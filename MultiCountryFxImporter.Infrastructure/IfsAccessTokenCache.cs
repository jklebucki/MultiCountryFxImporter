using System.Collections.Concurrent;

namespace MultiCountryFxImporter.Infrastructure;

/// <summary>In-memory cache of OAuth2 access tokens per environment (register as a singleton).</summary>
public sealed class IfsAccessTokenCache
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> _tokens = new(StringComparer.Ordinal);

    public bool TryGet(string key, out string token)
    {
        if (_tokens.TryGetValue(key, out var entry) && entry.ExpiresAt - RefreshMargin > DateTimeOffset.UtcNow)
        {
            token = entry.Token;
            return true;
        }

        token = string.Empty;
        return false;
    }

    public void Set(string key, string token, TimeSpan lifetime) => _tokens[key] = (token, DateTimeOffset.UtcNow + lifetime);

    public void Invalidate(string key) => _tokens.TryRemove(key, out _);
}
