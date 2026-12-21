using System.Text.RegularExpressions;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>Business Identifier Code (ISO 9362): 8 or 11 characters.</summary>
public readonly partial record struct Bic : IValueObject
{
    private Bic(string value) => Value = value;

    public string Value { get; }

    public static Bic Parse(string? value) =>
        TryParse(value, out var bic) ? bic : throw Invariant.Violation("BIC is not valid (ISO 9362)");

    public static bool TryParse(string? value, out Bic bic)
    {
        if (value is { Length: 8 or 11 } && Shape().IsMatch(value))
        {
            bic = new Bic(value);
            return true;
        }

        bic = default;
        return false;
    }

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex("^[A-Z]{4}[A-Z]{2}[A-Z0-9]{2}([A-Z0-9]{3})?$")]
    private static partial Regex Shape();
}
