using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

/// <summary>Lifecycle state of an account.</summary>
public enum AccountStatus
{
    Active,
    Inactive,
    Blocked,
}

/// <summary>Wire representation of <see cref="AccountStatus"/> (ACTIVE, INACTIVE, BLOCKED).</summary>
public static class AccountStatusNames
{
    public const string Active = "ACTIVE";
    public const string Inactive = "INACTIVE";
    public const string Blocked = "BLOCKED";

    public static string ToWire(this AccountStatus status) => status switch
    {
        AccountStatus.Active => Active,
        AccountStatus.Inactive => Inactive,
        AccountStatus.Blocked => Blocked,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown account status"),
    };

    public static bool TryParse(string? value, out AccountStatus status)
    {
        switch (value)
        {
            case Active:
                status = AccountStatus.Active;
                return true;
            case Inactive:
                status = AccountStatus.Inactive;
                return true;
            case Blocked:
                status = AccountStatus.Blocked;
                return true;
            default:
                status = default;
                return false;
        }
    }

    public static bool IsValid(string? value) => TryParse(value, out _);
}


/// <summary>Account identifier. Generated as a time-ordered UUID v7, which also makes it a stable keyset cursor.</summary>
public readonly partial record struct AccountId : IValueObject
{
    public const int MaxLength = 64;

    private AccountId(string value) => Value = value;

    public string Value { get; }

    public static AccountId New(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new AccountId(Guid.CreateVersion7(clock.GetUtcNow()).ToString());
    }

    public static AccountId Parse(string? value) =>
        TryParse(value, out var id) ? id : throw Invariant.Violation("Account id has an invalid format");

    public static bool TryParse(string? value, out AccountId id)
    {
        if (value is { Length: > 0 and <= MaxLength } && Allowed().IsMatch(value))
        {
            id = new AccountId(value);
            return true;
        }

        id = default;
        return false;
    }

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    private static partial Regex Allowed();
}

/// <summary>Validated e-mail address. Personal data.</summary>
public readonly record struct Email : IValueObject
{
    public const int MaxLength = 254;

    private Email(string value) => Value = value;

    public string Value { get; }

    public static Email Parse(string? value) =>
        TryParse(value, out var email) ? email : throw Invariant.Violation("Email must be a valid address");

    public static bool TryParse(string? value, out Email email)
    {
        var trimmed = value?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.Length <= MaxLength
            && MailAddress.TryCreate(trimmed, out var parsed) && parsed.Address == trimmed)
        {
            email = new Email(trimmed);
            return true;
        }

        email = default;
        return false;
    }

    public override string ToString() => Value ?? string.Empty;
}

/// <summary>Account holder name, restricted to letters, spaces and a few punctuation marks. Personal data.</summary>
public readonly partial record struct HolderName : IValueObject
{
    public const int MaxLength = 120;

    private HolderName(string value) => Value = value;

    public string Value { get; }

    public static HolderName Parse(string? value) =>
        TryParse(value, out var name) ? name : throw Invariant.Violation("Holder name contains invalid characters or has an invalid length");

    public static bool TryParse(string? value, out HolderName name)
    {
        var trimmed = value?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.Length <= MaxLength && Allowed().IsMatch(trimmed))
        {
            name = new HolderName(trimmed);
            return true;
        }

        name = default;
        return false;
    }

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex(@"^[\p{L}\p{M}][\p{L}\p{M} .'-]*$")]
    private static partial Regex Allowed();
}

/// <summary>Account product type (for example SAVINGS or CHECKING): upper-case letters and underscore.</summary>
public readonly partial record struct AccountType : IValueObject
{
    public const int MaxLength = 30;

    private AccountType(string value) => Value = value;

    public string Value { get; }

    public static AccountType Parse(string? value) =>
        TryParse(value, out var type) ? type : throw Invariant.Violation("Account type must be 3 to 30 upper-case letters or underscores");

    public static bool TryParse(string? value, out AccountType type)
    {
        var trimmed = value?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && Allowed().IsMatch(trimmed))
        {
            type = new AccountType(trimmed);
            return true;
        }

        type = default;
        return false;
    }

    public override string ToString() => Value ?? string.Empty;

    [GeneratedRegex("^[A-Z][A-Z_]{2,29}$")]
    private static partial Regex Allowed();
}

/// <summary>Non-negative monetary amount with at most four decimal places (matches numeric(19,4)).</summary>
public readonly record struct Money : IValueObject
{
    public const decimal MaxAmount = 999_999_999_999_999m;
    public const int MaxScale = 4;

    private Money(decimal amount) => Amount = amount;

    public decimal Amount { get; }

    public static Money Zero => new(0m);

    public static Money Of(decimal amount) =>
        TryOf(amount, out var money) ? money : throw Invariant.Violation("Balance must be between 0 and 999999999999999 with at most 4 decimals");

    public static bool TryOf(decimal amount, out Money money)
    {
        if (amount is >= 0m and <= MaxAmount && Invariant.ScaleOf(amount) <= MaxScale)
        {
            money = new Money(amount);
            return true;
        }

        money = default;
        return false;
    }

    public override string ToString() => Amount.ToString(CultureInfo.InvariantCulture);

}
