using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Domain.UseCases.Accounts;

/// <summary>Paging limits shared by every collection query.</summary>
public static class PageLimits
{
    public const int Max = 100;

    public static int Clamp(int requested) => Math.Clamp(requested, 1, Max);
}

/// <summary>Opens an active account owned by the caller and publishes ACCOUNT_CREATED in the same transaction.</summary>
public sealed class CreateAccountUseCase(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IEventPublisher events,
    IEventBroadcaster broadcaster,
    ICacheGateway cache,
    TimeProvider clock)
{
    public async Task<Versioned<Account>> ExecuteAsync(OpenAccountCommand command, CallerIdentity caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(caller);
        var id = AccountId.New(clock);
        var now = clock.GetUtcNow();
        var (saved, published) = await unitOfWork.ExecuteAsync(
            ct =>
            {
                var account = Account.Open(id, command.HolderName, command.Email, command.AccountType, command.Balance, caller.SubjectId, now);
                return AccountWrites.SaveAndPublishAsync(account, () => accounts.AddAsync(account, ct), events, ct);
            },
            cancellationToken).ConfigureAwait(false);
        await AccountWrites.AfterCommitAsync(saved, published, cache, broadcaster, cancellationToken).ConfigureAwait(false);
        return saved;
    }
}

/// <summary>Reads one account with cache-aside. Accounts the caller cannot access look like missing accounts.</summary>
public sealed class GetAccountUseCase(IAccountRepository accounts, ICacheGateway cache)
{
    public async Task<Versioned<Account>> ExecuteAsync(AccountId id, CallerIdentity caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var cached = await cache.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return cached.Value.IsAccessibleBy(caller) ? cached : throw new AccountNotFoundException(id.Value);
        }

        var account = await accounts.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (account is null || !account.Value.IsAccessibleBy(caller))
        {
            throw new AccountNotFoundException(id.Value);
        }

        await cache.SetAsync(account, cancellationToken).ConfigureAwait(false);
        return account;
    }
}

/// <summary>Keyset-paginated listing, streamed. Administrators see every account; other callers only their own.</summary>
public sealed class ListAccountsUseCase(IAccountRepository accounts)
{
    public IAsyncEnumerable<Account> ExecuteAsync(CallerIdentity caller, AccountId? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return accounts.StreamAllAsync(AccountWrites.PageFor(caller, after, limit), cancellationToken);
    }
}

