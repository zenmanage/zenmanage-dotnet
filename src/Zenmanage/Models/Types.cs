using System.Text.Json;
using Zenmanage.Rules;

namespace Zenmanage;

/// <summary>
/// Supported flag value types.
/// </summary>
public enum FlagType
{
    Boolean,
    String,
    Number,
    Json,

    /// <summary>
    /// A flag this SDK version can't read: its type is not one above (for example, a type
    /// introduced on the wire after this SDK shipped), or a field is missing or has a shape
    /// the SDK doesn't expect. Evaluation treats such a flag like a missing one, falling back
    /// to the caller's default rather than throwing.
    /// </summary>
    Unknown
}

public sealed record ContextValueData(string Value);

public sealed record AttributeData(string Key, IReadOnlyList<ContextValueData> Values);

public sealed record ContextData(
    string Type,
    string? Name = null,
    string? Identifier = null,
    IReadOnlyList<AttributeData>? Attributes = null);

public sealed record RuleContextTarget(string Identifier, string? Type = null);

public sealed record TypedValue(
    bool? Boolean = null,
    string? String = null,
    double? Number = null,
    JsonElement? Json = null);

public sealed record FlagValueData(string? Version, TypedValue Value)
{
    /// <summary>No value at all: a target that is absent, <c>null</c>, <c>[]</c> or <c>{}</c>.</summary>
    internal static readonly FlagValueData None = new(null, null!);
}

public sealed record FlagTarget(
    string? Version,
    DateTimeOffset? ExpiredAt,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? ScheduledAt,
    FlagValueData Value);

public sealed record RuleCondition(
    string Attribute,
    string Operator,
    object? Value = null);

public sealed record Rule(
    string? Version,
    string? Description,
    RuleCondition? Criteria,
    IReadOnlyList<RuleCondition>? Clauses,
    int? Position,
    FlagValueData Value);

public sealed record RolloutData(
    FlagTarget Target,
    IReadOnlyList<Rule> Rules,
    int Percentage,
    string Salt,
    string Status);

public sealed record FlagData(
    string Version,
    FlagType Type,
    string Key,
    string Name,
    FlagTarget Target,
    IReadOnlyList<Rule>? Rules = null,
    RolloutData? Rollout = null);

public sealed record RulesResponse(string Version, IReadOnlyList<FlagData> Flags)
{
    /// <summary>
    /// Set when the identifiers that context and segment rules list are digests. It travels with the
    /// flags, through the cache too, because its salt is what made those digests. A file without one
    /// lists the identifiers as they are.
    /// </summary>
    public IdentifierHash? IdentifierHash { get; init; }
}