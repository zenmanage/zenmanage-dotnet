using System.Text.Json;
using System.Text.Json.Nodes;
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
            if (element.Deserialize(options.TypeInfo<FlagFields>()) is { Key: not null, Type: { } type } flag
                && type != FlagType.Unknown
                && ReadRules(flag.Rules, options) is var rules
                && AreUsable(rules ?? [])
                && ReadRollout(flag.Rollout, options) is var (rollout, rolloutIsUsable)
                && rolloutIsUsable)
            {
                return new FlagData(
                    flag.Version!,
                    type,
                    flag.Key,
                    flag.Name!,
                    ReadTarget(flag.Target, options),
                    rules,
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
            new FlagFields(
                value.Version,
                value.Type,
                value.Key,
                value.Name,
                JsonSerializer.SerializeToElement(value.Target, options.TypeInfo<FlagTarget>()),
                value.Rules is null ? null : JsonSerializer.SerializeToElement(value.Rules, options.TypeInfo<IReadOnlyList<Rule>>()),
                value.Rollout is null ? null : JsonSerializer.SerializeToElement(value.Rollout, options.TypeInfo<RolloutData>())),
            options.TypeInfo<FlagFields>());

    /// <summary>
    /// A target that is absent, <c>null</c>, <c>[]</c> or <c>{}</c>, or whose shape this SDK can't read, is a target
    /// with no value: evaluation treats the flag as missing only for a context that is served it.
    /// </summary>
    private static FlagTarget ReadTarget(JsonElement? element, JsonSerializerOptions options)
    {
        if (IsEmpty(element))
        {
            return NoTarget;
        }

        try
        {
            return element!.Value.Deserialize(options.TypeInfo<FlagTarget>()) ?? NoTarget;
        }
        catch (JsonException)
        {
            return NoTarget;
        }
    }

    /// <summary>
    /// Reads the rules one at a time. A rule whose conditions are readable but whose value is not keeps the
    /// rule and has no value, so it counts only for a context that matches it. A rule whose conditions can't be
    /// read throws, because there is no telling which contexts it would match.
    /// </summary>
    private static IReadOnlyList<Rule>? ReadRules(JsonElement? element, JsonSerializerOptions options)
    {
        if (element is not { ValueKind: not JsonValueKind.Null } rules)
        {
            return null;
        }

        if (rules.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The rules are not a list.");
        }

        return rules.EnumerateArray().Select(rule => ReadRule(rule, options)!).ToArray();
    }

    private static Rule? ReadRule(JsonElement element, JsonSerializerOptions options)
    {
        try
        {
            return element.Deserialize(options.TypeInfo<Rule>());
        }
        catch (JsonException) when (element.ValueKind == JsonValueKind.Object)
        {
            var withoutValue = JsonNode.Parse(element.GetRawText())!.AsObject();
            if (!withoutValue.Remove("value"))
            {
                throw;
            }

            return withoutValue.Deserialize(options.TypeInfo<Rule>()) is { } rule ? rule with { Value = FlagValueData.None } : throw new JsonException("The rule is empty.");
        }
    }

    private static (RolloutData? Rollout, bool IsUsable) ReadRollout(JsonElement? element, JsonSerializerOptions options)
    {
        if (element is not { ValueKind: not JsonValueKind.Null } rollout)
        {
            return (null, true);
        }

        var fields = rollout.Deserialize(options.TypeInfo<RolloutFields>());
        var rules = ReadRules(fields?.Rules, options);

        return fields is not null && rules is not null && AreUsable(rules)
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
}

/// <summary>
/// The fields of <see cref="FlagData"/>, any of which the file may lack. A separate type so that
/// reading it doesn't come back to <see cref="FlagDataConverter"/>.
/// </summary>
internal sealed record FlagFields(
    string? Version,
    FlagType? Type,
    string? Key,
    string? Name,
    JsonElement? Target,
    JsonElement? Rules,
    JsonElement? Rollout);

/// <summary>The fields of a rollout, whose target is read apart, since it may have a shape this SDK can't read.</summary>
internal sealed record RolloutFields(
    JsonElement? Target,
    JsonElement? Rules,
    int Percentage,
    string? Salt,
    string? Status);
