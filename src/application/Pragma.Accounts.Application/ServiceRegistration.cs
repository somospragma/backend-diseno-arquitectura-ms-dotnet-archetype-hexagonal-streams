using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Cache;
//#if (consumer)
using Pragma.Accounts.Infrastructure.Consumer; // profile:consumer
//#endif
//#if (cosmos)
using Pragma.Accounts.Infrastructure.Cosmos; // profile:cosmos
//#endif
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Infrastructure.EventStream;
using Pragma.Accounts.Infrastructure.Helpers;
//#if (iso20022)
using Pragma.Accounts.Infrastructure.Iso20022; // profile:iso20022
//#endif
using Pragma.Accounts.Infrastructure.Messaging;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Application;

/// <summary>
/// Wiring of use cases and adapters. Every adapter is optional: Redis and Service Bus are registered only
/// when their configuration is present, and a no-op port takes their place otherwise.
/// </summary>
public static class ServiceRegistration
{
    public const string ServiceName = "pragma-accounts";
    public const string KeyVaultSection = "KeyVault";

    public static IServiceCollection AddAccountsUseCases(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<CreateAccountUseCase>();
        services.AddScoped<GetAccountUseCase>();
        services.AddScoped<ListAccountsUseCase>();
        services.AddScoped<UpdateAccountUseCase>();
        services.AddScoped<PatchAccountUseCase>();
        services.AddScoped<DeleteAccountUseCase>();
        services.AddScoped<SearchAccountsUseCase>();
        services.AddScoped<GetCreditScoreUseCase>();
        services.AddScoped<StreamAccountEventsUseCase>();
        return services;
    }

    public static IServiceCollection AddAccountsAdapters(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Domain events reach SSE subscribers straight from the in-process hub (after commit) and the
        // message broker through the transactional outbox + relay (Azure Service Bus).
        var messagingEnabled = !string.IsNullOrWhiteSpace(configuration[$"{ServiceBusOptions.Section}:QueueName"]);

        // Persistence:Provider selects the store: Postgres (default) or Cosmos (optional profile). The transactional
        // outbox only exists with PostgreSQL: with Cosmos the events are only broadcast to live subscribers (docs/profiles.md).
        var cosmos = false;
        //#if (cosmos)
        cosmos = string.Equals(configuration["Persistence:Provider"], "Cosmos", StringComparison.OrdinalIgnoreCase); // profile:cosmos
        //#endif
        var outboxEnabled = messagingEnabled && !cosmos;
        if (cosmos)
        {
            //#if (cosmos)
            services.AddCosmosPersistence(); // profile:cosmos
            //#endif
        }
        else
        {
            services.AddPostgresPersistence(enableOutbox: outboxEnabled);
        }

        if (outboxEnabled)
        {
            services.AddServiceBusOutboxRelay();
        }
        else
        {
            services.AddScoped<IEventPublisher, NoOpEventPublisher>();
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Redis")))
        {
            services.AddSingleton<ICacheGateway, NoCacheGateway>();
        }
        else
        {
            services.AddRedisAccountCache();
        }

        services.AddChannelEventStream();
        services.AddHttpCreditScoreGateway().AddCorrelationIdPropagation();
        //#if (iso20022)
        services.AddIso20022BalanceStatements(configuration); // profile:iso20022
        //#endif
        //#if (consumer)
        services.AddAccountEventConsumer(configuration); // profile:consumer
        //#endif
        return services;
    }

    /// <summary>
    /// Traces and metrics with OpenTelemetry (ASP.NET Core, HTTP client, runtime and the business meter). Azure Monitor
    /// exports them when APPLICATIONINSIGHTS_CONNECTION_STRING is set; OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set.
    /// </summary>
    public static IServiceCollection AddAccountsObservability(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddPragmaObservability(ServiceName);
        services.AddPragmaRedaction();
        var otel = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter(AccountsMetrics.MeterName));
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            otel.UseOtlpExporter();
        }

        if (!string.IsNullOrWhiteSpace(configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        {
            otel.UseAzureMonitor();
        }

        return services;
    }

    /// <summary>
    /// Loads secrets from Azure Key Vault (managed identity through DefaultAzureCredential) when <c>KeyVault:Uri</c>
    /// is set. Without it, configuration comes from environment variables only (local development).
    /// Secrets named <c>ConnectionStrings--Accounts</c> map to <c>ConnectionStrings:Accounts</c>; they reload periodically so a rotation needs no restart.
    /// </summary>
    public static IConfigurationBuilder AddAccountsKeyVault(this IConfigurationBuilder builder, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configuration);
        var vaultUri = configuration[$"{KeyVaultSection}:Uri"];
        if (string.IsNullOrWhiteSpace(vaultUri))
        {
            return builder;
        }

        var reloadMinutes = configuration.GetValue($"{KeyVaultSection}:ReloadIntervalMinutes", 5);
        builder.AddAzureKeyVault(
            new Uri(vaultUri),
            new DefaultAzureCredential(),
            new Azure.Extensions.AspNetCore.Configuration.Secrets.AzureKeyVaultConfigurationOptions
            {
                ReloadInterval = TimeSpan.FromMinutes(reloadMinutes),
            });
        return builder;
    }
}

/// <summary>Durable publisher used when no message broker is configured: events are only broadcast to live subscribers.</summary>
internal sealed class NoOpEventPublisher : IEventPublisher
{
    public Task PublishAsync(AccountEvent accountEvent, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Cache port used when Redis is not configured: every read is a miss.</summary>
internal sealed class NoCacheGateway : ICacheGateway
{
    public Task<Versioned<Account>?> GetAsync(AccountId id, CancellationToken cancellationToken) => Task.FromResult<Versioned<Account>?>(null);

    public Task SetAsync(Versioned<Account> account, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task EvictAsync(AccountId id, CancellationToken cancellationToken) => Task.CompletedTask;
}
