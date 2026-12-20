using Microsoft.Extensions.Logging;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>
/// Deduplication of consumed messages on top of the existing idempotency store (no extra table): the broker
/// MessageId is the idempotency key and the owner is fixed. A completed key means the message was already processed.
/// </summary>
public sealed class IdempotencyProcessedMessageStore(IIdempotencyStore store, TimeProvider clock) : IProcessedMessageStore
{
    public const string Owner = "consumer";
    private const string RequestHash = "account-event";
    private static readonly StoredResponse Done = new(200, string.Empty, null);

    public async Task<MessageReservation> TryBeginAsync(string messageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var result = await store.BeginAsync(Key(messageId), Owner, RequestHash, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return result.Outcome switch
        {
            IdempotencyOutcome.Started => MessageReservation.Reserved,
            IdempotencyOutcome.InProgress => MessageReservation.InProgress,
            _ => MessageReservation.AlreadyProcessed,
        };
    }

    public Task CompleteAsync(string messageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        return store.CompleteAsync(Key(messageId), Owner, Done, cancellationToken);
    }

    public Task AbandonAsync(string messageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        return store.AbandonAsync(Key(messageId), Owner, cancellationToken);
    }

    private static string Key(string messageId) => "msg:" + messageId;
}

/// <summary>Read model of the example consumer: it records the received event in the structured log (no personal data).</summary>
public sealed partial class LoggingAccountEventProjection(ILogger<LoggingAccountEventProjection> logger) : IAccountEventProjection
{
    public Task ProjectAsync(AccountEvent accountEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        Projected(logger, accountEvent.Type, accountEvent.AccountId, accountEvent.EventId);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Account event {EventType} for account {AccountId} projected (event {EventId})")]
    private static partial void Projected(ILogger logger, string eventType, string accountId, string eventId);
}
