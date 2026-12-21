namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>Masking of sensitive data for logs and responses.</summary>
public static class DataMasker
{
    /// <summary>Keeps the first letter and the domain: j***@domain.com.</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return string.Empty;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        return at <= 0 ? Full(email) : string.Concat(email.AsSpan(0, 1), "***", email.AsSpan(at));
    }

    /// <summary>Keeps the last four characters: ****1234.</summary>
    public static string MaskLastFour(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= 4 ? Full(value) : string.Concat("****", value.AsSpan(value.Length - 4));
    }

    public static string Full(string? value) => string.IsNullOrEmpty(value) ? string.Empty : "****";
}
