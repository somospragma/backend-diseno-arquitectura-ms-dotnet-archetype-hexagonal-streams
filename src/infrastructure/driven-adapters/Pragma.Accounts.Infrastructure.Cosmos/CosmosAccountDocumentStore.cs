using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Azure.Cosmos;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>
/// Real container access (Microsoft.Azure.Cosmos). Thin by design: status codes are translated and everything else is delegated
/// to the SDK. The repository logic is tested against a fake <see cref="IAccountDocumentStore"/>; this class needs a real
/// account or the emulator (see docs/profiles.md).
/// </summary>
[ExcludeFromCodeCoverage(Justification = "Thin glue over the Cosmos SDK; it needs a Cosmos account or the emulator")]
internal sealed class CosmosAccountDocumentStore(Container container) : IAccountDocumentStore
{
    public async Task<AccountDocument?> FindAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var response = await container.ReadItemAsync<AccountDocument>(id, new PartitionKey(id), cancellationToken: cancellationToken).ConfigureAwait(false);
            response.Resource.ETag = response.ETag;
            return response.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task<AccountDocument> CreateAsync(AccountDocument document, CancellationToken cancellationToken)
    {
        try
        {
            var response = await container.CreateItemAsync(document, new PartitionKey(document.Id), cancellationToken: cancellationToken).ConfigureAwait(false);
            response.Resource.ETag = response.ETag;
            return response.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new DocumentConflictException(document.Id);
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task<AccountDocument> ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken)
    {
        try
        {
            var response = await container.ReplaceItemAsync(
                document,
                document.Id,
                new PartitionKey(document.Id),
                new ItemRequestOptions { IfMatchEtag = etag },
                cancellationToken).ConfigureAwait(false);
            response.Resource.ETag = response.ETag;
            return response.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new DocumentPreconditionFailedException(document.Id);
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async IAsyncEnumerable<AccountDocument> QueryAsync(AccountQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (sql, parameters) = CosmosQueryBuilder.Build(query);
        var definition = new QueryDefinition(sql);
        foreach (var (name, value) in parameters)
        {
            definition = definition.WithParameter(name, value);
        }

        using var iterator = container.GetItemQueryIterator<AccountDocument>(definition, requestOptions: new QueryRequestOptions { MaxItemCount = query.Limit });
        while (iterator.HasMoreResults)
        {
            var page = await ReadNextAsync(iterator, cancellationToken).ConfigureAwait(false);
            foreach (var document in page)
            {
                yield return document;
            }
        }
    }

    public async Task PingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await container.ReadContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    private static async Task<FeedResponse<AccountDocument>> ReadNextAsync(FeedIterator<AccountDocument> iterator, CancellationToken cancellationToken)
    {
        try
        {
            return await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    private static TechnicalException Unavailable(CosmosException ex) => new(ErrorCatalog.PersistenceUnavailable, innerException: ex);
}
