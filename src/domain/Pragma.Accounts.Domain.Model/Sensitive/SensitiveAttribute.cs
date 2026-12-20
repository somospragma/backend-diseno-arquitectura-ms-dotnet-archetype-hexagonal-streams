namespace Pragma.Accounts.Domain.Model.Sensitive;

/// <summary>Classification of a sensitive data element (see docs/sensitive-data-catalog.md).</summary>
public enum SensitiveClassification
{
    Pii,
    Financial,
    Secret,
}

/// <summary>Masking strategy applied to logs and responses.</summary>
public enum MaskingStrategy
{
    Full,
    Email,
    LastFour,
}

/// <summary>Marks a property as sensitive data.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class SensitiveAttribute(SensitiveClassification classification, MaskingStrategy strategy) : Attribute
{
    public SensitiveClassification Classification { get; } = classification;

    public MaskingStrategy Strategy { get; } = strategy;
}