/// <summary>Full replacement (HTTP PUT) guarded by optimistic concurrency.</summary>
public sealed class UpdateAccountUseCase(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IEventPublisher events,
    IEventBroadcaster broadcaster,
    ICacheGateway cache,
    TimeProvider clock)
{
    public async Task<Versioned<Account>> ExecuteAsync(
        AccountId id,
        ReplaceAccountCommand command,
        Revision expected,
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(caller);
        var (saved, published) = await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var (account, current) = await AccountWrites.LoadForWriteAsync(accounts, id, caller, expected, ct).ConfigureAwait(false);
                account.Replace(command.HolderName, command.Email, command.AccountType, command.Balance, command.Status, clock.GetUtcNow());
                return await AccountWrites.SaveAndPublishAsync(account, () => accounts.UpdateAsync(account, current, ct), events, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        await AccountWrites.AfterCommitAsync(saved, published, cache, broadcaster, cancellationToken).ConfigureAwait(false);
        return saved;
    }
}

/// <summary>Partial update (HTTP PATCH): applies only the present fields, guarded by optimistic concurrency.</summary>
public sealed class PatchAccountUseCase(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IEventPublisher events,
    IEventBroadcaster broadcaster,
    ICacheGateway cache,
    TimeProvider clock)
{
    public async Task<Versioned<Account>> ExecuteAsync(
        AccountId id,
        AccountPatch patch,
        Revision expected,
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(caller);
        var (saved, published) = await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var (account, current) = await AccountWrites.LoadForWriteAsync(accounts, id, caller, expected, ct).ConfigureAwait(false);
                account.Apply(patch, clock.GetUtcNow());
                return await AccountWrites.SaveAndPublishAsync(account, () => accounts.UpdateAsync(account, current, ct), events, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        await AccountWrites.AfterCommitAsync(saved, published, cache, broadcaster, cancellationToken).ConfigureAwait(false);
        return saved;
    }
}

/// <summary>Soft-deletes an account and publishes ACCOUNT_DELETED in the same transaction.</summary>
public sealed class DeleteAccountUseCase(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IEventPublisher events,
    IEventBroadcaster broadcaster,
    ICacheGateway cache,
    TimeProvider clock)
{
    public async Task ExecuteAsync(AccountId id, Revision? expected, CallerIdentity caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var (saved, published) = await unitOfWork.ExecuteAsync(
            async ct =>
            {
                var (account, current) = await AccountWrites.LoadForWriteAsync(accounts, id, caller, expected, ct).ConfigureAwait(false);
                account.Delete(clock.GetUtcNow());
                return await AccountWrites.SaveAndPublishAsync(account, () => accounts.UpdateAsync(account, current, ct), events, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        await AccountWrites.AfterCommitAsync(saved, published, cache, broadcaster, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Search by criteria (HTTP QUERY method), keyset-paginated and streamed.</summary>
public sealed class SearchAccountsUseCase(IAccountRepository accounts)
{
    public IAsyncEnumerable<Account> ExecuteAsync(
        AccountSearchCriteria criteria,
        CallerIdentity caller,
        AccountId? after,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(caller);
        return accounts.SearchAsync(criteria, AccountWrites.PageFor(caller, after, limit), cancellationToken);
    }
}

/// <summary>Live domain events, optionally filtered by account. Callers only receive events of their own accounts unless they are administrators.</summary>
public sealed class StreamAccountEventsUseCase(IAccountEventStream stream)
{
    public async IAsyncEnumerable<AccountEvent> ExecuteAsync(
        CallerIdentity caller,
        string? accountId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await foreach (var accountEvent in stream.SubscribeAsync(cancellationToken).ConfigureAwait(false))
        {
            var visible = caller.IsAdmin || string.Equals(accountEvent.OwnerId, caller.SubjectId, StringComparison.Ordinal);
            if (visible && (accountId is null || accountEvent.AccountId == accountId))
            {
                yield return accountEvent;
            }
        }
    }
}

/// <summary>Credit score of an account the caller can access.</summary>
public sealed class GetCreditScoreUseCase(IAccountRepository accounts, ICreditScoreGateway creditScores)
{
    public async Task<CreditScore> ExecuteAsync(AccountId accountId, CallerIdentity caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var account = await accounts.FindByIdAsync(accountId, cancellationToken).ConfigureAwait(false);
        if (account is null || !account.Value.IsAccessibleBy(caller))
        {
            throw new AccountNotFoundException(accountId.Value);
        }

        return await creditScores.GetAsync(accountId.Value, cancellationToken).ConfigureAwait(false);
    }
}

internal static class AccountWrites
{
    public static AccountPageRequest PageFor(CallerIdentity caller, AccountId? after, int limit) =>
        new(caller.IsAdmin ? null : caller.SubjectId, after, PageLimits.Clamp(limit));

    /// <summary>Loads an accessible account and checks the revision the client expects, when it sent one.</summary>
    public static async Task<Versioned<Account>> LoadForWriteAsync(
        IAccountRepository accounts,
        AccountId id,
        CallerIdentity caller,
        Revision? expected,
        CancellationToken cancellationToken)
    {
        var account = await accounts.FindByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (account is null || !account.Value.IsAccessibleBy(caller))
        {
            throw new AccountNotFoundException(id.Value);
        }

        if (expected is { } revision && revision != account.Revision)
        {
            throw new ConcurrencyConflictException(id.Value);
        }

        return account;
    }

    /// <summary>
    /// Saves the aggregate and, only after the save succeeded, hands its recorded domain events to the publication
    /// port (the outbox row joins the same unit of work).
    /// </summary>
    public static async Task<(Versioned<Account> Saved, IReadOnlyList<AccountEvent> Published)> SaveAndPublishAsync(
        Account account,
        Func<Task<Versioned<Account>>> save,
        IEventPublisher events,
        CancellationToken cancellationToken)
    {
        var saved = await save().ConfigureAwait(false);
        var published = new List<AccountEvent>();
        foreach (var domainEvent in account.DequeueEvents().OfType<AccountDomainEvent>())
        {
            var message = AccountEvent.From(domainEvent);
            await events.PublishAsync(message, cancellationToken).ConfigureAwait(false);
            published.Add(message);
        }

        return (saved, published);
    }

    /// <summary>Runs after the transaction committed: drop the stale cache entry and notify live subscribers.</summary>
    public static async Task AfterCommitAsync(
        Versioned<Account> saved,
        IReadOnlyList<AccountEvent> published,
        ICacheGateway cache,
        IEventBroadcaster broadcaster,
        CancellationToken cancellationToken)
    {
        await cache.EvictAsync(saved.Value.Id, cancellationToken).ConfigureAwait(false);
        foreach (var accountEvent in published)
        {
            await broadcaster.BroadcastAsync(accountEvent, cancellationToken).ConfigureAwait(false);
        }
    }
}
