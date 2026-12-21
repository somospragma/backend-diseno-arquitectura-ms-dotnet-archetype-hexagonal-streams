using Testcontainers.PostgreSql;
using Testcontainers.Redis;
namespace Pragma.Accounts.Tests.Integration;
/// <summary>
/// Real PostgreSQL in a container (Testcontainers). Image tags are pinned to a patch version.
/// Set SKIP_CONTAINER_TESTS=true (or 1) to skip these tests where Docker is not available: the container is never
/// built or started and every test that needs it is skipped with an explicit message, never failed.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public static bool Skip => ContainerTests.Skip;
    public string ConnectionString => _container?.GetConnectionString() ?? string.Empty;
    public async ValueTask InitializeAsync()
    {
        if (!Skip)
        {
            _container = new PostgreSqlBuilder("postgres:17.6-alpine").Build();
            await _container.StartAsync();
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
/// <summary>Real Redis in a container (Testcontainers). Honors SKIP_CONTAINER_TESTS like <see cref="PostgresFixture"/>.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private RedisContainer? _container;
    public string ConnectionString => _container?.GetConnectionString() ?? string.Empty;
    public async ValueTask InitializeAsync()
    {
        if (!ContainerTests.Skip)
        {
            _container = new RedisBuilder("redis:7.4.6-alpine").Build();
            await _container.StartAsync();
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
/// <summary>Switch shared by the container fixtures: SKIP_CONTAINER_TESTS=true or 1.</summary>
public static class ContainerTests
{
    public const string SkipMessage = "SKIP_CONTAINER_TESTS is set: Docker containers are not available";
    public static bool Skip
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("SKIP_CONTAINER_TESTS");
            return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
        }
    }
}
