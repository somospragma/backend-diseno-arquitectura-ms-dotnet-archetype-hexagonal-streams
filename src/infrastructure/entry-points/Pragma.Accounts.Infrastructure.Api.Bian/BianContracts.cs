using System.Text.Json.Serialization;

namespace Pragma.Accounts.Infrastructure.Api.Bian;

// DTOs of the BIAN v14 CurrentAccount contract (contracts/bian/CurrentAccount.yaml). Type names and JSON names are EXACTLY
// the names of the official schemas (the contract test compares them). Only the subset of fields the domain uses is declared.

/// <summary>BIAN schema AccountIdentification (subset): Account = account id, Name = holder name.</summary>
public sealed record AccountIdentification
{
    [JsonPropertyName("Account")]
    public string? Account { get; init; }

    [JsonPropertyName("IBAN")]
    public string? Iban { get; init; }

    [JsonPropertyName("Name")]
    public string? Name { get; init; }
}

/// <summary>BIAN schema ItemInventory. The official schema only has a free-text field: it carries the customer e-mail.</summary>
public sealed record ItemInventory
{
    [JsonPropertyName("ItemInventoryType")]
    public string? ItemInventoryType { get; init; }
}

/// <summary>BIAN schema Currentaccounttypevalues (enumeration wrapped in an object by the official schema).</summary>
public sealed record Currentaccounttypevalues
{
    [JsonPropertyName("Currentaccounttypevalues")]
    public string? Value { get; init; }
}

/// <summary>BIAN schema Accountstatustypevalues (enumeration wrapped in an object by the official schema).</summary>
public sealed record Accountstatustypevalues
{
    [JsonPropertyName("Accountstatustypevalues")]
    public string? Value { get; init; }
}

/// <summary>BIAN schema Balance (subset): amount as text plus its ISO 4217 currency.</summary>
public sealed record Balance
{
    [JsonPropertyName("AmountValue")]
    public string? AmountValue { get; init; }

    [JsonPropertyName("AmountCurrency")]
    public string? AmountCurrency { get; init; }
}

/// <summary>Fields shared by the four CurrentAccountFacility schemas (subset implemented by this profile).</summary>
public abstract record CurrentAccountFacilityPayload
{
    [JsonPropertyName("CurrentAccountNumber")]
    public AccountIdentification? CurrentAccountNumber { get; init; }

    [JsonPropertyName("CustomerReference")]
    public ItemInventory? CustomerReference { get; init; }

    [JsonPropertyName("AccountType")]
    public Currentaccounttypevalues? AccountType { get; init; }

    [JsonPropertyName("AccountCurrency")]
    public string? AccountCurrency { get; init; }

    [JsonPropertyName("AccountBalance")]
    public Balance? AccountBalance { get; init; }

    [JsonPropertyName("AccountStatus")]
    public Accountstatustypevalues? AccountStatus { get; init; }
}

/// <summary>BIAN schema InitiateCurrentAccountFacility.</summary>
public sealed record InitiateCurrentAccountFacility : CurrentAccountFacilityPayload;

/// <summary>BIAN schema UpdateCurrentAccountFacility.</summary>
public sealed record UpdateCurrentAccountFacility : CurrentAccountFacilityPayload;

/// <summary>BIAN schema ControlCurrentAccountFacility.</summary>
public sealed record ControlCurrentAccountFacility : CurrentAccountFacilityPayload;

/// <summary>BIAN schema RetrieveCurrentAccountFacility.</summary>
public sealed record RetrieveCurrentAccountFacility : CurrentAccountFacilityPayload;
