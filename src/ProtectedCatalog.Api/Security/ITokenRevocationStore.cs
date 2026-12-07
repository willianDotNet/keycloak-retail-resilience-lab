using System.Collections.Concurrent;

namespace ProtectedCatalog.Api.Security;

public interface ITokenRevocationStore
{
    void RevokeToken(string jti, DateTimeOffset expiresAt);
    void RevokeSession(string sessionId, DateTimeOffset expiresAt);
    bool IsRevoked(string? jti, string? sessionId);
    int ActiveRevocationsCount { get; }
}

public sealed class InMemoryTokenRevocationStore : ITokenRevocationStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedSessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryTokenRevocationStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void RevokeToken(string jti, DateTimeOffset expiresAt)
    {
        if (string.IsNullOrWhiteSpace(jti)) return;
        _revokedTokens[jti] = expiresAt;
        CleanupExpired();
    }

    public void RevokeSession(string sessionId, DateTimeOffset expiresAt)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _revokedSessions[sessionId] = expiresAt;
        CleanupExpired();
    }

    public bool IsRevoked(string? jti, string? sessionId)
    {
        var now = _timeProvider.GetUtcNow();
        if (!string.IsNullOrWhiteSpace(jti) &&
            _revokedTokens.TryGetValue(jti, out var tokenExp) &&
            tokenExp > now)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(sessionId) &&
            _revokedSessions.TryGetValue(sessionId, out var sessionExp) &&
            sessionExp > now)
        {
            return true;
        }

        return false;
    }

    public int ActiveRevocationsCount
    {
        get
        {
            CleanupExpired();
            return _revokedTokens.Count + _revokedSessions.Count;
        }
    }

    private void CleanupExpired()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var kv in _revokedTokens)
        {
            if (kv.Value <= now) _revokedTokens.TryRemove(kv.Key, out _);
        }

        foreach (var kv in _revokedSessions)
        {
            if (kv.Value <= now) _revokedSessions.TryRemove(kv.Key, out _);
        }
    }
}
