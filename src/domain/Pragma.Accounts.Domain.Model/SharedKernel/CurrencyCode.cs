namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>ISO 4217 currency code (three upper-case letters) from the closed list of active codes, with its minor units.</summary>
public readonly record struct CurrencyCode : IValueObject
{
    // Active ISO 4217 codes grouped by minor units (number of decimals).
    private const string ZeroDecimals = "BIF CLP DJF GNF ISK JPY KMF KRW PYG RWF UGX UYI VND VUV XAF XOF XPF";
    private const string ThreeDecimals = "BHD IQD JOD KWD LYD OMR TND";
    private const string FourDecimals = "CLF UYW";
    private const string TwoDecimals =
        "AED AFN ALL AMD ANG AOA ARS AUD AWG AZN BAM BBD BDT BGN BMD BND BOB BRL BSD BTN BWP BYN BZD CAD CDF CHF CNY COP CRC "
        + "CUP CVE CZK DKK DOP DZD EGP ERN ETB EUR FJD FKP GBP GEL GHS GIP GMD GTQ GYD HKD HNL HTG HUF IDR ILS INR IRR JMD "
        + "KES KGS KHR KPW KYD KZT LAK LBP LKR LRD LSL MAD MDL MGA MKD MMK MNT MOP MRU MUR MVR MWK MXN MYR MZN NAD NGN NIO "
        + "NOK NPR NZD PAB PEN PGK PHP PKR PLN QAR RON RSD RUB SAR SBD SCR SDG SEK SGD SHP SLE SOS SRD SSP STN SVC SYP SZL "
        + "THB TJS TMT TOP TRY TTD TWD TZS UAH USD UYU UZS VED VES WST XCD YER ZAR ZMW ZWG";

    private static readonly Dictionary<string, int> MinorUnits = BuildMinorUnits();

    private CurrencyCode(string value) => Value = value;

    public string Value { get; }

    /// <summary>All active codes of the closed list.</summary>
    public static IReadOnlyCollection<string> Codes => MinorUnits.Keys;

    /// <summary>Number of decimals allowed for amounts in this currency (ISO 4217 minor units).</summary>
    public int MinorUnit => MinorUnits[Value];

    public static CurrencyCode Parse(string? value) =>
        TryParse(value, out var code) ? code : throw Invariant.Violation("Currency must be an active ISO 4217 code in upper case");

    public static bool TryParse(string? value, out CurrencyCode code)
    {
        if (value is { Length: 3 } && MinorUnits.ContainsKey(value))
        {
            code = new CurrencyCode(value);
            return true;
        }

        code = default;
        return false;
    }

    public override string ToString() => Value ?? string.Empty;

    private static Dictionary<string, int> BuildMinorUnits()
    {
        var units = new Dictionary<string, int>(StringComparer.Ordinal);
        Add(units, ZeroDecimals, 0);
        Add(units, TwoDecimals, 2);
        Add(units, ThreeDecimals, 3);
        Add(units, FourDecimals, 4);
        return units;
    }

    private static void Add(Dictionary<string, int> units, string codes, int minorUnit)
    {
        foreach (var code in codes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            units.Add(code, minorUnit);
        }
    }
}
