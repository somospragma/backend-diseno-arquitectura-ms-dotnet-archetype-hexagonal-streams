using System.Globalization;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Infrastructure.Api.Bian;

/// <summary>
/// Translation between the BIAN CurrentAccountFacility DTOs and the domain (commands, patches and views).
/// The official enumerations are mapped to the domain codes; a value without a domain equivalent is a validation error.
/// </summary>
internal static class BianMapper
{
    /// <summary>Currency reported for balances: the base domain does not store a currency (see docs/bian.md).</summary>
    public const string DefaultCurrency = "USD";

    private static readonly Dictionary<string, string> AccountTypeToDomain = new(StringComparer.Ordinal)
    {
        ["BusinessCurrentAccount"] = "BUSINESS",
        ["PersonalCurrentAccount"] = "PERSONAL",
        ["StandardCurrentAccount"] = "STANDARD",
        ["StudentCurrentAccount"] = "STUDENT",
        ["YouthCurrentAccount"] = "YOUTH",
        ["JointCurrentAccount"] = "JOINT",
        ["SalaryAccount"] = "SALARY",
        ["IslamicCurrentAccount"] = "ISLAMIC",
        ["BasicBankAccount"] = "BASIC",
        ["PrivateBankingCurrentAccount"] = "PRIVATE_BANKING",
    };

    private static readonly Dictionary<string, AccountStatus> StatusToDomain = new(StringComparer.Ordinal)
    {
        ["Enabled"] = AccountStatus.Active,
        ["Disabled"] = AccountStatus.Inactive,
        ["Pending"] = AccountStatus.Blocked,
    };

    /// <summary>Command for the Initiate operation. Every field of the subset is required.</summary>
    public static OpenAccountCommand ToOpenCommand(InitiateCurrentAccountFacility body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var holder = HolderName.Parse(body.CurrentAccountNumber?.Name);
        var email = Email.Parse(body.CustomerReference?.ItemInventoryType);
        var type = AccountType.Parse(ToDomainType(body.AccountType?.Value));
        var balance = ToBalance(body.AccountBalance, body.AccountCurrency);
        return new OpenAccountCommand(holder, email, type, balance);
    }

    /// <summary>Patch for the Update operation: only the fields present in the body are applied.</summary>
    public static AccountPatch ToPatch(UpdateCurrentAccountFacility body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return new AccountPatch(
            body.CurrentAccountNumber?.Name?.Trim(),
            body.CustomerReference?.ItemInventoryType?.Trim(),
            body.AccountType?.Value is null ? null : ToDomainType(body.AccountType.Value),
            body.AccountBalance?.AmountValue is null ? null : ToBalance(body.AccountBalance, body.AccountCurrency).Amount,
            body.AccountStatus?.Value is null ? null : ToDomainStatus(body.AccountStatus.Value).ToWire());
    }

    /// <summary>Patch for the Control operation: the status is the only controllable attribute.</summary>
    public static AccountPatch ToPatch(ControlCurrentAccountFacility body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var status = body.AccountStatus?.Value ?? throw new BusinessException(ErrorCatalog.ValidationError, "AccountStatus is required");
        return new AccountPatch(Status: ToDomainStatus(status).ToWire());
    }

    public static RetrieveCurrentAccountFacility ToView(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new RetrieveCurrentAccountFacility
        {
            CurrentAccountNumber = new AccountIdentification { Account = account.Id.Value, Name = account.HolderName.Value },
            AccountType = new Currentaccounttypevalues { Value = ToBianType(account.AccountType.Value) },
            AccountCurrency = DefaultCurrency,
            AccountBalance = new Balance
            {
                AmountValue = account.Balance.Amount.ToString(CultureInfo.InvariantCulture),
                AmountCurrency = DefaultCurrency,
            },
            AccountStatus = new Accountstatustypevalues { Value = ToBianStatus(account.Status) },
        };
    }

    /// <summary>AsyncAPI channel (contracts/bian/asyncapi/CurrentAccount.yaml) of the BIAN event equivalent to a domain event.</summary>
    public static string? ToChannel(IDomainEvent domainEvent) => domainEvent switch
    {
        AccountOpened => "CurrentAccountFacility/Created",
        AccountUpdated => "CurrentAccountFacility/Updated",
        _ => null,
    };

    private static Money ToBalance(Balance? balance, string? accountCurrency)
    {
        if (!decimal.TryParse(balance?.AmountValue, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "AccountBalance.AmountValue must be a decimal number");
        }

        var currency = CurrencyCode.Parse(balance?.AmountCurrency ?? accountCurrency);
        return Money.Of(MonetaryAmount.Of(amount, currency).Amount);
    }

    private static string ToDomainType(string? bianType) =>
        bianType is not null && AccountTypeToDomain.TryGetValue(bianType, out var type)
            ? type
            : throw new BusinessException(ErrorCatalog.ValidationError, "AccountType.Currentaccounttypevalues is not a supported value");

    private static AccountStatus ToDomainStatus(string bianStatus) =>
        StatusToDomain.TryGetValue(bianStatus, out var status)
            ? status
            : throw new BusinessException(ErrorCatalog.ValidationError, "AccountStatus.Accountstatustypevalues must be Enabled, Disabled or Pending");

    private static string ToBianType(string domainType) =>
        AccountTypeToDomain.FirstOrDefault(pair => pair.Value == domainType).Key ?? "StandardCurrentAccount";

    private static string ToBianStatus(AccountStatus status) => status switch
    {
        AccountStatus.Active => "Enabled",
        AccountStatus.Inactive => "Disabled",
        _ => "Pending",
    };
}
