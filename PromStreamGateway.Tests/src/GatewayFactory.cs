using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

/// <summary>
/// Runs the real gateway against a redis, and knows how many metrics were sent to it.
/// </summary>
public partial class GatewayFactory(Func<string> redisConnectionString, int workers) : WebApplicationFactory<Program>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private long _enqueued;

    public LogCollector Logs { get; } = new();

    /// <summary>Changes the app's services, to inject failures.</summary>
    public Action<IServiceCollection>? ConfigureTestServices { get; init; }

    public RedisOptions RedisOptions => Services.GetRequiredService<IOptions<RedisOptions>>().Value;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((context, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "Redis:ConnectionString", redisConnectionString() },
                { "Redis:MetricQueueWorkers", workers.ToString(CultureInfo.InvariantCulture) }
            });
        });
        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureServices(services => ConfigureTestServices?.Invoke(services));
    }

    public async Task EnqueueAsync(IDatabase redis, object metric, int times)
    {
        await EnqueueRawAsync(redis, JsonSerializer.Serialize(metric), times);
    }

    public async Task EnqueueRawAsync(IDatabase redis, string json, int times)
    {
        for (int i = 0; i < times; i++)
        {
            await redis.ListLeftPushAsync(RedisOptions.MetricQueueKey, json);
            _enqueued++;
        }
    }

    /// <summary>
    /// Waits until the workers counted every enqueued metric as processed or dropped, which they do after aggregating it.
    /// An empty queue isn't enough: a worker may still be busy with what it popped.
    /// </summary>
    public async Task WaitUntilQueueProcessedAsync()
    {
        double handled = 0;
        await WaitUntilAsync(
            async () => (handled = HandledMetricsRegex().Matches(await GetMetricsAsync()).Sum(Value)) == _enqueued,
            () => $"{_enqueued} metrics were enqueued, but the workers handled {handled}.");
    }

    /// <summary>
    /// Waits until every worker popped from the (empty) queue since the call, so none of them has stopped.
    /// </summary>
    public async Task WaitUntilAllWorkersPopAsync()
    {
        var before = await GetEmptyPopsAsync();
        var idle = Enumerable.Range(0, workers).ToList();
        await WaitUntilAsync(
            async () =>
            {
                var now = await GetEmptyPopsAsync();
                idle.RemoveAll(worker => now.GetValueOrDefault(worker) > before.GetValueOrDefault(worker));
                return idle.Count == 0;
            },
            () => $"Workers {string.Join(", ", idle)} no longer read from the queue.");
    }

    /// <summary>
    /// Waits until every worker logged that it had an error and will continue, since the logs were last cleared.
    /// </summary>
    public async Task WaitUntilAllWorkersLoggedAnErrorAsync()
    {
        await WaitUntilAsync(
            () => Task.FromResult(Enumerable.Range(0, workers).All(worker => Logs.Contains(LogLevel.Error, $"Error in worker {worker}. Will continue."))),
            () => $"Not every worker logged an error:\n{Logs}");
    }

    public async Task<string> GetMetricsAsync()
    {
        using var client = CreateClient();
        using var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private async Task<Dictionary<int, double>> GetEmptyPopsAsync()
    {
        return EmptyPopsRegex().Matches(await GetMetricsAsync())
            .ToDictionary(match => int.Parse(match.Groups["worker"].Value, CultureInfo.InvariantCulture), Value);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string> failure)
    {
        var deadline = DateTime.UtcNow + Deadline;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Waited {Deadline.TotalSeconds} seconds. {failure()}");
            }
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static double Value(Match match) => double.Parse(match.Groups["value"].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^prom_stream_gateway_(processed|dropped)_metrics_total\{.*\} (?<value>\S+)$", RegexOptions.Multiline)]
    private static partial Regex HandledMetricsRegex();

    [GeneratedRegex(@"^prom_stream_gateway_redis_queue_empty_pops_total\{worker=""(?<worker>\d+)"".*\} (?<value>\S+)$", RegexOptions.Multiline)]
    private static partial Regex EmptyPopsRegex();
}
