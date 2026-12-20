namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

/// <summary>Partial update (HTTP PATCH): null fields are not modified.</summary>
public sealed record AccountPatch(
    string? HolderName = null,
    string? Email = null,
    string? AccountType = null,
    decimal? Balance = null,
    string? Status = null);
