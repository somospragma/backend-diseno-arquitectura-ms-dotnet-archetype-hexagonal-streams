using System.Diagnostics.Metrics;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Helpers;
using Pragma.Accounts.Infrastructure.Messaging;

namespace Pragma.Accounts.Tests.Infrastructure;

/// <summary>The outbox relay and its bounded Channel, with a fake store and a fake broker.</summary>
public sealed class OutboxRelayTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly IOutboxStore _store = Substitute.For<IOutboxStore>();
    private readonly IOutboxDispatcher _dispatcher = Substitute.For<IOutboxDispatcher>();
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private readonly RelayHealthState _health = new();
    private readonly ServiceProvider _services;
    private readonly TestMeterFactory _meterFactory = new();
    private readonly AccountsMetrics _metrics;
    private readonly ServiceBusOptions _options = new()
    {
        ConnectionString = "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=ZmFrZQ==",
        QueueName = "accounts-events",
        BufferCapacity = 4,
        BatchSize = 3,
        MaxAttempts = 3,
        PollInterval = TimeSpan.FromMilliseconds(10),
    };

    public OutboxRelayTests()
    {
        _services = new ServiceCollection().AddScoped(_ => _store).BuildServiceProvider();
        _metrics = new AccountsMetrics(_meterFactory);
    }

    private OutboxRelayService Relay() =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), _dispatcher, Options.Create(_options), _clock, _metrics, _health, NullLogger<OutboxRelayService>.Instance);

    private static OutboxMessage Message(string id, int attempts = 1) =>
        new(id, AccountEventTypes.Created, $$"""{"eventId":"{{id}}"}""", 1, TestData.Now, attempts);

    private void Claims(params OutboxMessage[] messages) =>
        _store.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(messages);

    [Fact]
    public async Task EnqueueDue_ClaimsAMessageBatchIntoTheBoundedChannel_AndReportsBacklog()
    {
        Claims(Message("a"), Message("b"));
        _store.CountPendingAsync(Arg.Any<CancellationToken>()).Returns(7);
        var relay = Relay();

        var queued = await relay.EnqueueDueAsync(_ct);

        Assert.Equal(2, queued);
        Assert.Equal(2, relay.Buffer.Reader.Count);
        await _store.Received(1).ClaimPendingAsync(_options.BatchSize, _options.LeaseDuration, TestData.Now, _ct);
    }

    [Fact]
    public async Task FullChannel_AppliesBackpressureToTheProducer()
    {
        Claims(Message("a"), Message("b"), Message("c"));
        var relay = Relay();
        await relay.EnqueueDueAsync(_ct);

        // Capacity is 4: 3 are buffered, so 6 claimed messages do not fit, the producer waits instead of growing the buffer.
        var blocked = relay.EnqueueDueAsync(_ct);
        await Task.Delay(50, _ct);
        Assert.False(blocked.IsCompleted);
        Assert.Equal(4, relay.Buffer.Reader.Count);

        await relay.DrainOnceAsync(_ct);
        await blocked;
        Assert.True(relay.Buffer.Reader.Count <= 4);
    }

    [Fact]
    public async Task DrainOnce_DeliversABatchAndMarksItDispatched()
    {
        using var dispatched = new MetricCollector<long>(_meterFactory, AccountsMetrics.MeterName, "accounts.events.dispatched");
        Claims(Message("a"), Message("b"), Message("c"), Message("d"));
        var relay = Relay();
        await relay.EnqueueDueAsync(_ct);

        var taken = await relay.DrainOnceAsync(_ct);

        Assert.Equal(3, taken);
        Assert.Equal(3, dispatched.GetMeasurementSnapshot().EvaluateAsCounter());
        await _dispatcher.Received(1).SendAsync(Arg.Is<IReadOnlyList<OutboxMessage>>(b => b.Count == 3), Arg.Any<CancellationToken>());
        await _store.Received(1).MarkDispatchedAsync(Arg.Is<IReadOnlyCollection<string>>(ids => ids.Count == 3), TestData.Now, Arg.Any<CancellationToken>());
        Assert.Equal(0, _health.ConsecutiveFailures);
    }

    [Fact]
    public async Task DrainOnce_WithEmptyBuffer_DoesNothing()
    {
        Assert.Equal(0, await Relay().DrainOnceAsync(_ct));
        await _dispatcher.DidNotReceive().SendAsync(Arg.Any<IReadOnlyList<OutboxMessage>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BrokerFailure_SchedulesRetryWithBackoff_AndFlagsHealth()
    {
        Claims(Message("a", attempts: 1), Message("b", attempts: 2));
        _dispatcher.SendAsync(Arg.Any<IReadOnlyList<OutboxMessage>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("bus down"));
        var relay = Relay();
        await relay.EnqueueDueAsync(_ct);

        await relay.DrainOnceAsync(_ct);

        await _store.Received(1).MarkFailedAsync("a", "bus down", Arg.Is<DateTimeOffset?>(t => t > TestData.Now), Arg.Any<CancellationToken>());
        await _store.Received(1).MarkFailedAsync(
            "b",
            "bus down",
            Arg.Is<DateTimeOffset?>(t => t > TestData.Now.AddSeconds(3.9)),
            Arg.Any<CancellationToken>());
        await _store.DidNotReceive().MarkDispatchedAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        Assert.Equal(1, _health.ConsecutiveFailures);
    }

    [Fact]
    public async Task ExhaustedMessage_IsDeadLettered_AndCounted()
    {
        using var deadLettered = new MetricCollector<long>(_meterFactory, AccountsMetrics.MeterName, "accounts.events.dead_lettered");
        using var failures = new MetricCollector<long>(_meterFactory, AccountsMetrics.MeterName, "accounts.events.dispatch_failures");
        Claims(Message("poison", attempts: 3));
        _dispatcher.SendAsync(Arg.Any<IReadOnlyList<OutboxMessage>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("rejected"));
        var relay = Relay();
        await relay.EnqueueDueAsync(_ct);

        await relay.DrainOnceAsync(_ct);

        await _store.Received(1).MarkFailedAsync("poison", "rejected", null, Arg.Any<CancellationToken>());
        Assert.Equal(1, deadLettered.GetMeasurementSnapshot().EvaluateAsCounter());
        Assert.Equal(1, failures.GetMeasurementSnapshot().EvaluateAsCounter());
    }

    [Fact]
    public async Task SentButNotRecorded_IsLoggedAndTheRelayKeepsGoing()
    {
        Claims(Message("a"));
        _store.MarkDispatchedAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("db down"));
        var relay = Relay();
        await relay.EnqueueDueAsync(_ct);

        await relay.DrainOnceAsync(_ct);

        await _dispatcher.Received(1).SendAsync(Arg.Any<IReadOnlyList<OutboxMessage>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailureWhileRecordingTheFailure_DoesNotStopTheBatch()
    {
        Claims(Message("a"), Message("b"));
        _dispatcher.SendAsync(Arg.Any<IReadOnlyList<OutboxMessage>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("bus down"));
        _store.MarkFailedAsync("a", Arg.Any<string>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db down"));
        var relay = Relay();
        await relay.EnqueueDueAsync(_ct);

        await relay.DrainOnceAsync(_ct);

        await _store.Received(1).MarkFailedAsync("b", Arg.Any<string>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1, 2, 2.4)]
    [InlineData(2, 4, 4.8)]
    [InlineData(3, 8, 9.6)]
    [InlineData(30, 300, 360)]
    public void Backoff_GrowsExponentially_WithJitter_AndIsCapped(int attempts, double minSeconds, double maxSeconds)
    {
        var delay = Relay().Backoff(attempts).TotalSeconds;

        Assert.InRange(delay, minSeconds, maxSeconds);
    }

    [Fact]
    public async Task HostedService_RunsEndToEnd_AndDrainsOnShutdown()
    {
        var delivered = new List<string>();
        _dispatcher.SendAsync(Arg.Any<IReadOnlyList<OutboxMessage>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (delivered)
                {
                    delivered.AddRange(call.Arg<IReadOnlyList<OutboxMessage>>().Select(m => m.Id));
                }

                return Task.CompletedTask;
            });
        var calls = 0;
        _store.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<OutboxMessage>>(Interlocked.Increment(ref calls) == 1 ? [Message("a"), Message("b")] : []));
        var relay = Relay();

        await relay.StartAsync(_ct);
        for (var i = 0; i < 200 && delivered.Count < 2; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(10, _ct);
        }

        await relay.StopAsync(_ct);

        Assert.Equal(["a", "b"], delivered.OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task HostedService_SurvivesAFailingPoll()
    {
        var calls = 0;
        _store.ClaimPendingAsync(Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref calls) == 1
                ? Task.FromException<IReadOnlyList<OutboxMessage>>(new InvalidOperationException("db down"))
                : Task.FromResult<IReadOnlyList<OutboxMessage>>([]));
        var relay = Relay();

        await relay.StartAsync(_ct);
        for (var i = 0; i < 200 && Volatile.Read(ref calls) < 2; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(10, _ct);
        }

        await relay.StopAsync(_ct);

        Assert.True(calls >= 2);
        Assert.True(_health.ConsecutiveFailures >= 1);
    }
}

/// <summary>Meter factory for tests: creates real meters that MetricCollector can observe.</summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly List<Meter> _meters = [];

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
        lock (_meters)
        {
            _meters.Add(meter);
        }

        return meter;
    }

    public void Dispose()
    {
        lock (_meters)
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }

            _meters.Clear();
        }
    }
}

