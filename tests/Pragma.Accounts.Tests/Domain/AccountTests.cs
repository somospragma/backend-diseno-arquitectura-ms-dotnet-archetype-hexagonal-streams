using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Tests.Domain;

public sealed class ValueObjectTests
{
    [Theory]
    [InlineData("acc-1", true)]
    [InlineData("0197f3a2-1c5e-7a00-8000-000000000001", true)]
    [InlineData("A", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("-leading-dash", false)]
    [InlineData("has space", false)]
    [InlineData("../etc/passwd", false)]
    [InlineData("a;drop table", false)]
    public void AccountId_AcceptsOnlySafeIdentifiers(string? value, bool valid) =>
        Assert.Equal(valid, AccountId.TryParse(value, out _));

    [Fact]
    public void AccountId_RejectsMoreThanMaxLength() =>
        Assert.False(AccountId.TryParse(new string('a', AccountId.MaxLength + 1), out _));

    [Fact]
    public void AccountId_New_IsUuidV7AndTimeOrdered()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestData.Now);
        var first = AccountId.New(clock);
        clock.Advance(TimeSpan.FromMilliseconds(5));
        var second = AccountId.New(clock);
        Assert.Equal(7, Guid.Parse(first.Value).Version);
        Assert.True(string.CompareOrdinal(first.Value, second.Value) < 0);
    }

    [Fact]
    public void AccountId_Parse_InvalidThrowsValidationError()
    {
        var ex = Assert.Throws<BusinessException>(() => AccountId.Parse("not valid"));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
    }

    [Theory]
    [InlineData("ana@example.com", true)]
    [InlineData("  ana@example.com  ", true)]
    [InlineData("not-an-email", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("Ana <ana@example.com>", false)]
    public void Email_ValidatesFormat(string? value, bool valid) =>
        Assert.Equal(valid, Email.TryParse(value, out _));

    [Fact]
    public void Email_TooLong_IsRejected() =>
        Assert.False(Email.TryParse(new string('a', Email.MaxLength) + "@example.com", out _));

    [Fact]
    public void Email_Parse_TrimsAndPreservesValue() =>
        Assert.Equal("ana@example.com", Email.Parse("  ana@example.com ").Value);

    [Theory]
    [InlineData("Ana Perez", true)]
    [InlineData("María José O'Neil-Smith", true)]
    [InlineData("J. R. R. Tolkien", true)]
    [InlineData("<script>alert(1)</script>", false)]
    [InlineData("Robert'); DROP TABLE accounts;--", false)]
    [InlineData("12345", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void HolderName_UsesCharacterAllowlist(string? value, bool valid) =>
        Assert.Equal(valid, HolderName.TryParse(value, out _));

    [Fact]
    public void HolderName_RejectsOverMaxLength() =>
        Assert.False(HolderName.TryParse(new string('a', HolderName.MaxLength + 1), out _));

    [Theory]
    [InlineData("SAVINGS", true)]
    [InlineData("CHECKING_PLUS", true)]
    [InlineData("savings", false)]
    [InlineData("AB", false)]
    [InlineData("SAV1NGS", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AccountType_AcceptsUpperCaseWords(string? value, bool valid) =>
        Assert.Equal(valid, AccountType.TryParse(value, out _));

    [Theory]
    [InlineData("0", true)]
    [InlineData("100.5000", true)]
    [InlineData("999999999999999", true)]
    [InlineData("-0.01", false)]
    [InlineData("0.00001", false)]
    [InlineData("1000000000000000", false)]
    public void Money_EnforcesRangeAndScale(string value, bool valid) =>
        Assert.Equal(valid, Money.TryOf(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), out _));

    [Fact]
    public void Money_Of_InvalidThrows() => Assert.Throws<BusinessException>(() => Money.Of(-1m));

    [Fact]
    public void Money_ToString_UsesInvariantCulture() => Assert.Equal("12.5", Money.Of(12.5m).ToString());

    [Theory]
    [InlineData("ACTIVE", AccountStatus.Active)]
    [InlineData("INACTIVE", AccountStatus.Inactive)]
    [InlineData("BLOCKED", AccountStatus.Blocked)]
    public void Status_RoundTripsWireNames(string wire, AccountStatus status)
    {
        Assert.True(AccountStatusNames.TryParse(wire, out var parsed));
        Assert.Equal(status, parsed);
        Assert.Equal(wire, status.ToWire());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("CLOSED")]
    [InlineData(null)]
    public void Status_RejectsUnknownNames(string? wire) => Assert.False(AccountStatusNames.IsValid(wire));
}

public sealed class AccountTests
{
    [Fact]
    public void Open_CreatesActiveAccountOwnedByCaller()
    {
        var account = Account.Open(
            AccountId.Parse("acc-9"),
            HolderName.Parse("Ana Perez"),
            Email.Parse("ana@example.com"),
            AccountType.Parse("SAVINGS"),
            Money.Of(10m),
            "owner-1",
            TestData.Now);
        Assert.Equal(AccountStatus.Active, account.Status);
        Assert.Equal("owner-1", account.OwnerId);
        Assert.Equal(TestData.Now, account.CreatedAt);
        Assert.Equal(0, account.Version);
        Assert.False(account.IsDeleted);
    }

    [Fact]
    public void Open_WithoutOwner_Throws() =>
        Assert.Throws<ArgumentException>(() => Account.Open(
            AccountId.Parse("acc-9"),
            HolderName.Parse("Ana Perez"),
            Email.Parse("ana@example.com"),
            AccountType.Parse("SAVINGS"),
            Money.Zero,
            " ",
            TestData.Now));

    [Fact]
    public void Account_HasNoPublicSetters() =>
        Assert.All(
            typeof(Account).GetProperties(),
            property => Assert.True(property.SetMethod is null || !property.SetMethod.IsPublic, $"{property.Name} has a public setter"));

    [Fact]
    public void Replace_ChangesEveryMutableAttributeButKeepsIdentity()
    {
        var account = TestData.Account();
        account.Replace(HolderName.Parse("Luis"), Email.Parse("luis@example.com"), AccountType.Parse("CHECKING"), Money.Of(5m), AccountStatus.Blocked, TestData.Now);
        Assert.Equal("Luis", account.HolderName.Value);
        Assert.Equal("luis@example.com", account.Email.Value);
        Assert.Equal("CHECKING", account.AccountType.Value);
        Assert.Equal(5m, account.Balance.Amount);
        Assert.Equal(AccountStatus.Blocked, account.Status);
        Assert.Equal("acc-1", account.Id.Value);
        Assert.Equal("owner-1", account.OwnerId);
    }

    [Fact]
    public void Apply_WithAllFields_ReplacesEveryField()
    {
        var account = TestData.Account();
        account.Apply(new AccountPatch("Luis", "luis@example.com", "CHECKING", 5m, AccountStatusNames.Blocked), TestData.Now);
        Assert.Equal("Luis", account.HolderName.Value);
        Assert.Equal("luis@example.com", account.Email.Value);
        Assert.Equal("CHECKING", account.AccountType.Value);
        Assert.Equal(5m, account.Balance.Amount);
        Assert.Equal(AccountStatus.Blocked, account.Status);
    }

    [Fact]
    public void Apply_WithBlankFields_KeepsCurrentValues()
    {
        var account = TestData.Account();
        account.Apply(new AccountPatch(HolderName: " ", Email: ""), TestData.Now);
        Assert.Equal("Ana Perez", account.HolderName.Value);
        Assert.Equal("ana.perez@example.com", account.Email.Value);
        Assert.Equal("SAVINGS", account.AccountType.Value);
        Assert.Equal(100m, account.Balance.Amount);
        Assert.Equal(AccountStatus.Active, account.Status);
    }

    [Theory]
    [InlineData("<b>x</b>", null, null, null, null)]
    [InlineData(null, "nope", null, null, null)]
    [InlineData(null, null, "lower", null, null)]
    [InlineData(null, null, null, -5, null)]
    [InlineData(null, null, null, null, "CLOSED")]
    public void Apply_InvalidField_ThrowsAndLeavesAccountUntouched(string? holder, string? email, string? type, int? balance, string? status)
    {
        var account = TestData.Account();
        var patch = new AccountPatch(holder, email, type, balance, status);
        var ex = Assert.Throws<BusinessException>(() => account.Apply(patch, TestData.Now));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
        Assert.Equal("Ana Perez", account.HolderName.Value);
        Assert.Equal(AccountStatus.Active, account.Status);
    }

    [Fact]
    public void Apply_Null_Throws() => Assert.Throws<ArgumentNullException>(() => TestData.Account().Apply(null!, TestData.Now));

    [Fact]
    public void Delete_MarksSoftDeleteOnceKeepingFirstTimestamp()
    {
        var account = TestData.Account();
        account.Delete(TestData.Now);
        account.Delete(TestData.Now.AddHours(1));
        Assert.True(account.IsDeleted);
        Assert.Equal(TestData.Now, account.DeletedAt);
    }

    [Fact]
    public void IsAccessibleBy_AllowsOwnerAndAdminOnly()
    {
        var account = TestData.Account();
        Assert.True(account.IsAccessibleBy(TestData.Owner));
        Assert.True(account.IsAccessibleBy(TestData.Admin));
        Assert.False(account.IsAccessibleBy(TestData.OtherUser));
        Assert.Throws<ArgumentNullException>(() => account.IsAccessibleBy(null!));
    }

    [Fact]
    public void Exceptions_CarryCatalogCodes()
    {
        var notFound = new AccountNotFoundException("acc-9");
        Assert.Equal(ErrorCatalog.AccountNotFound, notFound.Error);
        Assert.Equal("acc-9", notFound.AccountId);
        Assert.Contains("acc-9", notFound.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCatalog.PreconditionFailed, new ConcurrencyConflictException("acc-9").Error);
        Assert.Equal(ErrorCatalog.CreditScoreUnavailable.DefaultMessage, new TechnicalException(ErrorCatalog.CreditScoreUnavailable).Message);
    }
}
