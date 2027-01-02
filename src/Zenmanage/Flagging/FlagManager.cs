using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zenmanage.Api;
using Zenmanage.Caching;
using Zenmanage.Contexting;
using Zenmanage.Defaults;
using Zenmanage.Exceptions;
using Zenmanage.Internal;
using Zenmanage.Rules;

namespace Zenmanage.Flagging;

/// <summary>
/// Loads, caches, and evaluates flags against the current context.
/// </summary>
public sealed class FlagManager : IFlagManager
{
    private readonly ApiClient apiClient;
    private readonly RuleEngine ruleEngine;
    private readonly ILogger logger;
    private readonly RuleStore ruleStore;
    private readonly Context context;
    private readonly DefaultsCollection defaults;

    public FlagManager(ApiClient apiClient, IZenmanageCache cache, RuleEngine ruleEngine, int cacheTtl, ILogger logger)
        : this(apiClient, cache, ruleEngine, cacheTtl, logger, TimeProvider.System)
    {
    }

    /// <summary>With another cache key, for client mode, or another clock, for tests.</summary>
    internal FlagManager(ApiClient apiClient, IZenmanageCache cache, RuleEngine ruleEngine, int cacheTtl, ILogger logger, TimeProvider time, string cacheKey = RuleStore.CacheKey)
        : this(
            apiClient,
            ruleEngine,
            SafeLogger.Wrap(logger),
            new RuleStore(apiClient, cache, cacheTtl, SafeLogger.Wrap(logger), time, cacheKey),
            new Context("anonymous"),
            new DefaultsCollection())
    {
    }

    private FlagManager(
        ApiClient apiClient,
        RuleEngine ruleEngine,
        ILogger logger,
        RuleStore ruleStore,
        Context context,
        DefaultsCollection defaults)
    {
        this.apiClient = apiClient;
        this.ruleEngine = ruleEngine;
        this.logger = logger;
        this.ruleStore = ruleStore;
        this.context = context;
        this.defaults = defaults;
    }

    /// <summary>The rules this manager shares with every copy made from it.</summary>
    internal RuleStore RuleStore => ruleStore;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Flag>> AllAsync(CancellationToken cancellationToken = default)
    {
        var loaded = (await ruleStore.CurrentAsync(cancellationToken).ConfigureAwait(false)).Rules ?? LoadedRules.None;

        var evaluatedByKey = new Dictionary<string, Flag>(StringComparer.Ordinal);
        foreach (var flag in loaded.Flags)
        {
            // A flag this SDK version can't read (e.g. one of a type introduced on the
            // wire after this SDK shipped), or one whose value for this context it can't read,
            // is treated like a missing flag: it's omitted here so a matching
            // DefaultsCollection entry can fill it in below.
            if (flag.Type == FlagType.Unknown || EvaluateFlag(flag, loaded.IdentifierHash) is not { } evaluated)
            {
                continue;
            }

            evaluatedByKey[evaluated.Key] = evaluated;
        }

        foreach (var (key, value) in defaults.All())
        {
            if (!evaluatedByKey.ContainsKey(key))
            {
                evaluatedByKey[key] = CreateFlagFromDefault(key, value);
            }
        }

        var usageContext = GetUsageContext();
        // A copy, because the app can change its context before it reads a flag.
        var reportedContext = usageContext is null ? null : Context.FromData(usageContext.ToData());
        return evaluatedByKey.Values.Select(flag => ReportingWhenRead(flag, reportedContext)).ToArray();
    }

    // A copy of the flag, as it can be the stored one, which every call returns.
    private Flag ReportingWhenRead(Flag flag, Context? reportedContext)
    {
        var defaultValue = AsSentNow(ResolveEffectiveDefault(flag.Key, null));
        return flag.ReportingWhenRead(() => apiClient.QueueUsageReport(flag.Key, reportedContext, defaultValue));
    }

    /// <summary>What a report sends, also if the app changes the object it uses as a default.</summary>
    private static object? AsSentNow(object? defaultValue)
    {
        if (defaultValue is null or string or ValueType)
        {
            return defaultValue;
        }

        try
        {
            return JsonSerializer.SerializeToElement(defaultValue, ApiClient.DefaultValueHeaderOptions);
        }
        catch (Exception)
        {
            // Can be anything, as this runs the app's code. The report leaves the default out, as the one from
            // SingleAsync does.
            return defaultValue;
        }
    }

