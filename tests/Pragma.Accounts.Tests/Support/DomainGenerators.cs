using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
namespace Pragma.Accounts.Tests.Support;
/// <summary>
/// Reusable generators of VALID domain values for the property-based tests (PBT-07). Each generator derives the value from an
/// integer seed that FsCheck generates and shrinks, so a failing case is reproduced with the seed that FsCheck prints.
/// </summary>
internal static class DomainGenerators
{
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private static readonly string[] Codes = [.. CurrencyCode.Codes.Order(StringComparer.Ordinal)];
    public static CurrencyCode ValidCurrency(int seed) => CurrencyCode.Parse(Codes[Positive(seed) % Codes.Length]);
    /// <summary>Amount with at most the scale allowed by the currency (0, 2, 3 or 4 decimals).</summary>
    public static decimal ValidAmount(int seed, CurrencyCode currency)
    {
        var random = new Random(seed);
        return random.NextInt64(0, 1_000_000_000_000) / Pow10(currency.MinorUnit);
    }
    /// <summary>Amount with one decimal more than the currency allows (always invalid).</summary>
    public static decimal AmountWithTooManyDecimals(int seed, CurrencyCode currency)
    {
        var random = new Random(seed);
        return ((random.NextInt64(0, 1_000_000_000_000) * 10) + 1) / Pow10(currency.MinorUnit + 1);
    }
    /// <summary>Valid IBAN: random country, random basic account number, check digits computed with mod 97.</summary>
    public static Iban ValidIban(int seed)
    {
        var random = new Random(seed);
        var country = Pick(random, Letters, 2);
        var bban = Pick(random, Alphanumeric, random.Next(11, 31));
        return Iban.FromBban(country, bban);
    }
    public static Bic ValidBic(int seed)
    {
        var random = new Random(seed);
        var institution = Pick(random, Letters, 4) + Pick(random, Letters, 2) + Pick(random, Alphanumeric, 2);
        var branch = random.Next(2) == 0 ? string.Empty : Pick(random, Alphanumeric, 3);
        return Bic.Parse(institution + branch);
    }
    public static HolderName ValidHolderName(int seed)
    {
        var random = new Random(seed);
        var first = Pick(random, Letters, random.Next(2, 12));
        return HolderName.Parse($"{first[..1]}{first[1..].ToLowerInvariant()} Perez");
    }
    public static Money ValidMoney(int seed)
    {
        var random = new Random(seed);
        return Money.Of(random.NextInt64(0, 1_000_000_000_000_000) / Pow10(random.Next(0, 5)));
    }
    private static string Pick(Random random, string alphabet, int count) =>
        string.Concat(Enumerable.Range(0, count).Select(_ => alphabet[random.Next(alphabet.Length)]));
    private static decimal Pow10(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < exponent; i++)
        {
            result *= 10m;
        }
        return result;
    }
    private static int Positive(int seed) => seed == int.MinValue ? 0 : Math.Abs(seed);
}
