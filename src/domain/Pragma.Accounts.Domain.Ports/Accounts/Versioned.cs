namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>
/// Opaque token of one stored state of an aggregate. The persistence adapter creates and reads it; the rest of the
/// application only carries it and compares it. It is what clients receive as the ETag and send back in If-Match.
/// </summary>
public readonly record struct Revision
{
    private readonly string? _value;

    public Revision(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _value = value;
    }

    public string Value => _value ?? throw new InvalidOperationException("The revision has no value");

    public override string ToString() => _value ?? string.Empty;
}

/// <summary>An aggregate together with the revision it was stored with. The aggregate itself knows nothing about it.</summary>
public sealed record Versioned<T>(T Value, Revision Revision);
