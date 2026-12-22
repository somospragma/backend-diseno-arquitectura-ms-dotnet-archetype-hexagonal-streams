using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using StackExchange.Redis;

namespace Pragma.Accounts.Infrastructure.Cache;

public sealed class CacheOptions
{
    public const string Section = "Cache";

    /// <summary>Redis connection string (Azure Cache for Redis). Comes from <c>ConnectionStrings:Redis</c> (Key Vault in Azure).</summary>
    [Required(AllowEmptyStrings = false)]
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Lifetime of each entry.</summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(5);

    [Range(100, 60_000)]
    public int ConnectTimeoutMilliseconds { get; set; } = 2_000;

    [Range(50, 60_000)]
    public int SyncTimeoutMilliseconds { get; set; } = 1_000;

    [Range(50, 60_000)]
    public int AsyncTimeoutMilliseconds { get; set; } = 1_000;
}

/// <summary>Serialization shape of a cached account: the domain aggregate is rebuilt through its factory.</summary>
internal sealed record CachedAccount(
    string Id,
    string HolderName,
    string Email,
    string AccountType,
    decimal Balance,
    string Status,
    string OwnerId,
    DateTimeOffset CreatedAt,
    string Revision)
{
    public static CachedAccount From(Versioned<Account> versioned) => From(versioned.Value, versioned.Revision);

    private static CachedAccount From(Account account, Revision revision) => new(
        account.Id.Value,
        account.HolderName.Value,
        account.Email.Value,
        account.AccountType.Value,
        account.Balance.Amount,
        account.Status.ToWire(),
        account.OwnerId,
        account.CreatedAt,
        revision.Value);

    /// <summary>Throws for an entry without revision (written by an older release): the gateway treats it as a miss.</summary>
    public Versioned<Account> ToDomain() => new(ToAccount(), new Pragma.Accounts.Domain.Ports.Accounts.Revision(Revision));

    private Account ToAccount() => Account.Restore(
        AccountId.Parse(Id),
        Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.HolderName.Parse(HolderName),
        Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Email.Parse(Email),
        Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.AccountType.Parse(AccountType),
        Money.Of(Balance),
        AccountStatusNames.TryParse(Status, out var status) ? status : throw new JsonException("Invalid cached status"),
        OwnerId,
        CreatedAt,
        null);
}

/// <summary>
/// Cache-aside over IDistributedCache (Azure Cache for Redis). If the cache fails the error is logged
/// and the flow continues: the cache must never take down a business operation.
/// </summary>
internal sealed partial class DistributedAccountCache(
    IDistributedCache cache,
    IOptions<CacheOptions> options,
    ILogger<DistributedAccountCache> logger) : ICacheGateway
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Versioned<Account>?> GetAsync(AccountId id, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await cache.GetAsync(Key(id.Value), cancellationToken).ConfigureAwait(false);
            return bytes is null ? null : JsonSerializer.Deserialize<CachedAccount>(bytes, Json)?.ToDomain();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheFailure(logger, "get", ex);
            return null;
        }
    }

    public async Task SetAsync(Versioned<Account> account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(CachedAccount.From(account), Json);
            var entry = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = options.Value.Ttl };
            await cache.SetAsync(Key(account.Value.Id.Value), bytes, entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheFailure(logger, "set", ex);
        }
    }

    public async Task EvictAsync(AccountId id, CancellationToken cancellationToken)
    {
        try
        {
            await cache.RemoveAsync(Key(id.Value), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheFailure(logger, "evict", ex);
        }
    }

    internal static string Key(string id) => $"accounts:{id}";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache operation '{Operation}' failed; continuing without cache")]
    private static partial void LogCacheFailure(ILogger logger, string operation, Exception exception);
}

/// <summary>Readiness of Redis. The cache is optional for correctness, so a failure degrades instead of failing readiness.</summary>
internal sealed class RedisHealthCheck(IDistributedCache cache) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await cache.GetAsync("health:probe", cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Degraded("Redis is unreachable; serving without cache", ex);
        }
    }
}

public static class CacheServiceCollectionExtensions
{
    /// <summary>Registers Azure Cache for Redis as the distributed account cache. Optional adapter.</summary>
    public static IServiceCollection AddRedisAccountCache(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<CacheOptions>()
            .BindConfiguration(CacheOptions.Section)
            .Configure<IConfiguration>((options, configuration) => options.ConnectionString = configuration.GetConnectionString("Redis") ?? string.Empty)
            .ValidateDataAnnotations()
            .Validate(o => o.Ttl > TimeSpan.Zero, "Cache:Ttl must be greater than zero")
            .ValidateOnStart();
        services.AddOptions<Microsoft.Extensions.Caching.StackExchangeRedis.RedisCacheOptions>()
            .Configure<IOptions<CacheOptions>>((redis, cacheOptions) =>
            {
                var settings = cacheOptions.Value;
                var configuration = ConfigurationOptions.Parse(settings.ConnectionString);
                configuration.ConnectTimeout = settings.ConnectTimeoutMilliseconds;
                configuration.SyncTimeout = settings.SyncTimeoutMilliseconds;
                configuration.AsyncTimeout = settings.AsyncTimeoutMilliseconds;
                configuration.AbortOnConnectFail = false;
                redis.ConfigurationOptions = configuration;
                redis.InstanceName = "pragma-accounts:";
            });
        services.AddStackExchangeRedisCache(_ => { });
        services.AddSingleton<ICacheGateway, DistributedAccountCache>();
        services.AddHealthChecks().AddCheck<RedisHealthCheck>("redis", tags: ["ready"]);
        return services;
    }
}
