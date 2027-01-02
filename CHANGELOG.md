# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- `Zenmanage.AspNetCore`: the rules can be kept in an `IDistributedCache`, such as Redis, so several servers or processes share them. Use `WithDistributedCache()` on the builder, or pass a `DistributedRulesCache` to `WithCache()`. The app registers the distributed cache itself, and the packages have no new dependency. (ZEN-1067)
- `Zenmanage.AspNetCore`: an `AddZenmanage()` overload whose callback also gets the `IServiceProvider`, so it can use other services of the app. (ZEN-1067)

### Changed
- The rules are cached under a new key, `zenmanage_dotnet_rules_v1_<hash>`, with a hash of the API endpoint and the environment token. It replaces `zenmanage_rules_v3`, and `zenmanage_rules_v3_client` in client mode. Several environments can now share one cache. **The first load after upgrading asks the API**, and rules that an older version saved aren't used if it can't be reached. That includes client apps that save their rules on the device: the first start after the upgrade needs a connection, or serves your defaults. The old entry is not deleted. If your own code reads, writes or deletes the cached rules by name, use the new key. (ZEN-1067)
- A cache that can't be reached delays a load by up to 10 seconds, no longer 20. When reading the cache fails, saving the rules of that load only gets what is left of the 10 seconds. (ZEN-1067)

## [Zenmanage.AspNetCore 2.4.0] - 2027-01-02

### Changed
- Rebuilt against Zenmanage 2.4.0, so it picks up the changes below. There is no change to this package's own code.

## [2.4.0] - 2027-01-02

### Added
- Client mode, for apps that run on a user's device. Call `WithRuntimeEnvironment(RuntimeEnvironment.Client)` and use a client key (`cli_`) or a mobile key (`mob_`). Server mode stays the default and takes only server keys. A key that doesn't fit the mode throws a `ConfigurationException`. Client mode caches its rules under a key of its own, `zenmanage_rules_v3_client`. (ZEN-2817)
- The SDK works in apps that are trimmed or compiled ahead of time, such as with Native AOT. Inline JSON defaults there can be a dictionary, a list or a `JsonElement`. An object of a class of your own throws a `NotSupportedException`. (ZEN-2815)
- The SDK works in Blazor WebAssembly, in client mode. (ZEN-2818)
- `DisposeAsync()` on `Zenmanage.Zenmanage` waits for the last usage reports without blocking the thread. (ZEN-2818)
- `FlushUsageAsync()` on `Zenmanage.Zenmanage` sends the usage reports that are waiting, and the client goes on working. Call it when a mobile app goes to the background. (ZEN-2819)

### Changed
- A flag from `AllAsync()` reports usage the first time its value is read, with the context and default from when `AllAsync()` was called. Before, flags read through `AllAsync()` were never reported. Calling `AllAsync()` still reports nothing, and neither does writing its flags as JSON. Code that reads the value of every flag marks every flag as used. (ZEN-1081)
- The `X-ZEN-CLIENT-AGENT` header goes only to the Zenmanage API, no longer to the CDN that serves the rules. (ZEN-2818)

### Fixed
- Old saved rules no longer replace newer ones in memory when the clock was set back and saving the newer ones failed. Before, that could still happen at a later load. (ZEN-2792)

## [Zenmanage.AspNetCore 2.3.0] - 2026-12-28

### Changed
- Rebuilt against Zenmanage 2.3.0, so it picks up the changes below. There is no change to this package's own code.

## [2.3.0] - 2026-12-28

