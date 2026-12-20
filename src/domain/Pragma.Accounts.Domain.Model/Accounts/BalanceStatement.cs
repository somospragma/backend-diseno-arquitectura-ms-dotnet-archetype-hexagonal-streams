using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts;

/// <summary>
/// Balance of an account on a date, as reported in a bank-to-customer statement. Belongs to the optional ISO 20022 profile
/// (see docs/profiles.md): the domain only knows the value object, never the XML.
/// </summary>
public readonly record struct BalanceStatement : IValueObject
{
    public BalanceStatement(Iban account, MonetaryAmount balance, DateOnly date)
    {
        Account = account;
        Balance = balance;
        Date = date;
    }

    public Iban Account { get; }

    public MonetaryAmount Balance { get; }

    public DateOnly Date { get; }
}
