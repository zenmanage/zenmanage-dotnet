using Zenmanage.Rules;

namespace Zenmanage.Flagging;

/// <summary>
/// What evaluations go by. It is replaced as a whole, so they read it without a lock.
/// </summary>
/// <param name="Rules">Null when there are none.</param>
/// <param name="DueAtTimestamp">When the rules must be loaded, by <see cref="TimeProvider.GetTimestamp"/>.</param>
/// <param name="DueAtWallTime">The same moment by the wall clock, in UTC ticks.</param>
/// <param name="EarliestWallTime">Before this, the wall clock was set back, and the rules must be loaded too.</param>
/// <param name="Error">Why the last load failed, or null if it didn't.</param>
/// <param name="AskApi">
/// Keeps the next load away from the cache. A failed refresh sets it, since the cache still has the rules that the refresh
/// was to replace, and a load from the API clears it.
/// </param>
internal sealed record RulesState(
    LoadedRules? Rules,
    long DueAtTimestamp,
    long DueAtWallTime,
    long EarliestWallTime,
    Exception? Error,
    bool AskApi)
{
    /// <summary>No rules yet, and due.</summary>
    public static readonly RulesState Initial = new(null, long.MinValue, long.MinValue, long.MinValue, null, false);

    /// <summary>A state that is good from now on, for a while or forever (<see cref="TimeSpan.MaxValue"/>).</summary>
    public static RulesState From(
        TimeProvider time, LoadedRules? rules, TimeSpan goodFor, TimeSpan clockTolerance, Exception? error, bool askApi)
    {
        if (goodFor == TimeSpan.MaxValue)
        {
            return new RulesState(rules, long.MaxValue, long.MaxValue, long.MinValue, error, askApi);
        }

        var wallTime = time.GetUtcNow().UtcTicks;
        return new RulesState(
            rules,
            time.GetTimestamp() + (long)(goodFor.TotalSeconds * time.TimestampFrequency),
            wallTime + goodFor.Ticks,
            wallTime - clockTolerance.Ticks,
            error,
            askApi);
    }
}

/// <summary>
/// The flags and the marker of the rules file they are from: one unit, so no flag is ever
/// evaluated with the salt of another file.
/// </summary>
/// <param name="Flags">The flags of the file.</param>
/// <param name="IdentifierHash">How the file lists identifiers.</param>
/// <param name="AskedAt">
/// When the API was asked for them, in Unix milliseconds. Null for a cache entry that doesn't say, which the SDK
/// didn't write.
/// </param>
internal sealed record LoadedRules(IReadOnlyList<Flag> Flags, IdentifierHash? IdentifierHash, long? AskedAt)
{
    public static readonly LoadedRules None = new(Array.Empty<Flag>(), null, null);
}
