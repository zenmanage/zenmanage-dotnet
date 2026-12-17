namespace Zenmanage.Internal;

internal static class FlagValues
{
    /// <summary>
    /// Whether there is a value of the flag's own type to serve. A target that has no value, and a value that
    /// holds none of the flag's type (a string flag whose value is <c>{"duration":"PT5S"}</c>), are not readable.
    /// </summary>
    public static bool IsReadable(FlagValueData? data, FlagType type)
        => data?.Value is { } value && type switch
        {
            FlagType.Boolean => value.Boolean is not null,
            FlagType.String => value.String is not null,
            FlagType.Number => value.Number is not null,
            // The API accepts null as a JSON flag's value, and the cache writes it as no value at all. A
            // value of another type is a value this flag can't read, as it is for the other types.
            FlagType.Json => value.Boolean is null && value.String is null && value.Number is null,
            _ => false
        };
}
