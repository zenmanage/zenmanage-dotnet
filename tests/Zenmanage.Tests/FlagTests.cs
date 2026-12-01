using System.Text.Json;
using Zenmanage.Flagging;

namespace Zenmanage.Tests;

public sealed class FlagTests
{
    [Fact]
    public void IsEnabled_ReturnsTrue_ForBooleanTrue()
    {
        var flag = new Flag("1", FlagType.Boolean, "test", "Test", TestData.BooleanTarget(true));

        Assert.True(flag.IsEnabled());
    }

    [Theory]
    [InlineData("control")]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("42")]
    public void AsString_ReturnsTheValue_ForStringFlag(string value)
    {
        var flag = new Flag("1", FlagType.String, "test", "Test", TestData.StringTarget(value));

        Assert.Equal(value, flag.AsString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AsString_ReturnsEmptyString_ForBooleanFlag(bool value)
    {
        var flag = new Flag("1", FlagType.Boolean, "test", "Test", TestData.BooleanTarget(value));

        Assert.Equal(string.Empty, flag.AsString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    [InlineData(1500)]
    public void AsString_ReturnsEmptyString_ForNumberFlag(double value)
    {
        var flag = new Flag("1", FlagType.Number, "test", "Test", TestData.NumberTarget(value));

        Assert.Equal(string.Empty, flag.AsString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3.14)]
    [InlineData(1500)]
    public void AsNumber_ReturnsTheValue_ForNumberFlag(double value)
    {
        var flag = new Flag("1", FlagType.Number, "test", "Test", TestData.NumberTarget(value));

        Assert.Equal(value, flag.AsNumber());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AsNumber_ReturnsZero_ForBooleanFlag(bool value)
    {
        var flag = new Flag("1", FlagType.Boolean, "test", "Test", TestData.BooleanTarget(value));

        Assert.Equal(0, flag.AsNumber());
    }

    [Theory]
    [InlineData("42")]
    [InlineData("3.14")]
    [InlineData("control")]
    [InlineData("")]
    public void AsNumber_ReturnsZero_ForStringFlag_EvenWhenNumeric(string value)
    {
        var flag = new Flag("1", FlagType.String, "test", "Test", TestData.StringTarget(value));

        Assert.Equal(0, flag.AsNumber());
    }

    [Fact]
    public void GetValue_ReturnsUnderlyingValue()
    {
        var flag = new Flag("1", FlagType.String, "test", "Test", TestData.StringTarget("hello"));

        Assert.Equal("hello", flag.GetValue());
    }

    [Fact]
    public void FromData_CreatesEquivalentFlag()
    {
        var data = new FlagData("1", FlagType.Boolean, "test", "Test", TestData.BooleanTarget(true), Array.Empty<Rule>());

        var flag = Flag.FromData(data);

        Assert.Equal("test", flag.Key);
        Assert.True(flag.IsEnabled());
    }

    [Fact]
    public void AsJson_ReturnsDecodedObject_ForJsonFlag()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("""{"nested":{"enabled":true},"list":[1,2,3]}"""));

        var json = flag.AsJson();

        Assert.Equal(JsonValueKind.Object, json.ValueKind);
        Assert.True(json.GetProperty("nested").GetProperty("enabled").GetBoolean());
        Assert.Equal(3, json.GetProperty("list").GetArrayLength());
    }

    [Fact]
    public void AsJson_ReturnsDecodedArray_ForJsonFlag()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("[1,2,3]"));

        var json = flag.AsJson();

        Assert.Equal(JsonValueKind.Array, json.ValueKind);
        Assert.Equal(3, json.GetArrayLength());
    }

    [Fact]
    public void AsJson_ReturnsEmptyArray_ForJsonFlagWithScalarValue()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("5"));

        var json = flag.AsJson();

        Assert.Equal(JsonValueKind.Array, json.ValueKind);
        Assert.Equal(0, json.GetArrayLength());
    }

    [Fact]
    public void AsJson_ReturnsEmptyArray_ForNonJsonFlag()
    {
        var flag = new Flag("1", FlagType.String, "test", "Test", TestData.StringTarget("hello"));

        var json = flag.AsJson();

        Assert.Equal(JsonValueKind.Array, json.ValueKind);
        Assert.Equal(0, json.GetArrayLength());
    }

    [Fact]
    public void AsString_ReturnsEmptyString_ForJsonFlag()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("[1,2,3]"));

        Assert.Equal(string.Empty, flag.AsString());
    }

    [Fact]
    public void AsNumber_ReturnsZero_ForJsonFlag()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("[1,2,3]"));

        Assert.Equal(0, flag.AsNumber());
    }

    [Fact]
    public void AsBool_ReturnsTrue_ForNumberFlag_WithZeroValue()
    {
        var flag = new Flag("1", FlagType.Number, "test", "Test", TestData.NumberTarget(0));

        Assert.True(flag.AsBool());
    }

    [Fact]
    public void AsBool_ReturnsTrue_ForStringFlag_WithEmptyValue()
    {
        var flag = new Flag("1", FlagType.String, "test", "Test", TestData.StringTarget(string.Empty));

        Assert.True(flag.AsBool());
    }

    [Fact]
    public void AsBool_ReturnsTrue_ForJsonFlag()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("[1,2,3]"));

        Assert.True(flag.AsBool());
    }

    [Fact]
    public void AsBool_ReturnsTrue_ForJsonFlag_WithEmptyArrayValue()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("[]"));

        Assert.True(flag.AsBool());
    }

    [Fact]
    public void AsBool_ReturnsTrue_ForJsonFlag_WithScalarValue()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("5"));

        Assert.True(flag.AsBool());
    }

    [Fact]
    public void GetValue_ReturnsDecodedJsonElement_ForJsonFlag()
    {
        var flag = new Flag("1", FlagType.Json, "test", "Test", TestData.JsonTarget("""{"a":1}"""));

        var value = Assert.IsType<JsonElement>(flag.GetValue());
        Assert.Equal(1, value.GetProperty("a").GetInt32());
    }
}