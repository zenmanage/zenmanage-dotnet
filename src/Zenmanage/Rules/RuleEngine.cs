using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Zenmanage.Contexting;

namespace Zenmanage.Rules;

/// <summary>
/// Evaluates rules against a context. Rules are processed in order and the first match wins.
/// </summary>
public sealed class RuleEngine
{
    /// <summary>The comparisons that can be negated: the ones <see cref="MatchesSingle"/> makes, and "in".</summary>
    private static readonly HashSet<string> Comparisons = new(StringComparer.Ordinal)
    {
        "equal", "in", "contains", "startswith", "endswith", "gt", "gte", "lt", "lte", "regex"
    };

    public Rule? Evaluate(IReadOnlyList<Rule> rules, Context context)
        => Evaluate(rules, context, null);

    /// <summary>
    /// Evaluates the rules of a file whose context and segment rules list digests, when it has an
    /// <c>identifier_hash</c> marker: the context's identifier is hashed the same way before it is
    /// compared with them. Without a marker, <paramref name="identifierHash"/> is <c>null</c> and
    /// identifiers are compared as they are. A marker this release can't use makes every context and
    /// segment rule not match, whatever its comparer; attribute rules still work.
    /// </summary>
    public Rule? Evaluate(IReadOnlyList<Rule> rules, Context context, IdentifierHash? identifierHash)
    {
        foreach (var rule in rules)
        {
            if (EvaluateRule(rule, context, identifierHash))
            {
                return rule;
            }
        }

        return null;
    }

    private bool EvaluateRule(Rule rule, Context context, IdentifierHash? identifierHash)
    {
        if (rule.Clauses is { Count: > 0 })
        {
            return rule.Clauses.All(clause => EvaluateClause(clause, context, identifierHash));
        }

        if (rule.Criteria is not null)
        {
            return EvaluateClause(rule.Criteria, context, identifierHash);
        }

        return true;
    }

    private bool EvaluateClause(RuleCondition clause, Context context, IdentifierHash? identifierHash)
    {
        if (clause.Attribute is "context" or "segment")
        {
            return EvaluateContextClause(clause, context, identifierHash);
        }

        var attribute = context.GetAttribute(clause.Attribute);
        if (attribute is null)
        {
            return clause.Operator is "isnull" or "notequal" or "notin" or "notcontains" or "notstartswith" or "notendswith" or "notregex";
        }

        var values = attribute.GetValues();

        if (clause.Operator is "isnull")
        {
            return values.All(string.IsNullOrEmpty);
        }

        if (clause.Operator is "notnull")
        {
            return values.Any(v => !string.IsNullOrEmpty(v));
        }

        var clauseValues = ToAttributeClauseValues(clause.Value);
        return EvaluateAttributeOperator(clause.Operator, values, clauseValues);
    }

    /// <summary>
    /// Evaluates a non-null/not-null attribute operator against every (attribute value, clause
    /// value) combination. "in" is the same comparison as "equal". A positive operator is true if
    /// ANY pair satisfies it; its negation ("notin", "notequal", ...) is true only if NO pair does.
    /// </summary>
    private static bool EvaluateAttributeOperator(string @operator, IReadOnlyList<string> attributeValues, IReadOnlyList<string> clauseValues)
    {
        var (baseOperator, negate) = SplitNegation(@operator);

        if (clauseValues.Count == 0)
        {
            // There is nothing to compare, so only "notin" matches, and only for an attribute with a value.
            return negate && baseOperator is "in" && attributeValues.Count > 0;
        }

        return EvaluatePositiveOrNegated(baseOperator, negate, attributeValues, clauseValues);
    }

