namespace Zenmanage.Tests.Helpers;

/// <summary>
/// A test that needs the Redis whose configuration is in <c>ZENMANAGE_TEST_REDIS</c>. Skipped without it, except in CI,
/// where it fails.
/// </summary>
internal sealed class RedisFactAttribute : FactAttribute
{
    public const string Variable = "ZENMANAGE_TEST_REDIS";

    public RedisFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")))
        {
            Skip = $"{Variable} is not set";
        }
    }

    public static string Configuration
        => Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } configuration
            ? configuration
            : throw new InvalidOperationException($"{Variable} is not set");
}
