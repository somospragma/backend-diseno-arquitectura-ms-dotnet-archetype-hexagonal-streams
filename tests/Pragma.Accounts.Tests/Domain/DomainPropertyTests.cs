using FsCheck.Xunit;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Tests.Support;
namespace Pragma.Accounts.Tests.Domain;
/// <summary>
/// Property-based tests (FsCheck, PBT-02/03/04/07/08) of the shared kernel and the aggregate. They complement the
/// example-based tests of FinancialValueObjectTests and AccountTests. FsCheck shrinks the failing seed and prints it
/// (replay with the seed in the failure message: Replay = "seed1,seed2").
/// </summary>
public sealed class DomainPropertyTests
{
    [Property]
    public void Iban_EveryGeneratedIbanIsValid_AndSurvivesNormalization(int seed)
    {
        var iban = DomainGenerators.ValidIban(seed);
        var spaced = string.Join(' ', Enumerable.Range(0, (iban.Value.Length + 3) / 4).Select(i => iban.Value.Substring(i * 4, Math.Min(4, iban.Value.Length - (i * 4)))));
        Assert.Equal(iban, Iban.Parse(spaced.ToLowerInvariant()));
        Assert.Equal(iban, Iban.Parse(iban.ToString()));
    }
    [Property]
    public void Iban_AnyAlterationOfADigit_IsRejected(int seed, int position, int shift)
    {
        var value = DomainGenerators.ValidIban(seed).Value;
        var digitIndexes = Enumerable.Range(2, value.Length - 2).Where(i => char.IsAsciiDigit(value[i])).ToArray();
        var index = digitIndexes[Math.Abs(position % digitIndexes.Length)];
        var replacement = (char)('0' + (((value[index] - '0') + 1 + Math.Abs(shift % 9)) % 10));
        var altered = string.Concat(value.AsSpan(0, index), replacement.ToString(), value.AsSpan(index + 1));
        Assert.NotEqual(value, altered);
        Assert.False(Iban.TryParse(altered, out _));
    }
    [Property]
    public void Bic_EveryGeneratedBicIsValid_AndKeepsItsLength(int seed)
    {
        var bic = DomainGenerators.ValidBic(seed);
        Assert.True(bic.Value.Length is 8 or 11);
        Assert.Equal(bic, Bic.Parse(bic.Value));
        Assert.False(Bic.TryParse(bic.Value + "X", out _));
    }
    [Property]
    public void CurrencyCode_EveryCodeOfTheClosedListParses_AndHasMinorUnitsBetweenZeroAndFour(int seed)
    {
        var currency = DomainGenerators.ValidCurrency(seed);
        Assert.Equal(currency, CurrencyCode.Parse(currency.Value));
        Assert.InRange(currency.MinorUnit, 0, 4);
        Assert.False(CurrencyCode.TryParse(currency.Value.ToLowerInvariant(), out _));
    }
    [Property]
    public void MonetaryAmount_AcceptsEveryAmountWithinTheCurrencyScale_AndRejectsOneDecimalMore(int currencySeed, int amountSeed)
    {
        var currency = DomainGenerators.ValidCurrency(currencySeed);
        var amount = DomainGenerators.ValidAmount(amountSeed, currency);
        Assert.Equal(amount, MonetaryAmount.Of(amount, currency).Amount);
        Assert.False(MonetaryAmount.TryOf(DomainGenerators.AmountWithTooManyDecimals(amountSeed, currency), currency, out _));
        Assert.False(MonetaryAmount.TryOf(-amount - 1m, currency, out _));
    }
    [Property]
    public void Money_EveryGeneratedAmountIsNonNegativeWithAtMostFourDecimals(int seed)
    {
        var money = DomainGenerators.ValidMoney(seed);
        Assert.True(money.Amount >= 0m);
        Assert.Equal(money, Money.Of(money.Amount));
        Assert.False(Money.TryOf(-money.Amount - 0.0001m, out _));
    }
    /// <summary>Round trip of the aggregate: restore(snapshot(open(x))) keeps every attribute and records no events (PBT-02).</summary>
    [Property]
    public void Account_RestoreOfASnapshotOfAnOpenedAccount_RebuildsTheSameState(int holderSeed, int moneySeed, int statusSeed, int versionSeed)
    {
        var holder = DomainGenerators.ValidHolderName(holderSeed);
        var money = DomainGenerators.ValidMoney(moneySeed);
        var opened = Account.Open(
            AccountId.Parse("acc-" + Math.Abs(holderSeed % 1000)),
            holder,
            Email.Parse("user@example.com"),
            AccountType.Parse("SAVINGS"),
            money,
            "owner-1",
            TestData.Now);
        var status = (AccountStatus)(Math.Abs(statusSeed % 3));
        var version = Math.Abs(versionSeed % 1000);
        var restored = Account.Restore(
            opened.Id,
            opened.HolderName,
            opened.Email,
            opened.AccountType,
            opened.Balance,
            status,
            opened.OwnerId,
            opened.CreatedAt,
            opened.DeletedAt,
            version);
        Assert.Equal(opened.Id, restored.Id);
        Assert.Equal(holder, restored.HolderName);
        Assert.Equal(money, restored.Balance);
        Assert.Equal(status, restored.Status);
        Assert.Equal(version, restored.Version);
        Assert.Empty(restored.DomainEvents);
        Assert.Single(opened.DomainEvents);
    }
    /// <summary>Invariant (PBT-03): the account balance never becomes negative through the domain methods.</summary>
    [Property]
    public void Account_Apply_NeverLeavesANegativeBalance(int balanceCents)
    {
        var account = TestData.Account();
        var requested = balanceCents / 100m;
        try
        {
            account.Apply(new AccountPatch(Balance: requested), TestData.Now);
        }
        catch (Pragma.Accounts.Domain.Model.Exceptions.BusinessException)
        {
            // Rejected: the previous balance stays.
        }
        Assert.True(account.Balance.Amount >= 0m);
        Assert.Equal(requested >= 0m, account.Balance.Amount == requested);
    }
}