### Fixed
- A rules request that times out no longer throws `TaskCanceledException` from `SingleAsync()` or `AllAsync()`. It is a failed attempt like any other: it is retried, up to 3 attempts, and then the old rules or your defaults are used. This includes a timeout set on an `HttpClient` you supply. `RefreshRulesAsync()` throws `FetchRulesException` and keeps the rules it had. Cancelling the token you pass still throws `OperationCanceledException`.
- A custom `IZenmanageCache` that times out while the rules are loaded no longer throws from `SingleAsync()` or `AllAsync()`. The rules are loaded from the API, as for any other cache error.
- An outage of the API no longer makes every `SingleAsync()` and `AllAsync()` ask it again, up to three times, and wait for it. After a failed load, evaluations wait 30 seconds before they ask again, or the cache TTL if that is shorter. Until then they use the old rules, or your defaults if there are none. `RefreshRulesAsync()` doesn't wait. (ZEN-1764)
- A flag manager and every copy made from it with `WithContext()` or `WithDefaults()` share the rules and the load. Before, a copy made before the first load, such as the `IFlagManager` of an ASP.NET Core request, loaded the rules for itself, and calls at the same time each made their own request. A refresh now reaches every copy, and waits for a load in progress before it makes its own request. (ZEN-1764)
- An application that restarts while the API is down now uses the rules it last saved, also when they are older than the cache TTL. Before, it got your defaults. The API is still asked first, and the saved rules are used only when that fails. This needs a cache that survives a restart, such as `CacheBackend.Filesystem`. (ZEN-1764)
- A failed load logs one warning, not one for every evaluation. It says why the load failed, and if the old rules or your defaults are served. Each attempt still logs `Failed to fetch rules`. (ZEN-1764)
- A cache that throws no longer costs you the rules, or makes `RefreshRulesAsync()` throw. The SDK logs a warning and goes on without the cache. The same goes for one that takes longer than 10 seconds. A logger that throws no longer breaks an evaluation either. (ZEN-1764)
- A slow load no longer puts older rules back in the cache after another process has saved newer ones. (ZEN-1764)
- A process that reads the `CacheBackend.Filesystem` cache while another one writes it no longer gets half a file, and a full disk no longer costs the value that was there. (ZEN-1764)
- The memory cache no longer loses a value that is set at the moment another thread finds the old one expired. (ZEN-1764)

### Changed
- The rules are loaded again after the cache TTL, which is an hour unless you set it. Before, a client that had loaded its rules kept them until you called `RefreshRulesAsync()` or restarted the application. The first call after the TTL waits for the new rules, and other calls use the old ones in the meantime. (ZEN-1764)
- Cancelling the token of `SingleAsync()`, `AllAsync()` or `RefreshRulesAsync()` stops that call, but no longer the load, which others may be waiting for. The next call uses its result. (ZEN-1764)
- A load no longer runs with the `AsyncLocal` values of the call that started it, such as the current `HttpContext` or `Activity`. A custom cache, logger or `HttpClient` handler that read them during a load gets none. The token a custom cache gets is no longer the caller's: it is cancelled after 10 seconds. (ZEN-1764)
- The cache keeps the rules for 30 days past the cache TTL. A custom `IZenmanageCache` now gets that longer time as the `ttlSeconds` of `SetAsync()`. **If yours calls Memcached, pass it the current Unix time plus `ttlSeconds`**, because Memcached reads more than 30 days as a date and drops the entry at once. (ZEN-1764)
- The rules are cached under a new key, `zenmanage_rules_v3`. The first load after upgrading fetches the rules once. An application that goes back to 2.2.0 doesn't read the new key, so it never gets rules that were kept past the TTL, which that release would use without loading them again. If your own code reads, writes or deletes the cached rules by name, use the new key. (ZEN-1764)
- When the rules can't be loaded, the `EvaluationException` that `SingleAsync()` throws for a flag without a default says why in its message, and its `InnerException` is the load error. (ZEN-1764)
- The `CacheBackend.Filesystem` cache no longer deletes an expired file when it reads it. The next save replaces it. `ClearAsync()` also removes files that a killed process left unfinished. (ZEN-1764)
- `Dispose()` ends a load in progress when the SDK made its own `HttpClient`. Calls that wait for it get the old rules or your defaults, and nothing is logged as a warning. (ZEN-1764)
- Each rules request is now limited to 10 seconds, the one to the API and the one to the CDN separately. There was no limit of the SDK's own, so a stalled request could take 100 seconds, the `HttpClient` default. If the API never answers, the evaluation that loads the rules gets the old rules, or your default if there are none, after about 30 seconds, once 3 attempts have timed out. Evaluations in the next 30 seconds get them at once. A shorter `Timeout` on an `HttpClient` you supply still applies; a longer one no longer extends a rules request.

## [Zenmanage.AspNetCore 2.2.0] - 2026-12-20

### Changed
- Rebuilt against Zenmanage 2.2.0, so it picks up the changes below. There is no change to this package's own code.

## [2.2.0] - 2026-12-20

