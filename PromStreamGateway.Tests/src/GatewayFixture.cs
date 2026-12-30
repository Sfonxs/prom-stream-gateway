public class GatewayFixture : IAsyncLifetime
{
    private readonly RedisTestFixture _redisFixture = new();

    public GatewayFactory Gateway { get; }

    public GatewayFixture()
    {
        Gateway = new GatewayFactory(() => _redisFixture.RedisConnectionString, workers: 2);
    }

    public async ValueTask InitializeAsync() => await _redisFixture.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await Gateway.DisposeAsync();  // Stops the WebApplicationFactory (shuts down the app)

        await _redisFixture.DisposeAsync();  // Now safely shut down Redis
        GC.SuppressFinalize(this);
    }
}
