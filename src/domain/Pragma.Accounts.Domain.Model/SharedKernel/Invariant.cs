using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>Builds the domain validation error used by every value object.</summary>
internal static class Invariant
{
    public static BusinessException Violation(string message) => new(ErrorCatalog.ValidationError, message);

    /// <summary>Number of decimal places of <paramref name="value"/>.</summary>
    public static int ScaleOf(decimal value) => (decimal.GetBits(value)[3] >> 16) & 0xFF;
}
