using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

/// <summary>
/// Bank account aggregate root. State changes go through domain methods that enforce the invariants and record
/// domain events; there are no public setters. <see cref="Restore"/> rebuilds an already persisted account without events.
/// </summary>
public sealed class Account : AggregateRoot<AccountId>
{
    private Account(
        AccountId id,
        HolderName holderName,
        Email email,
        AccountType accountType,
        Money balance,
        AccountStatus status,
        string ownerId,
        DateTimeOffset createdAt,
        DateTimeOffset? deletedAt,
        long version)
        : base(id)
    {
        HolderName = holderName;
        Email = email;
        AccountType = accountType;
        Balance = balance;
        Status = status;
        OwnerId = ownerId;
        CreatedAt = createdAt;
        DeletedAt = deletedAt;
        Version = version;
    }

    /// <summary>Holder name (personal data).</summary>
    [Sensitive(SensitiveClassification.Pii, MaskingStrategy.Full)]
    public HolderName HolderName { get; private set; }

    /// <summary>Contact e-mail (personal data): masked in logs and responses.</summary>
    [Sensitive(SensitiveClassification.Pii, MaskingStrategy.Email)]
    public Email Email { get; private set; }

    public AccountType AccountType { get; private set; }

    public Money Balance { get; private set; }

    public AccountStatus Status { get; private set; }

    /// <summary>Identity (Entra ID object id) of the principal that owns the account (personal data).</summary>
    [Sensitive(SensitiveClassification.Pii, MaskingStrategy.Full)]
    public string OwnerId { get; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>Soft-delete timestamp. A deleted account is invisible to every query.</summary>
    public DateTimeOffset? DeletedAt { get; private set; }

    /// <summary>Optimistic concurrency version, exposed to clients as the ETag. Incremented by persistence on every write.</summary>
    public long Version { get; }

    public bool IsDeleted => DeletedAt is not null;

    /// <summary>Opens a new active account owned by <paramref name="ownerId"/> and records <see cref="AccountOpened"/>.</summary>
    public static Account Open(
        AccountId id,
        HolderName holderName,
        Email email,
        AccountType accountType,
        Money balance,
        string ownerId,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var account = new Account(id, holderName, email, accountType, balance, AccountStatus.Active, ownerId, now, null, 0);
        account.Raise(new AccountOpened(Guid.CreateVersion7(now), now, id.Value, ownerId));
        return account;
    }

    /// <summary>Rebuilds an account from persisted state. It records no events.</summary>
    public static Account Restore(
        AccountId id,
        HolderName holderName,
        Email email,
        AccountType accountType,
        Money balance,
        AccountStatus status,
        string ownerId,
        DateTimeOffset createdAt,
        DateTimeOffset? deletedAt,
        long version) =>
        new(id, holderName, email, accountType, balance, status, ownerId, createdAt, deletedAt, version);

    /// <summary>Replaces every mutable attribute (HTTP PUT) and records <see cref="AccountUpdated"/>. Identity, owner and creation date are kept.</summary>
    public void Replace(HolderName holderName, Email email, AccountType accountType, Money balance, AccountStatus status, DateTimeOffset now)
    {
        HolderName = holderName;
        Email = email;
        AccountType = accountType;
        Balance = balance;
        Status = status;
        Raise(new AccountUpdated(Guid.CreateVersion7(now), now, Id.Value, OwnerId));
    }

    /// <summary>Applies only the fields present in the patch (HTTP PATCH). Blank values are ignored.</summary>
    public void Apply(AccountPatch patch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var holderName = string.IsNullOrWhiteSpace(patch.HolderName) ? HolderName : HolderName.Parse(patch.HolderName);
        var email = string.IsNullOrWhiteSpace(patch.Email) ? Email : Email.Parse(patch.Email);
        var accountType = string.IsNullOrWhiteSpace(patch.AccountType) ? AccountType : AccountType.Parse(patch.AccountType);
        var balance = patch.Balance is { } amount ? Money.Of(amount) : Balance;
        var status = Status;
        if (!string.IsNullOrWhiteSpace(patch.Status))
        {
            status = AccountStatusNames.TryParse(patch.Status, out var parsed)
                ? parsed
                : throw Invariant.Violation($"Status '{patch.Status}' is not valid");
        }

        Replace(holderName, email, accountType, balance, status, now);
    }

    /// <summary>Marks the account as deleted (soft delete) and records <see cref="AccountDeleted"/>. Deleting twice has no effect.</summary>
    public void Delete(DateTimeOffset now)
    {
        if (DeletedAt is not null)
        {
            return;
        }

        DeletedAt = now;
        Raise(new AccountDeleted(Guid.CreateVersion7(now), now, Id.Value, OwnerId));
    }

    /// <summary>The owner and administrators may access the account; anyone else must not even learn that it exists.</summary>
    public bool IsAccessibleBy(CallerIdentity caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.IsAdmin || string.Equals(OwnerId, caller.SubjectId, StringComparison.Ordinal);
    }
}
