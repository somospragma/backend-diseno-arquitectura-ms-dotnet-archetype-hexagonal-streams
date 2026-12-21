using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Infrastructure.Api;

namespace Pragma.Accounts.Tests.Infrastructure;

/// <summary>The [Sensitive] attribute of the domain model drives the masking of responses and log descriptions.</summary>
public sealed class SensitiveDataTests
{
    private sealed class Sample
    {
        [Sensitive(SensitiveClassification.Financial, MaskingStrategy.LastFour)]
        public string Card { get; init; } = "4111111111111111";

        [Sensitive(SensitiveClassification.Secret, MaskingStrategy.Full)]
        public string Token { get; init; } = "abc.def.ghi";

        public int Visits { get; init; } = 3;

        public string? Nothing { get; init; }

        public string this[int index] => index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Mask_UsesTheStrategyDeclaredOnTheProperty()
    {
        Assert.Equal("a***@example.com", SensitiveData.Mask(typeof(Account), nameof(Account.Email), "ana@example.com"));
        Assert.Equal("****", SensitiveData.Mask(typeof(Account), nameof(Account.HolderName), "Ana Perez"));
        Assert.Equal("Savings", SensitiveData.Mask(typeof(Account), nameof(Account.AccountType), "Savings"));
        Assert.Equal(string.Empty, SensitiveData.Mask(typeof(Account), nameof(Account.AccountType), null));
        Assert.Equal("Anything", SensitiveData.Mask(typeof(Account), "DoesNotExist", "Anything"));
    }

    [Fact]
    public void Describe_MasksEverySensitivePropertyAndKeepsTheRest()
    {
        var description = SensitiveData.Describe(new Sample());

        Assert.Equal("****1111", description["Card"]);
        Assert.Equal("****", description["Token"]);
        Assert.Equal("3", description["Visits"]);
        Assert.Equal(string.Empty, description["Nothing"]);
        Assert.False(description.ContainsKey("Item"));
    }

    [Fact]
    public void Describe_AnAccount_NeverContainsTheRawPersonalData()
    {
        var description = SensitiveData.Describe(TestData.Account("acc-9"));

        var text = string.Join(' ', description.Values);
        Assert.DoesNotContain("Ana Perez", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ana.perez@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("owner-1", text, StringComparison.Ordinal);
        Assert.Equal("a***@example.com", description["Email"]);
        Assert.Equal("acc-9", description["Id"]);
    }

    [Fact]
    public void Describe_Null_Throws() => Assert.Throws<ArgumentNullException>(() => SensitiveData.Describe(null!));
}
