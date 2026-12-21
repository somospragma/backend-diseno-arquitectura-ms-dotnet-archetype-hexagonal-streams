using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.Support;

namespace Pragma.Accounts.Tests.Infrastructure;

/// <summary>Model conventions and migrations: names in snake_case, explicit index names, snapshot in sync with the model.</summary>
public sealed partial class PersistenceModelTests
{
    private static AccountsDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql("Host=localhost;Database=design").UseSnakeCaseNamingConvention().Options);

    [GeneratedRegex("^[a-z][a-z0-9]*(_[a-z0-9]+)*$")]
    private static partial Regex SnakeCase();

    [Fact]
    public void EveryDatabaseName_IsSnakeCase_AndIndexesAndKeysAreNamedExplicitly()
    {
        using var context = NpgsqlContext();
        var model = context.GetService<IDesignTimeModel>().Model;
        var names = new List<string>();
        foreach (var entity in model.GetEntityTypes())
        {
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            names.Add(entity.GetTableName()!);
            names.AddRange(entity.GetProperties().Select(p => p.GetColumnName(table)!));
            names.AddRange(entity.GetKeys().Select(k => k.GetName()!));
            names.AddRange(entity.GetIndexes().Select(i => i.GetDatabaseName()!));
        }

        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.Matches(SnakeCase(), name));
        Assert.All(model.GetEntityTypes().SelectMany(e => e.GetIndexes()), index =>
            Assert.StartsWith("ix_", index.GetDatabaseName(), StringComparison.Ordinal));
        Assert.All(model.GetEntityTypes().SelectMany(e => e.GetKeys()), key =>
            Assert.StartsWith("pk_", key.GetName(), StringComparison.Ordinal));
    }

    [Fact]
    public void ModelSnapshot_IsInSyncWithTheModel_NoPendingMigrations()
    {
        using var context = NpgsqlContext();

        Assert.False(context.Database.HasPendingModelChanges(), "The EF model changed: add a migration (dotnet ef migrations add ...)");
    }

    [Fact]
    public void Migrations_AreVersioned_AndHaveAnInitialOne()
    {
        using var context = NpgsqlContext();

        var migrations = context.Database.GetMigrations().ToList();

        Assert.NotEmpty(migrations);
        Assert.Matches(@"^\d{14}_\w+$", migrations[0]);
    }

    [Fact]
    public void Indexes_CoverTheRealQueryFilters()
    {
        using var context = NpgsqlContext();
        var indexed = context.Model.FindEntityType(typeof(AccountEntity))!.GetIndexes()
            .Select(i => string.Join(',', i.Properties.Select(p => p.Name)))
            .ToList();

        Assert.Contains("OwnerId,Id", indexed);
        Assert.Contains("Status", indexed);
        Assert.Contains("AccountType", indexed);
        Assert.Contains("HolderName", indexed);
    }

    [Fact]
    public void ConnectionString_AppliesPoolAndTimeoutSettings()
    {
        var options = new PersistenceOptions
        {
            ConnectionString = "Host=db;Database=accounts",
            MaxPoolSize = 33,
            MinPoolSize = 4,
            ConnectionIdleLifetimeSeconds = 120,
            ConnectionTimeoutSeconds = 7,
            CommandTimeoutSeconds = 21,
        };

        var built = new Npgsql.NpgsqlConnectionStringBuilder(PersistenceServiceCollectionExtensions.BuildConnectionString(options));

        Assert.Equal(33, built.MaxPoolSize);
        Assert.Equal(4, built.MinPoolSize);
        Assert.Equal(120, built.ConnectionIdleLifetime);
        Assert.Equal(7, built.Timeout);
        Assert.Equal(21, built.CommandTimeout);
    }

    [Fact]
    public void Registration_ValidatesOptionsOnStart_AndRegistersOutboxOnlyWhenEnabled()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Accounts"] = "Host=db;Database=accounts",
        }).Build();

        var withOutbox = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddPostgresPersistence(enableOutbox: true);
        var withoutOutbox = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddPostgresPersistence(enableOutbox: false);

        Assert.Contains(withOutbox, d => d.ServiceType == typeof(IOutboxStore));
        Assert.Contains(withOutbox, d => d.ServiceType == typeof(IEventPublisher));
        Assert.DoesNotContain(withoutOutbox, d => d.ServiceType == typeof(IOutboxStore));
        Assert.DoesNotContain(withoutOutbox, d => d.ServiceType == typeof(IEventPublisher));
        Assert.Contains(withOutbox, d => d.ServiceType == typeof(IIdempotencyStore));
        Assert.Contains(withOutbox, d => d.ServiceType == typeof(IUnitOfWork));
    }

    [Theory]
    [InlineData("", 50, 5, false)]
    [InlineData("Host=db", 50, 5, true)]
    [InlineData("Host=db", 5, 50, false)]
    [InlineData("Host=db", 0, 0, false)]
    public void Options_AreValidated(string connection, int max, int min, bool valid)
    {
        var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Accounts"] = connection,
                ["Persistence:MaxPoolSize"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Persistence:MinPoolSize"] = min.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }).Build())
            .AddPostgresPersistence(enableOutbox: false)
            .BuildServiceProvider();

        if (valid)
        {
            Assert.NotNull(provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);
        }
        else
        {
            Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);
        }
    }
}

