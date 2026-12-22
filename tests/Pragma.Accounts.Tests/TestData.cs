using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

    public static readonly CallerIdentity Owner = new("owner-1", false);
    public static readonly CallerIdentity OtherUser = new("owner-2", false);
    public static readonly CallerIdentity Admin = new("admin-1", true);

    public static Account Account(string id = "acc-1", AccountStatus status = AccountStatus.Active, string owner = "owner-1") =>
        global::Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Account.Restore(
            AccountId.Parse(id),
            HolderName.Parse("Ana Perez"),
            Email.Parse("ana.perez@example.com"),
            AccountType.Parse("SAVINGS"),
            Money.Of(100m),
            status,
            owner,
            Now,
            null);

    /// <summary>An account as a repository returns it: with the revision it is stored with.</summary>
    public static Versioned<Account> Stored(string id = "acc-1", AccountStatus status = AccountStatus.Active, string owner = "owner-1", string revision = "1") =>
        new(Account(id, status, owner), new Revision(revision));

    public static OpenAccountCommand OpenCommand() =>
        new(HolderName.Parse("Ana Perez"), Email.Parse("ana.perez@example.com"), AccountType.Parse("SAVINGS"), Money.Of(100m));

    public static ReplaceAccountCommand ReplaceCommand(string holder = "Luis Gomez") =>
        new(HolderName.Parse(holder), Email.Parse("luis@example.com"), AccountType.Parse("CHECKING"), Money.Of(5m), AccountStatus.Blocked);
}
