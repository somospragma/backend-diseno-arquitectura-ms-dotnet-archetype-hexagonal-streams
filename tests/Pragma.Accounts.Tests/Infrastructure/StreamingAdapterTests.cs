using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.EventStream;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Tests.Infrastructure;

/// <summary>The in-process hub: one bounded Channel per subscriber, DropOldest, never blocks the publisher.</summary>
public sealed class ChannelAccountEventHubTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly TestMeterFactory _meterFactory = new();

    private ChannelAccountEventHub Hub(int buffer = 256) => new(new EventStreamOptions { SubscriberBufferSize = buffer }, new AccountsMetrics(_meterFactory));

    private static AccountEvent Event(string id) => new(id, $"evt-{id}", AccountEventTypes.Updated, TestData.Now, "owner-1");

    [Fact]
    public async Task Broadcast_FansOutToEverySubscriber()
    {
        var hub = Hub();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        await using var first = hub.SubscribeAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        await using var second = hub.SubscribeAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var firstNext = first.MoveNextAsync();
        var secondNext = second.MoveNextAsync();
        await WaitForSubscribersAsync(hub, 2);

        await hub.BroadcastAsync(Event("a"), _ct);

        Assert.True(await firstNext);
        Assert.True(await secondNext);
        Assert.Equal("a", first.Current.AccountId);
        Assert.Equal("a", second.Current.AccountId);
    }

    [Fact]
    public async Task SlowSubscriber_DropsOldestEvents_AndCountsThem()
    {
        using var dropped = new MetricCollector<long>(_meterFactory, AccountsMetrics.MeterName, "accounts.stream.dropped");
        var hub = Hub(buffer: 2);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        await using var subscriber = hub.SubscribeAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        var pending = subscriber.MoveNextAsync();
        await WaitForSubscribersAsync(hub, 1);

        // The pending reader takes the first one; of the next 3 only the 2 newest fit.
        await hub.BroadcastAsync(Event("1"), _ct);
        Assert.True(await pending);
        foreach (var id in new[] { "2", "3", "4" })
        {
            await hub.BroadcastAsync(Event(id), _ct);
        }

        Assert.True(await subscriber.MoveNextAsync());
        Assert.Equal("3", subscriber.Current.AccountId);
        Assert.True(await subscriber.MoveNextAsync());
        Assert.Equal("4", subscriber.Current.AccountId);
        Assert.Equal(1, dropped.GetMeasurementSnapshot().EvaluateAsCounter());
    }

    [Fact]
    public async Task Cancelling_Unsubscribes_AndUpdatesTheSubscriberGauge()
    {
        using var subscribers = new MetricCollector<long>(_meterFactory, AccountsMetrics.MeterName, "accounts.stream.subscribers");
        var hub = Hub();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var reading = Task.Run(
            async () =>
            {
                await foreach (var _ in hub.SubscribeAsync(cts.Token))
                {
                }
            },
            _ct);
        await WaitForSubscribersAsync(hub, 1);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        Assert.Equal(0, hub.SubscriberCount);
        Assert.Equal(0, subscribers.GetMeasurementSnapshot().EvaluateAsCounter());
    }

    [Fact]
    public async Task Broadcast_WithoutSubscribers_Completes()
    {
        var hub = Hub();

        await hub.BroadcastAsync(Event("a"), _ct);

        Assert.Equal(0, hub.SubscriberCount);
        await Assert.ThrowsAsync<ArgumentNullException>(() => hub.BroadcastAsync(null!, _ct));
    }

    [Fact]
    public void Registration_ExposesTheHubAsStreamAndBroadcaster_AndValidatesTheBuffer()
    {
        var provider = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<AccountsMetrics>()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["EventStream:SubscriberBufferSize"] = "8" }).Build())
            .AddChannelEventStream()
            .BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<IAccountEventStream>(), provider.GetRequiredService<IEventBroadcaster>());
        Assert.Equal(8, provider.GetRequiredService<IOptions<EventStreamOptions>>().Value.SubscriberBufferSize);

        var invalid = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["EventStream:SubscriberBufferSize"] = "0" }).Build())
            .AddChannelEventStream()
            .BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => invalid.GetRequiredService<IOptions<EventStreamOptions>>().Value);
    }

    private static async Task WaitForSubscribersAsync(ChannelAccountEventHub hub, int expected)
    {
        for (var i = 0; i < 200 && hub.SubscriberCount < expected; i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.Equal(expected, hub.SubscriberCount);
    }
}
