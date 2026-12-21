namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>
/// Base of aggregate roots. The root records domain events while its state changes; the use case
/// takes them with <see cref="DequeueEvents"/> after saving and hands them to the publication port.
/// </summary>
/// <typeparam name="TId">Identity type (a value object).</typeparam>
public abstract class AggregateRoot<TId>(TId id) : Entity<TId>(id)
    where TId : notnull
{
    private readonly List<IDomainEvent> _domainEvents = [];

    /// <summary>Events recorded and not yet dequeued.</summary>
    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    /// <summary>Returns the recorded events and clears the list.</summary>
    public IReadOnlyList<IDomainEvent> DequeueEvents()
    {
        var snapshot = _domainEvents.ToArray();
        _domainEvents.Clear();
        return snapshot;
    }

    protected void Raise(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        _domainEvents.Add(domainEvent);
    }
}
