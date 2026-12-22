using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
namespace Pragma.Accounts.Tests.Domain;
/// <summary>Example-based tests of the DDD building blocks: aggregate root, events and entity identity.</summary>
public sealed class AggregateAndSharedKernelTests
{
    private static Account Opened() => Account.Open(
        AccountId.Parse("acc-1"),
        HolderName.Parse("Ana Perez"),
        Email.Parse("ana.perez@example.com"),
        AccountType.Parse("SAVINGS"),
        Money.Of(100m),
        "owner-1",
        TestData.Now);
    [Fact]
    public void Open_RecordsAccountOpenedWithTheStableContractType()
    {
        var account = Opened();
        var recorded = Assert.IsType<AccountOpened>(Assert.Single(account.DomainEvents));
        Assert.Equal("acc-1", recorded.AggregateId);
        Assert.Equal("owner-1", recorded.OwnerId);
        Assert.Equal(TestData.Now, recorded.OccurredAt);
        Assert.Equal(AccountEventTypes.Created, recorded.Type);
        Assert.Equal(1, recorded.SchemaVersion);
        Assert.Equal(7, recorded.EventId.Version);
    }
    [Fact]
    public void Restore_RecordsNoEvents() => Assert.Empty(TestData.Account().DomainEvents);
    [Fact]
    public void Replace_AndApply_RecordAccountUpdated()
    {
        var account = TestData.Account();
        account.Replace(account.HolderName, account.Email, account.AccountType, Money.Of(5m), AccountStatus.Blocked, TestData.Now);
        account.Apply(new AccountPatch(Balance: 7m), TestData.Now);
        var events = account.DequeueEvents();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.IsType<AccountUpdated>(e));
        Assert.All(events, e => Assert.Equal(AccountEventTypes.Updated, e.Type));
    }
    [Fact]
    public void Delete_RecordsAccountDeletedOnlyTheFirstTime()
    {
        var account = TestData.Account();
        account.Delete(TestData.Now);
        account.Delete(TestData.Now.AddHours(1));
        var recorded = Assert.IsType<AccountDeleted>(Assert.Single(account.DomainEvents));
        Assert.Equal(AccountEventTypes.Deleted, recorded.Type);
    }
    [Fact]
    public void DequeueEvents_ReturnsTheRecordedEventsAndClearsThem()
    {
        var account = Opened();
        var first = account.DequeueEvents();
        Assert.Single(first);
        Assert.Empty(account.DomainEvents);
        Assert.Empty(account.DequeueEvents());
    }
    [Fact]
    public void AccountEvent_From_KeepsTheExistingMessageContract()
    {
        var recorded = Assert.IsType<AccountOpened>(Assert.Single(Opened().DomainEvents));
        var message = AccountEvent.From(recorded);
        Assert.Equal("acc-1", message.AccountId);
        Assert.Equal(recorded.EventId.ToString(), message.EventId);
        Assert.Equal(AccountEventTypes.Created, message.Type);
        Assert.Equal(TestData.Now, message.OccurredAt);
        Assert.Equal("owner-1", message.OwnerId);
        Assert.Equal(AccountEvent.CurrentSchemaVersion, message.SchemaVersion);
        Assert.Throws<ArgumentNullException>(() => AccountEvent.From(null!));
    }
    [Fact]
    public void Entities_AreEqualWhenTheyShareTypeAndIdentity()
    {
        var one = TestData.Account("acc-1");
        var same = TestData.Account("acc-1", AccountStatus.Blocked);
        var other = TestData.Account("acc-2");
        Assert.Equal(one, same);
        Assert.Equal(one.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(one, other);
        Assert.False(one.Equals((object?)null));
        Assert.False(one.Equals("acc-1"));
        Assert.True(one.Equals(one));
    }
    [Fact]
    public void Raise_RejectsNullEvents() => Assert.Throws<ArgumentNullException>(() => new NullEventRoot().RaiseNull());
    private sealed class NullEventRoot() : AggregateRoot<AccountId>(AccountId.Parse("acc-1"))
    {
        public void RaiseNull() => Raise(null!);
    }
    [Fact]
    public void Invariant_ValidationErrorsUseTheCatalogCode()
    {
        var ex = Assert.Throws<BusinessException>(() => Iban.Parse("nope"));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
    }
}
