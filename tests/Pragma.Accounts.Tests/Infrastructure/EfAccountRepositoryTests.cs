using Microsoft.EntityFrameworkCore;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Infrastructure;

/// <summary>Persistence adapter against SQLite in memory (same EF model and snake_case conventions as PostgreSQL).</summary>
public sealed class EfAccountRepositoryTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private TestDb _db = null!;
    private AccountsDbContext _context = null!;
    private EfAccountRepository _gateway = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDb.CreateAsync(_ct);
        _context = _db.NewContext();
        _gateway = new EfAccountRepository(_context);
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        await _db.DisposeAsync();
    }

    private static Account Open(string id, string owner = "owner-1", string holder = "Ana Perez", string type = "SAVINGS") =>
        Account.Open(
            AccountId.Parse(id),
            HolderName.Parse(holder),
            Email.Parse("ana.perez@example.com"),
            AccountType.Parse(type),
            Money.Of(100m),
            owner,
            TestData.Now);

    private async Task<List<Account>> ListAsync(AccountPageRequest page) => await _gateway.StreamAllAsync(page, _ct).ToListAsync(_ct);

    [Fact]
    public async Task Save_New_InsertsWithVersionOne_AndFinds()
    {
        var saved = await _gateway.AddAsync(Open("acc-1"), _ct);

        var found = await _gateway.FindByIdAsync(AccountId.Parse("acc-1"), _ct);

        Assert.Equal("1", saved.Revision.Value);
        Assert.NotNull(found);
        Assert.Equal("ana.perez@example.com", found.Value.Email.Value);
        Assert.Equal(100m, found.Value.Balance.Amount);
        Assert.Equal("owner-1", found.Value.OwnerId);
        Assert.True(await _gateway.ExistsByIdAsync(AccountId.Parse("acc-1"), _ct));
    }

    [Fact]
    public async Task Save_Existing_UpdatesAndIncrementsVersion()
    {
        var first = await _gateway.AddAsync(Open("acc-1"), _ct);
        var account = first.Value;
        account.Replace(HolderName.Parse("Otro Nombre"), account.Email, account.AccountType, account.Balance, account.Status, TestData.Now);

        var second = await _gateway.UpdateAsync(account, first.Revision, _ct);

        Assert.Equal("2", second.Revision.Value);
        Assert.Equal("Otro Nombre", (await _gateway.FindByIdAsync(AccountId.Parse("acc-1"), _ct))!.Value.HolderName.Value);
        Assert.Single(await ListAsync(new AccountPageRequest(null, null, 10)));
    }

    [Fact]
    public async Task Save_WithStaleVersion_ThrowsConcurrencyConflict()
    {
        var stored = await _gateway.AddAsync(Open("acc-1"), _ct);
        await _gateway.UpdateAsync(stored.Value, stored.Revision, _ct);

        // 'stored' still carries revision 1 while the row is already at revision 2.
        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => _gateway.UpdateAsync(stored.Value, stored.Revision, _ct));

        Assert.Equal(ErrorCatalog.PreconditionFailed, ex.Error);
    }

    [Fact]
    public async Task Save_ConcurrentWriters_OnlyOneWins()
    {
        await _gateway.AddAsync(Open("acc-1"), _ct);
        await using var other = _db.NewContext();
        var otherGateway = new EfAccountRepository(other);
        var mine = (await _gateway.FindByIdAsync(AccountId.Parse("acc-1"), _ct))!;
        var theirs = (await otherGateway.FindByIdAsync(AccountId.Parse("acc-1"), _ct))!;

        await _gateway.UpdateAsync(mine.Value, mine.Revision, _ct);

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => otherGateway.UpdateAsync(theirs.Value, theirs.Revision, _ct));
    }

    [Fact]
    public async Task FindById_Missing_ReturnsNull() =>
        Assert.Null(await _gateway.FindByIdAsync(AccountId.Parse("missing"), _ct));

    [Fact]
    public async Task Stream_RespectsLimitOrderAndKeysetCursor()
    {
        foreach (var id in new[] { "c", "a", "b", "d" })
        {
            await _gateway.AddAsync(Open(id), _ct);
        }

        var firstPage = await ListAsync(new AccountPageRequest(null, null, 2));
        var secondPage = await ListAsync(new AccountPageRequest(null, firstPage[^1].Id, 2));

        Assert.Equal(["a", "b"], firstPage.Select(a => a.Id.Value));
        Assert.Equal(["c", "d"], secondPage.Select(a => a.Id.Value));
        Assert.Empty(await ListAsync(new AccountPageRequest(null, secondPage[^1].Id, 2)));
    }

    [Fact]
    public async Task Stream_RestrictsToOwner()
    {
        await _gateway.AddAsync(Open("a1", "owner-1"), _ct);
        await _gateway.AddAsync(Open("b1", "owner-2"), _ct);

        var mine = await ListAsync(new AccountPageRequest("owner-1", null, 10));

        Assert.Equal(["a1"], mine.Select(a => a.Id.Value));
    }

    [Fact]
    public async Task SoftDelete_HidesAccountFromEveryQuery()
    {
        var saved = await _gateway.AddAsync(Open("acc-1"), _ct);
        saved.Value.Delete(TestData.Now);
        await _gateway.UpdateAsync(saved.Value, saved.Revision, _ct);

        Assert.Null(await _gateway.FindByIdAsync(AccountId.Parse("acc-1"), _ct));
        Assert.False(await _gateway.ExistsByIdAsync(AccountId.Parse("acc-1"), _ct));
        Assert.Empty(await ListAsync(new AccountPageRequest(null, null, 10)));
        Assert.Empty(await _gateway.SearchAsync(new AccountSearchCriteria(), new AccountPageRequest(null, null, 10), _ct).ToListAsync(_ct));

        // The row is still there (audit trail) with its deletion timestamp.
        var row = await _context.Accounts.IgnoreQueryFilters().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(TestData.Now, row.DeletedAt);
    }

    [Fact]
    public async Task Search_FiltersByEveryCriterion()
    {
        var blocked = Open("b1");
        blocked.Replace(blocked.HolderName, blocked.Email, blocked.AccountType, blocked.Balance, AccountStatus.Blocked, TestData.Now);
        foreach (var account in new[]
        {
            Open("a1"),
            blocked,
            Open("c1", type: "CHECKING"),
            Open("o1", holder: "Carlos Ruiz"),
        })
        {
            await _gateway.AddAsync(account, _ct);
        }

        var all = new AccountPageRequest(null, null, 10);
        Assert.Equal(["b1"], (await _gateway.SearchAsync(new AccountSearchCriteria(Status: AccountStatus.Blocked), all, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(["c1"], (await _gateway.SearchAsync(new AccountSearchCriteria(AccountType: "CHECKING"), all, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(["o1"], (await _gateway.SearchAsync(new AccountSearchCriteria(HolderName: "Carlos"), all, _ct).ToListAsync(_ct)).Select(a => a.Id.Value));
        Assert.Equal(4, (await _gateway.SearchAsync(new AccountSearchCriteria(), all, _ct).ToListAsync(_ct)).Count);
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("\\")]
    public async Task Search_TreatsLikeWildcardsAsLiterals(string term)
    {
        await _gateway.AddAsync(Open("a1"), _ct);

        var found = await _gateway.SearchAsync(new AccountSearchCriteria(HolderName: term), new AccountPageRequest(null, null, 10), _ct).ToListAsync(_ct);

        Assert.Empty(found);
    }

    [Fact]
    public async Task Search_PagesWithCursorAndOwnerScope()
    {
        await _gateway.AddAsync(Open("a1", "owner-1"), _ct);
        await _gateway.AddAsync(Open("a2", "owner-1"), _ct);
        await _gateway.AddAsync(Open("a3", "owner-2"), _ct);

        var page = await _gateway.SearchAsync(new AccountSearchCriteria(), new AccountPageRequest("owner-1", AccountId.Parse("a1"), 10), _ct).ToListAsync(_ct);

        Assert.Equal(["a2"], page.Select(a => a.Id.Value));
    }

    [Fact]
    public async Task ListingAFullPage_RunsASingleQuery_NoNPlusOne()
    {
        for (var i = 0; i < 20; i++)
        {
            await _gateway.AddAsync(Open($"acc-{i:D2}"), _ct);
        }

        _db.Commands.Reset();
        var page = await ListAsync(new AccountPageRequest("owner-1", null, 20));

        Assert.Equal(20, page.Count);
        Assert.Equal(1, _db.Commands.Count);
    }

    [Fact]
    public async Task StoreFailures_AreTranslatedToTechnicalExceptions()
    {
        // A database without schema: every statement fails with a provider DbException.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(_ct);
        await using var context = new AccountsDbContext(TestDb.Options(connection));
        var broken = new EfAccountRepository(context);

        var save = await Assert.ThrowsAnyAsync<Exception>(() => broken.AddAsync(Open("acc-1"), _ct));
        var find = await Assert.ThrowsAnyAsync<Exception>(() => broken.FindByIdAsync(AccountId.Parse("acc-1"), _ct));
        var exists = await Assert.ThrowsAnyAsync<Exception>(() => broken.ExistsByIdAsync(AccountId.Parse("acc-1"), _ct));
        var stream = await Assert.ThrowsAnyAsync<Exception>(async () => await broken.StreamAllAsync(new AccountPageRequest(null, null, 5), _ct).ToListAsync(_ct));

        Assert.All(new[] { save, find, exists, stream }, ex =>
        {
            var technical = Assert.IsType<TechnicalException>(ex);
            Assert.Equal(ErrorCatalog.PersistenceUnavailable, technical.Error);
        });
    }

    [Fact]
    public async Task Save_NullAccount_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() => _gateway.AddAsync(null!, _ct));
}
