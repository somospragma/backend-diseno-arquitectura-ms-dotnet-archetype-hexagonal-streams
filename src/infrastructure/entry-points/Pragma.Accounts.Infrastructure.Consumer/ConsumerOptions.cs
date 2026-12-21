using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>Settings of the optional broker consumer. Nothing is registered unless <see cref="Enabled"/> is true.</summary>
public sealed class ConsumerOptions
{
    public const string Section = "Consumer";

    public bool Enabled { get; set; }

    /// <summary>Namespace host name (for example my-bus.servicebus.windows.net). Used with managed identity (DefaultAzureCredential).</summary>
    public string? FullyQualifiedNamespace { get; set; }

    /// <summary>Connection string, only for local emulators.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Queue that carries the account events.</summary>
    [Required(AllowEmptyStrings = false)]
    public string QueueName { get; set; } = string.Empty;

    /// <summary>Messages processed in parallel by this instance.</summary>
    [Range(1, 64)]
    public int MaxConcurrentCalls { get; set; } = 4;

    [Range(0, 1000)]
    public int PrefetchCount { get; set; } = 20;

    /// <summary>Deliveries before the consumer dead-letters a message that keeps failing (should match the queue MaxDeliveryCount).</summary>
    [Range(1, 100)]
    public int MaxDeliveryCount { get; set; } = 10;

    /// <summary>Key of the application property that carries the correlation id of the producer.</summary>
    public string CorrelationIdProperty { get; set; } = "correlationId";
}

internal sealed class ConsumerOptionsValidator : IValidateOptions<ConsumerOptions>
{
    public ValidateOptionsResult Validate(string? name, ConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Enabled && string.IsNullOrWhiteSpace(options.FullyQualifiedNamespace) && string.IsNullOrWhiteSpace(options.ConnectionString)
            ? ValidateOptionsResult.Fail("Set Consumer:FullyQualifiedNamespace (managed identity) or Consumer:ConnectionString (emulator)")
            : ValidateOptionsResult.Success;
    }
}
