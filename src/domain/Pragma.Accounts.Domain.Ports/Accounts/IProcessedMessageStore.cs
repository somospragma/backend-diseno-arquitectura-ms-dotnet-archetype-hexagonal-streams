using Pragma.Accounts.Domain.Model.Accounts;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Deduplication of consumed messages by broker message id (at-least-once delivery). Optional consumer profile.</summary>
public interface IProcessedMessageStore
{
    /// <summary>Reserves the message id, or reports that it was already processed or is being processed.</summary>
    Task<MessageReservation> TryBeginAsync(string messageId, CancellationToken cancellationToken);

    /// <summary>Marks the message as processed for good.</summary>
    Task CompleteAsync(string messageId, CancellationToken cancellationToken);

    /// <summary>Releases the reservation after a failure so the redelivery can be processed.</summary>
    Task AbandonAsync(string messageId, CancellationToken cancellationToken);
}
