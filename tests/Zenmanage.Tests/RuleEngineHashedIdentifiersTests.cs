using System.Text.Json;
using Zenmanage.Contexting;
using Zenmanage.Rules;

namespace Zenmanage.Tests;

/// <summary>
/// The rules of a file whose context and segment rules list digests: the context's identifier is hashed
/// the same way before it is compared, and everything after that is as it was.
/// </summary>
public sealed class RuleEngineHashedIdentifiersTests
{
    private static readonly IdentifierHash Marker = new("sha256", IdentifierHashTests.Salt);

    private readonly RuleEngine engine = new();

    [Theory]
    [InlineData("equal", "alice@example.com", true)]
    [InlineData("equal", "bob@example.com", false)]
    [InlineData("in", "alice@example.com", true)]
    [InlineData("in", "bob@example.com", false)]
    [InlineData("notequal", "alice@example.com", false)]
    [InlineData("notequal", "bob@example.com", true)]
    [InlineData("notin", "alice@example.com", false)]
    [InlineData("notin", "bob@example.com", true)]
    public void Evaluate_ContextRule_ComparesDigests(string comparer, string identifier, bool expected)
    {
        var rule = ContextRule(comparer, Entry("alice@example.com", "user"));

        Assert.Equal(expected, Matches(rule, Context.Single("user", identifier), Marker));
    }

    [Theory]
    [InlineData("equal", false)]
    [InlineData("in", false)]
    [InlineData("notequal", true)]
    [InlineData("notin", true)]
    public void Evaluate_ContextRule_DoesNotMatchTheRawIdentifierListed(string comparer, bool expected)
    {
        // A hashed file never lists raw identifiers, so a raw one is just a value nobody has.
        using var document = JsonDocument.Parse("""[{"identifier":"alice@example.com","type":"user"}]""");
        var rule = new RuleCondition("context", comparer, document.RootElement.Clone());

        Assert.Equal(expected, Matches(rule, Context.Single("user", "alice@example.com"), Marker));
    }

    [Theory]
    [InlineData("equal", "Alice@example.com", false)]
    [InlineData("notequal", "Alice@example.com", true)]
    [InlineData("equal", " alice@example.com", false)]
    [InlineData("notequal", "alice@example.com ", true)]
    public void Evaluate_ContextRule_HashesTheIdentifierAsGiven(string comparer, string identifier, bool expected)
    {
        var rule = ContextRule(comparer, Entry("alice@example.com", "user"));

        Assert.Equal(expected, Matches(rule, Context.Single("user", identifier), Marker));
    }

    [Fact]
    public void Evaluate_ContextRule_UsesTheSaltOfTheMarker()
    {
        var rule = ContextRule("equal", Entry("alice@example.com", "user"));

        Assert.True(Matches(rule, Context.Single("user", "alice@example.com"), Marker));
        Assert.False(Matches(rule, Context.Single("user", "alice@example.com"), new IdentifierHash("sha256", "another-salt")));
    }

    [Theory]
    [InlineData("equal", true)]
    [InlineData("notequal", false)]
    public void Evaluate_ContextRule_KeepsTheTypeFilter(string comparer, bool matchesUser)
    {
        var rule = ContextRule(comparer, Entry("alice@example.com", "user"));

        Assert.Equal(matchesUser, Matches(rule, Context.Single("user", "alice@example.com"), Marker));
        // The type is not hashed: the same identifier in another context type is not the listed target.
        Assert.Equal(!matchesUser, Matches(rule, Context.Single("organization", "alice@example.com"), Marker));
    }

    [Fact]
    public void Evaluate_ContextRule_AnEntryWithNoTypeAppliesToEveryType()
    {
        var rule = ContextRule("equal", Entry("alice@example.com", null));

        Assert.True(Matches(rule, Context.Single("user", "alice@example.com"), Marker));
        Assert.True(Matches(rule, Context.Single("organization", "alice@example.com"), Marker));
    }

    [Theory]
    [InlineData("equal", "alice@example.com", true)]
    [InlineData("in", "carol@example.com", true)]
    [InlineData("in", "a-lookup-value", true)]
    [InlineData("equal", "bob@example.com", false)]
    [InlineData("notequal", "alice@example.com", false)]
    [InlineData("notin", "a-lookup-value", false)]
    [InlineData("notin", "bob@example.com", true)]
    [InlineData("notequal", "bob@example.com", true)]
    public void Evaluate_SegmentRule_CountsEveryDigestedMember(string comparer, string identifier, bool expected)
    {
        var rule = SegmentRule(
            comparer,
            Entry("alice@example.com", "user"),
            Entry("carol@example.com", "user"),
            Entry("a-lookup-value", null));

        Assert.Equal(expected, Matches(rule, Context.Single("user", identifier), Marker));
    }

    [Theory]
    [InlineData("equal", false)]
    [InlineData("in", false)]
    [InlineData("notequal", true)]
    [InlineData("notin", true)]
    public void Evaluate_EmptySegment_ContainsNobody(string comparer, bool expected)
    {
        Assert.Equal(expected, Matches(SegmentRule(comparer), Context.Single("user", "alice@example.com"), Marker));
    }

    [Theory]
    [InlineData("context")]
    [InlineData("segment")]
    public void Evaluate_ContextWithNoIdentifier_NeverMatches_WhateverTheComparer(string selector)
    {
        // The digest of an empty identifier is a real value that a file could list. A context without an
        // identifier must still match nothing: that is decided before anything is hashed.
        var contexts = new[] { new Context("user"), new Context("user", identifier: ""), new Context("anonymous") };

        foreach (var comparer in new[] { "equal", "in", "notequal", "notin" })
        {
            var rule = new RuleCondition(selector, comparer, Members(Entry("", null), Entry("alice@example.com", "user")));

            foreach (var context in contexts)
            {
                Assert.False(Matches(rule, context, Marker), $"{selector} {comparer}");
            }
        }
    }

