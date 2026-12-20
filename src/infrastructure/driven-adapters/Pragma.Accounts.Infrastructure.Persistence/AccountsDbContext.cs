using Microsoft.EntityFrameworkCore;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>Persistence entity: never exposed outside the adapter.</summary>
internal sealed class AccountEntity
{
    public string Id { get; set; } = string.Empty;

    public string HolderName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string AccountType { get; set; } = string.Empty;

    public decimal Balance { get; set; }

    public string Status { get; set; } = string.Empty;

    public string OwnerId { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Soft delete marker: a global query filter hides rows where it is set.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>Optimistic concurrency token, incremented by the application on every update.</summary>
    public long Version { get; set; }
}

/// <summary>Row of the transactional outbox: written in the same transaction as the aggregate change.</summary>
internal sealed class OutboxMessageEntity
{
    public string Id { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string Payload { get; set; } = string.Empty;

    public int SchemaVersion { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public OutboxState State { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    public DateTimeOffset? DispatchedAt { get; set; }

    public string? LastError { get; set; }
}

internal enum OutboxState
{
    Pending,
    Dispatched,
    DeadLettered,
}

internal enum IdempotencyState
{
    InProgress,
    Completed,
}

/// <summary>Idempotency record for POST requests: unique per owner and key.</summary>
internal sealed class IdempotencyKeyEntity
{
    public string OwnerId { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public string RequestHash { get; set; } = string.Empty;

    public IdempotencyState State { get; set; }

    public int? ResponseStatusCode { get; set; }

    public string? ResponseBody { get; set; }

    public string? ResponseLocation { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class AccountsDbContext(DbContextOptions<AccountsDbContext> options) : DbContext(options)
{
    public DbSet<AccountEntity> Accounts => Set<AccountEntity>();

    public DbSet<OutboxMessageEntity> Outbox => Set<OutboxMessageEntity>();

    public DbSet<IdempotencyKeyEntity> IdempotencyKeys => Set<IdempotencyKeyEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasPostgresExtension("pg_trgm");

        var account = modelBuilder.Entity<AccountEntity>();
        account.ToTable("accounts");
        account.HasKey(a => a.Id).HasName("pk_accounts");
        account.Property(a => a.Id).HasMaxLength(64);
        account.Property(a => a.HolderName).HasMaxLength(120).IsRequired();
        account.Property(a => a.Email).HasMaxLength(254).IsRequired();
        account.Property(a => a.AccountType).HasMaxLength(30).IsRequired();
        account.Property(a => a.Balance).HasPrecision(19, 4);
        account.Property(a => a.Status).HasMaxLength(20).IsRequired();
        account.Property(a => a.OwnerId).HasMaxLength(128).IsRequired();
        account.Property(a => a.Version).IsConcurrencyToken();
        account.HasQueryFilter(a => a.DeletedAt == null);

        // One index per real filter of the queries (see EfAccountRepository): owner + keyset order,
        // status, account type, and a trigram index for the "holder name contains" search.
        account.HasIndex(a => new { a.OwnerId, a.Id }).HasDatabaseName("ix_accounts_owner_id_id").HasFilter("deleted_at IS NULL");
        account.HasIndex(a => a.Status).HasDatabaseName("ix_accounts_status").HasFilter("deleted_at IS NULL");
        account.HasIndex(a => a.AccountType).HasDatabaseName("ix_accounts_account_type").HasFilter("deleted_at IS NULL");
        account.HasIndex(a => a.HolderName).HasDatabaseName("ix_accounts_holder_name_trgm").HasMethod("gin").HasOperators("gin_trgm_ops");

        var outbox = modelBuilder.Entity<OutboxMessageEntity>();
        outbox.ToTable("outbox_messages");
        outbox.HasKey(o => o.Id).HasName("pk_outbox_messages");
        outbox.Property(o => o.Id).HasMaxLength(64);
        outbox.Property(o => o.Type).HasMaxLength(50).IsRequired();
        outbox.Property(o => o.Payload).IsRequired();
        outbox.Property(o => o.State).HasConversion<string>().HasMaxLength(20);
        outbox.Property(o => o.LastError).HasMaxLength(500);
        outbox.HasIndex(o => new { o.NextAttemptAt, o.Id }).HasDatabaseName("ix_outbox_messages_pending")
            .HasFilter("state = 'Pending'");

        var idempotency = modelBuilder.Entity<IdempotencyKeyEntity>();
        idempotency.ToTable("idempotency_keys");
        idempotency.HasKey(i => new { i.OwnerId, i.Key }).HasName("pk_idempotency_keys");
        idempotency.Property(i => i.OwnerId).HasMaxLength(128);
        idempotency.Property(i => i.Key).HasMaxLength(64);
        idempotency.Property(i => i.RequestHash).HasMaxLength(64).IsRequired();
        idempotency.Property(i => i.State).HasConversion<string>().HasMaxLength(20);
        idempotency.Property(i => i.ResponseLocation).HasMaxLength(256);
        idempotency.HasIndex(i => i.ExpiresAt).HasDatabaseName("ix_idempotency_keys_expires_at");
    }
}
