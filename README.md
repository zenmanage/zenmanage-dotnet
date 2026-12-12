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

This SDK is for server applications.

- Supported: server keys prefixed with `srv_`
- Not supported: client keys prefixed with `cli_` and mobile keys prefixed with `mob_`. Setting up the SDK with either one throws a `ConfigurationException`.

Don't ship a server key in an app that runs on your users' devices, such as a Blazor WebAssembly, .NET MAUI or desktop app. Anyone who has the app can extract it.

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

## Usage Reporting

Each `SingleAsync()` call reports that the flag was used. The report is sent in the background, so it never delays or fails an evaluation, and each attempt is limited to 5 seconds.

Dispose the client when your application is done with it. `Dispose()` waits up to 10 seconds for reports still being sent:

```csharp
using var zenmanage = new Zenmanage.Zenmanage(config);
```

A program that exits without disposing the client waits up to 5 seconds for them. A process that is killed loses them. Up to 10,000 reports can be waiting at once, and any more are dropped.

Turn reporting off with `WithUsageReporting(false)`.

## Running Tests

Building the source needs the .NET 8 SDK or later.

```bash
dotnet restore
dotnet test --collect:"XPlat Code Coverage"
```

## Examples

See [examples/README.md](examples/README.md) for the sample set:

- `simple-flags.cs`
- `context-based-flags.cs`
- `defaults.cs`
- `caching.cs`
- `ab-testing.cs`
- `percentage-rollouts.cs`
- `aspnet-core.cs`