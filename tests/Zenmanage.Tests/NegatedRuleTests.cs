using System.Text.Json;
using Zenmanage.Contexting;
using Zenmanage.Rules;

namespace Zenmanage.Tests;

/// <summary>
/// A negated rule is the exact opposite of its positive form, whenever there is something to
/// compare.
/// </summary>
public sealed class NegatedRuleTests
{
    private const string Alice = """[{"identifier": "alice", "type": "user"}]""";

    private readonly RuleEngine engine = new();

    [Theory]
    [InlineData("in", """["staff"]""", true)]
    [InlineData("notin", """["staff"]""", false)]
    [InlineData("notin", """["ops"]""", true)]
    [InlineData("notin", """["ops", "beta"]""", false)]
    [InlineData("equal", """["staff"]""", true)]
    [InlineData("equal", """["beta"]""", true)]
    [InlineData("notequal", """["beta"]""", false)]
    [InlineData("notequal", """["ops"]""", true)]
    [InlineData("notcontains", """["bet"]""", false)]
    public void AttributeRule_NegatedComparerMatchesOnlyWhenNoAttributeValueDoes(string comparer, string values, bool expected)
    {
        var context = WithGroups("staff", "beta");

        Assert.Equal(expected, Matches("groups", comparer, values, context));
    }

    [Theory]
    [InlineData("equal", false)]
    [InlineData("in", false)]
    [InlineData("contains", false)]
    [InlineData("startswith", false)]
    [InlineData("endswith", false)]
    [InlineData("regex", false)]
    [InlineData("notequal", true)]
    [InlineData("notin", true)]
    [InlineData("notcontains", true)]
    [InlineData("notstartswith", true)]
    [InlineData("notendswith", true)]
    [InlineData("notregex", true)]
    [InlineData("isnull", true)]
    [InlineData("notnull", false)]
    public void AttributeRule_WithAMissingOrEmptyAttribute_MatchesOnlyNegatedComparers(string comparer, bool expected)
    {
        Assert.Equal(expected, Matches("groups", comparer, """["staff"]""", new Context("user")));
        Assert.Equal(expected, Matches("groups", comparer, """["staff"]""", WithGroups()));
    }

    /// <summary>With no rule values there is nothing to compare.</summary>
    [Theory]
    [InlineData("equal", false, false, false)]
    [InlineData("in", false, false, false)]
    [InlineData("contains", false, false, false)]
    [InlineData("notequal", false, true, false)]
    [InlineData("notin", true, true, false)]
    [InlineData("notcontains", false, true, false)]
    public void AttributeRule_WithoutRuleValues(string comparer, bool present, bool missing, bool empty)
    {
        Assert.Equal(present, Matches("groups", comparer, "[]", WithGroups("staff")));
        Assert.Equal(missing, Matches("groups", comparer, "[]", new Context("user")));
        Assert.Equal(empty, Matches("groups", comparer, "[]", WithGroups()));
    }

    [Theory]
    [InlineData("user", "alice", true)]
    [InlineData("user", "bob", false)]
    [InlineData("organization", "acme", false)]
    [InlineData("organization", "alice", false)]
    public void ContextRule_NegatedComparerIsTheExactOpposite(string type, string identifier, bool listed)
    {
        var context = Context.Single(type, identifier);

        Assert.Equal(listed, Matches("context", "equal", Alice, context));
        Assert.Equal(listed, Matches("context", "in", Alice, context));
        Assert.Equal(!listed, Matches("context", "notequal", Alice, context));
        Assert.Equal(!listed, Matches("context", "notin", Alice, context));
    }

    [Theory]
    [InlineData("context", null)]
    [InlineData("context", "")]
    [InlineData("segment", null)]
    [InlineData("segment", "")]
    public void ContextAndSegmentRules_NeverMatchAContextWithoutAnIdentifier(string selector, string? identifier)
    {
        var context = new Context("user", identifier: identifier);

        foreach (var comparer in new[] { "equal", "in", "notequal", "notin", "contains", "notcontains", "notstartswith", "notendswith", "notregex" })
        {
            Assert.False(Matches(selector, comparer, Alice, context), comparer);
            Assert.False(Matches(selector, comparer, "[]", context), comparer);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("7")]
    [InlineData("[7]")]
    [InlineData("[null]")]
    [InlineData("""[{"identifier": null, "type": "user"}]""")]
    [InlineData("""[{"type": "user"}]""")]
    [InlineData("""[{"identifier": 7, "type": "user"}]""")]
    [InlineData("""[{"identifier": "bob", "type": 7}]""")]
    public void ContextRule_WithoutATarget_NeverMatches(string? values)
    {
        foreach (var comparer in new[] { "equal", "in", "notequal", "notin", "contains", "notcontains" })
        {
            Assert.False(Matches("context", comparer, values, Context.Single("user", "alice")), comparer);
        }
    }

    [Theory]
    [InlineData("""[{"type": "user"}]""")]
    [InlineData("""[{"identifier": 7, "type": "user"}]""")]
    [InlineData("""[{"identifier": "bob", "type": 7}]""")]
    [InlineData("""[{"identifier": "bob", "type": "user"}, {"type": "user"}]""")]
    public void SegmentRule_WithAnUnreadableMember_NeverMatches(string values)
    {
        foreach (var comparer in new[] { "equal", "in", "notequal", "notin" })
        {
            Assert.False(Matches("segment", comparer, values, Context.Single("user", "alice")), comparer);
        }
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("in")]
    [InlineData("notequal")]
    [InlineData("notin")]
    public void SegmentRule_BuiltInCodeWithAnUnreadableMemberList_NeverMatches(string comparer)
    {
        var condition = new RuleCondition("segment", comparer, 7);

        Assert.False(Matches(condition, Context.Single("user", "alice")));
    }

    [Theory]
    [InlineData("notequal", "alice", false)]
    [InlineData("notequal", "bob", false)]
    [InlineData("notequal", "carol", true)]
    [InlineData("notin", "alice", false)]
    [InlineData("notin", "bob", false)]
    [InlineData("notin", "carol", true)]
    public void ContextRule_NegatedComparerNeverMatchesAListedContext(string comparer, string identifier, bool expected)
    {
        const string targets = """[{"identifier": "alice", "type": "user"}, {"identifier": "bob", "type": "user"}]""";

        Assert.Equal(expected, Matches("context", comparer, targets, Context.Single("user", identifier)));
    }

    [Theory]
    [InlineData("contains")]
    [InlineData("startswith")]
    [InlineData("endswith")]
    [InlineData("notcontains")]
    [InlineData("notstartswith")]
    [InlineData("notendswith")]
    [InlineData("notregex")]
    public void ContextRule_OtherComparers_NeverMatchWithoutAnApplicableTarget(string comparer)
    {
        Assert.False(Matches("context", comparer, Alice, Context.Single("organization", "acme")));
    }

    private static Context WithGroups(params string[] groups)
        => new Context("user", identifier: "u-1").AddAttribute(new ContextAttribute("groups", groups));

    private bool Matches(string selector, string comparer, string? values, Context context)
    {
        using var document = values is null ? null : JsonDocument.Parse(values);

        return Matches(new RuleCondition(selector, comparer, document?.RootElement.Clone()), context);
    }

    private bool Matches(RuleCondition condition, Context context)
    {
        var rule = new Rule(null, null, condition, null, null, new FlagValueData(null, new TypedValue(Boolean: true)));

        return engine.Evaluate(new[] { rule }, context) is not null;
    }
}
