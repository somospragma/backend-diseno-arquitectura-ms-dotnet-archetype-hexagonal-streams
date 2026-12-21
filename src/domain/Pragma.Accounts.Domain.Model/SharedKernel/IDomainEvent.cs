namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>Something that happened in the domain, recorded by an aggregate root.</summary>
public interface IDomainEvent
{
    /// <summary>Unique id of the event (UUID v7).</summary>
    Guid EventId { get; }

    DateTimeOffset OccurredAt { get; }

    /// <summary>Id of the aggregate root that raised the event.</summary>
    string AggregateId { get; }

    /// <summary>Stable event type code (published contract: it never changes).</summary>
    string Type { get; }

    int SchemaVersion { get; }
}
