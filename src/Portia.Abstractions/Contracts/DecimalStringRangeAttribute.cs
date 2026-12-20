using System.ComponentModel.DataAnnotations;

namespace Cntryl.Portia;

/// <summary>Validates a decimal string against exact decimal bounds.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public sealed class DecimalStringRangeAttribute : ValidationAttribute
{
    readonly decimal? _lower;
    readonly decimal? _upper;

    /// <summary>Creates a range with at least one exact decimal string bound. Omit a bound to leave that side open.</summary>
    public DecimalStringRangeAttribute(string? minimum = null, string? maximum = null)
        : base("The field {0} is outside its decimal string range.")
    {
        if (minimum is null && maximum is null)
            throw new ArgumentException("Specify at least one decimal bound.");

        _lower = ParseBound(minimum, nameof(minimum));
        _upper = ParseBound(maximum, nameof(maximum));

        if (_upper < _lower)
            throw new ArgumentException("The maximum must be at or above the minimum.", nameof(maximum));

        Minimum = minimum;
        Maximum = maximum;
    }

    /// <summary>Gets the declared lower bound, or null for an open lower side.</summary>
    public string? Minimum { get; }

    /// <summary>Gets the declared upper bound, or null for an open upper side.</summary>
    public string? Maximum { get; }

    /// <summary>Whether the lower bound is excluded.</summary>
    public bool MinimumIsExclusive { get; init; }

    /// <summary>Whether the upper bound is excluded.</summary>
    public bool MaximumIsExclusive { get; init; }

    /// <inheritdoc />
    public override bool IsValid(object? value) => value is null || value is DecimalString number &&
        (_lower is not { } lower || (MinimumIsExclusive ? number.Value > lower : number.Value >= lower)) &&
        (_upper is not { } upper || (MaximumIsExclusive ? number.Value < upper : number.Value <= upper));

    static decimal? ParseBound(string? text, string parameterName)
    {
        if (text is null)
            return null;

        if (!DecimalString.TryParse(text, out var bound))
            throw new ArgumentException("Expected an exact decimal string.", parameterName);

        return bound.Value;
    }
}
