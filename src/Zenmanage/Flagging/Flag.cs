using System.Text.Json;

namespace Zenmanage.Flagging;

/// <summary>
/// Represents a fully materialized feature flag.
/// </summary>
/// <remarks>
/// A flag from <see cref="IFlagManager.AllAsync"/> reports its usage the first time its value is read, with
/// <see cref="IsEnabled"/>, <see cref="GetValue"/> or one of the <c>As</c> methods. Its properties never report.
/// </remarks>
public sealed class Flag
{
    private static readonly JsonElement EmptyJsonArray = CreateEmptyJsonArray();

    private readonly UsageReport? usageReport;

    public Flag(
        string version,
        FlagType type,
        string key,
        string name,
        FlagTarget target,
        IReadOnlyList<Rule>? rules = null,
        RolloutData? rollout = null)
    {
        Version = version;
        Type = type;
        Key = key;
        Name = name;
        Target = target;
        Rules = rules ?? Array.Empty<Rule>();
        Rollout = rollout;
    }

    private Flag(Flag flag, UsageReport usageReport)
        : this(flag.Version, flag.Type, flag.Key, flag.Name, flag.Target, flag.Rules, flag.Rollout)
    {
        this.usageReport = usageReport;
    }

    /// <summary>A copy of this flag, with a report to send when its value is first read.</summary>
    internal Flag ReportingWhenRead(Action send) => new(this, new UsageReport(send));

    public string Version { get; }

    public FlagType Type { get; }

    public string Key { get; }

    public string Name { get; }

    public FlagTarget Target { get; }

    public IReadOnlyList<Rule> Rules { get; }

    public RolloutData? Rollout { get; }

    public bool IsEnabled()
    {
        MarkRead();
        return Type == FlagType.Boolean && GetTypedValue().Boolean.GetValueOrDefault();
    }

    public bool AsBool()
    {
        MarkRead();
        var value = GetTypedValue();

        if (value.Boolean is not null)
        {
            return value.Boolean.Value;
        }

        // Per the cross-SDK coercion contract, every non-boolean type returns true
        // from AsBool() unconditionally -- the value is wrapped in a non-empty
        // structure, and that wrapper is truthy, regardless of the underlying value
        // (including a number flag set to 0, or a string flag set to "").
        if (value.Number is not null || value.String is not null || value.Json is not null)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets the flag value as a string. Per the cross-SDK coercion contract, only a
    /// string flag returns its value; every other type returns <c>""</c> instead of a
    /// converted value.
    /// </summary>
    public string AsString()
    {
        MarkRead();
        return Type == FlagType.String ? GetTypedValue().String ?? string.Empty : string.Empty;
    }

    /// <summary>
    /// Gets the flag value as a number. Per the cross-SDK coercion contract, only a
    /// number flag returns its value; every other type returns <c>0</c> instead of a
    /// converted value, including a string flag holding a numeric string.
    /// </summary>
    public double AsNumber()
    {
        MarkRead();
        return Type == FlagType.Number ? GetTypedValue().Number ?? 0 : 0;
    }

    /// <summary>
    /// Gets the flag value as decoded JSON. Both JSON objects and JSON arrays are
    /// returned as-is via <see cref="JsonElement"/>. For a non-json flag, or for a json
    /// flag whose decoded value isn't itself an object or array (a bare JSON scalar,
    /// which the API allows but real flags won't normally use), this returns an empty
    /// JSON array — the same safe-zero-value fallback <see cref="AsString"/>/<see cref="AsNumber"/>
    /// use for their types.
    /// </summary>
    public JsonElement AsJson()
    {
        MarkRead();
        var value = GetTypedValue();

        if (value.Json is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } json)
        {
            return json;
        }

        return EmptyJsonArray;
    }

    private static JsonElement CreateEmptyJsonArray()
    {
        using var document = JsonDocument.Parse("[]");
        return document.RootElement.Clone();
    }

    public object GetValue()
    {
        MarkRead();
        var value = GetTypedValue();
        if (value.Boolean is not null)
        {
            return value.Boolean.Value;
        }

        if (value.String is not null)
        {
            return value.String;
        }

        if (value.Number is not null)
        {
            return value.Number.Value;
        }

        if (value.Json is not null)
        {
            return value.Json.Value;
        }

        return string.Empty;
    }

    public FlagData ToData() => new(Version, Type, Key, Name, Target, Rules, Rollout);

    public static Flag FromData(FlagData data)
        => new(data.Version, data.Type, data.Key, data.Name, data.Target, data.Rules, data.Rollout);

    private TypedValue GetTypedValue() => Target.Value.Value;

    /// <summary>For every public method that reads the value, whatever the flag's type: the first read reports.</summary>
    private void MarkRead() => usageReport?.SendOnce();
}