    [Theory]
    [InlineData("sha512", IdentifierHashTests.Salt)]
    [InlineData("md5", IdentifierHashTests.Salt)]
    [InlineData(null, IdentifierHashTests.Salt)]
    [InlineData("sha256", "")]
    [InlineData("sha256", null)]
    [InlineData(null, null)]
    public void Evaluate_AMarkerTheSdkCantUse_MakesEveryContextAndSegmentRuleNotMatch(string? algorithm, string? salt)
    {
        var marker = new IdentifierHash(algorithm, salt);
        var listed = Entry(Marker.Digest("alice@example.com"), "user");

        foreach (var comparer in new[] { "equal", "in", "notequal", "notin" })
        {
            foreach (var identifier in new[] { "alice@example.com", "bob@example.com" })
            {
                var context = Context.Single("user", identifier);

                Assert.False(Matches(ContextRule(comparer, listed), context, marker), $"context {comparer}");
                Assert.False(Matches(SegmentRule(comparer, listed), context, marker), $"segment {comparer}");
            }
        }
    }

    [Fact]
    public void Evaluate_AMarkerTheSdkCantUse_StillEvaluatesAttributeRules()
    {
        var marker = new IdentifierHash("sha512", IdentifierHashTests.Salt);
        var rules = new[]
        {
            Rule(ContextRule("equal", Entry("alice@example.com", "user")), "by-identifier"),
            Rule(new RuleCondition("country", "equal", new[] { "US" }), "by-country"),
        };
        var context = Context.Single("user", "alice@example.com");
        context.AddAttribute(new Contexting.Attribute("country", ["US"]));

        Assert.Equal("by-country", engine.Evaluate(rules, context, marker)!.Value.Value.String);
    }

    [Theory]
    [InlineData("contains")]
    [InlineData("notcontains")]
    [InlineData("startswith")]
    [InlineData("notstartswith")]
    [InlineData("endswith")]
    [InlineData("notendswith")]
    [InlineData("regex")]
    [InlineData("notregex")]
    [InlineData("gt")]
    [InlineData("lte")]
    [InlineData("not_sounds_like")]
    public void Evaluate_AComparerThatDoesNotCompareWholeIdentifiers_NeverMatchesDigests(string comparer)
    {
        // A digest is hex, so "starts with" or "matches" a pattern would say nothing about the identifier.
        var digest = Marker.Digest("alice@example.com");
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new[] { new { identifier = digest[..8], type = "user" } }));
        var rule = new RuleCondition("context", comparer, document.RootElement.Clone());

        Assert.False(Matches(rule, Context.Single("user", "alice@example.com"), Marker));
        Assert.False(Matches(rule, Context.Single("user", "bob@example.com"), Marker));
    }

    [Fact]
    public void Evaluate_WithoutAMarker_ComparesRawIdentifiersAsBefore()
    {
        using var document = JsonDocument.Parse("""[{"identifier":"alice@example.com","type":"user"}]""");
        var rule = new RuleCondition("context", "equal", document.RootElement.Clone());

        Assert.True(Matches(rule, Context.Single("user", "alice@example.com"), null));
        Assert.False(Matches(rule, Context.Single("user", "bob@example.com"), null));
        Assert.NotNull(engine.Evaluate(new[] { Rule(rule, "x") }, Context.Single("user", "alice@example.com")));
    }

    [Fact]
    public void Evaluate_ARuleWithSeveralClauses_NeedsEveryOneToMatch()
    {
        var rule = new Rule(
            null,
            null,
            null,
            new[]
            {
                ContextRule("equal", Entry("alice@example.com", "user")),
                new RuleCondition("country", "equal", new[] { "US" }),
            },
            null,
            new FlagValueData(null, new TypedValue(String: "both")));
        var us = Context.Single("user", "alice@example.com");
        us.AddAttribute(new Contexting.Attribute("country", ["US"]));
        var ca = Context.Single("user", "alice@example.com");
        ca.AddAttribute(new Contexting.Attribute("country", ["CA"]));

        Assert.NotNull(engine.Evaluate(new[] { rule }, us, Marker));
        Assert.Null(engine.Evaluate(new[] { rule }, ca, Marker));
    }

    private bool Matches(RuleCondition condition, Context context, IdentifierHash? marker)
        => engine.Evaluate(new[] { Rule(condition, "match") }, context, marker) is not null;

    private static Rule Rule(RuleCondition condition, string result)
        => new(null, null, condition, null, null, new FlagValueData(null, new TypedValue(String: result)));

    private static RuleCondition ContextRule(string comparer, params JsonElement[] entries)
        => new("context", comparer, Members(entries));

    private static RuleCondition SegmentRule(string comparer, params JsonElement[] entries)
        => new("segment", comparer, Members(entries));

    private static JsonElement Members(params JsonElement[] entries)
        => JsonSerializer.SerializeToElement(entries);

    /// <summary>One entry of a hashed file: the digest of the identifier, and the type as it was.</summary>
    private static JsonElement Entry(string identifier, string? type)
    {
        var digest = identifier.Length == 64 && identifier.All(Uri.IsHexDigit) ? identifier : Marker.Digest(identifier);
        return JsonSerializer.SerializeToElement(new { identifier = digest, type });
    }
}
