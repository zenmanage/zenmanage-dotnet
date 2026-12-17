using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zenmanage.Internal;

/// <summary>
/// Reads one flag of the rules file at a time, so that a flag this SDK can't read spoils only
/// itself and not the whole file. Such a flag comes back with <see cref="FlagType.Unknown"/>,
/// which evaluation treats like a missing flag. That covers a flag with no key or type, and one with a
/// field in a shape this SDK doesn't expect.
/// <para>
/// A value this SDK can't read does not make the flag unreadable. A base target, rule or rollout
/// whose value is missing or not of the flag's type keeps that value as it is, and evaluation treats the
/// flag as missing only for a context that is served that value (see <see cref="FlagValues.IsReadable"/>).
/// A base or rollout target that is absent, <c>null</c>, <c>[]</c> or <c>{}</c> (a flag whose only published
/// value is rolling out) has no value in the same way.
/// </para>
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
            if (element.Deserialize<Fields>(options) is { Key: not null, Type: { } type } flag
                && type != FlagType.Unknown
                && AreUsable(flag.Rules ?? [])
                && ReadRollout(flag.Rollout, options) is var (rollout, rolloutIsUsable)
                && rolloutIsUsable)
            {
                return new FlagData(
                    flag.Version!,
                    type,
                    flag.Key,
                    flag.Name!,
                    ReadTarget(flag.Target, options),
                    flag.Rules,
                    rollout);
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
            new Fields(
                value.Version,
                value.Type,
                value.Key,
                value.Name,
                JsonSerializer.SerializeToElement(value.Target, options),
                value.Rules,
                value.Rollout is null ? null : JsonSerializer.SerializeToElement(value.Rollout, options)),
            options);

    /// <summary>
    /// A target with a shape this SDK can't read throws, which makes the flag unreadable. One that is absent,
    /// <c>null</c>, <c>[]</c> or <c>{}</c> is a target with no value.
    /// </summary>
    private static FlagTarget ReadTarget(JsonElement? element, JsonSerializerOptions options)
        => IsEmpty(element)
            ? NoTarget
            : element!.Value.Deserialize<FlagTarget>(options) ?? NoTarget;

    private static (RolloutData? Rollout, bool IsUsable) ReadRollout(JsonElement? element, JsonSerializerOptions options)
    {
        if (element is not { ValueKind: not JsonValueKind.Null } rollout)
        {
            return (null, true);
        }

        var fields = rollout.Deserialize<RolloutFields>(options);

        return fields is { Rules: { } rules } && AreUsable(rules)
            ? (new RolloutData(ReadTarget(fields.Target, options), rules, fields.Percentage, fields.Salt!, fields.Status!), true)
            : (null, false);
    }

    private static bool IsEmpty(JsonElement? element)
        => element is not { } value
            || value.ValueKind == JsonValueKind.Null
            || (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0)
            || (value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any());

    private static readonly FlagTarget NoTarget = new(null, null, null, null, FlagValueData.None);

    private static bool AreUsable(IReadOnlyList<Rule> rules)
        => rules.All(rule => rule is not null && rule.Clauses?.All(clause => clause is not null) != false);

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
        JsonElement? Target,
        IReadOnlyList<Rule>? Rules,
        JsonElement? Rollout);

    /// <summary>The fields of a rollout, whose target is read apart (see <see cref="ReadTarget"/>).</summary>
    private sealed record RolloutFields(
        JsonElement? Target,
        IReadOnlyList<Rule>? Rules,
        int Percentage,
        string? Salt,
        string? Status);
}
