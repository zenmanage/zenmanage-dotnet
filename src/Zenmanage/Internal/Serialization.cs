using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Zenmanage.Internal;

/// <summary>JSON for the SDK's own types. Values that come from the application go through <see cref="CallerValues"/>.</summary>
internal static class Serialization
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = SdkJsonContext.Default,
        Converters =
        {
            new RuleConditionConverter(),
            new FlagTypeConverter(),
            new FlagDataConverter()
        }
    };

    /// <summary>How these options read and write a type that <see cref="SdkJsonContext"/> lists.</summary>
    public static JsonTypeInfo<T> TypeInfo<T>(this JsonSerializerOptions options)
        => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
}
