using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

/// <summary>
/// Only a shutdown may stop a worker: with one worker less the gateway falls behind, and with none it stops aggregating.
/// </summary>
public class WorkerResilienceTest(RestartableRedisTestFixture redis) : IClassFixture<RestartableRedisTestFixture>
{
    private const int Workers = 6; // As in production.

    [Fact]
    public async Task Workers_Survive_Commands_Cancelled_By_The_Redis_Client()
    {
        // The redis client can end a command it couldn't send with a TaskCanceledException, without anyone stopping the app.
        var cancelPops = true;
        await using var connection = await ConnectAsync();
        await using var gateway = CreateGateway(services => services.Replace(ServiceDescriptor.Singleton(
            InterceptPops(connection, () => cancelPops ? Task.FromException<RedisValue[]?>(new TaskCanceledException()) : null))));

        gateway.StartServer();
        await gateway.WaitUntilAllWorkersLoggedAnErrorAsync();
        cancelPops = false;

        await AssertEveryWorkerWorksAsync(gateway, "after_cancelled_commands", expected: 50);
    }

    [Fact]
    public async Task Workers_Survive_A_Failure_To_Create_The_Redis_Client()
    {
        var fail = true;
        await using var connection = await ConnectAsync();
        await using var gateway = CreateGateway(services => services.Replace(ServiceDescriptor.Singleton<IConnectionMultiplexer>(
            _ => fail ? throw new InvalidOperationException("No redis client.") : connection)));

        gateway.StartServer();
        await gateway.WaitUntilAllWorkersLoggedAnErrorAsync();
        fail = false;

        await AssertEveryWorkerWorksAsync(gateway, "after_failed_client", expected: 50);
    }

    [Fact]
    public async Task Workers_Survive_A_Redis_Restart()
    {
        await using var gateway = CreateGateway();
        await AssertEveryWorkerWorksAsync(gateway, "around_restart", expected: 50);

        gateway.Logs.Clear();
        await redis.RedisContainer.StopAsync(TestContext.Current.CancellationToken);
        await gateway.WaitUntilAllWorkersLoggedAnErrorAsync();
        await redis.RedisContainer.StartAsync(TestContext.Current.CancellationToken);

        await AssertEveryWorkerWorksAsync(gateway, "around_restart", expected: 100); // What was aggregated before is still there.
    }

    [Fact]
    public async Task Workers_Survive_A_Redis_That_Hangs()
    {
        await using var gateway = CreateGateway();
        await AssertEveryWorkerWorksAsync(gateway, "around_hang", expected: 50);

        gateway.Logs.Clear();
        await redis.RedisContainer.PauseAsync(TestContext.Current.CancellationToken);
        try
        {
            await gateway.WaitUntilAllWorkersLoggedAnErrorAsync();
        }
        finally
        {
            await redis.RedisContainer.UnpauseAsync(TestContext.Current.CancellationToken);
        }

        await AssertEveryWorkerWorksAsync(gateway, "around_hang", expected: 100);
    }

    [Fact]
    public async Task Workers_Survive_Dropped_Redis_Connections()
    {
        await using var gateway = CreateGateway();
        await AssertEveryWorkerWorksAsync(gateway, "around_dropped_connections", expected: 50);

        for (int i = 0; i < 20; i++)
        {
            var result = await redis.RedisContainer.ExecAsync(["redis-cli", "CLIENT", "KILL", "TYPE", "normal"], TestContext.Current.CancellationToken);
            Assert.Equal(0, result.ExitCode);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        await AssertEveryWorkerWorksAsync(gateway, "around_dropped_connections", expected: 100);
    }

    [Fact]
    public async Task Workers_Start_Without_Redis_And_Pick_Up_Once_It_Is_There()
    {
        await using var gateway = CreateGateway();
        await redis.RedisContainer.StopAsync(TestContext.Current.CancellationToken);
        try
        {
            gateway.StartServer();
            await gateway.WaitUntilAllWorkersLoggedAnErrorAsync();
        }
        finally
        {
            await redis.RedisContainer.StartAsync(TestContext.Current.CancellationToken);
        }

        await AssertEveryWorkerWorksAsync(gateway, "after_late_redis", expected: 50);
    }

    [Fact]
    public async Task A_Shutdown_Stops_Every_Worker_Without_Errors()
    {
        await using var gateway = CreateGateway();
        await AssertEveryWorkerWorksAsync(gateway, "before_shutdown", expected: 50);

        await gateway.Services.GetRequiredService<IHost>().StopAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.All(Enumerable.Range(0, Workers), worker =>
            Assert.True(gateway.Logs.Contains(LogLevel.Information, $"Worker {worker} is stopping."), gateway.Logs.ToString()));
        Assert.False(gateway.Logs.HasAtLeast(LogLevel.Warning), gateway.Logs.ToString());
    }

    private GatewayFactory CreateGateway(Action<IServiceCollection>? configureServices = null)
    {
        return new GatewayFactory(() => redis.RedisConnectionString, Workers) { ConfigureTestServices = configureServices };
    }

    private Task<ConnectionMultiplexer> ConnectAsync() => ConnectionMultiplexer.ConnectAsync(redis.RedisConnectionString);

    private async Task AssertEveryWorkerWorksAsync(GatewayFactory gateway, string metric, int expected)
    {
        await gateway.WaitUntilAllWorkersPopAsync();

        await using var connection = await ConnectAsync();
        await gateway.EnqueueAsync(connection.GetDatabase(), new { type = "counter", name = metric, value = 1 }, 50);
        await gateway.WaitUntilQueueProcessedAsync();

        Assert.Contains($"\n{metric} {expected}\n", await gateway.GetMetricsAsync());
    }

    private static IConnectionMultiplexer InterceptPops(IConnectionMultiplexer connection, Func<Task<RedisValue[]?>?> pop)
    {
        return Interceptor<IConnectionMultiplexer>.Create(connection, (method, result) => method.Name == nameof(IConnectionMultiplexer.GetDatabase)
            ? Interceptor<IDatabase>.Create((IDatabase)result()!, (method, result) => method.Name == nameof(IDatabase.ListRightPopAsync) && pop() is { } replaced
                ? replaced
                : result())
            : result());
    }

    /// <summary>
    /// Passes the calls on an interface to the real object, unless the interceptor returns something else.
    /// </summary>
    public class Interceptor<T> : DispatchProxy where T : class
    {
        private T _target = null!;
        private Func<MethodInfo, Func<object?>, object?> _intercept = null!;

        public static T Create(T target, Func<MethodInfo, Func<object?>, object?> intercept)
        {
            var proxy = Create<T, Interceptor<T>>();
            var interceptor = (Interceptor<T>)(object)proxy;
            interceptor._target = target;
            interceptor._intercept = intercept;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return _intercept(targetMethod!, () => targetMethod!.Invoke(_target, args));
        }
    }
}