/// <summary>Unit of work, outbox and idempotency store: the transactional guarantees of the persistence adapter.</summary>
public sealed class TransactionalPersistenceTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private TestDb _db = null!;
    private AccountsDbContext _context = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDb.CreateAsync(_ct);
        _context = _db.NewContext();
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        await _db.DisposeAsync();
    }

    private static AccountEvent Event(string id, string accountId = "acc-1") =>
        new(accountId, id, AccountEventTypes.Created, TestData.Now, "owner-1");

    private static Account Open(string id) =>
        Account.Open(AccountId.Parse(id), HolderName.Parse("Ana Perez"), Email.Parse("ana@example.com"), AccountType.Parse("SAVINGS"), Money.Of(1m), "owner-1", TestData.Now);

    [Fact]
    public async Task EntityAndOutboxEvent_CommitTogether()
    {
        var unitOfWork = new EfUnitOfWork(_context);
        var gateway = new EfAccountRepository(_context);
        var publisher = new OutboxEventPublisher(_context);

        await unitOfWork.ExecuteAsync(
            async ct =>
            {
                await gateway.SaveAsync(Open("acc-1"), ct);
                await publisher.PublishAsync(Event("evt-1"), ct);
                return 0;
            },
            _ct);

        await using var verify = _db.NewContext();
        Assert.Equal(1, await verify.Accounts.CountAsync(_ct));
        var row = await verify.Outbox.SingleAsync(_ct);
        Assert.Equal("evt-1", row.Id);
        Assert.Equal(OutboxState.Pending, row.State);
        using var payload = JsonDocument.Parse(row.Payload);
        Assert.Equal("acc-1", payload.RootElement.GetProperty("accountId").GetString());
        Assert.Equal(1, payload.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task WhenTheUnitOfWorkFails_NeitherTheEntityNorTheEventIsStored()
    {
        var unitOfWork = new EfUnitOfWork(_context);
        var gateway = new EfAccountRepository(_context);
        var publisher = new OutboxEventPublisher(_context);

        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.ExecuteAsync<int>(
            async ct =>
            {
                await gateway.SaveAsync(Open("acc-1"), ct);
                await publisher.PublishAsync(Event("evt-1"), ct);
                throw new InvalidOperationException("boom after both writes");
            },
            _ct));

        await using var verify = _db.NewContext();
        Assert.Equal(0, await verify.Accounts.CountAsync(_ct));
        Assert.Equal(0, await verify.Outbox.CountAsync(_ct));
    }

    [Fact]
    public async Task WhenTheEventCannotBeStored_TheEntityRollsBack()
    {
        var unitOfWork = new EfUnitOfWork(_context);
        var gateway = new EfAccountRepository(_context);
        var publisher = new OutboxEventPublisher(_context);
        await publisher.PublishAsync(Event("duplicate"), _ct);

        // The second event has the same primary key: the outbox insert fails after the account was written.
        var ex = await Assert.ThrowsAsync<TechnicalException>(() => unitOfWork.ExecuteAsync(
            async ct =>
            {
                await gateway.SaveAsync(Open("acc-2"), ct);
                await publisher.PublishAsync(Event("duplicate", "acc-2"), ct);
                return 0;
            },
            _ct));

        Assert.Equal(ErrorCatalog.PersistenceUnavailable, ex.Error);
        await using var verify = _db.NewContext();
        Assert.Equal(0, await verify.Accounts.CountAsync(_ct));
    }

    [Fact]
    public async Task Publish_NullEvent_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() => new OutboxEventPublisher(_context).PublishAsync(null!, _ct));

    [Fact]
    public async Task Claim_LeasesDueMessagesOnce_AndSkipsLeasedAndFutureOnes()
    {
        var publisher = new OutboxEventPublisher(_context);
        await publisher.PublishAsync(Event("evt-1"), _ct);
        await publisher.PublishAsync(Event("evt-2"), _ct);
        await publisher.PublishAsync(Event("evt-3") with { OccurredAt = TestData.Now.AddHours(1) }, _ct);
        var store = new EfOutboxStore(_context);

        var first = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now, _ct);
        var second = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now, _ct);
        var afterLease = await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now.AddMinutes(2), _ct);

        Assert.Equal(["evt-1", "evt-2"], first.Select(m => m.Id));
        Assert.All(first, m => Assert.Equal(1, m.Attempts));
        Assert.Empty(second);
        Assert.Equal(["evt-1", "evt-2"], afterLease.Select(m => m.Id));
        Assert.All(afterLease, m => Assert.Equal(2, m.Attempts));
    }

    [Fact]
    public async Task Claim_RespectsBatchSize()
    {
        var publisher = new OutboxEventPublisher(_context);
        for (var i = 0; i < 5; i++)
        {
            await publisher.PublishAsync(Event($"evt-{i}"), _ct);
        }

        var claimed = await new EfOutboxStore(_context).ClaimPendingAsync(3, TimeSpan.FromMinutes(1), TestData.Now, _ct);

        Assert.Equal(3, claimed.Count);
    }

    [Fact]
    public async Task MarkDispatched_RemovesMessagesFromThePendingSet()
    {
        var publisher = new OutboxEventPublisher(_context);
        await publisher.PublishAsync(Event("evt-1"), _ct);
        await publisher.PublishAsync(Event("evt-2"), _ct);
        var store = new EfOutboxStore(_context);
        await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now, _ct);

        await store.MarkDispatchedAsync(["evt-1"], TestData.Now, _ct);
        await store.MarkDispatchedAsync([], TestData.Now, _ct);

        Assert.Equal(1, await store.CountPendingAsync(_ct));
        await using var verify = _db.NewContext();
        var row = await verify.Outbox.AsNoTracking().SingleAsync(o => o.Id == "evt-1", _ct);
        Assert.Equal(OutboxState.Dispatched, row.State);
        Assert.Equal(TestData.Now, row.DispatchedAt);
    }

    [Fact]
    public async Task MarkFailed_SchedulesRetry_OrDeadLetters()
    {
        var publisher = new OutboxEventPublisher(_context);
        await publisher.PublishAsync(Event("evt-1"), _ct);
        await publisher.PublishAsync(Event("evt-2"), _ct);
        var store = new EfOutboxStore(_context);
        await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now, _ct);

        await store.MarkFailedAsync("evt-1", new string('x', 800), TestData.Now.AddMinutes(5), _ct);
        await store.MarkFailedAsync("evt-2", "poison", null, _ct);

        await using var verify = _db.NewContext();
        var retry = await verify.Outbox.AsNoTracking().SingleAsync(o => o.Id == "evt-1", _ct);
        var dead = await verify.Outbox.AsNoTracking().SingleAsync(o => o.Id == "evt-2", _ct);
        Assert.Equal(OutboxState.Pending, retry.State);
        Assert.Equal(TestData.Now.AddMinutes(5), retry.NextAttemptAt);
        Assert.Equal(500, retry.LastError!.Length);
        Assert.Null(retry.LockedUntil);
        Assert.Equal(OutboxState.DeadLettered, dead.State);
        Assert.Equal("poison", dead.LastError);
        Assert.Equal(1, await store.CountPendingAsync(_ct));
        Assert.Empty(await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now.AddMinutes(1), _ct));
        Assert.Single(await store.ClaimPendingAsync(10, TimeSpan.FromMinutes(1), TestData.Now.AddMinutes(6), _ct));
    }

    [Fact]
    public async Task Idempotency_FirstRequestStarts_RetryAfterCompletionReplays()
    {
        var store = new EfIdempotencyStore(_context);

        var first = await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);
        var inProgress = await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);
        await store.CompleteAsync("key-0001", "owner-1", new StoredResponse(201, """{"id":"acc-1"}""", "/api/v1/accounts/acc-1"), _ct);
        var replay = await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);

        Assert.Equal(IdempotencyOutcome.Started, first.Outcome);
        Assert.Equal(IdempotencyOutcome.InProgress, inProgress.Outcome);
        Assert.Equal(IdempotencyOutcome.Replay, replay.Outcome);
        Assert.Equal(201, replay.Response!.StatusCode);
        Assert.Equal("""{"id":"acc-1"}""", replay.Response.Body);
        Assert.Equal("/api/v1/accounts/acc-1", replay.Response.Location);
    }

    [Fact]
    public async Task Idempotency_SameKeyWithDifferentPayload_IsAMismatch()
    {
        var store = new EfIdempotencyStore(_context);
        await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);

        var other = await store.BeginAsync("key-0001", "owner-1", "hash-b", TestData.Now, _ct);

        Assert.Equal(IdempotencyOutcome.Mismatch, other.Outcome);
    }

    [Fact]
    public async Task Idempotency_KeysAreScopedPerOwner()
    {
        var store = new EfIdempotencyStore(_context);
        await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);

        var other = await store.BeginAsync("key-0001", "owner-2", "hash-a", TestData.Now, _ct);

        Assert.Equal(IdempotencyOutcome.Started, other.Outcome);
    }

    [Fact]
    public async Task Idempotency_AbandonedKeyCanBeRetried_AndCompletedKeyIsNotAbandoned()
    {
        var store = new EfIdempotencyStore(_context);
        await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);
        await store.AbandonAsync("key-0001", "owner-1", _ct);
        var retried = await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);
        await store.CompleteAsync("key-0001", "owner-1", new StoredResponse(201, "{}", null), _ct);
        await store.AbandonAsync("key-0001", "owner-1", _ct);
        var replay = await store.BeginAsync("key-0001", "owner-1", "hash-a", TestData.Now, _ct);

        Assert.Equal(IdempotencyOutcome.Started, retried.Outcome);
        Assert.Equal(IdempotencyOutcome.Replay, replay.Outcome);
    }

    [Fact]
    public async Task Idempotency_ExpiredAndStuckKeysAreReleased()
    {
        var store = new EfIdempotencyStore(_context);
        await store.BeginAsync("stuck-001", "owner-1", "hash-a", TestData.Now, _ct);
        await store.BeginAsync("done-0001", "owner-1", "hash-a", TestData.Now, _ct);
        await store.CompleteAsync("done-0001", "owner-1", new StoredResponse(201, "{}", null), _ct);

        var stuck = await store.BeginAsync("stuck-001", "owner-1", "hash-a", TestData.Now.AddMinutes(3), _ct);
        var expired = await store.BeginAsync("done-0001", "owner-1", "hash-a", TestData.Now.AddHours(25), _ct);

        Assert.Equal(IdempotencyOutcome.Started, stuck.Outcome);
        Assert.Equal(IdempotencyOutcome.Started, expired.Outcome);
    }

    [Fact]
    public async Task Complete_NullResponse_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() => new EfIdempotencyStore(_context).CompleteAsync("k", "o", null!, _ct));
}