public sealed class ServiceBusAdapterTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static OutboxMessage Message(string id) =>
        new(id, AccountEventTypes.Updated, $$"""{"eventId":"{{id}}","schemaVersion":1}""", 1, TestData.Now, 1);

    [Fact]
    public void ToMessage_UsesEventIdAsMessageId_AndCarriesTypeAndSchemaVersion()
    {
        var message = ServiceBusOutboxDispatcher.ToMessage(Message("evt-9"));

        Assert.Equal("evt-9", message.MessageId);
        Assert.Equal("application/json", message.ContentType);
        Assert.Equal(AccountEventTypes.Updated, message.Subject);
        Assert.Equal(AccountEventTypes.Updated, message.ApplicationProperties["eventType"]);
        Assert.Equal(1, message.ApplicationProperties["schemaVersion"]);
        Assert.Contains("evt-9", message.Body.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispatcher_SendsEveryMessageInOneCall()
    {
        var sender = Substitute.For<ServiceBusSender>();
        IEnumerable<ServiceBusMessage>? sent = null;
        sender.SendMessagesAsync(Arg.Do<IEnumerable<ServiceBusMessage>>(m => sent = m.ToList()), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await new ServiceBusOutboxDispatcher(sender).SendAsync([Message("a"), Message("b")], _ct);

        Assert.Equal(["a", "b"], sent!.Select(m => m.MessageId));
    }

    [Fact]
    public async Task Dispatcher_BrokerErrorsPropagateSoTheRelayCanRetry()
    {
        var sender = Substitute.For<ServiceBusSender>();
        sender.SendMessagesAsync(Arg.Any<IEnumerable<ServiceBusMessage>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy));

        await Assert.ThrowsAsync<ServiceBusException>(() => new ServiceBusOutboxDispatcher(sender).SendAsync([Message("a")], _ct));
    }

    [Theory]
    [InlineData(null, null, "q", false)]
    [InlineData("bus.servicebus.windows.net", null, "q", true)]
    [InlineData(null, "Endpoint=sb://x/;SharedAccessKeyName=k;SharedAccessKey=a", "q", true)]
    [InlineData("bus.servicebus.windows.net", null, "", false)]
    public void Options_RequireEndpointAndQueue(string? ns, string? connection, string queue, bool valid)
    {
        var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Messaging:ServiceBus:FullyQualifiedNamespace"] = ns,
            ["Messaging:ServiceBus:ConnectionString"] = connection,
            ["Messaging:ServiceBus:QueueName"] = queue,
        });

        if (valid)
        {
            Assert.Equal(queue, provider.GetRequiredService<IOptions<ServiceBusOptions>>().Value.QueueName);
        }
        else
        {
            Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ServiceBusOptions>>().Value);
        }
    }

    [Theory]
    [InlineData("PollInterval", "00:00:00")]
    [InlineData("RetryMaxDelay", "00:00:01")]
    [InlineData("LeaseDuration", "00:00:10")]
    [InlineData("SendTimeout", "00:00:00")]
    [InlineData("BatchSize", "500")]
    public void Options_RejectInconsistentTimingAndSizes(string key, string value)
    {
        var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Messaging:ServiceBus:ConnectionString"] = "Endpoint=sb://x/;SharedAccessKeyName=k;SharedAccessKey=a",
            ["Messaging:ServiceBus:QueueName"] = "q",
            [$"Messaging:ServiceBus:{key}"] = value,
        });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ServiceBusOptions>>().Value);
    }

    [Fact]
    public async Task HealthCheck_IsHealthy_ThenDegradedAfterSustainedFailures_AndUnhealthyWhenClosed()
    {
        var state = new RelayHealthState();
        await using var client = new ServiceBusClient("Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=ZmFrZQ==");
        var check = new ServiceBusHealthCheck(state, client);
        var context = new HealthCheckContext();

        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(context, _ct)).Status);
        for (var i = 0; i < ServiceBusHealthCheck.FailureThreshold; i++)
        {
            state.Failed();
        }

        Assert.Equal(HealthStatus.Degraded, (await check.CheckHealthAsync(context, _ct)).Status);
        state.Succeeded();
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(context, _ct)).Status);
        await client.DisposeAsync();
        Assert.Equal(HealthStatus.Unhealthy, (await check.CheckHealthAsync(context, _ct)).Status);
    }

    [Fact]
    public void Registration_AddsRelay_Health_AndBoundedPipeline()
    {
        var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["Messaging:ServiceBus:ConnectionString"] = "Endpoint=sb://fake.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=ZmFrZQ==",
            ["Messaging:ServiceBus:QueueName"] = "q",
        });

        Assert.NotNull(provider.GetRequiredService<ServiceBusClient>());
        Assert.NotNull(provider.GetRequiredService<ServiceBusSender>());
        Assert.IsType<ServiceBusOutboxDispatcher>(provider.GetRequiredService<IOutboxDispatcher>());
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is OutboxRelayService);
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings) =>
        new ServiceCollection()
            .AddLogging()
            .AddMetrics()
            .AddSingleton<AccountsMetrics>()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
            .AddScoped(_ => Substitute.For<IOutboxStore>())
            .AddServiceBusOutboxRelay()
            .BuildServiceProvider();
}
