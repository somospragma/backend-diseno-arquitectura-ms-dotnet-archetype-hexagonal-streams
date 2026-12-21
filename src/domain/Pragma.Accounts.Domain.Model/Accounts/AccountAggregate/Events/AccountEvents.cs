using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;

/// <summary>Base of the account domain events: they carry the owner so live subscribers can be filtered.</summary>
public abstract record AccountDomainEvent(Guid EventId, DateTimeOffset OccurredAt, string AggregateId, string OwnerId) : IDomainEvent
{
    public const int CurrentSchemaVersion = 1;

    public abstract string Type { get; }

    public int SchemaVersion => CurrentSchemaVersion;
}

/// <summary>An account was opened. Published as <c>ACCOUNT_CREATED</c>.</summary>
public sealed record AccountOpened(Guid EventId, DateTimeOffset OccurredAt, string AggregateId, string OwnerId)
    : AccountDomainEvent(EventId, OccurredAt, AggregateId, OwnerId)
{
    public override string Type => AccountEventTypes.Created;
}

/// <summary>An account changed. Published as <c>ACCOUNT_UPDATED</c>.</summary>
public sealed record AccountUpdated(Guid EventId, DateTimeOffset OccurredAt, string AggregateId, string OwnerId)
    : AccountDomainEvent(EventId, OccurredAt, AggregateId, OwnerId)
{
    public override string Type => AccountEventTypes.Updated;
}

/// <summary>An account was deleted (soft delete). Published as <c>ACCOUNT_DELETED</c>.</summary>
public sealed record AccountDeleted(Guid EventId, DateTimeOffset OccurredAt, string AggregateId, string OwnerId)
    : AccountDomainEvent(EventId, OccurredAt, AggregateId, OwnerId)
{
    public override string Type => AccountEventTypes.Deleted;
}
