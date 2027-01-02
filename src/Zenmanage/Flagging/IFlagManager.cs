using Zenmanage.Contexting;
using Zenmanage.Defaults;

namespace Zenmanage.Flagging;

/// <summary>
/// Public contract for flag evaluation.
/// </summary>
/// <remarks>
/// The first evaluation loads the rules, and the first one after the cache TTL loads them again. A manager and every
/// copy made from it share the rules, one load at a time, and the wait of 30 seconds (or the cache TTL if that is
/// shorter) after a load that failed.
/// </remarks>
public interface IFlagManager
{
    /// <summary>
    /// Evaluates every flag. A flag that is missing gets its value from the <see cref="DefaultsCollection"/>. Never throws
    /// because the rules can't be loaded: the old rules are used, or the defaults if there are none.
    /// </summary>
    /// <remarks>
    /// This reports no usage. Each flag reports it once, when its value is first read, with the context and the default of
    /// this call.
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting for the rules. A load in progress goes on for other callers.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before there were rules.</exception>
    Task<IReadOnlyList<Flag>> AllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates one flag. A flag that is missing gets <paramref name="defaultValue"/>, or else its value from the
    /// <see cref="DefaultsCollection"/>. If the rules can't be loaded, the old rules are used, or the defaults if there are
    /// none.
    /// </summary>
    /// <param name="key">The key of the flag.</param>
    /// <param name="defaultValue">What to serve when the flag is missing.</param>
    /// <param name="cancellationToken">Stops waiting for the rules. A load in progress goes on for other callers.</param>
    /// <exception cref="Exceptions.EvaluationException">
    /// The flag is missing and has no default. When that is because the rules couldn't be loaded, the message says why and
    /// the inner exception is the load error.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before there were rules.</exception>
    Task<Flag> SingleAsync(string key, object? defaultValue = null, CancellationToken cancellationToken = default);

    /// <summary>A copy that evaluates for another context. It shares the rules with this manager.</summary>
    IFlagManager WithContext(Context context);

    /// <summary>A copy with other defaults. It shares the rules with this manager.</summary>
    IFlagManager WithDefaults(DefaultsCollection defaults);

    /// <summary>
    /// Loads the rules from the API, for this manager and all its copies, with a request made after this was called. Waits
    /// for a load in progress first. Calls that wait at the same time share one request.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting. The load goes on for other callers.</param>
    /// <exception cref="Exceptions.FetchRulesException">The rules could not be fetched. The old rules stay.</exception>
    /// <exception cref="Exceptions.InvalidRulesException">The answer was something other than rules. The old rules stay.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task RefreshRulesAsync(CancellationToken cancellationToken = default);
}
