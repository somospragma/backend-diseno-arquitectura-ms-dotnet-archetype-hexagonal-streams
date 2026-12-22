using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Cache;

namespace Pragma.Accounts.Tests.Integration;

/// <summary>The cache adapter against a real Redis: cache-aside round trip, eviction, TTL and readiness.</summary>
public sealed class RedisIntegrationTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private ServiceProvider _provider = null!;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(ContainerTests.Skip, ContainerTests.SkipMessage);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Redis"] = redis.ConnectionString,
            ["Cache:Ttl"] = "00:00:02",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddRedisAccountCache();
        _provider = services.BuildServiceProvider();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetGetEvict_RoundTripsAnAccountThroughRedis()
    {
        var cache = _provider.GetRequiredService<ICacheGateway>();
        var id = AccountId.Parse("redis-1");
        await cache.SetAsync(TestData.Stored("redis-1", revision: "3"), _ct);

        var cached = await cache.GetAsync(id, _ct);
        await cache.EvictAsync(id, _ct);

        Assert.Equal("redis-1", cached!.Value.Id.Value);
        Assert.Equal("3", cached.Revision.Value);
        Assert.Equal("owner-1", cached.Value.OwnerId);
        Assert.Null(await cache.GetAsync(id, _ct));
    }

    [Fact]
    public async Task Entries_ExpireAfterTheConfiguredTtl()
    {
        var cache = _provider.GetRequiredService<ICacheGateway>();
        await cache.SetAsync(TestData.Stored("redis-ttl"), _ct);

        await Task.Delay(TimeSpan.FromSeconds(3), _ct);

        Assert.Null(await cache.GetAsync(AccountId.Parse("redis-ttl"), _ct));
    }

    [Fact]
    public async Task ReadinessCheck_ReportsHealthyWhenRedisIsUp()
    {
        var registration = _provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single(r => r.Name == "redis");
        var check = registration.Factory(_provider);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, _ct);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }
}
