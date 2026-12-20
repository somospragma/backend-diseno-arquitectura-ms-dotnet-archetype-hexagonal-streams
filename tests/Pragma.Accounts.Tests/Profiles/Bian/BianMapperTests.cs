using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Api.Bian;
namespace Pragma.Accounts.Tests.Profiles.Bian;

public sealed class BianMapperTests
{
    [Theory]
    [InlineData("BusinessCurrentAccount", "BUSINESS")]
    [InlineData("StudentCurrentAccount", "STUDENT")]
    [InlineData("PrivateBankingCurrentAccount", "PRIVATE_BANKING")]
    public void OpenCommand_MapsTheOfficialAccountTypeEnumeration(string bianType, string domainType)
    {
        var body = new InitiateCurrentAccountFacility
        {
            CurrentAccountNumber = new AccountIdentification { Name = "Ana Perez" },
            CustomerReference = new ItemInventory { ItemInventoryType = "ana@example.com" },
            AccountType = new Currentaccounttypevalues { Value = bianType },
            AccountCurrency = "EUR",
            AccountBalance = new Balance { AssetHolding = "5" },
        };
        Assert.Equal(domainType, BianMapper.ToOpenCommand(body).AccountType.Value);
    }
    [Fact]
    public void OpenCommand_TakesTheCurrencyFromAccountCurrency()
    {
        var body = new InitiateCurrentAccountFacility
        {
            CurrentAccountNumber = new AccountIdentification { Name = "Ana Perez" },
            CustomerReference = new ItemInventory { ItemInventoryType = "ana@example.com" },
            AccountType = new Currentaccounttypevalues { Value = "SalaryAccount" },
            AccountCurrency = "JPY",
            AccountBalance = new Balance { AssetHolding = "1000" },
        };
        Assert.Equal(1000m, BianMapper.ToOpenCommand(body).Balance.Amount);
    }
    [Theory]
    [InlineData("Unknown", "10", "USD")]
    [InlineData("SalaryAccount", "ten", "USD")]
    [InlineData("SalaryAccount", "10.555", "USD")]
    [InlineData("SalaryAccount", "10.5", "JPY")]
    [InlineData("SalaryAccount", "10", "XXX")]
    [InlineData("SalaryAccount", "10", null)]
    public void OpenCommand_InvalidValues_AreValidationErrors(string type, string amount, string? currency)
    {
        var body = new InitiateCurrentAccountFacility
        {
            CurrentAccountNumber = new AccountIdentification { Name = "Ana Perez" },
            CustomerReference = new ItemInventory { ItemInventoryType = "ana@example.com" },
            AccountType = new Currentaccounttypevalues { Value = type },
            AccountCurrency = currency,
            AccountBalance = new Balance { AssetHolding = amount },
        };
        var ex = Assert.Throws<BusinessException>(() => BianMapper.ToOpenCommand(body));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
    }
    [Fact]
    public void Patch_OnlyCarriesThePresentFields()
    {
        var patch = BianMapper.ToPatch(new UpdateCurrentAccountFacility
        {
            AccountType = new Currentaccounttypevalues { Value = "YouthCurrentAccount" },
            AccountCurrency = "USD",
            AccountBalance = new Balance { AssetHolding = "7.25" },
            AccountStatus = new Accountstatustypevalues { Value = "Enabled" },
        });
        Assert.Null(patch.HolderName);
        Assert.Null(patch.Email);
        Assert.Equal("YOUTH", patch.AccountType);
        Assert.Equal(7.25m, patch.Balance);
        Assert.Equal("ACTIVE", patch.Status);
        Assert.Equal(new AccountPatch(), BianMapper.ToPatch(new UpdateCurrentAccountFacility()));
    }
    [Fact]
    public void Control_RequiresAStatusWithADomainEquivalent()
    {
        Assert.Throws<BusinessException>(() => BianMapper.ToPatch(new ControlCurrentAccountFacility()));
        var deleted = new ControlCurrentAccountFacility { AccountStatus = new Accountstatustypevalues { Value = "Deleted" } };
        Assert.Throws<BusinessException>(() => BianMapper.ToPatch(deleted));
        var blocked = new ControlCurrentAccountFacility { AccountStatus = new Accountstatustypevalues { Value = "Pending" } };
        Assert.Equal("BLOCKED", BianMapper.ToPatch(blocked).Status);
    }
    [Fact]
    public void NullBodies_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => BianMapper.ToOpenCommand(null!));
        Assert.Throws<ArgumentNullException>(() => BianMapper.ToPatch((UpdateCurrentAccountFacility)null!));
        Assert.Throws<ArgumentNullException>(() => BianMapper.ToPatch((ControlCurrentAccountFacility)null!));
        Assert.Throws<ArgumentNullException>(() => BianMapper.ToView(null!));
    }
}
