using System.Security.Cryptography;
using System.Text;

namespace Zenmanage.Caching;

/// <summary>The key the rules are cached under.</summary>
internal static class RulesCacheKey
{
    /// <summary>
    /// Has the version of what this SDK saves. Raise it when an older release must not get what a newer one saves.
    /// 2.4.0 and earlier used other keys, which this release doesn't read, so the first load after an upgrade asks the
    /// API.
    /// </summary>
    private const string Prefix = "zenmanage_dotnet_rules_v1_";

    private const int HashLength = 16;

    /// <summary>
    /// A key for each environment, so several can share a cache. The token is a secret, so only a part of a digest of it
    /// is in the key.
    /// </summary>
    public static string For(string apiEndpoint, string environmentToken)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{apiEndpoint.TrimEnd('/')}|{environmentToken}"));
        return Prefix + Convert.ToHexString(digest).ToLowerInvariant()[..HashLength];
    }
}
