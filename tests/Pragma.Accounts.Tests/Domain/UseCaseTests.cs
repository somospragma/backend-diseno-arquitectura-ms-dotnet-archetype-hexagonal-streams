using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Domain;

public sealed class UseCaseTests
{
    private readonly IAccountRepository _accounts = Substitute.For<IAccountRepository>();
    private readonly ICacheGateway _cache = Substitute.For<ICacheGateway>();
    private readonly IEventPublisher _events = Substitute.For<IEventPublisher>();
    private readonly IEventBroadcaster _broadcaster = Substitute.For<IEventBroadcaster>();
    private readonly ICreditScoreGateway _scores = Substitute.For<ICreditScoreGateway>();
    private readonly PassThroughUnitOfWork _unitOfWork = new();
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public UseCaseTests()
    {
        _accounts.AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), new Revision("1")));
        _accounts.UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), new Revision("2")));
    }

    private CreateAccountUseCase Create() => new(_accounts, _unitOfWork, _events, _broadcaster, _cache, _clock);

    private UpdateAccountUseCase Update() => new(_accounts, _unitOfWork, _events, _broadcaster, _cache, _clock);

    private PatchAccountUseCase Patch() => new(_accounts, _unitOfWork, _events, _broadcaster, _cache, _clock);

    private DeleteAccountUseCase Delete() => new(_accounts, _unitOfWork, _events, _broadcaster, _cache, _clock);

    [Fact]
    public async Task Create_OpensActiveAccountOwnedByCaller_PublishesInsideUnitOfWork_ThenBroadcasts()
    {
        var (created, _) = await Create().ExecuteAsync(TestData.OpenCommand(), TestData.Owner, _ct);

        Assert.Equal(7, Guid.Parse(created.Id.Value).Version);
        Assert.Equal(AccountStatus.Active, created.Status);
        Assert.Equal("owner-1", created.OwnerId);
        Assert.Equal(TestData.Now, created.CreatedAt);
        Assert.Equal(1, _unitOfWork.Executions);
        await _events.Received(1).PublishAsync(
            Arg.Is<AccountEvent>(e => e.AccountId == created.Id.Value && e.Type == AccountEventTypes.Created
                && e.OccurredAt == TestData.Now && e.OwnerId == "owner-1" && e.SchemaVersion == AccountEvent.CurrentSchemaVersion),
            _ct);
        await _broadcaster.Received(1).BroadcastAsync(Arg.Is<AccountEvent>(e => e.Type == AccountEventTypes.Created), _ct);
        await _cache.Received(1).EvictAsync(created.Id, _ct);
    }

    [Fact]
    public async Task Create_WhenPublishFails_DoesNotBroadcastOrEvict()
    {
        _events.PublishAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TechnicalException(ErrorCatalog.EventPublisherUnavailable)));

        await Assert.ThrowsAsync<TechnicalException>(() => Create().ExecuteAsync(TestData.OpenCommand(), TestData.Owner, _ct));

        await _broadcaster.DidNotReceive().BroadcastAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>());
        await _cache.DidNotReceive().EvictAsync(Arg.Any<AccountId>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NullArguments_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Create().ExecuteAsync(null!, TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Create().ExecuteAsync(TestData.OpenCommand(), null!, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Update().ExecuteAsync(AccountId.Parse("acc-1"), null!, new Revision("1"), TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Patch().ExecuteAsync(AccountId.Parse("acc-1"), null!, new Revision("1"), TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Get().ExecuteAsync(AccountId.Parse("acc-1"), null!, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Delete().ExecuteAsync(AccountId.Parse("acc-1"), null, null!, _ct));
        Assert.Throws<ArgumentNullException>(() => new SearchAccountsUseCase(_accounts).ExecuteAsync(null!, TestData.Owner, null, 10, _ct));
        Assert.Throws<ArgumentNullException>(() => new SearchAccountsUseCase(_accounts).ExecuteAsync(new AccountSearchCriteria(), null!, null, 10, _ct));
        Assert.Throws<ArgumentNullException>(() => new ListAccountsUseCase(_accounts).ExecuteAsync(null!, null, 10, _ct));
        await _accounts.DidNotReceive().FindByIdAsync(Arg.Any<AccountId>(), Arg.Any<CancellationToken>());
    }

    private GetAccountUseCase Get() => new(_accounts, _cache);

    [Fact]
    public async Task Get_CacheHit_DoesNotQueryGateway()
    {
        _cache.GetAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored());

        var account = await Get().ExecuteAsync(AccountId.Parse("acc-1"), TestData.Owner, _ct);

        Assert.Equal("acc-1", account.Value.Id.Value);
        await _accounts.DidNotReceive().FindByIdAsync(Arg.Any<AccountId>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_CacheHitOfAnotherOwner_LooksLikeNotFound()
    {
        _cache.GetAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored());

        await Assert.ThrowsAsync<AccountNotFoundException>(() => Get().ExecuteAsync(AccountId.Parse("acc-1"), TestData.OtherUser, _ct));
    }

    [Fact]
    public async Task Get_CacheMiss_LoadsAndCaches()
    {
        var stored = TestData.Stored();
        _accounts.FindByIdAsync(stored.Value.Id, _ct).Returns(stored);

        var account = await Get().ExecuteAsync(stored.Value.Id, TestData.Owner, _ct);

        Assert.Same(stored, account);
        await _cache.Received(1).SetAsync(stored, _ct);
    }

    [Fact]
    public async Task Get_AdminCanReadAnyAccount()
    {
        var stored = TestData.Stored(owner: "someone-else");
        _accounts.FindByIdAsync(stored.Value.Id, _ct).Returns(stored);

        Assert.Same(stored, await Get().ExecuteAsync(stored.Value.Id, TestData.Admin, _ct));
    }

    [Fact]
    public async Task Get_OfAnotherOwner_ThrowsNotFoundAndDoesNotCache()
    {
        var stored = TestData.Stored(owner: "someone-else");
        _accounts.FindByIdAsync(stored.Value.Id, _ct).Returns(stored);

        await Assert.ThrowsAsync<AccountNotFoundException>(() => Get().ExecuteAsync(stored.Value.Id, TestData.Owner, _ct));

        await _cache.DidNotReceive().SetAsync(Arg.Any<Versioned<Account>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_Missing_Throws() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() => Get().ExecuteAsync(AccountId.Parse("missing"), TestData.Owner, _ct));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50, 50)]
    [InlineData(1000, PageLimits.Max)]
    public void List_ClampsLimit_AndRestrictsToOwner(int requested, int expected)
    {
        _ = new ListAccountsUseCase(_accounts).ExecuteAsync(TestData.Owner, null, requested, _ct);

        _ = _accounts.Received(1).StreamAllAsync(Arg.Is<AccountPageRequest>(p => p.Limit == expected && p.OwnerId == "owner-1" && p.After == null), _ct);
    }

    [Fact]
    public void List_AsAdmin_SeesEveryOwner_AndPassesCursor()
    {
        var after = AccountId.Parse("acc-5");

        _ = new ListAccountsUseCase(_accounts).ExecuteAsync(TestData.Admin, after, 10, _ct);

        _ = _accounts.Received(1).StreamAllAsync(Arg.Is<AccountPageRequest>(p => p.OwnerId == null && p.After == after), _ct);
    }

    [Fact]
    public async Task Update_AppliesReplacement_KeepsIdentity_AndPublishesInsideUnitOfWork()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(TestData.Stored());

        var updated = await Update().ExecuteAsync(AccountId.Parse("acc-1"), TestData.ReplaceCommand(), new Revision("1"), TestData.Owner, _ct);

        Assert.Equal("acc-1", updated.Value.Id.Value);
        Assert.Equal("Luis Gomez", updated.Value.HolderName.Value);
        Assert.Equal(AccountStatus.Blocked, updated.Value.Status);
        Assert.Equal(TestData.Now, updated.Value.CreatedAt);
        await _cache.Received(1).EvictAsync(updated.Value.Id, _ct);
        await _events.Received(1).PublishAsync(Arg.Is<AccountEvent>(e => e.Type == AccountEventTypes.Updated), Arg.Any<CancellationToken>());
        await _broadcaster.Received(1).BroadcastAsync(Arg.Is<AccountEvent>(e => e.Type == AccountEventTypes.Updated), _ct);
    }

    [Fact]
    public async Task Update_NotFound_Throws() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() =>
            Update().ExecuteAsync(AccountId.Parse("missing"), TestData.ReplaceCommand(), new Revision("1"), TestData.Owner, _ct));

    [Fact]
    public async Task Update_OfAnotherOwner_ThrowsNotFound_WithoutSaving()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(TestData.Stored(owner: "someone-else"));

        await Assert.ThrowsAsync<AccountNotFoundException>(() =>
            Update().ExecuteAsync(AccountId.Parse("acc-1"), TestData.ReplaceCommand(), new Revision("1"), TestData.Owner, _ct));

        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_WithStaleVersion_ThrowsPreconditionFailed_WithoutSaving()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(TestData.Stored(revision: "3"));

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() =>
            Update().ExecuteAsync(AccountId.Parse("acc-1"), TestData.ReplaceCommand(), new Revision("2"), TestData.Owner, _ct));

        Assert.Equal(ErrorCatalog.PreconditionFailed, ex.Error);
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
        await _events.DidNotReceive().PublishAsync(Arg.Any<AccountEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Patch_AppliesOnlyPresentFields()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(TestData.Stored());

        var patched = await Patch().ExecuteAsync(AccountId.Parse("acc-1"), new AccountPatch(Balance: 250m), new Revision("1"), TestData.Owner, _ct);

        Assert.Equal(250m, patched.Value.Balance.Amount);
        Assert.Equal("Ana Perez", patched.Value.HolderName.Value);
        await _cache.Received(1).EvictAsync(patched.Value.Id, _ct);
    }

    [Fact]
    public async Task Patch_InvalidField_ThrowsValidation_WithoutSaving()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(TestData.Stored());

        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            Patch().ExecuteAsync(AccountId.Parse("acc-1"), new AccountPatch(Status: "CLOSED"), new Revision("1"), TestData.Owner, _ct));

        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Patch_NotFound_Throws() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() =>
            Patch().ExecuteAsync(AccountId.Parse("missing"), new AccountPatch(), new Revision("1"), TestData.Owner, _ct));

    [Fact]
    public async Task Delete_SoftDeletesEvictsAndPublishes()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(TestData.Stored());

        await Delete().ExecuteAsync(AccountId.Parse("acc-1"), null, TestData.Admin, _ct);

        await _accounts.Received(1).UpdateAsync(Arg.Is<Account>(a => a.IsDeleted && a.DeletedAt == TestData.Now), new Revision("1"), Arg.Any<CancellationToken>());
        await _cache.Received(1).EvictAsync(AccountId.Parse("acc-1"), _ct);
        await _events.Received(1).PublishAsync(Arg.Is<AccountEvent>(e => e.Type == AccountEventTypes.Deleted), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_WithMatchingVersion_Succeeds_AndWithStaleVersion_Fails()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), Arg.Any<CancellationToken>()).Returns(_ => TestData.Stored(revision: "4"));

        await Delete().ExecuteAsync(AccountId.Parse("acc-1"), new Revision("4"), TestData.Admin, _ct);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Delete().ExecuteAsync(AccountId.Parse("acc-1"), new Revision("3"), TestData.Admin, _ct));
    }

    [Fact]
    public async Task Delete_NotFound_Throws()
    {
        await Assert.ThrowsAsync<AccountNotFoundException>(() => Delete().ExecuteAsync(AccountId.Parse("missing"), null, TestData.Admin, _ct));

        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Search_PassesCriteria_ClampedLimit_AndOwnerScope()
    {
        var criteria = new AccountSearchCriteria(Status: AccountStatus.Active);
        _accounts.SearchAsync(criteria, Arg.Any<AccountPageRequest>(), _ct).Returns(new[] { TestData.Account() }.ToAsyncEnumerable());

        _ = new SearchAccountsUseCase(_accounts).ExecuteAsync(criteria, TestData.Owner, null, 500, _ct);

        _ = _accounts.Received(1).SearchAsync(criteria, Arg.Is<AccountPageRequest>(p => p.Limit == PageLimits.Max && p.OwnerId == "owner-1"), _ct);
    }

    [Fact]
    public async Task StreamEvents_WithoutFilter_YieldsOnlyOwnEvents()
    {
        var stream = Substitute.For<IAccountEventStream>();
        stream.SubscribeAsync(_ct).Returns(Events(("a", "owner-1"), ("b", "owner-2"), ("c", "owner-1")));

        var received = await new StreamAccountEventsUseCase(stream).ExecuteAsync(TestData.Owner, null, _ct).ToListAsync(_ct);

        Assert.Equal(["a", "c"], received.Select(e => e.AccountId));
    }

    [Fact]
    public async Task StreamEvents_AsAdmin_YieldsEverything()
    {
        var stream = Substitute.For<IAccountEventStream>();
        stream.SubscribeAsync(_ct).Returns(Events(("a", "owner-1"), ("b", "owner-2")));

        var received = await new StreamAccountEventsUseCase(stream).ExecuteAsync(TestData.Admin, null, _ct).ToListAsync(_ct);

        Assert.Equal(2, received.Count);
    }

    [Fact]
    public async Task StreamEvents_WithAccountFilter_YieldsOnlyThatAccount()
    {
        var stream = Substitute.For<IAccountEventStream>();
        stream.SubscribeAsync(_ct).Returns(Events(("a", "owner-1"), ("b", "owner-1"), ("a", "owner-1")));

        var received = await new StreamAccountEventsUseCase(stream).ExecuteAsync(TestData.Owner, "a", _ct).ToListAsync(_ct);

        Assert.Equal(2, received.Count);
        Assert.All(received, e => Assert.Equal("a", e.AccountId));
    }

    [Fact]
    public async Task StreamEvents_NullCaller_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await new StreamAccountEventsUseCase(Substitute.For<IAccountEventStream>()).ExecuteAsync(null!, null, _ct).ToListAsync(_ct));

    private static IAsyncEnumerable<AccountEvent> Events(params (string AccountId, string Owner)[] items) =>
        items.Select((item, i) => new AccountEvent(item.AccountId, $"e{i}", AccountEventTypes.Updated, TestData.Now, item.Owner)).ToAsyncEnumerable();

    [Fact]
    public async Task CreditScore_OwnAccount_ReturnsProviderScore()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored());
        _scores.GetAsync("acc-1", _ct).Returns(new CreditScore("acc-1", 720, "A"));

        var score = await new GetCreditScoreUseCase(_accounts, _scores).ExecuteAsync(AccountId.Parse("acc-1"), TestData.Owner, _ct);

        Assert.Equal(720, score.Score);
    }

    [Fact]
    public async Task CreditScore_MissingOrForeignAccount_Throws_WithoutCallingProvider()
    {
        _accounts.FindByIdAsync(AccountId.Parse("acc-1"), _ct).Returns(TestData.Stored(owner: "someone-else"));
        var useCase = new GetCreditScoreUseCase(_accounts, _scores);

        await Assert.ThrowsAsync<AccountNotFoundException>(() => useCase.ExecuteAsync(AccountId.Parse("missing"), TestData.Owner, _ct));
        await Assert.ThrowsAsync<AccountNotFoundException>(() => useCase.ExecuteAsync(AccountId.Parse("acc-1"), TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => useCase.ExecuteAsync(AccountId.Parse("acc-1"), null!, _ct));

        await _scores.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