    private bool EvaluateContextClause(RuleCondition clause, Context context, IdentifierHash? identifierHash)
    {
        // Whether there is an identifier is decided on the raw value, before it is hashed.
        if (string.IsNullOrEmpty(context.Identifier))
        {
            return false;
        }

        var identifier = context.Identifier;
        if (identifierHash is not null)
        {
            // The file lists digests. If this release can't make them, or the comparer is one that
            // doesn't compare identifiers whole, there is nothing to compare: guessing at raw
            // comparison would serve the wrong values, so nothing matches (notequal and notin included).
            if (!identifierHash.IsUsable || !IsMembershipOperator(clause.Operator))
            {
                return false;
            }

            identifier = identifierHash.Digest(identifier);
        }

        var targets = ToContextTargets(clause.Value);
        var matchingTargets = targets
            .Where(target => target.Type is null || target.Type == context.Type)
            .Select(target => target.Identifier)
            .ToArray();

        // A segment's values are its member list, and a missing or unreadable one matches
        // nothing, whatever the operator.
        if (clause.Attribute is "segment" && !IsMemberList(clause.Value))
        {
            return false;
        }

        if (clause.Operator is "equal" or "in" or "notequal" or "notin")
        {
            // An empty member list is an empty segment, which leaves everyone outside it. A
            // context rule with no targets matches nothing.
            var hasTargets = clause.Attribute is "segment" || targets.Count > 0;
            var matchesListed = clause.Operator is "equal" or "in";

            // The negated operator is the exact opposite, including when no target applies to
            // the context's type.
            return hasTargets
                && matchingTargets.Contains(identifier, StringComparer.Ordinal) == matchesListed;
        }

        // Every other operator needs a target that applies to the context.
        if (matchingTargets.Length == 0)
        {
            return false;
        }

        var (baseOperator, negate) = SplitNegation(clause.Operator);
        return EvaluatePositiveOrNegated(baseOperator, negate, new[] { identifier }, matchingTargets);
    }

    private static bool IsMembershipOperator(string @operator) => @operator is "equal" or "in" or "notequal" or "notin";

    /// <summary>Whether every entry of a segment rule's value can be read as a member.</summary>
    private static bool IsMemberList(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().All(IsMember),
        JsonElement json => IsMember(json),
        RuleContextTarget or string or IEnumerable<RuleContextTarget> or IEnumerable<string> => true,
        _ => false
    };

    // A nested array isn't a member, whatever it holds.
    private static bool IsMember(JsonElement json)
        => json.ValueKind != JsonValueKind.Array && ParseContextTargets(json).Count == 1;

    private static bool EvaluatePositiveOrNegated(string baseOperator, bool negate, IReadOnlyList<string> actualValues, IReadOnlyList<string> expectedValues)
    {
        // Against a single value, "in" is the same comparison as "equal".
        var comparison = baseOperator is "in" ? "equal" : baseOperator;
        var anyPositiveMatch = actualValues.Any(actual => expectedValues.Any(expected => MatchesSingle(comparison, actual, expected)));

        return negate ? !anyPositiveMatch : anyPositiveMatch;
    }

    private static IReadOnlyList<RuleContextTarget> ToContextTargets(object? value)
    {
        if (value is null)
        {
            return Array.Empty<RuleContextTarget>();
        }

        if (value is RuleContextTarget target)
        {
            return new[] { target };
        }

        if (value is IEnumerable<RuleContextTarget> targets)
        {
            return targets.ToArray();
        }

        if (value is string identifier)
        {
            return new[] { new RuleContextTarget(identifier) };
        }

        if (value is IEnumerable<string> strings)
        {
            return strings.Select(entry => new RuleContextTarget(entry)).ToArray();
        }

        if (value is JsonElement json)
        {
            return ParseContextTargets(json);
        }

        return Array.Empty<RuleContextTarget>();
    }

