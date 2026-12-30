using System.Net;
using System.Net.Sockets;
using Testcontainers.Redis;

public class RedisTestFixture : IAsyncLifetime
{
    // The same image and command as production.
    private const string Image = "redis:7.4.11-alpine";
    private static readonly string[] Command = ["redis-server", "--save", "", "--appendonly", "no"];

    public RedisContainer RedisContainer { get; }

    public string RedisConnectionString { get; private set; } = string.Empty;

    public RedisTestFixture() : this(fixedPort: false) { }

    /// <param name="fixedPort">Docker gives a random port a new number when the container restarts, a fixed one stays.</param>
    protected RedisTestFixture(bool fixedPort)
    {
        var builder = new RedisBuilder(Image).WithCommand(Command);
        RedisContainer = (fixedPort ? builder.WithPortBinding(GetFreePort(), 6379) : builder).Build();
    }

    public async ValueTask InitializeAsync()
    {
        await RedisContainer.StartAsync();
        RedisConnectionString = RedisContainer.GetConnectionString(); // Only known while the container runs.
    }

    public async ValueTask DisposeAsync()
    {
        await RedisContainer.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public class RestartableRedisTestFixture() : RedisTestFixture(fixedPort: true) { }
