using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Consumer;
using Pragma.Accounts.Infrastructure.Helpers;
using Pragma.Accounts.Tests.Infrastructure;
namespace Pragma.Accounts.Tests.Profiles.Consumer;
/// <summary>The consumer worker logic with doubles (no Azure): dedup, retries with abandon, explicit dead-letter and complete after processing.</summary>
public sealed class ConsumerTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IProcessedMessageStore _processed = Substitute.For<IProcessedMessageStore>();
    private readonly IAccountEventProjection _projection = Substitute.For<IAccountEventProjection>();
    private readonly RecordingSettlement _settlement = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AccountEventMessageProcessor _processor;
    public ConsumerTests()
    {
        _processed.TryBeginAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(MessageReservation.Reserved);
        var services = new ServiceCollection();
        services.AddSingleton(_processed);
        services.AddSingleton(_projection);
        services.AddScoped<HandleAccountEventUseCase>();
        var provider = services.BuildServiceProvider();
        _processor = new AccountEventMessageProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ConsumerOptions { QueueName = "q", MaxDeliveryCount = 3 }),
            new AccountsMetrics(new TestMeterFactory()),
            NullLogger<AccountEventMessageProcessor>.Instance);
    }
    private static IncomingMessage Message(object? body, int delivery = 1, string id = "m-1") =>
        new(id, "ACCOUNT_CREATED", delivery, BinaryData.FromString(body is string text ? text : JsonSerializer.Serialize(body, Json)), new Dictionary<string, object> { ["correlationId"] = "corr-1" });
    private static AccountEvent Event(string type = AccountEventTypes.Created, int schema = 1) =>
        new("acc-1", "evt-1", type, TestData.Now, "owner-1", schema);
    [Fact]
    public async Task ValidEvent_IsProjectedAndOnlyThenCompleted()
    {
        await _processor.ProcessAsync(Message(Event()), _settlement, _ct);
        Assert.Equal(["complete"], _settlement.Calls);
        await _projection.Received(1).ProjectAsync(Arg.Is<AccountEvent>(e => e.AccountId == "acc-1"), _ct);
        await _processed.Received(1).CompleteAsync("m-1", _ct);
    }
    [Fact]
    public async Task DuplicateMessage_IsCompletedWithoutProcessing()
    {
        _processed.TryBeginAsync("m-1", Arg.Any<CancellationToken>()).Returns(MessageReservation.AlreadyProcessed);
        await _processor.ProcessAsync(Message(Event()), _settlement, _ct);
        Assert.Equal(["complete"], _settlement.Calls);
        await _projection.DidNotReceive().ProjectAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>());
    }
    [Fact]
    public async Task MessageBeingProcessedElsewhere_IsAbandonedSoItComesBack()
    {
        _processed.TryBeginAsync("m-1", Arg.Any<CancellationToken>()).Returns(MessageReservation.InProgress);
        await _processor.ProcessAsync(Message(Event()), _settlement, _ct);
        Assert.Equal(["abandon"], _settlement.Calls);
    }
    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task InvalidBody_IsDeadLetteredExplicitly(string body)
    {
        await _processor.ProcessAsync(Message(body), _settlement, _ct);
        Assert.Equal(["deadletter:InvalidMessage"], _settlement.Calls);
        await _processed.DidNotReceive().TryBeginAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
    [Theory]
    [InlineData("ACCOUNT_EXPLODED", 1)]
    [InlineData(AccountEventTypes.Created, 2)]
    public async Task UnknownTypeOrSchemaVersion_IsDeadLetteredAndTheReservationReleased(string type, int schema)
    {
        await _processor.ProcessAsync(Message(Event(type, schema)), _settlement, _ct);
        Assert.Equal(["deadletter:InvalidEvent"], _settlement.Calls);
        await _processed.Received(1).AbandonAsync("m-1", _ct);
        await _projection.DidNotReceive().ProjectAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>());
    }
    [Fact]
    public async Task TransientFailure_IsAbandonedUntilTheDeliveryLimit_ThenDeadLettered()
    {
        _projection.ProjectAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new TechnicalException(ErrorCatalog.PersistenceUnavailable)));
        await _processor.ProcessAsync(Message(Event(), delivery: 1), _settlement, _ct);
        await _processor.ProcessAsync(Message(Event(), delivery: 3), _settlement, _ct);
        Assert.Equal(["abandon", "deadletter:MaxDeliveryCountExceeded"], _settlement.Calls);
        await _processed.DidNotReceive().CompleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
    [Fact]
    public async Task FailureWhileReleasingTheReservation_DoesNotStopTheSettlement()
    {
        _projection.ProjectAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new TimeoutException()));
        _processed.AbandonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new TimeoutException()));
        await _processor.ProcessAsync(Message(Event()), _settlement, _ct);
        Assert.Equal(["abandon"], _settlement.Calls);
    }
    [Fact]
    public async Task Arguments_AreValidated()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _processor.ProcessAsync(null!, _settlement, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => _processor.ProcessAsync(Message(Event()), null!, _ct));
    }
    [Fact]
    public async Task ProcessedMessageStore_MapsTheIdempotencyOutcomes()
    {
        var idempotency = Substitute.For<IIdempotencyStore>();
        var store = new IdempotencyProcessedMessageStore(idempotency, new FakeTimeProvider(TestData.Now));
        idempotency.BeginAsync("msg:a", IdempotencyProcessedMessageStore.Owner, Arg.Any<string>(), TestData.Now, _ct)
            .Returns(new IdempotencyResult(IdempotencyOutcome.Started));
        idempotency.BeginAsync("msg:b", IdempotencyProcessedMessageStore.Owner, Arg.Any<string>(), TestData.Now, _ct)
            .Returns(new IdempotencyResult(IdempotencyOutcome.InProgress));
        idempotency.BeginAsync("msg:c", IdempotencyProcessedMessageStore.Owner, Arg.Any<string>(), TestData.Now, _ct)
            .Returns(new IdempotencyResult(IdempotencyOutcome.Replay, new StoredResponse(200, string.Empty, null)));
        Assert.Equal(MessageReservation.Reserved, await store.TryBeginAsync("a", _ct));
        Assert.Equal(MessageReservation.InProgress, await store.TryBeginAsync("b", _ct));
        Assert.Equal(MessageReservation.AlreadyProcessed, await store.TryBeginAsync("c", _ct));
        await store.CompleteAsync("a", _ct);
        await store.AbandonAsync("b", _ct);
        await idempotency.Received(1).CompleteAsync("msg:a", IdempotencyProcessedMessageStore.Owner, Arg.Any<StoredResponse>(), _ct);
        await idempotency.Received(1).AbandonAsync("msg:b", IdempotencyProcessedMessageStore.Owner, _ct);
        await Assert.ThrowsAsync<ArgumentException>(() => store.TryBeginAsync(" ", _ct));
    }
    [Fact]
    public async Task LoggingProjection_AcceptsEventsAndRejectsNull()
    {
        var projection = new LoggingAccountEventProjection(NullLogger<LoggingAccountEventProjection>.Instance);
        await projection.ProjectAsync(Event(), _ct);
        await Assert.ThrowsAsync<ArgumentNullException>(() => projection.ProjectAsync(null!, _ct));
    }
    [Fact]
    public void Registration_AddsNothingUnlessEnabled_AndRegistersTheWorkerWhenEnabled()
    {
        var disabled = new ServiceCollection();
        disabled.AddAccountEventConsumer(new ConfigurationBuilder().Build());
        Assert.Empty(disabled);
        var enabled = new ServiceCollection();
        enabled.AddAccountEventConsumer(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Consumer:Enabled"] = "true",
            ["Consumer:QueueName"] = "accounts",
            ["Consumer:ConnectionString"] = "Endpoint=sb://localhost/;SharedAccessKeyName=k;SharedAccessKey=v",
        }).Build());
        Assert.Contains(enabled, d => d.ServiceType == typeof(AccountEventMessageProcessor));
        Assert.Contains(enabled, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        Assert.Throws<ArgumentNullException>(() => ConsumerServiceCollectionExtensions.AddAccountEventConsumer(null!, new ConfigurationBuilder().Build()));
    }
    [Fact]
    public void OptionsValidator_RequiresABrokerEndpointWhenEnabled()
    {
        var validator = new ConsumerOptionsValidator();
        Assert.True(validator.Validate(null, new ConsumerOptions { Enabled = false }).Succeeded);
        Assert.False(validator.Validate(null, new ConsumerOptions { Enabled = true }).Succeeded);
        Assert.True(validator.Validate(null, new ConsumerOptions { Enabled = true, FullyQualifiedNamespace = "bus.servicebus.windows.net" }).Succeeded);
    }
    private sealed class RecordingSettlement : IMessageSettlement
    {
        public List<string> Calls { get; } = [];
        public Task CompleteAsync(CancellationToken cancellationToken)
        {
            Calls.Add("complete");
            return Task.CompletedTask;
        }
        public Task AbandonAsync(CancellationToken cancellationToken)
        {
            Calls.Add("abandon");
            return Task.CompletedTask;
        }
        public Task DeadLetterAsync(string reason, string description, CancellationToken cancellationToken)
        {
            Calls.Add("deadletter:" + reason);
            return Task.CompletedTask;
        }
    }
}