    /// <inheritdoc/>
    public async Task<Flag> SingleAsync(string key, object? defaultValue = null, CancellationToken cancellationToken = default)
    {
        var state = await ruleStore.CurrentAsync(cancellationToken).ConfigureAwait(false);
        var loaded = state.Rules ?? LoadedRules.None;

        foreach (var flag in loaded.Flags)
        {
            // A flag this SDK version can't read, or one whose value for this context it
            // can't read, is treated like a missing flag rather than served, so it falls
            // through to the caller's default below instead of returning a bogus/empty value.
            if (flag.Key == key && flag.Type != FlagType.Unknown)
            {
                if (EvaluateFlag(flag, loaded.IdentifierHash) is { } evaluated)
                {
                    apiClient.QueueUsageReport(key, GetUsageContext(), ResolveEffectiveDefault(key, defaultValue));
                    return evaluated;
                }

                break;
            }
        }

        // Flag not found (including when rule-loading failed outright, or this SDK
        // version can't read the flag or its value for this context): fall back to the effective
        // default (inline parameter, prioritized over a DefaultsCollection entry), if
        // one exists.
        var effectiveDefault = ResolveEffectiveDefault(key, defaultValue);
        if (effectiveDefault is not null)
        {
            apiClient.QueueUsageReport(key, GetUsageContext(), effectiveDefault);
            return CreateFlagFromDefault(key, effectiveDefault);
        }

        throw state.Error is null
            ? new EvaluationException($"Flag not found: {key}")
            : new EvaluationException($"Flag not found: {key} (rules failed to load: {RuleStore.Reason(state.Error)})", state.Error);
    }

    /// <inheritdoc/>
    public IFlagManager WithContext(Context context)
        => new FlagManager(apiClient, ruleEngine, logger, ruleStore, context, defaults);

    /// <inheritdoc/>
    public IFlagManager WithDefaults(DefaultsCollection defaults)
        => new FlagManager(apiClient, ruleEngine, logger, ruleStore, context, defaults);

    /// <inheritdoc/>
    public Task RefreshRulesAsync(CancellationToken cancellationToken = default)
        => ruleStore.RefreshAsync(cancellationToken);

    internal Context CurrentContext => context;

    private Context? GetUsageContext()
        => context.Type == "anonymous" && context.Name is null && context.Identifier is null && context.GetAttributes().Count == 0
            ? null
            : context;

    private object? ResolveEffectiveDefault(string key, object? defaultValue)
        => defaultValue ?? (defaults.Has(key) ? defaults.Get(key) : null);

    /// <summary>
    /// The flag as this context is served it, or <c>null</c> when it is served no value of the flag's type: the
    /// base target has none and the context is outside the rollout, or the value the rollout and the rules chose
    /// is one this SDK can't read. The value is checked after they have chosen it, so an unreadable value
    /// takes the flag out only for the contexts that are served it.
    /// </summary>
    private Flag? EvaluateFlag(Flag flag, IdentifierHash? identifierHash)
    {
        var rollout = flag.Rollout;
        var target = flag.Target;
        var rules = flag.Rules;

        if (rollout is not null)
        {
            var inBucket = RolloutEvaluator.IsInBucket(rollout.Salt, context.Identifier, rollout.Percentage);
            if (inBucket)
            {
                target = rollout.Target;
                rules = rollout.Rules;
            }
        }

        var matchedRule = rules.Count == 0 ? null : ruleEngine.Evaluate(rules, context, identifierHash);
        var chosen = matchedRule is null ? target : target with { Value = matchedRule.Value };

        if (!FlagValues.IsReadable(chosen.Value, flag.Type))
        {
            logger.LogDebug(
                "Flag '{Key}' has a value this SDK can't read for this context; treating it as missing and falling back to the caller's default",
                flag.Key);
            return null;
        }

        return matchedRule is null && ReferenceEquals(target, flag.Target) && ReferenceEquals(rules, flag.Rules)
            ? flag
            : new Flag(flag.Version, flag.Type, flag.Key, flag.Name, chosen, rules);
    }

    private static Flag CreateFlagFromDefault(string key, object defaultValue)
    {
        return defaultValue switch
        {
            bool boolValue => new Flag("1", FlagType.Boolean, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Boolean: boolValue)))),
            byte byteValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: byteValue)))),
            short shortValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: shortValue)))),
            int intValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: intValue)))),
            long longValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: longValue)))),
            float floatValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: floatValue)))),
            double doubleValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: doubleValue)))),
            decimal decimalValue => new Flag("1", FlagType.Number, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Number: (double)decimalValue)))),
            JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array } jsonValue
                => new Flag("1", FlagType.Json, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Json: jsonValue)))),
            System.Collections.IDictionary dictionaryValue
                => CreateJsonFlagFromDefault(key, dictionaryValue),
            System.Collections.IEnumerable enumerableValue and not string
                => CreateJsonFlagFromDefault(key, enumerableValue),
            _ => new Flag("1", FlagType.String, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(String: Convert.ToString(defaultValue, System.Globalization.CultureInfo.InvariantCulture)))))
        };
    }

    /// <summary>
    /// Object/array defaults (e.g. a <see cref="System.Collections.IDictionary"/> or a
    /// list) are typed as json rather than falling through to the string branch and
    /// being stringified, matching the PHP reference SDK's default-value typing.
    /// </summary>
    private static Flag CreateJsonFlagFromDefault(string key, object defaultValue)
    {
        var json = JsonSerializer.SerializeToElement(defaultValue, Serialization.JsonOptions);
        return new Flag("1", FlagType.Json, key, key, new FlagTarget(null, null, null, null, new FlagValueData(null, new TypedValue(Json: json))));
    }
}