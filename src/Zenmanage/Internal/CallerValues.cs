using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Zenmanage.Internal;

/// <summary>
/// Writes values that come from the application, such as inline defaults, as JSON. They can be of any type, so no code
/// can be generated for them in advance. Where the application can use reflection, <see cref="JsonSerializer"/> writes
/// them. Where it can't, because it was compiled ahead of time, this writes dictionaries, lists and simple values itself.
/// </summary>
internal static class CallerValues
{
    private static readonly bool CanReflect = RuntimeFeature.IsDynamicCodeSupported && JsonSerializer.IsReflectionEnabledByDefault;

    /// <summary>A default as the value of a JSON flag.</summary>
    public static JsonElement ToFlagValue(object value)
        => CanReflect ? Reflection.ToFlagValue(value) : ToFlagValueWithoutReflection(value);

    /// <summary>A default as a usage report has it, with its keys as they are.</summary>
    public static JsonElement ToReportedValue(object value)
        => CanReflect ? Reflection.ToReportedValue(value) : Parse(ToBytes(value, keyPolicy: null, enumsAsNames: false));

    /// <summary>The JSON text of defaults by flag key, for a usage report. The keys stay as they are, or the flag would get another name.</summary>
    public static string ToReportedText(Dictionary<string, object?> defaults)
        => CanReflect ? Reflection.ToReportedText(defaults) : ToReportedTextWithoutReflection(defaults);

    /// <summary>For <see cref="RuleCondition.Value"/>, which is a <see cref="JsonElement"/> unless the application made the condition.</summary>
    public static void Write(Utf8JsonWriter writer, object value)
        => (value is JsonElement element ? element : ToFlagValue(value)).WriteTo(writer);

    internal static JsonElement ToFlagValueWithoutReflection(object value)
        => Parse(ToBytes(value, JsonNamingPolicy.SnakeCaseLower, enumsAsNames: true));

    internal static string ToReportedTextWithoutReflection(Dictionary<string, object?> defaults)
        => Encoding.UTF8.GetString(ToBytes(defaults, keyPolicy: null, enumsAsNames: false));

    private static JsonElement Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static byte[] ToBytes(object value, JsonNamingPolicy? keyPolicy, bool enumsAsNames)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteValue(writer, value, keyPolicy, enumsAsNames);
        }

        return stream.ToArray();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value, JsonNamingPolicy? keyPolicy, bool enumsAsNames)
    {
        // A value that contains itself would otherwise end the process.
        if (writer.CurrentDepth >= JsonDepthLimit)
        {
            throw new JsonException("The value is nested too deeply to write as JSON.");
        }

        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case JsonElement element: element.WriteTo(writer); break;
            case JsonDocument document: document.WriteTo(writer); break;
            case JsonNode node: node.WriteTo(writer); break;
            case string text: writer.WriteStringValue(text); break;
            case char character: writer.WriteStringValue(character.ToString()); break;
            case bool boolean: writer.WriteBooleanValue(boolean); break;
            case Enum name when enumsAsNames: writer.WriteStringValue(CamelCase(name)); break;
            case Enum number: writer.WriteRawValue(number.ToString("D")); break;
            case byte or sbyte or short or ushort or int or long: writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case uint or ulong: writer.WriteNumberValue(Convert.ToUInt64(value, CultureInfo.InvariantCulture)); break;
            case float number: writer.WriteNumberValue(number); break;
            case double number: writer.WriteNumberValue(number); break;
            case decimal number: writer.WriteNumberValue(number); break;
            case DateTime time: writer.WriteStringValue(time); break;
            case DateTimeOffset time: writer.WriteStringValue(time); break;
            case Guid guid: writer.WriteStringValue(guid); break;
            case byte[] bytes: writer.WriteBase64StringValue(bytes); break;
            case IDictionary dictionary: WriteObject(writer, dictionary, keyPolicy, enumsAsNames); break;
            // ExpandoObject, which isn't an IDictionary.
            case IEnumerable<KeyValuePair<string, object?>> pairs: WriteObject(writer, pairs.ToDictionary(pair => pair.Key, pair => pair.Value), keyPolicy, enumsAsNames); break;
            case IEnumerable list: WriteArray(writer, list, keyPolicy, enumsAsNames); break;
            default:
                throw new NotSupportedException(
                    $"A default can't hold a {value.GetType()} in an application that is compiled ahead of time. Use a dictionary, a list or a JsonElement.");
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, IDictionary dictionary, JsonNamingPolicy? keyPolicy, bool enumsAsNames)
    {
        writer.WriteStartObject();
        foreach (DictionaryEntry entry in dictionary)
        {
            writer.WritePropertyName(KeyText(entry.Key, keyPolicy, enumsAsNames));
            WriteValue(writer, entry.Value, keyPolicy, enumsAsNames);
        }

        writer.WriteEndObject();
    }

    /// <summary>A key as <see cref="JsonSerializer"/> writes it, which renames only those that are text or an enum.</summary>
    private static string KeyText(object key, JsonNamingPolicy? keyPolicy, bool enumsAsNames)
    {
        switch (key)
        {
            case string text:
                return keyPolicy?.ConvertName(text) ?? text;
            case Enum member:
                var names = (enumsAsNames ? CamelCase(member) : member.ToString()).Split(", ");
                return string.Join(", ", names.Select(name => keyPolicy?.ConvertName(name) ?? name));
            case DateTime or DateTimeOffset:
                return Parse(ToBytes(key, keyPolicy: null, enumsAsNames: false)).GetString()!;
            default:
                return Convert.ToString(key, CultureInfo.InvariantCulture)!;
        }
    }

    /// <summary>The name of an enum value. One that combines several flags has a name for each, such as <c>read, writeAll</c>.</summary>
    private static string CamelCase(Enum value)
        => string.Join(", ", value.ToString().Split(", ").Select(JsonNamingPolicy.CamelCase.ConvertName));

    private static void WriteArray(Utf8JsonWriter writer, IEnumerable list, JsonNamingPolicy? keyPolicy, bool enumsAsNames)
    {
        writer.WriteStartArray();
        foreach (var item in list)
        {
            WriteValue(writer, item, keyPolicy, enumsAsNames);
        }

        writer.WriteEndArray();
    }

    /// <summary>The limit <see cref="JsonSerializer"/> has by default.</summary>
    private const int JsonDepthLimit = 64;

    /// <summary>Apart, so its options are made only where they can be used.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Used only where reflection is enabled. Dictionaries, lists and simple values need no members that trimming removes.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Used only where dynamic code is supported.")]
    private static class Reflection
    {
        private static readonly JsonSerializerOptions FlagValueOptions = new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
        };

        private static readonly JsonSerializerOptions ReportOptions = new();

        public static JsonElement ToFlagValue(object value) => JsonSerializer.SerializeToElement(value, FlagValueOptions);

        public static JsonElement ToReportedValue(object value) => JsonSerializer.SerializeToElement(value, ReportOptions);

        public static string ToReportedText(Dictionary<string, object?> defaults) => JsonSerializer.Serialize(defaults, ReportOptions);
    }
}
