using System.Text.Json;
using Zenmanage.Contexting;
using Zenmanage.Rules;

namespace Zenmanage.Tests;

public sealed class SegmentRuleTests
{
    /// <summary>The flag JSON lists every segment member as a value.</summary>
    private const string Members = """
        [
          {"identifier": "a", "type": "user"},
          {"identifier": "b", "type": "user"},
          {"identifier": "c", "type": null}
        ]
        """;

    private readonly RuleEngine engine = new();

    [Theory]
    [InlineData("equal", "a", true)]
    [InlineData("equal", "b", true)]
    [InlineData("equal", "c", true)]
    [InlineData("equal", "z", false)]
    [InlineData("in", "a", true)]
    [InlineData("in", "b", true)]
    [InlineData("in", "c", true)]
    [InlineData("in", "z", false)]
    [InlineData("notequal", "a", false)]
    [InlineData("notequal", "b", false)]
    [InlineData("notequal", "c", false)]
    [InlineData("notequal", "z", true)]
    [InlineData("notin", "a", false)]
    [InlineData("notin", "b", false)]
    [InlineData("notin", "c", false)]
    [InlineData("notin", "z", true)]
    public void Evaluate_Segment_CountsEveryMember(string comparer, string identifier, bool expected)
    {
        Assert.Equal(expected, Matches(comparer, Members, Context.Single("user", identifier)));
    }

    [Theory]
    [InlineData("equal", false)]
    [InlineData("in", false)]
    [InlineData("notequal", true)]
    [InlineData("notin", true)]
    public void Evaluate_EmptySegment_ContainsNobody(string comparer, bool expected)
    {
        Assert.Equal(expected, Matches(comparer, "[]", Context.Single("user", "a")));
    }

    [Theory]
    [InlineData("equal", false)]
    [InlineData("in", false)]
    [InlineData("notequal", true)]
    [InlineData("notin", true)]
    public void Evaluate_Segment_IgnoresMemberOfAnotherContextType(string comparer, bool expected)
    {
        const string members = """[{"identifier": "a", "type": "user"}]""";

        Assert.Equal(expected, Matches(comparer, members, Context.Single("organization", "a")));
    }

    [Theory]
    [InlineData("""[["a", "b"], 7]""")]
    [InlineData("""[[], "a"]""")]
    [InlineData("""[{"identifier": "a"}, {}]""")]
    [InlineData("""["a", null]""")]
    public void Evaluate_Segment_WithAnyUnreadableMember_NeverMatches(string members)
    {
        foreach (var comparer in new[] { "equal", "in", "notequal", "notin", "contains", "notcontains", "startswith" })
        {
            Assert.False(Matches(comparer, members, Context.Single("user", "a")), comparer);
            Assert.False(Matches(comparer, members, Context.Single("user", "z")), comparer);
        }
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("in")]
    [InlineData("notequal")]
    [InlineData("notin")]
    public void Evaluate_Segment_NeverMatchesContextWithoutIdentifier(string comparer)
    {
        Assert.False(Matches(comparer, Members, new Context("user")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("[7]")]
    [InlineData("[null]")]
    [InlineData("""[{"identifier": "z", "type": "user"}, 7]""")]
    public void Evaluate_Segment_WithoutAReadableMemberList_NeverMatches(string? values)
    {
        foreach (var comparer in new[] { "equal", "in", "notequal", "notin" })
        {
            using var document = values is null ? null : JsonDocument.Parse(values);
            var condition = new RuleCondition("segment", comparer, document?.RootElement.Clone());

            Assert.False(Matches(condition, Context.Single("user", "a")), comparer);
        }
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("in")]
    [InlineData("notequal")]
    [InlineData("notin")]
    public void Evaluate_ContextRule_WithEmptyValueList_NeverMatches(string comparer)
    {
        using var document = JsonDocument.Parse("[]");
        var condition = new RuleCondition("context", comparer, document.RootElement.Clone());

        Assert.False(Matches(condition, Context.Single("user", "a")));
    }

    [Theory]
    [InlineData("equal", "a", true)]
    [InlineData("equal", "z", false)]
    [InlineData("in", "a", true)]
    [InlineData("in", "z", false)]
    [InlineData("notequal", "a", false)]
    [InlineData("notequal", "z", true)]
    [InlineData("notin", "a", false)]
    [InlineData("notin", "z", true)]
    public void Evaluate_ContextRule_IsUnchanged(string comparer, string identifier, bool expected)
    {
        using var document = JsonDocument.Parse("""[{"identifier": "a", "type": "user"}]""");
        var condition = new RuleCondition("context", comparer, document.RootElement.Clone());

        Assert.Equal(expected, Matches(condition, Context.Single("user", identifier)));
    }

    private bool Matches(string comparer, string values, Context context)
    {
        using var document = JsonDocument.Parse(values);

        return Matches(new RuleCondition("segment", comparer, document.RootElement.Clone()), context);
    }

    private bool Matches(RuleCondition condition, Context context)
    {
        var rule = new Rule(
            null,
            null,
            condition,
            null,
            null,
            new FlagValueData(null, new TypedValue(Boolean: true)));

        return engine.Evaluate(new[] { rule }, context) is not null;
    }
}
