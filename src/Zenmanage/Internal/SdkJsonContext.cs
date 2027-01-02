using System.Text.Json.Serialization;
using Zenmanage.Caching;
using Zenmanage.Rules;

namespace Zenmanage.Internal;

/// <summary>
/// How to read and write the SDK's own types, generated when it is built. Reflection would fail in an application that
/// is trimmed or compiled ahead of time. The naming and converters come from the options this is used with.
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RulesResponse))]
[JsonSerializable(typeof(FlagFields))]
[JsonSerializable(typeof(RolloutFields))]
[JsonSerializable(typeof(FlagTarget))]
[JsonSerializable(typeof(Rule))]
[JsonSerializable(typeof(IReadOnlyList<Rule>))]
[JsonSerializable(typeof(RolloutData))]
[JsonSerializable(typeof(IdentifierHash))]
[JsonSerializable(typeof(ContextData))]
[JsonSerializable(typeof(MetadataEnvelope))]
[JsonSerializable(typeof(CacheItem))]
internal sealed partial class SdkJsonContext : JsonSerializerContext;

/// <summary>What the API answers when it is asked for the rules: where the file is.</summary>
internal sealed record MetadataEnvelope(MetadataData? Data);

internal sealed record MetadataData(string? Cdn, string? Path);
