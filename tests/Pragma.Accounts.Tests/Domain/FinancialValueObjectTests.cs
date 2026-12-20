using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
namespace Pragma.Accounts.Tests.Domain;
/// <summary>Example-based tests of the financial value objects of the shared kernel (CurrencyCode, MonetaryAmount, Iban, Bic).</summary>
public sealed class FinancialValueObjectTests
{
    [Theory]
    [InlineData("USD", 2)]
    [InlineData("EUR", 2)]
    [InlineData("JPY", 0)]
    [InlineData("CLP", 0)]
    [InlineData("KRW", 0)]
    [InlineData("KWD", 3)]
    [InlineData("BHD", 3)]
    [InlineData("TND", 3)]
    [InlineData("CLF", 4)]
    public void CurrencyCode_ExposesIso4217MinorUnits(string code, int minorUnit) =>
        Assert.Equal(minorUnit, CurrencyCode.Parse(code).MinorUnit);
    [Theory]
    [InlineData("usd")]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("XXX")]
    [InlineData("")]
    [InlineData(null)]
    public void CurrencyCode_RejectsUnknownOrMalformedCodes(string? value)
    {
        Assert.False(CurrencyCode.TryParse(value, out _));
        Assert.Throws<BusinessException>(() => CurrencyCode.Parse(value));
    }
    [Fact]
    public void CurrencyCode_ClosedListIsNotEmptyAndEveryCodeParses() =>
        Assert.All(CurrencyCode.Codes, code => Assert.Equal(code, CurrencyCode.Parse(code).Value));
    [Fact]
    public void MonetaryAmount_AcceptsTheScaleOfTheCurrency()
    {
        Assert.Equal(10.25m, MonetaryAmount.Of(10.25m, CurrencyCode.Parse("EUR")).Amount);
        Assert.Equal(1000m, MonetaryAmount.Of(1000m, CurrencyCode.Parse("JPY")).Amount);
        Assert.Equal(1.234m, MonetaryAmount.Of(1.234m, CurrencyCode.Parse("KWD")).Amount);
    }
    [Fact]
    public void MonetaryAmount_RejectsExtraDecimalsNegativesAndHugeValues()
    {
        Assert.False(MonetaryAmount.TryOf(10.5m, CurrencyCode.Parse("JPY"), out _));
        Assert.False(MonetaryAmount.TryOf(10.255m, CurrencyCode.Parse("EUR"), out _));
        Assert.False(MonetaryAmount.TryOf(-1m, CurrencyCode.Parse("EUR"), out _));
        Assert.False(MonetaryAmount.TryOf(MonetaryAmount.MaxAmount + 1m, CurrencyCode.Parse("EUR"), out _));
        Assert.False(MonetaryAmount.TryOf(1m, default, out _));
        Assert.Throws<BusinessException>(() => MonetaryAmount.Of(0.001m, CurrencyCode.Parse("USD")));
    }
    [Fact]
    public void MonetaryAmount_ToStringShowsAmountAndCurrency() =>
        Assert.Equal("10.50 USD", MonetaryAmount.Of(10.50m, CurrencyCode.Parse("USD")).ToString());
    [Theory]
    [InlineData("GB82 WEST 1234 5698 7654 32", "GB82WEST12345698765432")]
    [InlineData("de89370400440532013000", "DE89370400440532013000")]
    [InlineData("FR1420041010050500013M02606", "FR1420041010050500013M02606")]
    public void Iban_NormalizesAndAcceptsValidCheckDigits(string input, string expected)
    {
        var iban = Iban.Parse(input);
        Assert.Equal(expected, iban.Value);
        Assert.Equal(expected[..2], iban.CountryCode);
        Assert.Equal(expected, iban.ToString());
    }
    [Theory]
    [InlineData("GB82WEST12345698765433")]
    [InlineData("GB00WEST12345698765432")]
    [InlineData("1282WEST12345698765432")]
    [InlineData("GB82")]
    [InlineData("")]
    [InlineData(null)]
    public void Iban_RejectsBadChecksumShapeOrLength(string? value) => Assert.False(Iban.TryParse(value, out _));
    [Fact]
    public void Iban_RejectsMoreThanMaxLength() => Assert.False(Iban.TryParse("GB82" + new string('0', Iban.MaxLength), out _));
    [Fact]
    public void Iban_FromBban_ComputesCheckDigits()
    {
        var iban = Iban.FromBban("GB", "WEST12345698765432");
        Assert.Equal("GB82WEST12345698765432", iban.Value);
    }
    [Theory]
    [InlineData("DEUTDEFF")]
    [InlineData("DEUTDEFF500")]
    [InlineData("BSCHESMMXXX")]
    public void Bic_AcceptsEightOrElevenCharacters(string value) => Assert.Equal(value, Bic.Parse(value).Value);
    [Theory]
    [InlineData("deutdeff")]
    [InlineData("DEUTDEF")]
    [InlineData("DEUTDEFF5")]
    [InlineData("DEUT1EFF")]
    [InlineData("")]
    [InlineData(null)]
    public void Bic_RejectsOtherShapes(string? value)
    {
        Assert.False(Bic.TryParse(value, out _));
        Assert.Throws<BusinessException>(() => Bic.Parse(value));
    }
}
