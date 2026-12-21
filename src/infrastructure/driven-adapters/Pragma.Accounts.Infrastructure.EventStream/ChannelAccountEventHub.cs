using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.EventStream;

public sealed class EventStreamOptions
{
    public const string Section = "EventStream";

    /// <summary>
    /// Buffer per subscriber. When a slow consumer fills it the oldest events are dropped (DropOldest):
    /// a slow client never slows the publisher or other clients. Drops are counted in <c>accounts.stream.dropped</c>.
    /// </summary>
    [Range(1, 100_000)]
    public int SubscriberBufferSize { get; set; } = 256;
}

/// <summary>
/// In-process fan-out of domain events: every subscriber gets its own bounded Channel.
/// Broadcasting never blocks. Events reach live subscribers after the database transaction committed.
/// </summary>
internal sealed class ChannelAccountEventHub(EventStreamOptions options, AccountsMetrics metrics) : IAccountEventStream, IEventBroadcaster
{
    private readonly ConcurrentDictionary<Guid, Channel<AccountEvent>> _subscribers = new();

    public int SubscriberCount => _subscribers.Count;

    public Task BroadcastAsync(AccountEvent accountEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        foreach (var subscriber in _subscribers.Values)
        {
            // With DropOldest TryWrite always accepts; it only fails when the channel is already closed.
            subscriber.Writer.TryWrite(accountEvent);
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<AccountEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<AccountEvent>(
            new BoundedChannelOptions(options.SubscriberBufferSize)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            _ => metrics.StreamEventDropped());
        var id = Guid.NewGuid();
        _subscribers[id] = channel;
        metrics.StreamSubscriberAdded();
        try
        {
            await foreach (var accountEvent in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return accountEvent;
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
            metrics.StreamSubscriberRemoved();
        }
    }
}

public static class EventStreamServiceCollectionExtensions
{
    /// <summary>Registers the hub as <see cref="IAccountEventStream"/> and as <see cref="IEventBroadcaster"/>.</summary>
    public static IServiceCollection AddChannelEventStream(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<EventStreamOptions>()
            .BindConfiguration(EventStreamOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton(provider => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<EventStreamOptions>>().Value);
        services.AddSingleton<ChannelAccountEventHub>();
        services.AddSingleton<IAccountEventStream>(sp => sp.GetRequiredService<ChannelAccountEventHub>());
        services.AddSingleton<IEventBroadcaster>(sp => sp.GetRequiredService<ChannelAccountEventHub>());
        return services;
    }
}
