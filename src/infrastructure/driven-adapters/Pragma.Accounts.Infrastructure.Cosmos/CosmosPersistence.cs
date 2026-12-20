using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>Cosmos DB settings. Authentication is Microsoft Entra ID (DefaultAzureCredential); the connection string is only for the emulator.</summary>
public sealed class CosmosOptions
{
    public const string Section = "Persistence:Cosmos";

    /// <summary>Account endpoint, for example https://my-account.documents.azure.com:443/.</summary>
    public string? AccountEndpoint { get; set; }

    /// <summary>Connection string, only for the local emulator.</summary>
    public string? ConnectionString { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string DatabaseName { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false)]
    public string ContainerName { get; set; } = "accounts";

    [Range(0, 20)]
    public int MaxRetryAttemptsOnRateLimited { get; set; } = 5;

    [Range(1, 600)]
    public int RequestTimeoutSeconds { get; set; } = 30;
}

internal sealed class CosmosOptionsValidator : IValidateOptions<CosmosOptions>
{
    public ValidateOptionsResult Validate(string? name, CosmosOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return string.IsNullOrWhiteSpace(options.AccountEndpoint) && string.IsNullOrWhiteSpace(options.ConnectionString)
            ? ValidateOptionsResult.Fail("Set Persistence:Cosmos:AccountEndpoint (managed identity) or Persistence:Cosmos:ConnectionString (emulator)")
            : ValidateOptionsResult.Success;
    }
}

/// <summary>Unit of work without a transaction: Cosmos has no cross-document transaction here, the aggregate is a single document.</summary>
internal sealed class NonTransactionalUnitOfWork : IUnitOfWork
{
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        return work(cancellationToken);
    }
}

/// <summary>
/// Idempotency store in memory (per instance). With the Cosmos provider there is no shared table: a retry that reaches
/// another instance is not detected. See docs/profiles.md for the production alternative (a Cosmos container with TTL).
/// </summary>
internal sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly TimeSpan InProgressTimeout = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private readonly Dictionary<(string Owner, string Key), Entry> _entries = [];

    public Task<IdempotencyResult> BeginAsync(string key, string ownerId, string requestHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var id = (ownerId, key);
            if (_entries.TryGetValue(id, out var existing) && (existing.ExpiresAt <= now || (existing.Response is null && existing.CreatedAt + InProgressTimeout <= now)))
            {
                _entries.Remove(id);
            }

            if (!_entries.TryGetValue(id, out var entry))
            {
                _entries[id] = new Entry(requestHash, now, now + Retention);
                return Task.FromResult(new IdempotencyResult(IdempotencyOutcome.Started));
            }

            if (!string.Equals(entry.RequestHash, requestHash, StringComparison.Ordinal))
            {
                return Task.FromResult(new IdempotencyResult(IdempotencyOutcome.Mismatch));
            }

            return Task.FromResult(entry.Response is { } stored
                ? new IdempotencyResult(IdempotencyOutcome.Replay, stored)
                : new IdempotencyResult(IdempotencyOutcome.InProgress));
        }
    }

    public Task CompleteAsync(string key, string ownerId, StoredResponse response, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue((ownerId, key), out var entry))
            {
                entry.Response = response;
            }
        }

        return Task.CompletedTask;
    }

    public Task AbandonAsync(string key, string ownerId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue((ownerId, key), out var entry) && entry.Response is null)
            {
                _entries.Remove((ownerId, key));
            }
        }

        return Task.CompletedTask;
    }

    private sealed class Entry(string requestHash, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        public string RequestHash { get; } = requestHash;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public StoredResponse? Response { get; set; }
    }
}

/// <summary>Readiness of the Cosmos container: a failed ping makes the instance not ready.</summary>
internal sealed class CosmosHealthCheck(IAccountDocumentStore store) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await store.PingAsync(cancellationToken).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Cosmos DB is not reachable", ex);
        }
    }
}

public static class CosmosPersistenceServiceCollectionExtensions
{
    /// <summary>
    /// Registers Azure Cosmos DB as the implementation of the account repository (<c>Persistence:Provider=Cosmos</c>). Events are not
    /// published through an outbox with this provider (the publisher is registered by the composition root).
    /// </summary>
    public static IServiceCollection AddCosmosPersistence(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<CosmosOptions>()
            .BindConfiguration(CosmosOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CosmosOptions>, CosmosOptionsValidator>();
        services.AddSingleton(provider => CreateClient(provider.GetRequiredService<IOptions<CosmosOptions>>().Value));
        services.AddSingleton<IAccountDocumentStore>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<CosmosOptions>>().Value;
            return new CosmosAccountDocumentStore(provider.GetRequiredService<CosmosClient>().GetContainer(options.DatabaseName, options.ContainerName));
        });
        services.AddSingleton<IAccountRepository, CosmosAccountRepository>();
        services.AddSingleton<IUnitOfWork, NonTransactionalUnitOfWork>();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddHealthChecks().AddCheck<CosmosHealthCheck>("cosmos", tags: ["ready"]);
        return services;
    }

    [ExcludeFromCodeCoverage(Justification = "Creates the SDK client with real credentials")]
    internal static CosmosClient CreateClient(CosmosOptions options)
    {
        var clientOptions = new CosmosClientOptions
        {
            ApplicationName = "pragma-accounts",
            MaxRetryAttemptsOnRateLimitedRequests = options.MaxRetryAttemptsOnRateLimited,
            RequestTimeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds),
            UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web),
        };
        return string.IsNullOrWhiteSpace(options.ConnectionString)
            ? new CosmosClient(options.AccountEndpoint, new DefaultAzureCredential(), clientOptions)
            : new CosmosClient(options.ConnectionString, clientOptions);
    }
}
