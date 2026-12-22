using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Cosmos;
namespace Pragma.Accounts.Tests.Profiles.Cosmos;
/// <summary>Cosmos adapter against a fake document store (no emulator): repository contract, query text and wiring.</summary>
public sealed class CosmosTests
{
    private readonly FakeDocumentStore _store = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private CosmosAccountRepository Repository() => new(_store);
    private static Account NewAccount(string id = "acc-1", string owner = "owner-1") => Account.Open(
        AccountId.Parse(id),
        HolderName.Parse("Ana Perez"),
        Email.Parse("ana@example.com"),
        AccountType.Parse("SAVINGS"),
        Money.Of(10m),
        owner,
        TestData.Now);
    [Fact]
    public async Task Save_NewAccount_CreatesTheDocumentWithVersionOne()
    {
        var saved = await Repository().AddAsync(NewAccount(), _ct);
        Assert.Equal("1", saved.Revision.Value);
        Assert.Equal("ACTIVE", _store.Documents["acc-1"].Status);
        Assert.Equal("owner-1", _store.Documents["acc-1"].OwnerId);
    }
    [Fact]
    public async Task Save_ExistingAccount_IncrementsTheVersionAndReplacesWithTheEtag()
    {
        var repository = Repository();
        var first = await repository.AddAsync(NewAccount(), _ct);
        first.Value.Replace(first.Value.HolderName, first.Value.Email, first.Value.AccountType, Money.Of(99m), AccountStatus.Blocked, TestData.Now);
        var second = await repository.UpdateAsync(first.Value, first.Revision, _ct);
        Assert.Equal("2", second.Revision.Value);
        Assert.Equal(99m, _store.Documents["acc-1"].Balance);
        Assert.Equal(1, _store.Replaces);
    }
    [Fact]
    public async Task Save_WithAStaleVersion_IsAConcurrencyConflict()
    {
        var repository = Repository();
        var first = await repository.AddAsync(NewAccount(), _ct);
        await repository.UpdateAsync(first.Value, first.Revision, _ct);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => repository.UpdateAsync(first.Value, first.Revision, _ct));
    }
    [Fact]
    public async Task Save_WhenTheEtagChangesBetweenReadAndReplace_IsAConcurrencyConflict()
    {
        var repository = Repository();
        var first = await repository.AddAsync(NewAccount(), _ct);
        _store.BeforeReplace = () => _store.Documents["acc-1"].ETag = "changed-by-someone-else";
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => repository.UpdateAsync(first.Value, first.Revision, _ct));
    }
    [Fact]
    public async Task Save_WhenAnotherInstanceCreatedTheSameId_IsAnAlreadyExistsError()
    {
        _store.ConflictOnCreate = true;
        var ex = await Assert.ThrowsAsync<BusinessException>(() => Repository().AddAsync(NewAccount(), _ct));
        Assert.Equal(ErrorCatalog.AccountAlreadyExists, ex.Error);
    }
    [Fact]
    public async Task FindById_HidesDeletedAndMissingAccounts()
    {
        var repository = Repository();
        var saved = await repository.AddAsync(NewAccount(), _ct);
        Assert.NotNull(await repository.FindByIdAsync(AccountId.Parse("acc-1"), _ct));
        Assert.True(await repository.ExistsByIdAsync(AccountId.Parse("acc-1"), _ct));
        saved.Value.Delete(TestData.Now);
        await repository.UpdateAsync(saved.Value, saved.Revision, _ct);
        Assert.Null(await repository.FindByIdAsync(AccountId.Parse("acc-1"), _ct));
        Assert.False(await repository.ExistsByIdAsync(AccountId.Parse("acc-1"), _ct));
        Assert.Null(await repository.FindByIdAsync(AccountId.Parse("other"), _ct));
    }
    [Fact]
    public async Task StreamAll_ReturnsOwnAccountsAfterTheCursorInIdOrder_WithoutDeletedOnes()
    {
        var repository = Repository();
        foreach (var id in new[] { "a-3", "a-1", "a-2", "b-1" })
        {
            await repository.AddAsync(NewAccount(id, id.StartsWith('a') ? "owner-1" : "owner-2"), _ct);
        }
        var page = await repository.StreamAllAsync(new AccountPageRequest("owner-1", AccountId.Parse("a-1"), 10), _ct).ToListAsync(_ct);
        Assert.Equal(["a-2", "a-3"], page.Select(a => a.Id.Value));
        var limited = await repository.StreamAllAsync(new AccountPageRequest(null, null, 2), _ct).ToListAsync(_ct);
        Assert.Equal(["a-1", "a-2"], limited.Select(a => a.Id.Value));
    }
    [Fact]
    public async Task Search_FiltersByStatusTypeAndHolderName()
    {
        var repository = Repository();
        var blocked = NewAccount("s-1");
        blocked.Replace(HolderName.Parse("Luis Gomez"), blocked.Email, AccountType.Parse("CHECKING"), blocked.Balance, AccountStatus.Blocked, TestData.Now);
        await repository.AddAsync(blocked, _ct);
        await repository.AddAsync(NewAccount("s-2"), _ct);
        var page = new AccountPageRequest(null, null, 10);
        Assert.Equal(["s-1"], (await repository.SearchAsync(new AccountSearchCriteria(AccountStatus.Blocked), page, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(["s-1"], (await repository.SearchAsync(new AccountSearchCriteria(AccountType: "CHECKING"), page, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(["s-1"], (await repository.SearchAsync(new AccountSearchCriteria(HolderName: " gomez "), page, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(["s-1", "s-2"], (await repository.SearchAsync(new AccountSearchCriteria(AccountType: " "), page, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(new AccountQuery(null, null, 10, null, null, null), _store.LastQuery);
    }
    [Fact]
    public async Task Repository_ValidatesArguments()
    {
        var repository = Repository();
        await Assert.ThrowsAsync<ArgumentNullException>(() => repository.AddAsync(null!, _ct));
        Assert.Throws<ArgumentNullException>(() => repository.StreamAllAsync(null!, _ct));
        Assert.Throws<ArgumentNullException>(() => repository.SearchAsync(null!, new AccountPageRequest(null, null, 1), _ct));
        Assert.Throws<ArgumentNullException>(() => repository.SearchAsync(new AccountSearchCriteria(), null!, _ct));
    }
    [Fact]
    public void Mapper_RejectsAStoredStatusThatIsNotValid()
    {
        var document = AccountDocumentMapper.ToDocument(NewAccount(), 1, "e");
        document.Status = "CLOSED";
        Assert.Throws<InvalidOperationException>(() => AccountDocumentMapper.ToDomain(document));
    }
    [Fact]
    public void QueryBuilder_AlwaysExcludesDeletedAndOrdersById_WithoutConcatenatingValues()
    {
        var (sql, parameters) = CosmosQueryBuilder.Build(new AccountQuery(null, null, 5));
        Assert.Equal("SELECT * FROM c WHERE (NOT IS_DEFINED(c.deletedAt) OR IS_NULL(c.deletedAt)) ORDER BY c.id OFFSET 0 LIMIT @limit", sql);
        Assert.Equal(5, parameters["@limit"]);
        var (full, all) = CosmosQueryBuilder.Build(new AccountQuery("o'; DROP", "id-9", 7, "ACTIVE", "SAVINGS", "AnA"));
        Assert.Contains("c.ownerId = @ownerId AND c.id > @after AND c.status = @status AND c.accountType = @accountType AND CONTAINS(LOWER(c.holderName), @holderName)", full, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP", full, StringComparison.Ordinal);
        Assert.Equal("o'; DROP", all["@ownerId"]);
        Assert.Equal("ana", all["@holderName"]);
        Assert.Throws<ArgumentNullException>(() => CosmosQueryBuilder.Build(null!));
    }
    [Fact]
    public async Task UnitOfWork_JustRunsTheWork()
    {
        var unitOfWork = new NonTransactionalUnitOfWork();
        Assert.Equal(42, await unitOfWork.ExecuteAsync(_ => Task.FromResult(42), _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => unitOfWork.ExecuteAsync<int>(null!, _ct));
    }
    [Fact]
    public async Task IdempotencyStore_StartsReplaysDetectsMismatchAndReleases()
    {
        var store = new InMemoryIdempotencyStore();
        var now = TestData.Now;
        Assert.Equal(IdempotencyOutcome.Started, (await store.BeginAsync("k", "o", "h1", now, _ct)).Outcome);
        Assert.Equal(IdempotencyOutcome.InProgress, (await store.BeginAsync("k", "o", "h1", now, _ct)).Outcome);
        Assert.Equal(IdempotencyOutcome.Mismatch, (await store.BeginAsync("k", "o", "h2", now, _ct)).Outcome);
        await store.CompleteAsync("k", "o", new StoredResponse(201, "{}", "/x"), _ct);
        var replay = await store.BeginAsync("k", "o", "h1", now, _ct);
        Assert.Equal(IdempotencyOutcome.Replay, replay.Outcome);
        Assert.Equal(201, replay.Response!.StatusCode);
        await store.AbandonAsync("k", "o", _ct);
        Assert.Equal(IdempotencyOutcome.Replay, (await store.BeginAsync("k", "o", "h1", now, _ct)).Outcome);
        Assert.Equal(IdempotencyOutcome.Started, (await store.BeginAsync("k", "o", "h1", now.AddDays(2), _ct)).Outcome);
        await store.CompleteAsync("missing", "o", new StoredResponse(200, string.Empty, null), _ct);
        Assert.Equal(IdempotencyOutcome.Started, (await store.BeginAsync("p", "o", "h", now, _ct)).Outcome);
        await store.AbandonAsync("p", "o", _ct);
        Assert.Equal(IdempotencyOutcome.Started, (await store.BeginAsync("p", "o", "h", now, _ct)).Outcome);
        Assert.Equal(IdempotencyOutcome.Started, (await store.BeginAsync("p", "o", "h", now.AddMinutes(3), _ct)).Outcome);
    }
    [Fact]
    public async Task HealthCheck_ReflectsThePing()
    {
        var healthy = await new CosmosHealthCheck(_store).CheckHealthAsync(new HealthCheckContext(), _ct);
        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        _store.PingFails = true;
        var unhealthy = await new CosmosHealthCheck(_store).CheckHealthAsync(new HealthCheckContext(), _ct);
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
    }
    [Fact]
    public void Registration_ProvidesTheRepositoryAndTheSupportingPorts()
    {
        var services = new ServiceCollection();
        services.AddCosmosPersistence();
        Assert.Contains(services, d => d.ServiceType == typeof(IAccountRepository));
        Assert.Contains(services, d => d.ServiceType == typeof(IUnitOfWork));
        Assert.Contains(services, d => d.ServiceType == typeof(IIdempotencyStore));
        Assert.Throws<ArgumentNullException>(() => CosmosPersistenceServiceCollectionExtensions.AddCosmosPersistence(null!));
    }
    [Fact]
    public void OptionsValidator_RequiresAnEndpointOrAConnectionString()
    {
        var validator = new CosmosOptionsValidator();
        Assert.False(validator.Validate(null, new CosmosOptions()).Succeeded);
        Assert.True(validator.Validate(null, new CosmosOptions { AccountEndpoint = "https://x.documents.azure.com:443/" }).Succeeded);
        Assert.True(validator.Validate(null, new CosmosOptions { ConnectionString = "AccountEndpoint=https://localhost:8081/;AccountKey=a" }).Succeeded);
        var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Persistence:Cosmos:DatabaseName"] = "db" }).Build();
        Assert.Equal("db", configured.GetSection(CosmosOptions.Section).Get<CosmosOptions>()!.DatabaseName);
    }
    private sealed class FakeDocumentStore : IAccountDocumentStore
    {
        private int _etag;
        public Dictionary<string, AccountDocument> Documents { get; } = [];
        public int Replaces { get; private set; }
        public bool ConflictOnCreate { get; set; }
        public bool PingFails { get; set; }
        public Action? BeforeReplace { get; set; }
        public AccountQuery? LastQuery { get; private set; }
        public Task<AccountDocument?> FindAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult(Documents.TryGetValue(id, out var document) ? Clone(document) : null);
        public Task<AccountDocument> CreateAsync(AccountDocument document, CancellationToken cancellationToken)
        {
            if (ConflictOnCreate || Documents.ContainsKey(document.Id))
            {
                throw new DocumentConflictException(document.Id);
            }
            document.ETag = $"etag-{++_etag}";
            Documents[document.Id] = Clone(document);
            return Task.FromResult(Clone(document));
        }
        public Task<AccountDocument> ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken)
        {
            BeforeReplace?.Invoke();
            if (Documents[document.Id].ETag != etag)
            {
                throw new DocumentPreconditionFailedException(document.Id);
            }
            Replaces++;
            document.ETag = $"etag-{++_etag}";
            Documents[document.Id] = Clone(document);
            return Task.FromResult(Clone(document));
        }
        public async IAsyncEnumerable<AccountDocument> QueryAsync(AccountQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            LastQuery = query;
            var matches = Documents.Values
                .Where(d => d.DeletedAt is null)
                .Where(d => query.OwnerId is null || d.OwnerId == query.OwnerId)
                .Where(d => query.AfterId is null || string.CompareOrdinal(d.Id, query.AfterId) > 0)
                .Where(d => query.Status is null || d.Status == query.Status)
                .Where(d => query.AccountType is null || d.AccountType == query.AccountType)
                .Where(d => query.HolderNameContains is null || d.HolderName.Contains(query.HolderNameContains, StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Id, StringComparer.Ordinal)
                .Take(query.Limit);
            foreach (var document in matches)
            {
                await Task.Yield();
                yield return Clone(document);
            }
        }
        public Task PingAsync(CancellationToken cancellationToken) =>
            PingFails ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
        private static AccountDocument Clone(AccountDocument d) => new()
        {
            Id = d.Id,
            HolderName = d.HolderName,
            Email = d.Email,
            AccountType = d.AccountType,
            Balance = d.Balance,
            Status = d.Status,
            OwnerId = d.OwnerId,
            CreatedAt = d.CreatedAt,
            DeletedAt = d.DeletedAt,
            Version = d.Version,
            ETag = d.ETag,
        };
    }
}
