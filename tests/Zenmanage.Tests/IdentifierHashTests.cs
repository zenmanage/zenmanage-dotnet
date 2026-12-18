using System.Text.Json;
using Zenmanage.Internal;
using Zenmanage.Rules;

namespace Zenmanage.Tests;

/// <summary>The hash, and the marker that names it, as the spec "Hashed identifier format for flag JSON" defines them.</summary>
public sealed class IdentifierHashTests
{
    public const string Salt = "0123456789abcdef0123456789abcdef";

    private static readonly IdentifierHash Marker = new("sha256", Salt);

    [Theory]
    [InlineData("user-123", "713c00343f48e46d8df004d15f113adefc282f0ee4f911978ac1e5eee565dd63")]
    [InlineData("alice@example.com", "b1e9eb041fcabf4b96691134e65f11b0d6b22a2783af6f57bb588e921671fe2a")]
    [InlineData("Alice@example.com", "8604eedc393f685684a24591a7db2341900a115bf77872b0a38d2c4553c359de")]
    [InlineData("jürgen-😀", "bc8f579e2970c047f464d0be6675fda9c079e6ecb9393065b8502fec30ecaa2b")]
    [InlineData(" user-123", "72e6d1fd45e32ea0a198ddcdf216ffaeddc9c6071e202c4fe746752ecc1f9da4")]
    public void Digest_MatchesTheSpecsExamples(string identifier, string expected)
    {
        Assert.Equal(expected, Marker.Digest(identifier));
    }

    [Fact]
    public void Digest_DoesNotNormalizeTheIdentifier()
    {
        Assert.NotEqual(Marker.Digest("alice@example.com"), Marker.Digest("Alice@example.com"));
        Assert.NotEqual(Marker.Digest("user-123"), Marker.Digest(" user-123"));
        Assert.NotEqual(Marker.Digest("user-123"), Marker.Digest("user-123 "));
        Assert.NotEqual(Marker.Digest("\u00e9"), Marker.Digest("e\u0301"));
    }

    [Fact]
    public void Digest_TreatsTheSaltAsText_AndAnotherSaltGivesAnotherDigest()
    {
        // 32 hex characters, but never decoded as hex.
        Assert.NotEqual(Marker.Digest("user-123"), new IdentifierHash("sha256", "other").Digest("user-123"));
        Assert.Equal(64, Marker.Digest("user-123").Length);
        Assert.Matches("^[0-9a-f]{64}$", Marker.Digest("user-123"));
    }

    [Fact]
    public void Digest_EncodesALoneSurrogateAsTheReplacementCharacter()
    {
        Assert.Equal(Marker.Digest("a\uFFFDb"), Marker.Digest("a\uD800b"));
    }

    [Theory]
    [InlineData("sha256", Salt, true)]
    [InlineData("sha256", "x", true)]
    [InlineData("sha512", Salt, false)]
    [InlineData("SHA256", Salt, false)]
    [InlineData(null, Salt, false)]
    [InlineData("sha256", "", false)]
    [InlineData("sha256", null, false)]
    [InlineData(null, null, false)]
    public void IsUsable_NeedsTheKnownAlgorithmAndASalt(string? algorithm, string? salt, bool expected)
    {
        Assert.Equal(expected, new IdentifierHash(algorithm, salt).IsUsable);
    }

    [Fact]
    public void Digest_RefusesAMarkerThatCantBeUsed()
    {
        Assert.Throws<InvalidOperationException>(() => new IdentifierHash("sha512", Salt).Digest("user-123"));
    }

    [Fact]
    public void RulesResponse_ReadsTheMarker_AndKeepsItThroughACacheRoundTrip()
    {
        var json = $$"""{"version":"1","identifier_hash":{"algorithm":"sha256","salt":"{{Salt}}","extra":1},"flags":[]}""";

        var response = JsonSerializer.Deserialize<RulesResponse>(json, Serialization.JsonOptions)!;
        Assert.Equal(Marker, response.IdentifierHash);

        var cached = JsonSerializer.Serialize(response, Serialization.JsonOptions);
        Assert.Equal(Marker, JsonSerializer.Deserialize<RulesResponse>(cached, Serialization.JsonOptions)!.IdentifierHash);
    }

    [Theory]
    [InlineData("""{"version":"1","flags":[]}""")]
    [InlineData("""{"version":"1","identifier_hash":null,"flags":[]}""")]
    public void RulesResponse_WithoutAMarker_HasNone(string json)
    {
        var response = JsonSerializer.Deserialize<RulesResponse>(json, Serialization.JsonOptions)!;

        Assert.Null(response.IdentifierHash);
        Assert.DoesNotContain("identifier_hash", JsonSerializer.Serialize(response, Serialization.JsonOptions));
    }

    [Theory]
    [InlineData("\"sha256\"")]
    [InlineData("7")]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("[{\"algorithm\":\"sha256\",\"salt\":\"x\"}]")]
    [InlineData("{}")]
    [InlineData("""{"algorithm":"sha256"}""")]
    [InlineData("""{"algorithm":"sha256","salt":7}""")]
    [InlineData("""{"algorithm":"sha256","salt":null}""")]
    [InlineData("""{"algorithm":"sha256","salt":""}""")]
    [InlineData("""{"algorithm":7,"salt":"x"}""")]
    [InlineData("""{"algorithm":"md5","salt":"x"}""")]
    public void RulesResponse_ReadsAMarkerItCantUse_WithoutFailingTheFile(string marker)
    {
        var json = $$"""{"version":"1","identifier_hash":{{marker}},"flags":[]}""";

        var response = JsonSerializer.Deserialize<RulesResponse>(json, Serialization.JsonOptions)!;

        Assert.NotNull(response.IdentifierHash);
        Assert.False(response.IdentifierHash!.IsUsable);

        // It stays unusable after the cache has stored it.
        var cached = JsonSerializer.Serialize(response, Serialization.JsonOptions);
        Assert.False(JsonSerializer.Deserialize<RulesResponse>(cached, Serialization.JsonOptions)!.IdentifierHash!.IsUsable);
    }
}