### Added
- The SDK now matches hashed identifiers. When a rules file carries an `identifier_hash` marker, the context and segment rules in it list digests instead of raw identifiers, and the SDK hashes the identifier of the context you evaluate for (SHA-256 of the salt, a colon and the identifier, as lowercase hex) before it compares. A file without the marker is evaluated as before. Rollouts still bucket on the raw identifier. A context with no identifier still matches no context or segment rule. A marker the SDK can't use (another algorithm, or no usable salt) makes every context and segment rule not match, `notequal` and `notin` included, and logs one warning each time rules are loaded; attribute rules, rollouts and flag values still work. Without this, identifier rules stop matching once Zenmanage serves hashed rules files to this SDK. (ZEN-2252)
- `RuleEngine.Evaluate(rules, context, identifierHash)`, the `IdentifierHash` type, and `RulesResponse.IdentifierHash`.

### Changed
- The SDK stores its cached rules under the key `zenmanage_rules_v2` instead of `zenmanage_rules`, and keeps the `identifier_hash` marker with the flags in that entry. A rules file cached by an earlier release is no longer read, so the first load after the upgrade fetches the rules again. An earlier release never reads the new entry, so downgrading is safe. Nothing changes in the cache interface, so a custom `IZenmanageCache` keeps working.

### Fixed
- A flag whose only published value is rolling out (`"target": []` with an active rollout) is no longer dropped. A context inside the rollout is served the rollout value, and `AllAsync()` includes the flag. A context outside the rollout is served your default, and `AllAsync()` leaves the flag out.
- A rule or rollout with a value the SDK can't read no longer takes the whole flag out of play. Only a context that is served that value gets your default (and is left out of `AllAsync()`). A context that matches no rule, or sits outside the rollout, is served the flag's base value as before.

## [Zenmanage.AspNetCore 2.1.1] - 2026-12-14

### Changed
- Rebuilt against Zenmanage 2.1.1, so it picks up the changes below. There is no change to this package's own code.

## [2.1.1] - 2026-12-14

### Fixed
- A rules file with one flag the SDK can't read, such as a flag with no published value (`"target": []`), no longer fails to load as a whole. That flag is treated as missing and every other flag is served.
- A flag with no target or no type is treated as missing: `SingleAsync()` serves your default and `AllAsync()` leaves it out. The same goes for a boolean, string or number flag with no value of its type, which was served as `false`, `""` or `0`, and for a rule or rollout with a missing part. A flag with no target threw `NullReferenceException` when read, and a flag with no type was taken to be a boolean.
- A rule with a negated comparer the SDK doesn't know, such as `not_sounds_like`, matched every context. It now matches none, and the rules after it still apply.
- A rollout percentage below 0 or above 100 no longer throws `ArgumentOutOfRangeException`. It is clamped, so below 0 includes nobody and above 100 includes every context with an identifier. `RolloutEvaluator.IsInBucket()` does the same.

## [Zenmanage.AspNetCore 2.1.0] - 2026-12-13

### Changed
- Rebuilt against Zenmanage 2.1.0, so it picks up the changes below. There is no change to this package's own code.

## [2.1.0] - 2026-12-13

### Added
- `FetchRulesException.StatusCode` holds the HTTP status that failed the request. It is `null` when there was no status, such as a network error.

### Fixed
- A rules request that answers 401, 403 or 404 is no longer retried. It is made once and the defaults are used. It was made 3 times on every evaluation while the rules could not be loaded. 429, 5xx and network errors still get 3 attempts.

## [Zenmanage.AspNetCore 2.0.2] - 2026-12-12

### Changed
- Rebuilt against Zenmanage 2.0.2, so it picks up the changes below. There is no change to this package's own code.

## [2.0.2] - 2026-12-12

### Fixed
- A slow usage endpoint no longer delays evaluations. `SingleAsync()` waited for its usage report, and no timeout was set, so one call could take minutes. Reports are now sent in the background, and each attempt is limited to 5 seconds.

### Changed
- `Dispose()` now waits up to 10 seconds for usage reports still being sent. Dispose the client when your application is done with it. A program that exits without doing so waits up to 5 seconds for them.
- At most 8 usage reports are sent at once and 10,000 can be waiting. Any more are dropped, so a stalled API can't use up your application's memory.
- Cancelling the token passed to `SingleAsync()` no longer cancels its usage report.

## [Zenmanage.AspNetCore 2.0.1] - 2026-12-11

### Changed
- Rebuilt against Zenmanage 2.0.1, so it picks up the fixes below. There is no change to this package's own code.

## [2.0.1] - 2026-12-11

### Security
- The API key is no longer sent when the rules file is downloaded from the CDN. Only requests to the API carry it. It is also no longer added to the `DefaultRequestHeaders` of an `HttpClient` you supply.