    private static IReadOnlyList<string> ToAttributeClauseValues(object? value)
    {
        if (value is null)
        {
            return Array.Empty<string>();
        }

        if (value is string entry)
        {
            return new[] { entry };
        }

        if (value is IEnumerable<string> strings)
        {
            return strings.ToArray();
        }

        if (value is JsonElement json)
        {
            return ParseStrings(json);
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<RuleContextTarget> ParseContextTargets(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.String)
        {
            return new[] { new RuleContextTarget(json.GetString()!) };
        }

        if (json.ValueKind == JsonValueKind.Object)
        {
            if (!json.TryGetProperty("identifier", out var identifier) || identifier.ValueKind != JsonValueKind.String)
            {
                return Array.Empty<RuleContextTarget>();
            }

            string? type = null;
            if (json.TryGetProperty("type", out var typeProperty) && typeProperty.ValueKind != JsonValueKind.Null)
            {
                if (typeProperty.ValueKind != JsonValueKind.String)
                {
                    return Array.Empty<RuleContextTarget>();
                }

                type = typeProperty.GetString();
            }

            return new[] { new RuleContextTarget(identifier.GetString()!, type) };
        }

        if (json.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<RuleContextTarget>();
        }

        var targets = new List<RuleContextTarget>();
        foreach (var item in json.EnumerateArray())
        {
            targets.AddRange(ParseContextTargets(item));
        }

        return targets;
    }

    private static IReadOnlyList<string> ParseStrings(JsonElement json)
    {
        return json.ValueKind switch
        {
            JsonValueKind.String => new[] { json.GetString() ?? string.Empty },
            JsonValueKind.Number => new[] { json.ToString() },
            JsonValueKind.True => new[] { "true" },
            JsonValueKind.False => new[] { "false" },
            JsonValueKind.Array => json.EnumerateArray().SelectMany(ParseStrings).ToArray(),
            _ => Array.Empty<string>()
        };
    }

    /// <summary>
    /// Splits an operator token into its positive base form and whether it was negated
    /// (prefixed with "not"), e.g. "notcontains" → ("contains", true). Only a comparison this SDK
    /// knows can be negated. Anything else is left whole and matches nothing: negating an unknown
    /// comparison would match everyone.
    /// </summary>
    private static (string BaseOperator, bool Negate) SplitNegation(string @operator)
    {
        if (@operator.StartsWith("not", StringComparison.Ordinal))
        {
            var baseOperator = @operator["not".Length..];
            if (Comparisons.Contains(baseOperator))
            {
                return (baseOperator, true);
            }
        }

        return (@operator, false);
    }

    /// <summary>Evaluates one positive (non-negated) operator against a single value pair.</summary>
    private static bool MatchesSingle(string baseOperator, string actual, string expected) => baseOperator switch
    {
        "equal" => actual == expected,
        "contains" => actual.Contains(expected, StringComparison.Ordinal),
        "startswith" => actual.StartsWith(expected, StringComparison.Ordinal),
        "endswith" => actual.EndsWith(expected, StringComparison.Ordinal),
        "gt" => CompareNumeric(actual, expected, (left, right) => left > right),
        "gte" => CompareNumeric(actual, expected, (left, right) => left >= right),
        "lt" => CompareNumeric(actual, expected, (left, right) => left < right),
        "lte" => CompareNumeric(actual, expected, (left, right) => left <= right),
        "regex" => MatchesRegex(actual, expected),
        _ => false
    };

    private static bool CompareNumeric(string actual, string expected, Func<double, double, bool> comparison)
        => double.TryParse(actual, NumberStyles.Any, CultureInfo.InvariantCulture, out var left)
            && double.TryParse(expected, NumberStyles.Any, CultureInfo.InvariantCulture, out var right)
            && comparison(left, right);

    /// <summary>
    /// Matches a value against a regex pattern, accepting either a raw .NET pattern or a
    /// PCRE-style delimited pattern (e.g. "/^foo$/i") as produced by the reference PHP SDK's
    /// preg_match-based implementation. Invalid patterns fail closed (return false), matching PHP.
    /// </summary>
    private static bool MatchesRegex(string actual, string pattern)
    {
        try
        {
            var (body, options) = ParsePattern(pattern);
            return Regex.IsMatch(actual, body, options);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static (string Pattern, RegexOptions Options) ParsePattern(string pattern)
    {
        if (pattern.Length < 2 || char.IsLetterOrDigit(pattern[0]) || pattern[0] == '\\')
        {
            return (pattern, RegexOptions.None);
        }

        var delimiter = pattern[0];
        var closingIndex = pattern.LastIndexOf(delimiter);
        if (closingIndex <= 0)
        {
            return (pattern, RegexOptions.None);
        }

        var body = pattern[1..closingIndex];
        var options = RegexOptions.None;
        foreach (var flag in pattern[(closingIndex + 1)..])
        {
            options |= flag switch
            {
                'i' => RegexOptions.IgnoreCase,
                'm' => RegexOptions.Multiline,
                's' => RegexOptions.Singleline,
                'x' => RegexOptions.IgnorePatternWhitespace,
                _ => RegexOptions.None
            };
        }

        return (body, options);
    }
}