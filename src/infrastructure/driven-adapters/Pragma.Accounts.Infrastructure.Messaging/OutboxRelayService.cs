using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Messaging;

/// <summary>Delivers a batch of outbox messages to the broker. All-or-nothing: an exception means none was accepted.</summary>
internal interface IOutboxDispatcher
{
    Task SendAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken);
}

/// <summary>Tracks the outcome of the latest deliveries so readiness can report a sustained broker failure.</summary>
internal sealed class RelayHealthState
{
    private int _consecutiveFailures;

    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    public void Succeeded() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    public void Failed() => Interlocked.Increment(ref _consecutiveFailures);
}

/// <summary>
/// Transactional outbox relay. A producer claims due messages from the outbox table and writes them to a bounded Channel
/// (FullMode.Wait: when the sender is slow the producer waits, which is the backpressure toward the database).
/// A consumer drains the Channel in batches and delivers them to Azure Service Bus.
/// Delivery is at-least-once: failures are retried with exponential backoff and jitter; after
/// <see cref="ServiceBusOptions.MaxAttempts"/> the message is dead-lettered in the outbox table (see the DLQ runbook).
/// </summary>
internal sealed partial class OutboxRelayService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOutboxDispatcher _dispatcher;
    private readonly ServiceBusOptions _options;
    private readonly TimeProvider _clock;
    private readonly AccountsMetrics _metrics;
    private readonly RelayHealthState _health;
    private readonly ILogger<OutboxRelayService> _logger;

    public OutboxRelayService(
        IServiceScopeFactory scopes,
        IOutboxDispatcher dispatcher,
        IOptions<ServiceBusOptions> options,
        TimeProvider clock,
        AccountsMetrics metrics,
        RelayHealthState health,
        ILogger<OutboxRelayService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _scopes = scopes;
        _dispatcher = dispatcher;
        _options = options.Value;
        _clock = clock;
        _metrics = metrics;
        _health = health;
        _logger = logger;
        Buffer = Channel.CreateBounded<OutboxMessage>(new BoundedChannelOptions(_options.BufferCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
    }

    /// <summary>Bounded buffer between the outbox poller and the broker sender.</summary>
    internal Channel<OutboxMessage> Buffer { get; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) =>
        await Task.WhenAll(ProduceAsync(stoppingToken), ConsumeAsync()).ConfigureAwait(false);

    /// <summary>Claims due messages and queues them for the sender. Returns how many were queued.</summary>
    internal async Task<int> EnqueueDueAsync(CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
            var claimed = await store.ClaimPendingAsync(_options.BatchSize, _options.LeaseDuration, _clock.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
            foreach (var message in claimed)
            {
                await Buffer.Writer.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            }

            _metrics.SetOutboxBacklog(await store.CountPendingAsync(cancellationToken).ConfigureAwait(false));
            return claimed.Count;
        }
    }

    /// <summary>Reads up to one batch from the buffer and delivers it. Returns how many messages were taken.</summary>
    internal async Task<int> DrainOnceAsync(CancellationToken cancellationToken)
    {
        var batch = new List<OutboxMessage>(_options.BatchSize);
        while (batch.Count < _options.BatchSize && Buffer.Reader.TryRead(out var message))
        {
            batch.Add(message);
        }

        if (batch.Count > 0)
        {
            await DeliverAsync(batch, cancellationToken).ConfigureAwait(false);
        }

        return batch.Count;
    }

    private async Task ProduceAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var queued = 0;
                try
                {
                    queued = await EnqueueDueAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The data store is unavailable: events stay in the outbox table, so wait and try again.
                    LogPollFailed(_logger, ex);
                    _health.Failed();
                }

                if (queued == 0)
                {
                    await Task.Delay(_options.PollInterval, _clock, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Orderly shutdown: the consumer drains what is already buffered.
        }
        finally
        {
            Buffer.Writer.TryComplete();
        }
    }

    private async Task ConsumeAsync()
    {
        // Not tied to the stopping token: the buffer is completed on shutdown and drained here.
        while (await Buffer.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            await DrainOnceAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task DeliverAsync(IReadOnlyList<OutboxMessage> batch, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.SendTimeout);
        try
        {
            await _dispatcher.SendAsync(batch, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _health.Failed();
            await RecordFailureAsync(batch, ex, cancellationToken).ConfigureAwait(false);
            return;
        }

        _health.Succeeded();
        _metrics.EventsDispatched(batch.Count);
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                await store.MarkDispatchedAsync(batch.Select(m => m.Id).ToList(), _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Sent but not recorded: the lease expires and the messages go out again (duplicates are expected, consumers deduplicate by MessageId).
            LogMarkFailed(_logger, batch.Count, ex);
        }
    }

    private async Task RecordFailureAsync(IReadOnlyList<OutboxMessage> batch, Exception error, CancellationToken cancellationToken)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
            foreach (var message in batch)
            {
                _metrics.EventDispatchFailed(message.Type);
                var exhausted = message.Attempts >= _options.MaxAttempts;
                try
                {
                    await store.MarkFailedAsync(
                        message.Id,
                        error.Message,
                        exhausted ? null : _clock.GetUtcNow() + Backoff(message.Attempts),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception markError)
                {
                    LogMarkFailed(_logger, 1, markError);
                    continue;
                }

                if (exhausted)
                {
                    _metrics.EventDeadLettered(message.Type);
                    LogDeadLettered(_logger, message.Id, message.Type, message.Attempts, error);
                }
                else
                {
                    LogRetry(_logger, message.Id, message.Attempts, error);
                }
            }
        }
    }

    internal TimeSpan Backoff(int attempts)
    {
        var exponent = Math.Min(Math.Max(attempts - 1, 0), 16);
        var delay = TimeSpan.FromTicks(Math.Min(_options.RetryBaseDelay.Ticks * (1L << exponent), _options.RetryMaxDelay.Ticks));
        var jitter = delay.TotalMilliseconds * 0.2 * Random.Shared.NextDouble();
        return delay + TimeSpan.FromMilliseconds(jitter);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox poll failed; events remain stored and will be retried")]
    private static partial void LogPollFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbox event {EventId} not delivered (attempt {Attempt}); it will be retried")]
    private static partial void LogRetry(ILogger logger, string eventId, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox event {EventId} ({EventType}) dead-lettered after {Attempts} attempts")]
    private static partial void LogDeadLettered(ILogger logger, string eventId, string eventType, int attempts, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record the delivery state of {Count} outbox events; they may be delivered again")]
    private static partial void LogMarkFailed(ILogger logger, int count, Exception exception);
}
