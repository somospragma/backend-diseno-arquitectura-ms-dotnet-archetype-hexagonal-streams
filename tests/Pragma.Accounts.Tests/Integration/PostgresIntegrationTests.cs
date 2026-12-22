using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Integration;

/// <summary>
/// The persistence adapter against a real PostgreSQL: the versioned migrations are applied (not EnsureCreated),
/// so the committed schema, the partial and trigram indexes, the constraints and the outbox leases are what is actually tested.
/// </summary>
public sealed class PostgresIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private ServiceProvider _provider = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(ContainerTests.Skip, ContainerTests.SkipMessage);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Accounts"] = postgres.ConnectionString,
            ["Persistence:MinPoolSize"] = "0",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgresPersistence(enableOutbox: true);
        _provider = services.BuildServiceProvider();
        await _provider.ApplyPersistenceMigrationsAsync(_ct);
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE accounts, outbox_messages, idempotency_keys", _ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    private static Account Opened(string id, string holder = "Ana Perez", string owner = "owner-1", string type = "SAVINGS") =>
        Account.Open(
            AccountId.Parse(id),
            HolderName.Parse(holder),
            Email.Parse("ana.perez@example.com"),
            AccountType.Parse(type),
            Money.Of(100m),
            owner,
            TestData.Now);

    private AsyncServiceScope Scope() => _provider.CreateAsyncScope();

    private static async Task<List<Account>> ListAsync(IAccountRepository gateway, AccountPageRequest page, CancellationToken ct) =>
        await gateway.StreamAllAsync(page, ct).ToListAsync(ct);

    [Fact]
    public async Task Migrations_CreateTheDocumentedSchema_WithExplicitNames()
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(_ct));

        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync(_ct);
        await using var command = new NpgsqlCommand("SELECT indexname FROM pg_indexes WHERE schemaname = 'public'", connection);
        var indexes = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(_ct))
        {
            while (await reader.ReadAsync(_ct))
            {
                indexes.Add(reader.GetString(0));
            }
        }

        Assert.Contains("pk_accounts", indexes);
        Assert.Contains("ix_accounts_owner_id_id", indexes);
        Assert.Contains("ix_accounts_status", indexes);
        Assert.Contains("ix_accounts_account_type", indexes);
        Assert.Contains("ix_accounts_holder_name_trgm", indexes);
        Assert.Contains("pk_outbox_messages", indexes);
        Assert.Contains("ix_outbox_messages_pending", indexes);
        Assert.Contains("pk_idempotency_keys", indexes);
    }

    [Fact]
    public async Task Gateway_RoundTripsAnAccount_AndIncrementsTheVersionToken()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        var saved = await gateway.AddAsync(Opened("pg-1"), _ct);
        saved.Value.Apply(new AccountPatch(HolderName: "Renamed"), TestData.Now);

        var updated = await gateway.UpdateAsync(saved.Value, saved.Revision, _ct);
        var found = await gateway.FindByIdAsync(AccountId.Parse("pg-1"), _ct);

        Assert.Equal("1", saved.Revision.Value);
        Assert.Equal("2", updated.Revision.Value);
        Assert.Equal("Renamed", found!.Value.HolderName.Value);
        Assert.Equal(100m, found.Value.Balance.Amount);
    }

    [Fact]
    public async Task Gateway_SecondWriterWithAStaleVersion_GetsAConcurrencyConflict()
    {
        await using var first = Scope();
        await using var second = Scope();
        var gatewayA = first.ServiceProvider.GetRequiredService<IAccountRepository>();
        var gatewayB = second.ServiceProvider.GetRequiredService<IAccountRepository>();
        await gatewayA.AddAsync(Opened("pg-2"), _ct);
        var a = (await gatewayA.FindByIdAsync(AccountId.Parse("pg-2"), _ct))!;
        var b = (await gatewayB.FindByIdAsync(AccountId.Parse("pg-2"), _ct))!;
        a.Value.Apply(new AccountPatch(HolderName: "Winner"), TestData.Now);
        b.Value.Apply(new AccountPatch(HolderName: "Loser"), TestData.Now);

        await gatewayA.UpdateAsync(a.Value, a.Revision, _ct);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => gatewayB.UpdateAsync(b.Value, b.Revision, _ct));

        await using var verify = Scope();
        var stored = await verify.ServiceProvider.GetRequiredService<IAccountRepository>().FindByIdAsync(AccountId.Parse("pg-2"), _ct);
        Assert.Equal("Winner", stored!.Value.HolderName.Value);
    }

    [Fact]
    public async Task SoftDelete_KeepsTheRow_ButHidesItFromEveryQuery()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        var account = await gateway.AddAsync(Opened("pg-3"), _ct);
        account.Value.Delete(TestData.Now);
        await gateway.UpdateAsync(account.Value, account.Revision, _ct);

        Assert.Null(await gateway.FindByIdAsync(AccountId.Parse("pg-3"), _ct));
        Assert.Empty(await ListAsync(gateway, new AccountPageRequest(null, null, 10), _ct));
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal(1, await db.Accounts.IgnoreQueryFilters().CountAsync(a => a.Id == "pg-3", _ct));
    }

    [Fact]
    public async Task Streaming_PaginatesByKeyset_AndSearchesByHolderNameWithTheTrigramIndex()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        foreach (var (id, holder) in new[] { ("c", "Carlos Ruiz"), ("a", "Ana Perez"), ("e", "Elena Gomez"), ("b", "Beatriz Lopez"), ("d", "Real Name") })
        {
            await gateway.AddAsync(Opened(id, holder), _ct);
        }

        var first = await ListAsync(gateway, new AccountPageRequest(null, null, 2), _ct);
        var second = await ListAsync(gateway, new AccountPageRequest(null, first[^1].Id, 2), _ct);
        var third = await ListAsync(gateway, new AccountPageRequest(null, second[^1].Id, 2), _ct);
        var byName = await gateway.SearchAsync(new AccountSearchCriteria(HolderName: "lopez"), new AccountPageRequest(null, null, 10), _ct).ToListAsync(_ct);

        Assert.Equal(["a", "b"], first.Select(a => a.Id.Value));
        Assert.Equal(["c", "d"], second.Select(a => a.Id.Value));
        Assert.Equal(["e"], third.Select(a => a.Id.Value));
        Assert.Equal(["b"], byName.Select(a => a.Id.Value));
    }

    [Fact]
    public async Task UnitOfWork_RollsBackTheAccountAndTheOutboxEventTogether()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync<bool>(
            async ct =>
            {
                await gateway.AddAsync(Opened("pg-4"), ct);
                await publisher.PublishAsync(new AccountEvent("pg-4", "evt-rollback", AccountEventTypes.Created, TestData.Now, "owner-1"), ct);
                throw new InvalidOperationException("boom");
            },
            _ct));

        await using var verify = Scope();
        var db = verify.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.False(await db.Accounts.AnyAsync(_ct));
        Assert.False(await db.Outbox.AnyAsync(_ct));
    }

    [Fact]
    public async Task Outbox_CommitPersistsBoth_AndTheRelayStoreClaimsLeasesAndMarksDelivery()
    {
        var now = TimeProvider.System.GetUtcNow();
        await using (var scope = Scope())
        {
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
            var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
            await uow.ExecuteAsync(
                async ct =>
                {
                    await gateway.AddAsync(Opened("pg-5"), ct);
                    await publisher.PublishAsync(new AccountEvent("pg-5", "evt-commit", AccountEventTypes.Created, now, "owner-1"), ct);
                    return true;
                },
                _ct);
        }

        await using var relay = Scope();
        var store = relay.ServiceProvider.GetRequiredService<IOutboxStore>();
        var claimed = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), now.AddSeconds(1), _ct);
        var claimedAgain = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), now.AddSeconds(2), _ct);
        var pending = await store.CountPendingAsync(_ct);
        await store.MarkDispatchedAsync(["evt-commit"], now.AddSeconds(3), _ct);

        Assert.Equal(["evt-commit"], claimed.Select(m => m.Id));
        Assert.Equal(1, claimed[0].Attempts);
        Assert.Equal(1, claimed[0].SchemaVersion);
        Assert.Empty(claimedAgain);
        Assert.Equal(1, pending);
        Assert.Equal(0, await store.CountPendingAsync(_ct));
    }

    [Fact]
    public async Task Outbox_ARetryIsRescheduled_AndAnExhaustedMessageIsDeadLettered()
    {
        var now = TimeProvider.System.GetUtcNow();
        await using (var scope = Scope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
            await publisher.PublishAsync(new AccountEvent("pg-6", "evt-retry", AccountEventTypes.Updated, now, "owner-1"), _ct);
        }

        await using var relay = Scope();
        var store = relay.ServiceProvider.GetRequiredService<IOutboxStore>();
        await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), now.AddSeconds(1), _ct);
        await store.MarkFailedAsync("evt-retry", "broker down", now.AddMinutes(5), _ct);
        var tooEarly = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), now.AddMinutes(1), _ct);
        var due = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), now.AddMinutes(6), _ct);
        await store.MarkFailedAsync("evt-retry", "gave up", null, _ct);

        Assert.Empty(tooEarly);
        Assert.Equal(2, due.Single().Attempts);
        Assert.Equal(0, await store.CountPendingAsync(_ct));
        var db = relay.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal("DeadLettered", (await db.Outbox.AsNoTracking().SingleAsync(_ct)).State.ToString());
    }

    [Fact]
    public async Task IdempotencyStore_ConcurrentRequestsWithTheSameKey_ExactlyOneStarts()
    {
        var now = TimeProvider.System.GetUtcNow();
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var scope = Scope();
            var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
            return await store.BeginAsync("key-race", "owner-1", "hash", now, _ct);
        }));

        Assert.Equal(1, results.Count(r => r.Outcome == IdempotencyOutcome.Started));
        Assert.All(results.Where(r => r.Outcome != IdempotencyOutcome.Started), r => Assert.Equal(IdempotencyOutcome.InProgress, r.Outcome));
    }

    [Fact]
    public async Task IdempotencyStore_StoresAndReplaysTheFirstResponse_AndRejectsADifferentPayload()
    {
        var now = TimeProvider.System.GetUtcNow();
        await using var scope = Scope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        Assert.Equal(IdempotencyOutcome.Started, (await store.BeginAsync("key-1", "owner-1", "hash", now, _ct)).Outcome);
        await store.CompleteAsync("key-1", "owner-1", new StoredResponse(201, "{\"id\":\"x\"}", "/api/v1/accounts/x"), _ct);

        var replay = await store.BeginAsync("key-1", "owner-1", "hash", now, _ct);
        var mismatch = await store.BeginAsync("key-1", "owner-1", "other-hash", now, _ct);

        Assert.Equal(IdempotencyOutcome.Replay, replay.Outcome);
        Assert.Equal(201, replay.Response!.StatusCode);
        Assert.Equal("/api/v1/accounts/x", replay.Response.Location);
        Assert.Equal(IdempotencyOutcome.Mismatch, mismatch.Outcome);
    }

    [Fact]
    public async Task ReadingAPageOfAccounts_UsesASingleQuery()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        for (var i = 0; i < 20; i++)
        {
            await gateway.AddAsync(Opened($"pg-n{i:00}"), _ct);
        }

        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<AccountsDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(counter)
            .Options;
        await using var db = new AccountsDbContext(options);
        var page = await ListAsync(new EfAccountRepository(db), new AccountPageRequest(null, null, 20), _ct);

        Assert.Equal(20, page.Count);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task ReadinessCheck_CanConnectToTheRunningDatabase()
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.True(await db.Database.CanConnectAsync(_ct));
    }
}
