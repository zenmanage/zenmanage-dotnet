using System.Dynamic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Zenmanage.Internal;

namespace Zenmanage.Tests;

/// <summary>
/// An application that is compiled ahead of time can't use reflection, so the SDK writes its defaults in another way.
/// The JSON must be the same as elsewhere.
/// </summary>
public sealed class CallerValuesTests
{
    private enum Plan
    {
        FreeTrial = 3
    }

    [Flags]
    private enum Access
    {
        ReadOnly = 1,
        WriteAll = 2
    }

    private static ExpandoObject Expando()
    {
        dynamic expando = new ExpandoObject();
        expando.maxRetries = 3;
        return expando;
    }

    public static TheoryData<object> Values() =>
    [
        new Dictionary<string, object> { ["maxRetries"] = 3, ["providers"] = new[] { "stripe", "paypal" } },
        new Dictionary<string, object?> { ["none"] = null, ["nested"] = new Dictionary<string, int> { ["aB"] = 1 } },
        new Dictionary<int, string> { [7] = "seven" },
        new object?[] { null, true, 'c', "é<>\"", (byte)1, (short)-2, 3, 4L, ulong.MaxValue, 1.5f, 0.1, 2.50m },
        new Dictionary<DateTime, int> { [new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc)] = 1 },
        new Dictionary<DateTimeOffset, int> { [new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.FromHours(-6))] = 1 },
        new Dictionary<Guid, int> { [Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")] = 1 },
        new Dictionary<bool, int> { [true] = 1 },
        new Dictionary<double, int> { [0.1] = 1 },
        new Dictionary<Plan, int> { [Plan.FreeTrial] = 1 },
        new Dictionary<Access, int> { [Access.ReadOnly | Access.WriteAll] = 1 },
        new SortedDictionary<string, int> { ["bB"] = 1, ["aA"] = 2 },
        Expando(),
        new List<object> { Access.ReadOnly | Access.WriteAll },
        new List<object> { new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.FromHours(-6)), Guid.Empty },
        new List<object> { Plan.FreeTrial, new byte[] { 1, 2, 3 } },
        new List<object> { JsonNode.Parse("""{"aB":[1]}""")!, JsonDocument.Parse("""{"cD":null}""").RootElement },
        Array.Empty<string>(),
    ];

    [Theory]
    [MemberData(nameof(Values))]
    public void AFlagValue_IsTheSameWithoutReflection(object value)
        => Assert.Equal(
            CallerValues.ToFlagValue(value).GetRawText(),
            CallerValues.ToFlagValueWithoutReflection(value).GetRawText());

    [Theory]
    [MemberData(nameof(Values))]
    public void AReportedDefault_IsTheSameWithoutReflection(object value)
    {
        var defaults = new Dictionary<string, object?> { ["my-Flag"] = value };

        Assert.Equal(CallerValues.ToReportedText(defaults), CallerValues.ToReportedTextWithoutReflection(defaults));
    }

    [Fact]
    public void AnObjectOfTheApplication_IsRefusedWithoutReflection()
    {
        var exception = Assert.Throws<NotSupportedException>(
            () => CallerValues.ToFlagValueWithoutReflection(new List<object> { new { Name = "x" } }));

        Assert.Contains("Use a dictionary, a list or a JsonElement", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AValueThatContainsItself_IsRefusedWithoutReflection()
    {
        var list = new List<object>();
        list.Add(list);

        Assert.Throws<JsonException>(() => CallerValues.ToFlagValueWithoutReflection(list));
    }
}
