using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>A broker message as the processor sees it (independent of the Service Bus SDK types).</summary>
public sealed record IncomingMessage(
    string MessageId,
    string? Subject,
    int DeliveryCount,
    BinaryData Body,
    IReadOnlyDictionary<string, object> ApplicationProperties);

/// <summary>How the processor settles a message with the broker.</summary>
public interface IMessageSettlement
{
    /// <summary>Acknowledges the message: it is removed from the queue.</summary>
    Task CompleteAsync(CancellationToken cancellationToken);

    /// <summary>Releases the message so the broker delivers it again.</summary>
    Task AbandonAsync(CancellationToken cancellationToken);

    /// <summary>Moves the message to the dead-letter queue.</summary>
    Task DeadLetterAsync(string reason, string description, CancellationToken cancellationToken);
}

/// <summary>
/// Handles one message: deduplicates by MessageId, validates the contract, runs the use case and settles the message.
/// A failure never escapes: an invalid message is dead-lettered, a transient failure is abandoned until the delivery
/// limit is reached and then dead-lettered explicitly. Only after the processing finished is the message completed.
/// </summary>
public sealed partial class AccountEventMessageProcessor(
    IServiceScopeFactory scopes,
    IOptions<ConsumerOptions> options,
    AccountsMetrics metrics,
    ILogger<AccountEventMessageProcessor> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task ProcessAsync(IncomingMessage message, IMessageSettlement settlement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(settlement);
        var settings = options.Value;
        message.ApplicationProperties.TryGetValue(settings.CorrelationIdProperty, out var correlation);
        using var scopeLog = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlation?.ToString(), ["MessageId"] = message.MessageId });
        var accountEvent = TryRead(message);
        if (accountEvent is null)
        {
            await DeadLetterAsync(settlement, "InvalidMessage", "The body is not an account event", "invalid", cancellationToken).ConfigureAwait(false);
            return;
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<IProcessedMessageStore>();
            var useCase = scope.ServiceProvider.GetRequiredService<HandleAccountEventUseCase>();
            try
            {
                var reservation = await store.TryBeginAsync(message.MessageId, cancellationToken).ConfigureAwait(false);
                if (reservation != MessageReservation.Reserved)
                {
                    await SettleWithoutProcessingAsync(reservation, settlement, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandleAsync(message, accountEvent, store, useCase, settlement, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await FailAsync(message, store, settlement, settings, ex, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task SettleWithoutProcessingAsync(MessageReservation reservation, IMessageSettlement settlement, CancellationToken cancellationToken)
    {
        if (reservation == MessageReservation.AlreadyProcessed)
        {
            await settlement.CompleteAsync(cancellationToken).ConfigureAwait(false);
            metrics.ConsumerMessageHandled("duplicate");
            return;
        }

        await settlement.AbandonAsync(cancellationToken).ConfigureAwait(false);
        metrics.ConsumerMessageHandled("in_progress");
    }

    private async Task HandleAsync(
        IncomingMessage message,
        AccountEvent accountEvent,
        IProcessedMessageStore store,
        HandleAccountEventUseCase useCase,
        IMessageSettlement settlement,
        CancellationToken cancellationToken)
    {
        try
        {
            await useCase.ExecuteAsync(accountEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (BusinessException ex)
        {
            await store.AbandonAsync(message.MessageId, cancellationToken).ConfigureAwait(false);
            await DeadLetterAsync(settlement, "InvalidEvent", ex.Message, "dead_lettered", cancellationToken).ConfigureAwait(false);
            return;
        }

        await store.CompleteAsync(message.MessageId, cancellationToken).ConfigureAwait(false);
        await settlement.CompleteAsync(cancellationToken).ConfigureAwait(false);
        metrics.ConsumerMessageHandled("processed");
    }

    private async Task FailAsync(
        IncomingMessage message,
        IProcessedMessageStore store,
        IMessageSettlement settlement,
        ConsumerOptions settings,
        Exception failure,
        CancellationToken cancellationToken)
    {
        FailureLogged(logger, failure, message.MessageId, message.DeliveryCount);
        try
        {
            await store.AbandonAsync(message.MessageId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FailureLogged(logger, ex, message.MessageId, message.DeliveryCount);
        }

        if (message.DeliveryCount >= settings.MaxDeliveryCount)
        {
            await DeadLetterAsync(settlement, "MaxDeliveryCountExceeded", failure.GetType().Name, "dead_lettered", cancellationToken).ConfigureAwait(false);
            return;
        }

        await settlement.AbandonAsync(cancellationToken).ConfigureAwait(false);
        metrics.ConsumerMessageHandled("abandoned");
    }

    private async Task DeadLetterAsync(IMessageSettlement settlement, string reason, string description, string outcome, CancellationToken cancellationToken)
    {
        await settlement.DeadLetterAsync(reason, description, cancellationToken).ConfigureAwait(false);
        metrics.ConsumerMessageHandled(outcome);
    }

    private static AccountEvent? TryRead(IncomingMessage message)
    {
        try
        {
            var accountEvent = message.Body.ToObjectFromJson<AccountEvent>(Json);
            return accountEvent is { AccountId.Length: > 0, Type.Length: > 0 } ? accountEvent : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Processing of message {MessageId} failed (delivery {DeliveryCount})")]
    private static partial void FailureLogged(ILogger logger, Exception exception, string messageId, int deliveryCount);
}
