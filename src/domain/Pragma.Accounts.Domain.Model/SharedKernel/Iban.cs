using System.Globalization;
using System.Text.RegularExpressions;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>International Bank Account Number (ISO 13616). Normalized without spaces and in upper case; the check digits are verified (mod 97).</summary>
public readonly partial record struct Iban : IValueObject
{
    public const int MinLength = 15;
    public const int MaxLength = 34;

    private Iban(string value) => Value = value;

    public string Value { get; }

    public string CountryCode => Value[..2];

    public static Iban Parse(string? value) =>
        TryParse(value, out var iban) ? iban : throw Invariant.Violation("IBAN is not valid (ISO 13616)");

    public static bool TryParse(string? value, out Iban iban)
    {
        var normalized = Normalize(value);
        if (normalized.Length is >= MinLength and <= MaxLength && Shape().IsMatch(normalized) && Mod97(normalized) == 1)
        {
            iban = new Iban(normalized);
            return true;
        }

        iban = default;
        return false;
    }

    /// <summary>Builds a valid IBAN from the country (two letters) and the basic bank account number, computing the check digits.</summary>
    public static Iban FromBban(string country, string bban)
    {
        ArgumentNullException.ThrowIfNull(country);
        ArgumentNullException.ThrowIfNull(bban);
        var remainder = Mod97(country + "00" + bban);
        var check = 98 - remainder;
        return Parse(country + check.ToString("D2", CultureInfo.InvariantCulture) + bban);
    }

    public override string ToString() => Value ?? string.Empty;

    private static string Normalize(string? value) =>
        value is null ? string.Empty : string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    /// <summary>Remainder mod 97 of the IBAN with the first four characters moved to the end and letters expanded (A=10...Z=35).</summary>
    private static int Mod97(string iban)
    {
        var rearranged = string.Concat(iban.AsSpan(4), iban.AsSpan(0, 4));
        var remainder = 0;
        foreach (var c in rearranged)
        {
            remainder = char.IsAsciiDigit(c)
                ? ((remainder * 10) + (c - '0')) % 97
                : ((remainder * 100) + (c - 'A' + 10)) % 97;
        }

        return remainder;
    }

    [GeneratedRegex("^[A-Z]{2}[0-9]{2}[A-Z0-9]+$")]
    private static partial Regex Shape();
}
