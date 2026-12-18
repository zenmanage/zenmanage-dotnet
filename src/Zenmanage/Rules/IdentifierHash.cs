using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zenmanage.Rules;

/// <summary>
/// The marker a rules file carries when the identifiers of its context and segment rules are
/// digests, not the identifiers themselves (<c>identifier_hash</c> in the payload).
/// </summary>
/// <remarks>
/// The salt is public: it is in every payload of the environment. Hashing keeps the list of
/// targeted identifiers from being read, but doesn't stop anyone confirming an identifier they
/// already have. A marker is read and cached together with the flags it belongs to, never apart
/// from them, because its salt is what made the digests in those flags.
/// </remarks>
[JsonConverter(typeof(IdentifierHashConverter))]
public sealed record IdentifierHash(string? Algorithm, string? Salt)
{
    /// <summary>
    /// The one algorithm this release can match. Its name covers the whole function: SHA-256 of
    /// the UTF-8 bytes of <c>salt + ":" + identifier</c>, written as 64 lowercase hex characters.
    /// </summary>
    public const string Sha256 = "sha256";

    /// <summary>
    /// Whether this release can hash an identifier the way the file did. A marker it can't use is
    /// still a marker: the file's context and segment rules then match nothing.
    /// </summary>
    public bool IsUsable => Algorithm == Sha256 && !string.IsNullOrEmpty(Salt);

    /// <summary>
    /// The digest of an identifier: lowercase hex of SHA-256 of the UTF-8 bytes of
    /// <c>salt + ":" + identifier</c>. The identifier is hashed as the caller gave it, with no
    /// trimming, case folding or normalization. Only for a usable marker.
    /// </summary>
    public string Digest(string identifier)
    {
        if (!IsUsable)
        {
            throw new InvalidOperationException("This marker names a hash this release can't make.");
        }

        // The default encoder writes U+FFFD for a lone surrogate, as the other SDKs do.
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{Salt}:{identifier}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>
/// Reads the marker and never fails: a marker this release can't use must not fail the rules file,
/// whose attribute rules and rollouts still work. A marker that isn't an object, or whose fields
/// aren't strings, reads as one that can't be used.
/// </summary>
internal sealed class IdentifierHashConverter : JsonConverter<IdentifierHash>
{
    public override IdentifierHash Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var marker = document.RootElement;

        return marker.ValueKind == JsonValueKind.Object
            ? new IdentifierHash(Text(marker, "algorithm"), Text(marker, "salt"))
            : new IdentifierHash(null, null);
    }

    public override void Write(Utf8JsonWriter writer, IdentifierHash value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Algorithm is not null)
        {
            writer.WriteString("algorithm", value.Algorithm);
        }

        if (value.Salt is not null)
        {
            writer.WriteString("salt", value.Salt);
        }

        writer.WriteEndObject();
    }

    private static string? Text(JsonElement marker, string name)
        => marker.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
