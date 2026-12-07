using System.Globalization;

namespace Cntryl.Portia;

readonly record struct ReactionEffectIdentity(string ReactorName, WorkloadIdentity? Workload)
{
    internal Uuid Create(Uuid sourceId, string effectName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectName);

        if (HasMalformedUtf16(effectName))
            throw new ArgumentException("An effect name cannot contain malformed UTF-16 text.", nameof(effectName));

        return Uuid.CreateVersion5(Uuid.UrlNamespace,
            "portia:effect:v2:" + EffectField(Workload?.Name) + EffectField(Workload?.Tenant?.Value)
            + EffectField(ReactorName) + EffectField(sourceId.ToString()) + EffectField(effectName));
    }

    static string EffectField(string? value) => value is null
        ? "-:"
        : value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;

    static bool HasMalformedUtf16(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];

            if (char.IsLowSurrogate(character))
                return true;

            if (char.IsHighSurrogate(character)
                && (++index == value.Length || !char.IsLowSurrogate(value[index])))
            {
                return true;
            }
        }

        return false;
    }
}
