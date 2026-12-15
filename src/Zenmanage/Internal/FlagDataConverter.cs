using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zenmanage.Internal;

/// <summary>
/// Reads one flag of the rules file at a time, so that a flag this SDK can't read spoils only
/// itself and not the whole file. Such a flag comes back with <see cref="FlagType.Unknown"/>,
/// which evaluation treats like a missing flag. That covers a flag with no key, type or value,
/// and one with a field in a shape this SDK doesn't expect, such as <c>"target": []</c>.
/// </summary>
internal sealed class FlagDataConverter : JsonConverter<FlagData>
{
    // A null entry in the flags list is one more flag that can't be read.
    public override bool HandleNull => true;

    public override FlagData Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var element = JsonElement.ParseValue(ref reader);

        try
        {
            if (element.Deserialize<Fields>(options) is { Key: not null, Type: { } type, Target.Value.Value: not null } flag
                && AreComplete(flag.Rules ?? [])
                && (flag.Rollout is null || flag.Rollout is { Target.Value.Value: not null, Rules: { } rules } && AreComplete(rules)))
            {
                return new FlagData(flag.Version!, type, flag.Key, flag.Name!, flag.Target, flag.Rules, flag.Rollout);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
        {
            // Fall through to the unreadable flag below.
        }

        return new FlagData(
            Text(element, "version"),
            FlagType.Unknown,
            Text(element, "key"),
            Text(element, "name"),
            new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue())));
    }

    public override void Write(Utf8JsonWriter writer, FlagData value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(
            writer,
            new Fields(value.Version, value.Type, value.Key, value.Name, value.Target, value.Rules, value.Rollout),
            options);

    private static bool AreComplete(IReadOnlyList<Rule> rules)
        => rules.All(rule => rule is { Value.Value: not null });

    private static string Text(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : string.Empty;

    /// <summary>
    /// The fields of <see cref="FlagData"/>, any of which the file may lack. A separate type so that
    /// reading it doesn't come back to this converter.
    /// </summary>
    private sealed record Fields(
        string? Version,
        FlagType? Type,
        string? Key,
        string? Name,
        FlagTarget? Target,
        IReadOnlyList<Rule>? Rules,
        RolloutData? Rollout);
}
