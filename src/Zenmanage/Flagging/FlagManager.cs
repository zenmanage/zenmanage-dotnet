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
    // A cache written by a release that matches hashed identifiers holds digests. An older release
    // that read it would compare raw identifiers with them, so this release stores its rules under a
    // key of its own and an older one never sees them. Rules cached under the old key aren't read:
    // the cost is one extra fetch after the upgrade.
    private const string CacheKey = "zenmanage_rules_v2";

    private readonly ApiClient apiClient;
    private readonly IZenmanageCache cache;
    private readonly RuleEngine ruleEngine;
    private readonly int cacheTtl;
    private readonly ILogger logger;
    private readonly Context context;
    private readonly DefaultsCollection defaults;
    private LoadedRules? rules;

    public FlagManager(ApiClient apiClient, IZenmanageCache cache, RuleEngine ruleEngine, int cacheTtl, ILogger logger)
        : this(apiClient, cache, ruleEngine, cacheTtl, logger, new Context("anonymous"), new DefaultsCollection(), null)
    {
    }

    private FlagManager(
        ApiClient apiClient,
        IZenmanageCache cache,
        RuleEngine ruleEngine,
        int cacheTtl,
        ILogger logger,
        Context context,
        DefaultsCollection defaults,
        LoadedRules? rules)
    {
        this.apiClient = apiClient;
        this.cache = cache;
        this.ruleEngine = ruleEngine;
        this.cacheTtl = cacheTtl;
        this.logger = logger;
        this.context = context;
        this.defaults = defaults;
        this.rules = rules;
    }

    public async Task<IReadOnlyList<Flag>> AllAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await LoadRulesOrFallBackToDefaultsAsync(cancellationToken).ConfigureAwait(false);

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

        return evaluatedByKey.Values.ToArray();
    }

    public async Task<Flag> SingleAsync(string key, object? defaultValue = null, CancellationToken cancellationToken = default)
    {
        var loaded = await LoadRulesOrFallBackToDefaultsAsync(cancellationToken).ConfigureAwait(false);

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

        throw new EvaluationException($"Flag not found: {key}");
    }

    public IFlagManager WithContext(Context context)
        => new FlagManager(apiClient, cache, ruleEngine, cacheTtl, logger, context, defaults, rules);

    public IFlagManager WithDefaults(DefaultsCollection defaults)
        => new FlagManager(apiClient, cache, ruleEngine, cacheTtl, logger, context, defaults, rules);

    public async Task RefreshRulesAsync(CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Refreshing rules from API");
        await LoadRulesFromApiAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Context CurrentContext => context;

    private Context? GetUsageContext()
        => context.Type == "anonymous" && context.Name is null && context.Identifier is null && context.GetAttributes().Count == 0
            ? null
            : context;

    private object? ResolveEffectiveDefault(string key, object? defaultValue)
        => defaultValue ?? (defaults.Has(key) ? defaults.Get(key) : null);

    /// <summary>
    /// Loads the current rules, falling back to an empty flag list (so callers fall
    /// through to their own defaults handling) if rule-loading fails outright.
    /// </summary>
    private async Task<LoadedRules> LoadRulesOrFallBackToDefaultsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureRulesLoadedAsync(cancellationToken).ConfigureAwait(false);
            return rules ?? LoadedRules.None;
        }
        // A timeout, such as one in a custom cache, can be an OperationCanceledException too, so only
        // the caller's own cancellation is let through.
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Failed to load rules, falling back to configured defaults");
            return LoadedRules.None;
        }
    }

    private async Task EnsureRulesLoadedAsync(CancellationToken cancellationToken)
    {
        if (rules is not null)
        {
            return;
        }

        var cached = await cache.GetAsync(CacheKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            try
            {
                var response = JsonSerializer.Deserialize<RulesResponse>(cached, Serialization.JsonOptions);
                if (response?.Flags is not null)
                {
                    // The marker is read from the same entry as the flags, never from another one.
                    UseRules(response);
                    return;
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Failed to parse cached rules");
            }
        }

        await LoadRulesFromApiAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task LoadRulesFromApiAsync(CancellationToken cancellationToken)
    {
        var response = await apiClient.GetRulesAsync(cancellationToken).ConfigureAwait(false);

        // The flags and the marker replace the previous ones together: a response with no marker
        // clears it, and the salt of one response is never kept with the flags of another.
        UseRules(response);
        await cache.SetAsync(CacheKey, JsonSerializer.Serialize(response, Serialization.JsonOptions), cacheTtl, cancellationToken).ConfigureAwait(false);
    }

    private void UseRules(RulesResponse response)
    {
        var flags = response.Flags?.Select(Flag.FromData).ToArray() ?? [];
        rules = new LoadedRules(flags, response.IdentifierHash);
        LogUnreadableFlags(flags);

        // The rules list their identifiers as digests this release can't make, so context and segment
        // rules match nothing; attribute rules, rollouts and the flags' own values still work. Said
        // once for each set of rules loaded.
        if (response.IdentifierHash is { IsUsable: false } marker)
        {
            logger.LogWarning(
                "The rules hash their identifiers in a way this SDK version can't read (algorithm '{Algorithm}'); context and segment rules will not match. Upgrade this SDK",
                marker.Algorithm);
        }
    }

    /// <summary>
    /// Logs once per loaded flag set (rather than silently swallowing it) when the
    /// payload contains a flag this SDK version can't read, e.g. one of a type introduced
    /// on the wire after this SDK shipped, or one with no value. Those flags are treated as
    /// missing during evaluation instead of throwing.
    /// </summary>
    private void LogUnreadableFlags(IReadOnlyList<Flag> loadedFlags)
    {
        foreach (var flag in loadedFlags)
        {
            if (flag.Type == FlagType.Unknown)
            {
                logger.LogWarning(
                    "Flag '{Key}' has a type this SDK version does not recognize, or a field it can't read; treating it as missing and falling back to the caller's default",
                    flag.Key);
            }
        }
    }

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

    /// <summary>
    /// The flags and the marker of the rules file they are from: one unit, so no flag is ever
    /// evaluated with the salt of another file.
    /// </summary>
    private sealed record LoadedRules(IReadOnlyList<Flag> Flags, IdentifierHash? IdentifierHash)
    {
        public static readonly LoadedRules None = new(Array.Empty<Flag>(), null);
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