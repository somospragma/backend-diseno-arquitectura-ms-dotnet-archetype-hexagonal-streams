namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;

/// <summary>Stable event type codes of the published contract (docs/asyncapi.yaml).</summary>
public static class AccountEventTypes
{
    public const string Created = "ACCOUNT_CREATED";
    public const string Updated = "ACCOUNT_UPDATED";
    public const string Deleted = "ACCOUNT_DELETED";
}