### Fixed
- A path on a custom API endpoint is no longer dropped. With the endpoint set to `http://host/prefix`, rules and usage requests now go to `http://host/prefix/v1/...` instead of `http://host/v1/...`, with or without a trailing slash. If your endpoint has a path the SDK was ignoring, remove it or make sure that path serves the API before upgrading.

## [Zenmanage.AspNetCore 2.0.0] - 2026-12-04

### Changed
- **Breaking:** rebuilt against Zenmanage 2.0.0. `Flag.AsString()` and `Flag.AsNumber()` no longer convert between flag types, and the client runtime mode is gone, so setting up the SDK with a client (`cli_`) or mobile (`mob_`) key now throws a `ConfigurationException`. See the Zenmanage 2.0.0 entry for the migration steps. This also brings its targeting rule fixes, which change which contexts some negated rules match. No code changes in this package.

## [2.0.0] - 2026-12-04

### Changed
- **Breaking:** `AsString()` and `AsNumber()` no longer convert between flag types. They return a value only for their own type: `AsString()` for a `String` flag and `AsNumber()` for a `Number` flag. Every other type now returns `""` from `AsString()` and `0` from `AsNumber()`. This is the cross-SDK coercion contract; the .NET SDK was the outlier. It needs a major version.
  - `AsString()` on a boolean flag returned `"true"` or `"false"`. It now returns `""`.
  - `AsString()` on a number flag returned the number as text. It now returns `""`.
  - `AsNumber()` on a boolean flag returned `1` or `0`. It now returns `0`.
  - `AsNumber()` on a string flag parsed the string, so `"42"` gave `42`. It now returns `0`.
  - To migrate, call the accessor that matches the flag's type, or use `IsEnabled()` for a boolean flag. Code that read a number flag with `AsString()`, or a numeric string flag with `AsNumber()`, must change the flag type or parse the value itself.
- The README coercion table now matches the code: `AsBool()` is `true` for every non-boolean flag, including `Json`, and the table shows `IsEnabled()`.

### Removed
- **Breaking:** the client runtime mode is gone, including the `RuntimeEnvironment` enum, `ConfigBuilder.WithRuntimeEnvironment()` and the `Config.RuntimeEnvironment` property. It never worked: the Zenmanage API accepts only server keys from the .NET SDK, so an app set up with a client key couldn't load its rules.
  - To migrate, delete the `WithRuntimeEnvironment()` call and use a server key (`srv_...`) in a server application.
  - `ConfigBuilder.Build()` and `new Zenmanage(config)` now throw a `ConfigurationException` for a client (`cli_`) or mobile (`mob_`) key, so a wrong key fails at setup.
  - Code that creates a `Config` with positional arguments must drop the runtime environment argument.

### Fixed
- `context` rules with `notequal` and more than one target matched contexts the rule lists. `notequal` now matches only a context that is none of the targets for its type, as `notin` already does.
- Negated targeting rules are now the exact opposite of their positive form. This changes which contexts some rules match:
  - Attribute `notin` matched when any value of the attribute was outside the list. It now matches only when no value is in the list, which includes an attribute that is present with no values.
  - `context` rules with `notequal` or `notin` did not match a context whose type none of the targets applies to, such as an organization when only users are listed. They now match it.
  - `context` and `segment` rules no longer match a context whose identifier is an empty string. A context without an identifier matches no `context` or `segment` rule.
- A `context` or `segment` rule with a target that can't be read, such as one with no `identifier`, no longer throws during evaluation. A `context` rule skips that target. A `segment` rule with an unreadable member matches nothing, whatever its operator, and a nested list counts as unreadable. A `segment` rule built in code with a value that is not a member list also matches nothing, where `notequal` and `notin` used to match.
- The source builds with the .NET 8 SDK again. The `Microsoft.SourceLink.GitHub` build-time dependency is removed from both packages, because the .NET SDK has Source Link built in.
- Apps that target .NET 8 no longer get "doesn't support net8.0" build warnings. `Zenmanage` now needs `Microsoft.Extensions.Logging.Abstractions` 8.0.3 or later, instead of 11.0.0 or later.

## [Zenmanage.AspNetCore 1.1.1] - 2026-11-29

### Changed
- Rebuilt against Zenmanage 1.2.1, so the `segment` rule fix in 1.2.1 reaches ASP.NET Core users. No code changes in this package.

