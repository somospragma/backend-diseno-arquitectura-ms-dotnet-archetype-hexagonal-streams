using System.Globalization;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>
/// Non-negative amount of money in a currency. The number of decimals cannot exceed the minor units of the
/// currency (0 for JPY, 2 for EUR, 3 for KWD...). The sign of an ISO 20022 balance travels in a separate credit/debit indicator.
/// </summary>
public readonly record struct MonetaryAmount : IValueObject
{
    public const decimal MaxAmount = 999_999_999_999_999m;

    private MonetaryAmount(decimal amount, CurrencyCode currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public CurrencyCode Currency { get; }

    public static MonetaryAmount Of(decimal amount, CurrencyCode currency) =>
        TryOf(amount, currency, out var money)
            ? money
            : throw Invariant.Violation($"Amount must be between 0 and {MaxAmount.ToString(CultureInfo.InvariantCulture)} with at most {currency.MinorUnit} decimals for {currency}");

    public static bool TryOf(decimal amount, CurrencyCode currency, out MonetaryAmount money)
    {
        if (currency.Value is not null && amount is >= 0m and <= MaxAmount && Invariant.ScaleOf(amount) <= currency.MinorUnit)
        {
            money = new MonetaryAmount(amount, currency);
            return true;
        }

        money = default;
        return false;
    }

    public override string ToString() => $"{Amount.ToString(CultureInfo.InvariantCulture)} {Currency}";
}
