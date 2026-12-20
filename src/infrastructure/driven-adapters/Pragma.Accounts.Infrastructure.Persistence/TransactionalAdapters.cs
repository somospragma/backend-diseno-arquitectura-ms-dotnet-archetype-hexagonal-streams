using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// Unit of work over one EF Core transaction. The whole delegate is wrapped in the provider
/// execution strategy so a transient failure re-runs it from the start (the change tracker is cleared first).
/// </summary>
internal sealed class EfUnitOfWork(AccountsDbContext db) : IUnitOfWork
{
    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(
                async ct =>
                {
                    db.ChangeTracker.Clear();
                    var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await using (transaction.ConfigureAwait(false))
                    {
                        var result = await work(ct).ConfigureAwait(false);
                        await transaction.CommitAsync(ct).ConfigureAwait(false);
                        return result;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }
}

/// <summary>
/// Durable IEventPublisher: appends the event to the outbox table through the same DbContext (and therefore the same
/// transaction) as the aggregate change. A relay delivers it to the message broker afterwards.
/// </summary>
internal sealed class OutboxEventPublisher(AccountsDbContext db) : IEventPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task PublishAsync(AccountEvent accountEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        db.Outbox.Add(new OutboxMessageEntity
        {
            Id = accountEvent.EventId,
            Type = accountEvent.Type,
            Payload = JsonSerializer.Serialize(accountEvent, Json),
            SchemaVersion = accountEvent.SchemaVersion,
            OccurredAt = accountEvent.OccurredAt,
            State = OutboxState.Pending,
            NextAttemptAt = accountEvent.OccurredAt,
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }
}

/// <summary>Outbox read side used by the relay. Claims are leases: a crashed relay releases its rows when the lease expires.</summary>
internal sealed class EfOutboxStore(AccountsDbContext db) : IOutboxStore
{
    public async Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(
        int maxMessages,
        TimeSpan lease,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            var candidates = await db.Outbox.AsNoTracking()
                .Where(o => o.State == OutboxState.Pending && o.NextAttemptAt <= now && (o.LockedUntil == null || o.LockedUntil <= now))
                .OrderBy(o => o.Id)
                .Take(maxMessages)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            var claimed = new List<OutboxMessage>(candidates.Count);
            var lockedUntil = now + lease;
            foreach (var candidate in candidates)
            {
                // The guard in the WHERE clause makes the claim atomic when several relays compete for the same row.
                var id = candidate.Id;
                var updated = await db.Outbox
                    .Where(o => o.Id == id && o.State == OutboxState.Pending && (o.LockedUntil == null || o.LockedUntil <= now))
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(o => o.LockedUntil, lockedUntil).SetProperty(o => o.Attempts, o => o.Attempts + 1),
                        cancellationToken).ConfigureAwait(false);
                if (updated == 1)
                {
                    claimed.Add(new OutboxMessage(
                        candidate.Id,
                        candidate.Type,
                        candidate.Payload,
                        candidate.SchemaVersion,
                        candidate.OccurredAt,
                        candidate.Attempts + 1));
                }
            }

            return claimed;
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }

    public async Task MarkDispatchedAsync(IReadOnlyCollection<string> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            var idList = ids.ToList();
            await db.Outbox.Where(o => idList.Contains(o.Id))
                .ExecuteUpdateAsync(
                    s => s.SetProperty(o => o.State, OutboxState.Dispatched)
                        .SetProperty(o => o.DispatchedAt, now)
                        .SetProperty(o => o.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(o => o.LastError, (string?)null),
                    cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }

    public async Task MarkFailedAsync(string id, string error, DateTimeOffset? nextAttemptAt, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var message = error.Length > 500 ? error[..500] : error;
        try
        {
            if (nextAttemptAt is { } next)
            {
                await db.Outbox.Where(o => o.Id == id)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(o => o.NextAttemptAt, next)
                            .SetProperty(o => o.LockedUntil, (DateTimeOffset?)null)
                            .SetProperty(o => o.LastError, message),
                        cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await db.Outbox.Where(o => o.Id == id)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(o => o.State, OutboxState.DeadLettered)
                            .SetProperty(o => o.LockedUntil, (DateTimeOffset?)null)
                            .SetProperty(o => o.LastError, message),
                        cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }

    public async Task<int> CountPendingAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await db.Outbox.AsNoTracking().CountAsync(o => o.State == OutboxState.Pending, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }
}

/// <summary>Persistent idempotency store (table with a unique key per owner), shared by every service instance.</summary>
internal sealed class EfIdempotencyStore(AccountsDbContext db) : IIdempotencyStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    /// <summary>A request that never completed (crashed instance) releases its key after this time.</summary>
    private static readonly TimeSpan InProgressTimeout = TimeSpan.FromMinutes(2);

    public async Task<IdempotencyResult> BeginAsync(
        string key,
        string ownerId,
        string requestHash,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await LoadAsync(key, ownerId, cancellationToken).ConfigureAwait(false);
            if (existing is not null
                && (existing.ExpiresAt <= now || (existing.State == IdempotencyState.InProgress && existing.CreatedAt + InProgressTimeout <= now)))
            {
                await db.IdempotencyKeys.Where(i => i.OwnerId == ownerId && i.Key == key)
                    .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
                existing = null;
            }

            if (existing is null)
            {
                var record = new IdempotencyKeyEntity
                {
                    OwnerId = ownerId,
                    Key = key,
                    RequestHash = requestHash,
                    State = IdempotencyState.InProgress,
                    CreatedAt = now,
                    ExpiresAt = now + Retention,
                };
                db.IdempotencyKeys.Add(record);
                try
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    // The record is later changed with set-based updates: do not keep a stale copy in the change tracker.
                    db.Entry(record).State = EntityState.Detached;
                    return new IdempotencyResult(IdempotencyOutcome.Started);
                }
                catch (DbUpdateException)
                {
                    // Lost the race against a concurrent request with the same key: evaluate the winner's record.
                    db.ChangeTracker.Clear();
                    existing = await LoadAsync(key, ownerId, cancellationToken).ConfigureAwait(false);
                    if (existing is null)
                    {
                        throw;
                    }
                }
            }

            return Evaluate(existing, requestHash);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }

    public async Task CompleteAsync(string key, string ownerId, StoredResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        try
        {
            await db.IdempotencyKeys.Where(i => i.OwnerId == ownerId && i.Key == key)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(i => i.State, IdempotencyState.Completed)
                        .SetProperty(i => i.ResponseStatusCode, response.StatusCode)
                        .SetProperty(i => i.ResponseBody, response.Body)
                        .SetProperty(i => i.ResponseLocation, response.Location),
                    cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }

    public async Task AbandonAsync(string key, string ownerId, CancellationToken cancellationToken)
    {
        try
        {
            await db.IdempotencyKeys.Where(i => i.OwnerId == ownerId && i.Key == key && i.State == IdempotencyState.InProgress)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex);
        }
    }

    private static IdempotencyResult Evaluate(IdempotencyKeyEntity existing, string requestHash)
    {
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return new IdempotencyResult(IdempotencyOutcome.Mismatch);
        }

        return existing.State == IdempotencyState.Completed && existing.ResponseStatusCode is { } status
            ? new IdempotencyResult(
                IdempotencyOutcome.Replay,
                new StoredResponse(status, existing.ResponseBody ?? string.Empty, existing.ResponseLocation))
            : new IdempotencyResult(IdempotencyOutcome.InProgress);
    }

    private Task<IdempotencyKeyEntity?> LoadAsync(string key, string ownerId, CancellationToken cancellationToken) =>
        db.IdempotencyKeys.AsNoTracking().FirstOrDefaultAsync(i => i.OwnerId == ownerId && i.Key == key, cancellationToken);
}