## [1.2.1] - 2026-11-29

### Fixed
- `segment` rules with `notequal` matched members of the segment: with more than one member, every context passed. `notequal` and `notin` now match only contexts outside the segment, including when the segment is empty or has no member of the context's type. A rule whose member list is missing or can't be read matches nothing. `context` rules are unchanged.

## [Zenmanage.AspNetCore 1.1.0] - 2026-11-21

### Changed
- Updated the `Microsoft.SourceLink.GitHub` build-time dependency to 11.0.100 and rebuilt against Zenmanage 1.2.0. No code changes in this package.

## [1.2.0] - 2026-11-21

### Changed
- Updated `Microsoft.Extensions.Logging.Abstractions` to 11.0.0 and the `Microsoft.SourceLink.GitHub` build-time dependency to 11.0.100. No changes to the SDK's public API.
- Pinned GitHub Actions to commit SHAs. No SDK behavior changes.

## [Zenmanage.AspNetCore 1.0.2] - 2026-11-07

### Changed
- Updated the `Microsoft.SourceLink.GitHub` build-time dependency to 10.0.403. No code changes in this package.

## [Zenmanage.AspNetCore 1.0.1] - 2026-10-30

### Changed
- Rebuilt against Zenmanage 1.1.1, so the `Flag.AsBool()` fix in 1.1.1 reaches ASP.NET Core users. No code changes in this package.

## [1.1.1] - 2026-10-30

### Fixed
- `Flag.AsBool()` now returns `true` unconditionally for every non-boolean flag type (`number`, `string`, and `json`), matching the documented cross-SDK coercion contract. Previously only `json` fell through to `false`; `number`/`string` were already value-dependent (e.g. `0` or `""` incorrectly returned `false`) even before `json` support existed.

## [1.1.0] - 2026-09-25

### Added
- `json` flag type support: `Flag.AsJson()` returns the decoded value as a `System.Text.Json.JsonElement`, covering both JSON objects and JSON arrays. Inline defaults (`IDictionary`, `IEnumerable`, or `JsonElement` holding an object/array) and `DefaultsCollection.Add(key, JsonElement)` now produce a json-typed flag instead of a stringified fallback.

### Fixed
- A flag whose `type` this SDK version doesn't recognize (e.g. a type introduced on the wire after this SDK shipped) no longer throws and drops the *entire* rules payload — it now parses as `FlagType.Unknown` and is treated like a missing flag, falling back to the caller's default while the rest of the flags evaluate normally.

## [1.0.0] - 2026-09-20

First public release.

### Added
- Flag client with builder pattern, async/await API, ASP.NET Core middleware and dependency injection.
- `CacheException`, raised when a cache backend fails to read or write cached data.
- `IZenmanageClient`/`ApiClient` now implement `IDisposable`, disposing the underlying `HttpClient` only when the SDK created it itself.
- `DefaultsCollection.All()` for enumerating configured defaults.

### Fixed
- `FlagManager.AllAsync()`/`SingleAsync()` now fall back to configured defaults (inline or `DefaultsCollection`) when rule loading fails outright — previously the exception propagated straight through, unlike the PHP SDK's documented fallback contract.
- `AllAsync()` now merges in any `DefaultsCollection` keys missing from the loaded flag set, matching PHP's `all()`.
- Rule conditions with multiple clause values (e.g. `equal` against a list) now check every value instead of only the first — previously only `clauseValues[0]` was ever compared.
- `not_in` now matches when *any* attribute value is outside the configured list, matching the PHP SDK's aggregation semantics — previously it required *all* attribute values to be outside the list.
- Added the `regex` operator to the rule engine; it was previously unimplemented and always evaluated to `false`.
- The CDN rules URL returned by the API is now required to use HTTPS, matching the PHP SDK's fail-closed behavior.
- `ReportUsageAsync` now checks the HTTP response status and retries transient failures with backoff instead of silently treating any response (including 4xx/5xx) as success.
- `GetRulesAsync` no longer retries on a malformed/invalid rules response — it fails fast, matching PHP.
- Fixed `dotnet pack` failing for the `Zenmanage.AspNetCore` package (missing packaged README), and updated CI/release workflows to pack and publish both packages instead of only `Zenmanage`.

### Changed
- `SdkInfo.Version` (used in the SDK's client-agent header) is now derived from the assembly's informational version at runtime instead of a hand-maintained constant, so it can't drift from the version actually shipped on each release.
