using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;

namespace Pragma.Accounts.Domain.Model.Accounts;

/// <summary>Authenticated caller as seen by the domain.</summary>
public sealed record CallerIdentity(string SubjectId, bool IsAdmin);

/// <summary>Command to open an account.</summary>
public sealed record OpenAccountCommand(
    HolderName HolderName,
    Email Email,
    AccountType AccountType,
    Money Balance);

/// <summary>Command that replaces every mutable attribute of an account (HTTP PUT).</summary>
public sealed record ReplaceAccountCommand(
    HolderName HolderName,
    Email Email,
    AccountType AccountType,
    Money Balance,
    AccountStatus Status);

/// <summary>Search criteria (HTTP QUERY method). Null fields do not filter.</summary>
public sealed record AccountSearchCriteria(
    AccountStatus? Status = null,
    string? AccountType = null,
    string? HolderName = null);

/// <summary>Keyset page request: accounts with an id greater than <paramref name="After"/>, restricted to an owner when given.</summary>
public sealed record AccountPageRequest(string? OwnerId, AccountId? After, int Limit);

/// <summary>Published message about an account domain event. <see cref="SchemaVersion"/> versions the published contract.</summary>
public sealed record AccountEvent(
    string AccountId,
    string EventId,
    string Type,
    DateTimeOffset OccurredAt,
    string OwnerId,
    int SchemaVersion = AccountEvent.CurrentSchemaVersion)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Message published for a domain event raised by the account aggregate (same fields and codes as before: the contract does not change).</summary>
    public static AccountEvent From(AccountDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        return new AccountEvent(
            domainEvent.AggregateId,
            domainEvent.EventId.ToString(),
            domainEvent.Type,
            domainEvent.OccurredAt,
            domainEvent.OwnerId,
            domainEvent.SchemaVersion);
    }
}


/// <summary>Credit score obtained from an external provider.</summary>
public sealed record CreditScore(string AccountId, int Score, string Rating);

/// <summary>Event pending delivery, read from the transactional outbox.</summary>
public sealed record OutboxMessage(
    string Id,
    string Type,
    string Payload,
    int SchemaVersion,
    DateTimeOffset OccurredAt,
    int Attempts);

/// <summary>Result of trying to start an idempotent request.</summary>
public enum IdempotencyOutcome
{
    /// <summary>First time this key is seen: the request must be processed.</summary>
    Started,

    /// <summary>The same request already completed: replay the stored response.</summary>
    Replay,

    /// <summary>Another request with the same key is still being processed.</summary>
    InProgress,

    /// <summary>The key was already used with a different request payload.</summary>
    Mismatch,
}

/// <summary>Response stored for replay.</summary>
public sealed record StoredResponse(int StatusCode, string Body, string? Location);

/// <summary>Outcome of an idempotency check, with the stored response when it is a replay.</summary>
public sealed record IdempotencyResult(IdempotencyOutcome Outcome, StoredResponse? Response = null);
