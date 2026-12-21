namespace Pragma.Accounts.Domain.Model.Accounts;

/// <summary>Result of reserving a consumed message id (optional consumer profile).</summary>
public enum MessageReservation
{
    /// <summary>First time this message is seen: it must be processed.</summary>
    Reserved,

    /// <summary>The message was already processed: it can be acknowledged without processing it again.</summary>
    AlreadyProcessed,

    /// <summary>Another instance is processing it right now: release it so it is delivered again later.</summary>
    InProgress,
}
