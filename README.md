# Zenmanage .NET SDK

[![CI](https://github.com/zenmanage/zenmanage-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/zenmanage/zenmanage-dotnet/actions/workflows/ci.yml) [![Version](https://img.shields.io/nuget/v/Zenmanage)](https://www.nuget.org/packages/Zenmanage) [![License](https://img.shields.io/github/license/zenmanage/zenmanage-dotnet)](LICENSE) [![Codacy Badge](https://app.codacy.com/project/badge/Grade/5e9dda89b0e44fd2a1ffb7f4032a88be)](https://app.codacy.com/gh/zenmanage/zenmanage-dotnet/dashboard?utm_source=gh&utm_medium=referral&utm_content=&utm_campaign=Badge_grade)

Add feature flags to your .NET applications in minutes. Control feature rollouts, A/B tests, and configuration values without deploying code.

## Why Zenmanage?

- Fast local rule evaluation after rules are cached.
- Target users, organizations, and custom segments with context-aware rules.
- Roll out features safely with deterministic percentage bucketing.
- Use inline defaults or reusable defaults collections to avoid brittle code paths.
- Package layout and metadata are ready for public NuGet publishing.

## Requirements

- .NET 8.0+

## Installation

```bash
dotnet add package Zenmanage
```

## Key Compatibility

The key depends on where your application runs:

| Your app runs on | Mode | Keys |
|---|---|---|
| A server you control, such as ASP.NET Core | `RuntimeEnvironment.Server`, the default | Server keys, prefixed with `srv_` |
| A user's device, such as a Blazor WebAssembly, .NET MAUI or desktop app | `RuntimeEnvironment.Client` | Client keys, prefixed with `cli_`, and mobile keys, prefixed with `mob_` |

Setting up the SDK with a key that doesn't fit the mode throws a `ConfigurationException`.

**Don't ship a server key in an app that runs on your users' devices.** Anyone who has the app can extract it, and it reads every flag in the environment. A client or mobile key reads only the flags you made available to client or mobile apps.

```csharp
var zenmanage = new Zenmanage.Zenmanage(
    ConfigBuilder.Create()
        .WithRuntimeEnvironment(RuntimeEnvironment.Client)
        .WithEnvironmentToken("cli_your_client_key_here")
        .Build());
```

## Get Started

```csharp
using Zenmanage;

using var zenmanage = new Zenmanage.Zenmanage(
    ConfigBuilder.Create()
        .WithEnvironmentToken("srv_your_server_key_here")
        .Build());

var flag = await zenmanage.Flags().SingleAsync("new-dashboard");

if (flag.IsEnabled())
{
    Console.WriteLine("Render the new dashboard");
}
else
{
    Console.WriteLine("Render the classic dashboard");
}
```

## Common Use Cases

### Gradual Rollouts

```csharp
using Zenmanage.Contexting;

var context = Context.Single("user", "user-123", "Jane Doe");

var rolloutFlag = await zenmanage.Flags()
    .WithContext(context)
    .SingleAsync("beta-program");

if (rolloutFlag.IsEnabled())
{
    Console.WriteLine("User is part of the beta rollout");
}
```

### A/B Testing

```csharp
using Zenmanage.Contexting;

var context = new Context(
    "user",
    name: "Jane Doe",
    identifier: "user-123",
    attributes: new[]
    {
        new Attribute("country", new[] { "US" }),
        new Attribute("plan", new[] { "premium" })
    });

var variant = await zenmanage.Flags()
    .WithContext(context)
    .SingleAsync("checkout-flow", "control");

Console.WriteLine($"Variant: {variant.AsString()}");
```

### Defaults

```csharp
using Zenmanage.Defaults;

var defaults = new DefaultsCollection()
    .Add("new-ui", true)
    .Add("api-version", "v2")
    .Add("max-items", 100);

var flag = await zenmanage.Flags()
    .WithDefaults(defaults)
    .SingleAsync("new-ui");

Console.WriteLine(flag.IsEnabled());
```

### Json Flags

```csharp
var config = await zenmanage.Flags().SingleAsync("checkout-config", new Dictionary<string, object>
{
    ["maxRetries"] = 3,
    ["providers"] = new[] { "stripe", "paypal" }
});

var maxRetries = config.AsJson().GetProperty("maxRetries").GetInt32();
```

A json default can be an inline `IDictionary`/`IEnumerable` (list, array, etc.), a
`System.Text.Json.JsonElement`, or registered on a `DefaultsCollection` via
`Add(key, JsonElement)`.

In an app that is compiled ahead of time, such as with Native AOT or on iOS, a dictionary or list can hold
only simple values and other dictionaries and lists, not objects of a class of your own.

### Filesystem Caching

```csharp
using Zenmanage.Caching;

var sdk = new Zenmanage.Zenmanage(
    ConfigBuilder.Create()
        .WithEnvironmentToken("srv_your_server_key_here")
        .WithCacheBackend(CacheBackend.Filesystem)
        .WithCacheDirectory(Path.Combine(AppContext.BaseDirectory, ".zenmanage-cache"))
        .Build());
```

### ASP.NET Core Registration

```csharp
using Zenmanage;
using Zenmanage.Caching;

builder.Services.AddSingleton(sp => new Zenmanage.Zenmanage(
    ConfigBuilder.Create()
        .WithEnvironmentToken(builder.Configuration["Zenmanage:EnvironmentToken"]!)
        .WithCacheBackend(CacheBackend.Memory)
        .Build()));
```

### Shared Cache with Redis

When your app runs on several servers, or in several processes, they can share one copy of the rules. The first one saves them, and the others read them instead of asking the API. An app that restarts while the API can't be reached starts with them too.

The `Zenmanage.AspNetCore` package keeps the rules in the `IDistributedCache` of your app. For Redis, that is Microsoft's provider:

```bash
dotnet add package Zenmanage.AspNetCore
dotnet add package Microsoft.Extensions.Caching.StackExchangeRedis
```

```csharp
using Microsoft.Extensions.Caching.Distributed;
using Zenmanage.AspNetCore;

builder.Services.AddStackExchangeRedisCache(options =>
    options.Configuration = builder.Configuration.GetConnectionString("Redis"));

builder.Services.AddZenmanage((services, options) => options
    .WithEnvironmentToken(builder.Configuration["Zenmanage:EnvironmentToken"]!)
    .WithDistributedCache(services.GetRequiredService<IDistributedCache>()));
```

This `AddZenmanage()` registers an `IZenmanageClient`, and an `IFlagManager` for each request. Any other `IDistributedCache` works the same way, such as the one for SQL Server.

- Each environment has its own key, so several environments and apps can use one Redis. `WithDistributedCache(cache, "my-app:")` puts a prefix in front of the key.
- Each process also keeps the rules in memory until the cache TTL is over. Rules that one process loads with `RefreshRulesAsync()` reach the others when their TTL ends, not at once. For a faster update, set a shorter TTL with `WithCacheTtl()`. Most reloads then only read the cache.
- When Redis is down or doesn't answer, flags still evaluate, with rules from the API. The call that loads the rules can wait up to 10 seconds for Redis first. Calls that already have rules in memory don't wait.
- `ClearAsync()` on a `DistributedRulesCache` removes only the entries that object has read or written.

### Blazor WebAssembly

Use client mode, with a client key. Register one client for the app in `Program.cs`:

```csharp
using Zenmanage;

builder.Services.AddSingleton(_ => new Zenmanage.Zenmanage(
    ConfigBuilder.Create()
        .WithRuntimeEnvironment(RuntimeEnvironment.Client)
        .WithEnvironmentToken("cli_your_client_key_here")
        .Build()));
```

Then inject it into a component with `@inject Zenmanage.Zenmanage Zenmanage`.

The rules are cached in memory, so a page reload fetches them again. To start with the last rules while the API can't be reached, keep them in the browser's storage with a cache of your own:

```csharp
using Microsoft.JSInterop;
using Zenmanage.Caching;

public sealed class LocalStorageCache(IJSRuntime js) : IZenmanageCache
{
    // Every app on the same address shares localStorage. Use another prefix for each app.
    private const string Prefix = "my-app:";

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        => await js.InvokeAsync<string?>("localStorage.getItem", cancellationToken, Prefix + key);

    public async Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default)
        => await js.InvokeVoidAsync("localStorage.setItem", cancellationToken, Prefix + key, value);

    public async Task<bool> HasAsync(string key, CancellationToken cancellationToken = default)
        => await GetAsync(key, cancellationToken) is not null;

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        => await js.InvokeVoidAsync("localStorage.removeItem", cancellationToken, Prefix + key);

    // The SDK doesn't call this, and localStorage.clear would remove what the rest of your app keeps there.
    public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
```

Pass it to the builder with `.WithCache(new LocalStorageCache(services.GetRequiredService<IJSRuntime>()))`. `CacheBackend.Filesystem` is no use in a browser, because its files are gone after a reload.

Components of a Blazor Server app run on your server, so they use server mode and a server key.

### .NET MAUI and Desktop Apps

Use client mode, with a mobile key (`mob_`) or a client key (`cli_`). Give the filesystem cache a folder of the app's own, so the app starts with the last rules when there is no connection:

```csharp
using Zenmanage;
using Zenmanage.Caching;

// MauiProgram.cs
builder.Services.AddSingleton(_ => new Zenmanage.Zenmanage(
    ConfigBuilder.Create()
        .WithRuntimeEnvironment(RuntimeEnvironment.Client)
        .WithEnvironmentToken("mob_your_mobile_key_here")
        .WithCacheBackend(CacheBackend.Filesystem)
        .WithCacheDirectory(Path.Combine(FileSystem.CacheDirectory, "zenmanage"))
        .Build()));
```

In a WPF, Windows Forms, WinUI or Avalonia app, use a folder under `Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)`.

A phone can end an app in the background without disposing anything, and usage reports still being sent are lost. Start sending them when the app goes to the background:

```csharp
// App.xaml.cs
protected override async void OnSleep() => await zenmanage.FlushUsageAsync();
```

MAUI doesn't wait for `OnSleep`. The reports have the few seconds the system gives an app before it suspends it, which is normally enough. On iOS, you can ask for longer with `UIApplication.SharedApplication.BeginBackgroundTask`, and end that task when `FlushUsageAsync()` returns. A lost report only affects usage figures, never flag values.

On the UI thread, close the client with `await zenmanage.DisposeAsync()`. `Dispose()` can block it for up to 10 seconds when the connection is bad.

## Value Types & Cross-Type Coercion

A flag's type is one of `Boolean`, `String`, `Number`, or `Json`. Each has a matching accessor (`AsBool()`, `AsString()`, `AsNumber()`, `AsJson()`), plus `IsEnabled()` for boolean flags specifically.

**`AsJson()`** returns the decoded value as a `System.Text.Json.JsonElement`, covering both JSON objects and JSON arrays.

**Calling the "wrong" accessor for a flag's type never throws.** Each accessor recognizes only its own type and returns a safe zero value for every other one. It never converts between types:

| Called on → Flag type ↓ | `AsBool()` | `AsString()` | `AsNumber()` | `AsJson()` | `IsEnabled()` |
|---|---|---|---|---|---|
| `Boolean` | the bool | `""` | `0` | empty array | the bool |
| `String` | `true` | the string | `0` | empty array | `false` |
| `Number` | `true` | `""` | the number | empty array | `false` |
| `Json` | `true` | `""` | `0` | the decoded value | `false` |

A string flag set to `"42"` gives `AsNumber()` `0`, and a number flag set to `1500` gives `AsString()` `""`.

`AsBool()` returns `true` for every non-boolean type, whatever the value: a number flag set to `0`, a string flag set to `""` and a string flag set to `"false"` are all `true`. To ask whether a boolean flag is on, use `IsEnabled()`. It returns `false` for every non-boolean flag.

A `Json` flag whose decoded value isn't itself an object or array (a bare JSON scalar such as `5` or `"x"`, which the API allows but which real flags won't normally use) makes `AsJson()` return an empty array too — the same safe-zero-value fallback as calling it on a non-json flag, rather than wrapping the scalar or throwing.

**Default values** passed to `SingleAsync(key, defaultValue)` or `DefaultsCollection` are typed from the .NET value itself: an `IDictionary`, an `IEnumerable` (excluding `string`), or a `JsonElement` holding an object/array becomes a `Json`-typed flag (not a stringified fallback), so `AsJson()` on a missing flag with such a default returns that value unchanged.

## Configuration

```csharp
using Zenmanage;
using Zenmanage.Caching;

var config = ConfigBuilder.Create()
    .WithEnvironmentToken("srv_your_server_key_here")
    .WithCacheTtl(3600)
    .WithCacheBackend(CacheBackend.Memory)
    .WithUsageReporting(true)
    .WithApiEndpoint("https://api.zenmanage.com")
    .Build();
```

Supported environment variables:

- `ZENMANAGE_ENVIRONMENT_TOKEN`
- `ZENMANAGE_CACHE_TTL`
- `ZENMANAGE_CACHE_BACKEND`
- `ZENMANAGE_CACHE_DIR`
- `ZENMANAGE_ENABLE_USAGE_REPORTING`
- `ZENMANAGE_API_ENDPOINT`

`WithCacheTtl()` is in seconds, an hour unless you set it. With 0, rules in memory never expire by themselves, and a new process asks the API first.

The cache backends are:

- `Memory`: the default. It is empty after a restart.
- `Filesystem`: survives a restart. Several processes can share a directory.
- `Null`: nothing is saved. The rules stay in memory, and each new process loads them from the API.

In ASP.NET Core, the rules can also be in Redis or another `IDistributedCache`. See [Shared Cache with Redis](#shared-cache-with-redis).

`WithCache()` takes an `IZenmanageCache` of your own. See [What the Cache Keeps](#what-the-cache-keeps) for what it gets.

## Loading the Rules

The first evaluation loads the rules, and the first one after the cache TTL loads them again. Rules that come from the cache are used for the rest of their TTL.

The call that starts a load waits until it is done. During a reload, all other calls use the old rules and don't wait. There is never more than one load at a time.

A flag manager and every copy made from it with `WithContext()` or `WithDefaults()` share the rules, so one load or refresh serves them all. That includes the `IFlagManager` of each ASP.NET Core request.

`RefreshRulesAsync()` always asks the API, with a request made after you called it. If a load is in progress, it waits for that one first. Calls that wait at the same time share one request.

```csharp
await zenmanage.Flags().RefreshRulesAsync();
```

### When the API Can't Be Reached

- Flags keep the values they had. If there are no rules yet, `SingleAsync()` serves your default and `AllAsync()` returns the entries of your `DefaultsCollection`. Only `SingleAsync()` for a flag with no default throws `EvaluationException`, as it does for any missing flag. Its message says why the rules failed to load, and `InnerException` is that error.
- After a failed load, no evaluation asks the API again for 30 seconds, or for the cache TTL if that is shorter. `RefreshRulesAsync()` doesn't wait. If it fails it throws `FetchRulesException`, or `InvalidRulesException` for an answer that isn't a rules file. Your flags keep the rules they had, and the 30 seconds start again.
- Each failed load logs one warning to your `ILogger`. It gives the reason, and says if the old rules or your defaults are served. Each of its attempts also logs `Failed to fetch rules`.
- An application that restarts uses the rules it last saved, also if they are older than the cache TTL. The API is still asked first. This needs a cache that survives a restart, such as `Filesystem` or Redis.
- The call that tries again waits for the result. If the API accepts connections but never answers, that takes about 30 seconds: three tries of 10 seconds.

### Cancellation

A load belongs to no single caller. If you cancel the token you passed, your call stops waiting at once with `OperationCanceledException`, and the load goes on for the other callers and for the next call. That is not a failed load: nothing is logged and there is no wait. A token that is already cancelled starts no load, and an evaluation that has rules in memory still uses them.

The load doesn't see the `AsyncLocal` values of the call that started it, such as the current `HttpContext` or `Activity`. A custom cache, a logger or an `HttpClient` handler can't rely on them.

After `Dispose()`, flags keep serving the rules they have, or your defaults. If the SDK made its own `HttpClient`, calls that were waiting for a load return at once. One that you supplied with `WithHttpClientFactory()` stays yours to dispose, and a load that uses it goes on.

### What the Cache Keeps

The cache keeps the rules for 30 days past the TTL, for a restart while the API can't be reached. A custom `IZenmanageCache` gets that longer time as the `ttlSeconds` of `SetAsync()`. It doesn't have to check how old the rules are, because the entry says when the API was asked for them, in the field `zenmanage_asked_at`. An entry without that field, such as a file you put there yourself, counts as new.

**Memcached reads a lifetime of more than 30 days as a date**, and the entry is gone at once. If your cache calls Memcached, pass it the current Unix time plus `ttlSeconds`.

The rules are cached under the key `zenmanage_dotnet_rules_v1_<hash>`. The hash is the first 16 characters of the SHA-256 of the API endpoint, a `|` and the environment token, in lowercase hex. So each environment has its own entry, and a server key and a client key never share one. The token itself is not in the key.

Version 2.4.0 and earlier used `zenmanage_rules_v3`, `zenmanage_rules_v3_client`, `zenmanage_rules_v2` or `zenmanage_rules`. The SDK doesn't read or delete those entries, so the first load after upgrading asks the API.

When several processes share a cache, a slow load in one of them doesn't put older rules back over newer ones that another has saved. The SDK checks just before it saves, without a lock, so two that save at the same moment can still end with the older rules until the next load.

A cache that throws, or that takes longer than 10 seconds, doesn't break an evaluation. The SDK logs a warning and goes on without it. If reading the cache fails, saving the rules of that load only gets what is left of the 10 seconds. It can't stop a cache that blocks its thread instead of returning a task, so give a synchronous client a time limit of its own. A cache or `ILogger` that evaluates a flag while the rules are being loaded gets the old rules, or your default. If it calls `RefreshRulesAsync()` then, that throws. The SDK recognizes such a call by the `ExecutionContext`, so a cache or logger must not wait for one that it makes where that doesn't flow, such as on a thread of its own.

## Usage Reporting

Each `SingleAsync()` call reports that the flag was used. `AllAsync()` reports nothing itself. Each flag it returns reports once, the first time you read its value with `IsEnabled()`, `GetValue()` or one of the `As` methods.

The report is sent in the background, so it never delays or fails an evaluation, and each attempt is limited to 5 seconds.

Dispose the client when your application is done with it. `Dispose()` waits up to 10 seconds for reports still being sent:

```csharp
using var zenmanage = new Zenmanage.Zenmanage(config);
```

`DisposeAsync()` does the same without blocking the thread. Use it on the UI thread of an app. A browser can't block its only thread, so in Blazor WebAssembly `Dispose()` returns at once and the reports go on in the background.

`FlushUsageAsync()` waits for the reports being sent now, also up to 10 seconds, and the client goes on working. Use it when an app goes to the background.

A program that exits without disposing the client waits up to 5 seconds for them. A process that is killed loses them. Up to 10,000 reports can be waiting at once, and any more are dropped.

Turn reporting off with `WithUsageReporting(false)`.

## Running Tests

Building the source needs the .NET 8 SDK or later.

```bash
dotnet restore
dotnet test --collect:"XPlat Code Coverage"
```

The tests of the shared cache need a Redis, and are skipped without one. Set `ZENMANAGE_TEST_REDIS` to its configuration, such as `localhost:6379`, to run them.

## Examples

See [examples/README.md](examples/README.md) for the sample set:

- `simple-flags.cs`
- `context-based-flags.cs`
- `defaults.cs`
- `caching.cs`
- `ab-testing.cs`
- `percentage-rollouts.cs`
- `aspnet-core.cs`