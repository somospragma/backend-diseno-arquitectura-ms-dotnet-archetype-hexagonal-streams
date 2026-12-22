using System.Runtime.CompilerServices;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>Document-level operations over the Cosmos container (the seam the repository is tested through).</summary>
internal interface IAccountDocumentStore
{
    /// <summary>Reads a document by id (partition key = id), including soft-deleted ones. Null when it does not exist.</summary>
    Task<AccountDocument?> FindAsync(string id, CancellationToken cancellationToken);

    /// <summary>Creates the document. Throws <see cref="DocumentConflictException"/> when the id exists.</summary>
    Task<AccountDocument> CreateAsync(AccountDocument document, CancellationToken cancellationToken);

    /// <summary>Replaces the document with IfMatchEtag. Throws <see cref="DocumentPreconditionFailedException"/> when the etag is stale.</summary>
    Task<AccountDocument> ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken);

    /// <summary>Streams the non-deleted documents that match, ordered by id.</summary>
    IAsyncEnumerable<AccountDocument> QueryAsync(AccountQuery query, CancellationToken cancellationToken);

    /// <summary>Cheap round trip to the container, used by the readiness check.</summary>
    Task PingAsync(CancellationToken cancellationToken);
}

/// <summary>
/// IAccountRepository over Azure Cosmos DB. Optimistic concurrency uses a numeric version stored in the document (same
/// revision as the PostgreSQL adapter) and the document <c>_etag</c> (IfMatchEtag) to make the replace atomic. The listing cursor is the last id (keyset),
/// so continuation tokens never leak to clients.
/// </summary>
internal sealed class CosmosAccountRepository(IAccountDocumentStore store) : IAccountRepository
{
    public async Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        try
        {
            var created = await store.CreateAsync(AccountDocumentMapper.ToDocument(account, 1, null), cancellationToken).ConfigureAwait(false);
            return AccountDocumentMapper.ToVersioned(created);
        }
        catch (DocumentConflictException)
        {
            throw new BusinessException(ErrorCatalog.AccountAlreadyExists, $"Account {account.Id.Value} already exists");
        }
    }

    public async Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var existing = await store.FindAsync(account.Id.Value, cancellationToken).ConfigureAwait(false);
        if (existing is null || AccountDocumentMapper.ToRevision(existing.Version) != expected)
        {
            throw new ConcurrencyConflictException(account.Id.Value);
        }

        try
        {
            var replaced = await store.ReplaceAsync(
                AccountDocumentMapper.ToDocument(account, existing.Version + 1, existing.ETag),
                existing.ETag ?? string.Empty,
                cancellationToken).ConfigureAwait(false);
            return AccountDocumentMapper.ToVersioned(replaced);
        }
        catch (DocumentPreconditionFailedException)
        {
            throw new ConcurrencyConflictException(account.Id.Value);
        }
    }

    public async Task<Versioned<Account>?> FindByIdAsync(AccountId id, CancellationToken cancellationToken)
    {
        var document = await store.FindAsync(id.Value, cancellationToken).ConfigureAwait(false);
        return document is null || document.DeletedAt is not null ? null : AccountDocumentMapper.ToVersioned(document);
    }

    public IAsyncEnumerable<Account> StreamAllAsync(AccountPageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        return StreamAsync(new AccountQuery(page.OwnerId, page.After?.Value, page.Limit), cancellationToken);
    }

    public async Task<bool> ExistsByIdAsync(AccountId id, CancellationToken cancellationToken) =>
        await FindByIdAsync(id, cancellationToken).ConfigureAwait(false) is not null;

    public IAsyncEnumerable<Account> SearchAsync(AccountSearchCriteria criteria, AccountPageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(page);
        return StreamAsync(
            new AccountQuery(
                page.OwnerId,
                page.After?.Value,
                page.Limit,
                criteria.Status?.ToWire(),
                string.IsNullOrWhiteSpace(criteria.AccountType) ? null : criteria.AccountType,
                string.IsNullOrWhiteSpace(criteria.HolderName) ? null : criteria.HolderName.Trim()),
            cancellationToken);
    }

    private async IAsyncEnumerable<Account> StreamAsync(AccountQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var document in store.QueryAsync(query, cancellationToken).ConfigureAwait(false))
        {
            yield return AccountDocumentMapper.ToDomain(document);
        }
    }
}
