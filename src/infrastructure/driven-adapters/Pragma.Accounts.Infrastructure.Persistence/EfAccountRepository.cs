using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// IAccountRepository implementation with EF Core. Collections are read as streams
/// (AsAsyncEnumerable): each row is mapped and delivered without loading the whole result in memory.
/// Data store errors are translated into domain exceptions so no EF or Npgsql type leaks out.
/// </summary>
internal sealed class EfAccountRepository(AccountsDbContext db) : IAccountRepository
{
    public async Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        try
        {
            var entity = new AccountEntity { Id = account.Id.Value, Version = 1 };
            AccountMapper.CopyTo(account, entity);
            db.Accounts.Add(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AccountMapper.ToVersioned(entity);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex, account.Id.Value);
        }
    }

    public async Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        try
        {
            // IgnoreQueryFilters: the aggregate may be the one being soft-deleted right now.
            var entity = await db.Accounts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(a => a.Id == account.Id.Value, cancellationToken).ConfigureAwait(false);
            if (entity is null || AccountMapper.ToRevision(entity.Version) != expected)
            {
                throw new ConcurrencyConflictException(account.Id.Value);
            }

            entity.Version++;
            AccountMapper.CopyTo(account, entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AccountMapper.ToVersioned(entity);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex, account.Id.Value);
        }
    }

    public async Task<Versioned<Account>?> FindByIdAsync(AccountId id, CancellationToken cancellationToken)
    {
        try
        {
            var entity = await db.Accounts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == id.Value, cancellationToken).ConfigureAwait(false);
            return entity is null ? null : AccountMapper.ToVersioned(entity);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex, id.Value);
        }
    }

    public IAsyncEnumerable<Account> StreamAllAsync(AccountPageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        return StreamAsync(Page(db.Accounts.AsNoTracking(), page), cancellationToken);
    }

    public async Task<bool> ExistsByIdAsync(AccountId id, CancellationToken cancellationToken)
    {
        try
        {
            return await db.Accounts.AsNoTracking().AnyAsync(a => a.Id == id.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
        {
            throw PersistenceErrors.Translate(ex, id.Value);
        }
    }

    public IAsyncEnumerable<Account> SearchAsync(AccountSearchCriteria criteria, AccountPageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(page);
        var query = db.Accounts.AsNoTracking();
        if (criteria.Status is { } status)
        {
            var wire = status.ToWire();
            query = query.Where(a => a.Status == wire);
        }

        if (!string.IsNullOrWhiteSpace(criteria.AccountType))
        {
            query = query.Where(a => a.AccountType == criteria.AccountType);
        }

        if (!string.IsNullOrWhiteSpace(criteria.HolderName))
        {
            var pattern = $"%{EscapeLike(criteria.HolderName.Trim())}%";
            // PostgreSQL: ILIKE served by the trigram index. Other providers (SQLite in tests): LIKE.
            query = db.Database.IsNpgsql()
                ? query.Where(a => EF.Functions.ILike(a.HolderName, pattern, "\\"))
                : query.Where(a => EF.Functions.Like(a.HolderName, pattern, "\\"));
        }

        return StreamAsync(Page(query, page), cancellationToken);
    }

    private static IQueryable<AccountEntity> Page(IQueryable<AccountEntity> query, AccountPageRequest page)
    {
        if (page.OwnerId is not null)
        {
            query = query.Where(a => a.OwnerId == page.OwnerId);
        }

        if (page.After is { } after)
        {
            var cursor = after.Value;
            query = query.Where(a => a.Id.CompareTo(cursor) > 0);
        }

        return query.OrderBy(a => a.Id).Take(page.Limit);
    }

    private static string EscapeLike(string term) =>
        term.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static async IAsyncEnumerable<Account> StreamAsync(
        IQueryable<AccountEntity> query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var enumerator = query.AsAsyncEnumerable().GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (PersistenceErrors.IsStoreFailure(ex))
                {
                    throw PersistenceErrors.Translate(ex);
                }

                if (!hasNext)
                {
                    yield break;
                }

                yield return AccountMapper.ToDomain(enumerator.Current);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal static class AccountMapper
{
    public static Account ToDomain(AccountEntity entity) => Account.Restore(
        AccountId.Parse(entity.Id),
        HolderName.Parse(entity.HolderName),
        Email.Parse(entity.Email),
        AccountType.Parse(entity.AccountType),
        Money.Of(entity.Balance),
        AccountStatusNames.TryParse(entity.Status, out var status) ? status : throw new InvalidOperationException($"Stored status '{entity.Status}' is not valid"),
        entity.OwnerId,
        entity.CreatedAt,
        entity.DeletedAt);

    public static Versioned<Account> ToVersioned(AccountEntity entity) => new(ToDomain(entity), ToRevision(entity.Version));

    /// <summary>The numeric version is a detail of this adapter: outside it only the opaque revision exists.</summary>
    public static Revision ToRevision(long version) => new(version.ToString(CultureInfo.InvariantCulture));

    /// <summary>Copies the aggregate state into the entity. The version is managed by the repository.</summary>
    public static void CopyTo(Account account, AccountEntity entity)
    {
        entity.HolderName = account.HolderName.Value;
        entity.Email = account.Email.Value;
        entity.AccountType = account.AccountType.Value;
        entity.Balance = account.Balance.Amount;
        entity.Status = account.Status.ToWire();
        entity.OwnerId = account.OwnerId;
        entity.CreatedAt = account.CreatedAt;
        entity.DeletedAt = account.DeletedAt;
    }
}

/// <summary>Translation of data store failures into domain exceptions.</summary>
internal static class PersistenceErrors
{
    public static bool IsStoreFailure(Exception ex) =>
        ex is DbUpdateException or DbException or TimeoutException or RetryLimitExceededException;

    public static Exception Translate(Exception ex, string? accountId = null) => ex switch
    {
        DbUpdateConcurrencyException => new ConcurrencyConflictException(accountId ?? "unknown"),
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } =>
            new BusinessException(ErrorCatalog.AccountAlreadyExists, $"Account {accountId} already exists"),
        _ => new TechnicalException(ErrorCatalog.PersistenceUnavailable, innerException: ex),
    };
}
