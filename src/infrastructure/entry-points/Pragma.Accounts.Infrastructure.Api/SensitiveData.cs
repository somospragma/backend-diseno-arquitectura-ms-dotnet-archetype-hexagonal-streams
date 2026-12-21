using System.Collections.Concurrent;
using System.Reflection;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>
/// Applies the masking declared with <see cref="SensitiveAttribute"/> so the rule lives in one place: the domain model
/// marks the property, and responses and log descriptions mask it accordingly (see docs/sensitive-data-catalog.md).
/// </summary>
internal static class SensitiveData
{
    private static readonly ConcurrentDictionary<(Type Owner, string Property), SensitiveAttribute?> Cache = new();

    /// <summary>Masks <paramref name="value"/> with the strategy declared on <c>owner.property</c>; unmarked properties are returned as they are.</summary>
    public static string Mask(Type owner, string property, string? value)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var attribute = Cache.GetOrAdd((owner, property), key => key.Owner.GetProperty(key.Property)?.GetCustomAttribute<SensitiveAttribute>());
        return attribute is null ? value ?? string.Empty : Apply(attribute.Strategy, value);
    }

    /// <summary>Describes an object for logging: every [Sensitive] property is masked, the others use their text form.</summary>
    public static IReadOnlyDictionary<string, string> Describe(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var description = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var raw = property.GetValue(value);
            var text = raw switch
            {
                null => string.Empty,
                IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => TextOf(raw),
            };
            var sensitive = property.GetCustomAttribute<SensitiveAttribute>();
            description[property.Name] = sensitive is null ? text : Apply(sensitive.Strategy, text);
        }

        return description;
    }

    private static string TextOf(object raw)
    {
        // Value objects expose their text in a Value property.
        var inner = raw.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
        return inner?.GetValue(raw)?.ToString() ?? raw.ToString() ?? string.Empty;
    }

    private static string Apply(MaskingStrategy strategy, string? value) => strategy switch
    {
        MaskingStrategy.Email => DataMasker.MaskEmail(value),
        MaskingStrategy.LastFour => DataMasker.MaskLastFour(value),
        _ => DataMasker.Full(value),
    };
}
