using System.Globalization;
using System.Text.Json.Serialization;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Cosmos;
/// <summary>
/// Cosmos document of an account (persistence model, never exposed outside the adapter). The container partition key is
/// <c>/id</c>: every access is a point operation by id, and listings are cross-partition queries ordered by id.
/// </summary>
internal sealed class AccountDocument
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;
    [JsonPropertyName("holderName")]
    public string HolderName { get; set; } = string.Empty;
    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;
    [JsonPropertyName("accountType")]
    public string AccountType { get; set; } = string.Empty;
    [JsonPropertyName("balance")]
    public decimal Balance { get; set; }
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;
    [JsonPropertyName("ownerId")]
    public string OwnerId { get; set; } = string.Empty;
    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Soft delete marker: queries exclude the documents where it is set.</summary>
    [JsonPropertyName("deletedAt")]
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>Version exposed to clients as the HTTP ETag (the same semantics as the PostgreSQL adapter).</summary>
    [JsonPropertyName("version")]
    public long Version { get; set; }
    /// <summary>Cosmos concurrency token (<c>_etag</c>), sent as IfMatchEtag on every replace.</summary>
    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }
}
/// <summary>Criteria of a listing or search, already translated from the domain page request and search criteria.</summary>
internal sealed record AccountQuery(
    string? OwnerId,
    string? AfterId,
    int Limit,
    string? Status = null,
    string? AccountType = null,
    string? HolderNameContains = null);
/// <summary>A document with that id already exists (HTTP 409).</summary>
internal sealed class DocumentConflictException(string id) : Exception($"Document {id} already exists");
/// <summary>The stored etag differs from the one sent (HTTP 412): somebody else modified the document.</summary>
internal sealed class DocumentPreconditionFailedException(string id) : Exception($"Document {id} was modified by another request");
internal static class AccountDocumentMapper
{
    public static AccountDocument ToDocument(Account account, long version, string? etag) => new()
    {
        Id = account.Id.Value,
        HolderName = account.HolderName.Value,
        Email = account.Email.Value,
        AccountType = account.AccountType.Value,
        Balance = account.Balance.Amount,
        Status = account.Status.ToWire(),
        OwnerId = account.OwnerId,
        CreatedAt = account.CreatedAt,
        DeletedAt = account.DeletedAt,
        Version = version,
        ETag = etag,
    };
    public static Account ToDomain(AccountDocument document) => Account.Restore(
        AccountId.Parse(document.Id),
        HolderName.Parse(document.HolderName),
        Email.Parse(document.Email),
        AccountType.Parse(document.AccountType),
        Money.Of(document.Balance),
        AccountStatusNames.TryParse(document.Status, out var status) ? status : throw new InvalidOperationException($"Stored status '{document.Status}' is not valid"),
        document.OwnerId,
        document.CreatedAt,
        document.DeletedAt);

    public static Versioned<Account> ToVersioned(AccountDocument document) => new(ToDomain(document), ToRevision(document.Version));

    /// <summary>The numeric version is a detail of this adapter: outside it only the opaque revision exists.</summary>
    public static Revision ToRevision(long version) => new(version.ToString(CultureInfo.InvariantCulture));
}
