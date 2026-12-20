using System.ComponentModel.DataAnnotations;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;

namespace Pragma.Accounts.Infrastructure.Messaging;

public sealed class ServiceBusOptions
{
    public const string Section = "Messaging:ServiceBus";

    /// <summary>Namespace host name (for example my-bus.servicebus.windows.net). Used with managed identity (DefaultAzureCredential).</summary>
    public string? FullyQualifiedNamespace { get; set; }

    /// <summary>Connection string, only for local emulators. Prefer <see cref="FullyQualifiedNamespace"/> with managed identity.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Queue (or topic) that receives the domain events.</summary>
    [Required(AllowEmptyStrings = false)]
    public string QueueName { get; set; } = string.Empty;

    /// <summary>Capacity of the bounded Channel between the outbox poller and the sender.</summary>
    [Range(1, 100_000)]
    public int BufferCapacity { get; set; } = 500;

    /// <summary>Maximum messages per outbox claim and per broker send.</summary>
    [Range(1, 100)]
    public int BatchSize { get; set; } = 50;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a claimed outbox row stays reserved for this instance.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Delivery attempts before a message is dead-lettered in the outbox.</summary>
    [Range(1, 50)]
    public int MaxAttempts { get; set; } = 8;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Timeout of one broker send (applies to the SDK try timeout and to the relay).</summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

internal sealed class ServiceBusOptionsValidator : IValidateOptions<ServiceBusOptions>
{
    public ValidateOptionsResult Validate(string? name, ServiceBusOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.FullyQualifiedNamespace) && string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            failures.Add("Set Messaging:ServiceBus:FullyQualifiedNamespace (managed identity) or Messaging:ServiceBus:ConnectionString (emulator)");
        }

        RequirePositive(failures, options.PollInterval, nameof(options.PollInterval));
        RequirePositive(failures, options.LeaseDuration, nameof(options.LeaseDuration));
        RequirePositive(failures, options.RetryBaseDelay, nameof(options.RetryBaseDelay));
        RequirePositive(failures, options.RetryMaxDelay, nameof(options.RetryMaxDelay));
        RequirePositive(failures, options.SendTimeout, nameof(options.SendTimeout));
        if (options.RetryMaxDelay < options.RetryBaseDelay)
        {
            failures.Add("RetryMaxDelay must not be lower than RetryBaseDelay");
        }

        if (options.LeaseDuration <= options.SendTimeout)
        {
            failures.Add("LeaseDuration must be greater than SendTimeout so a claim outlives a slow send");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void RequirePositive(List<string> failures, TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero)
        {
            failures.Add($"{name} must be greater than zero");
        }
    }
}

/// <summary>Sends outbox messages to Azure Service Bus. The event id is the MessageId so the queue can apply duplicate detection.</summary>
internal sealed class ServiceBusOutboxDispatcher(ServiceBusSender sender) : IOutboxDispatcher
{
    public const string ContentType = "application/json";

    public Task SendAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return sender.SendMessagesAsync(messages.Select(ToMessage).ToList(), cancellationToken);
    }

    internal static ServiceBusMessage ToMessage(OutboxMessage message) => new(BinaryData.FromString(message.Payload))
    {
        MessageId = message.Id,
        ContentType = ContentType,
        Subject = message.Type,
        ApplicationProperties =
        {
            ["eventType"] = message.Type,
            ["schemaVersion"] = message.SchemaVersion,
        },
    };
}

/// <summary>Readiness of the broker integration. Sustained delivery failures degrade (not fail) readiness: the outbox keeps the events.</summary>
internal sealed class ServiceBusHealthCheck(RelayHealthState state, ServiceBusClient client) : IHealthCheck
{
    internal const int FailureThreshold = 5;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (client.IsClosed)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("Service Bus client is closed"));
        }

        return Task.FromResult(state.ConsecutiveFailures >= FailureThreshold
            ? HealthCheckResult.Degraded($"{state.ConsecutiveFailures} consecutive outbox delivery failures; events are retained in the outbox")
            : HealthCheckResult.Healthy());
    }
}

public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Azure Service Bus adapter: the relay that delivers the transactional outbox, its
    /// bounded buffer and a readiness check. The adapter is optional: without it the outbox is not used.
    /// </summary>
    public static IServiceCollection AddServiceBusOutboxRelay(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<ServiceBusOptions>()
            .BindConfiguration(ServiceBusOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ServiceBusOptions>, ServiceBusOptionsValidator>();
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<ServiceBusOptions>>().Value;
            var clientOptions = new ServiceBusClientOptions
            {
                RetryOptions = new ServiceBusRetryOptions
                {
                    Mode = ServiceBusRetryMode.Exponential,
                    MaxRetries = 3,
                    Delay = TimeSpan.FromMilliseconds(800),
                    MaxDelay = TimeSpan.FromSeconds(10),
                    TryTimeout = options.SendTimeout,
                },
            };
            return string.IsNullOrWhiteSpace(options.ConnectionString)
                ? new ServiceBusClient(options.FullyQualifiedNamespace, new DefaultAzureCredential(), clientOptions)
                : new ServiceBusClient(options.ConnectionString, clientOptions);
        });
        services.AddSingleton(provider =>
            provider.GetRequiredService<ServiceBusClient>().CreateSender(provider.GetRequiredService<IOptions<ServiceBusOptions>>().Value.QueueName));
        services.AddSingleton<IOutboxDispatcher, ServiceBusOutboxDispatcher>();
        services.AddSingleton<RelayHealthState>();
        services.AddSingleton(TimeProvider.System);
        services.AddHostedService<OutboxRelayService>();
        services.AddHealthChecks().AddCheck<ServiceBusHealthCheck>("servicebus", tags: ["ready"]);
        return services;
    }
}
