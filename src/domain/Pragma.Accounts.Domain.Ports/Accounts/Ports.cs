using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>
/// Repository of the Account aggregate: receives and returns the aggregate root. Collection queries are streams
/// (IAsyncEnumerable) consumed one element at a time, without materializing the list. Deleted accounts are never returned.
/// </summary>
public interface IAccountRepository
{
    /// <summary>Stores a new account.</summary>
    Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces a stored account. Throws <c>ConcurrencyConflictException</c> when the stored revision is not
    /// <paramref name="expected"/>.
    /// </summary>
    Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken);

    Task<Versioned<Account>?> FindByIdAsync(AccountId id, CancellationToken cancellationToken);

    /// <summary>Keyset-paginated stream ordered by id.</summary>
    IAsyncEnumerable<Account> StreamAllAsync(AccountPageRequest page, CancellationToken cancellationToken);

    Task<bool> ExistsByIdAsync(AccountId id, CancellationToken cancellationToken);

    /// <summary>Search by criteria (HTTP QUERY method), keyset-paginated and streamed.</summary>
    IAsyncEnumerable<Account> SearchAsync(AccountSearchCriteria criteria, AccountPageRequest page, CancellationToken cancellationToken);
}

/// <summary>Runs a unit of work in one database transaction (entity change plus outbox event commit together).</summary>
public interface IUnitOfWork
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken);
}

/// <summary>Distributed account cache (cache-aside). A cache failure must not break the flow.</summary>
public interface ICacheGateway
{
    Task<Versioned<Account>?> GetAsync(AccountId id, CancellationToken cancellationToken);

    Task SetAsync(Versioned<Account> account, CancellationToken cancellationToken);

    Task EvictAsync(AccountId id, CancellationToken cancellationToken);
}

/// <summary>Durable publication of domain events. Must be called inside the unit of work that changes the aggregate.</summary>
public interface IEventPublisher
{
    Task PublishAsync(AccountEvent accountEvent, CancellationToken cancellationToken);
}

/// <summary>Best-effort in-process notification to live subscribers. Called after the transaction commits.</summary>
public interface IEventBroadcaster
{
    Task BroadcastAsync(AccountEvent accountEvent, CancellationToken cancellationToken);
}

/// <summary>Live subscription to domain events (for example for Server-Sent Events).</summary>
public interface IAccountEventStream
{
    /// <summary>Event stream from the moment of subscription until the token is cancelled.</summary>
    IAsyncEnumerable<AccountEvent> SubscribeAsync(CancellationToken cancellationToken);
}

/// <summary>Transactional outbox read side, used by the relay that delivers events to the message broker.</summary>
public interface IOutboxStore
{
    /// <summary>Claims up to <paramref name="maxMessages"/> due messages for <paramref name="lease"/>. Other relays skip claimed rows.</summary>
    Task<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(int maxMessages, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken);

    Task MarkDispatchedAsync(IReadOnlyCollection<string> ids, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Schedules a retry at <paramref name="nextAttemptAt"/>, or dead-letters the message when it is null.</summary>
    Task MarkFailedAsync(string id, string error, DateTimeOffset? nextAttemptAt, CancellationToken cancellationToken);

    /// <summary>Number of messages not yet delivered (pending, including those leased).</summary>
    Task<int> CountPendingAsync(CancellationToken cancellationToken);
}

/// <summary>Idempotency store for POST requests identified by an Idempotency-Key header.</summary>
public interface IIdempotencyStore
{
    Task<IdempotencyResult> BeginAsync(string key, string ownerId, string requestHash, DateTimeOffset now, CancellationToken cancellationToken);

    Task CompleteAsync(string key, string ownerId, StoredResponse response, CancellationToken cancellationToken);

    /// <summary>Releases the key after a failed request so the client can retry.</summary>
    Task AbandonAsync(string key, string ownerId, CancellationToken cancellationToken);
}

/// <summary>External credit score provider.</summary>
public interface ICreditScoreGateway
{
    Task<CreditScore> GetAsync(string accountId, CancellationToken cancellationToken);
}
