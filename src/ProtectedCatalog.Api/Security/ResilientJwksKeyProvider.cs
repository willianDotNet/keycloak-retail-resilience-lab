using System.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ProtectedCatalog.Api.Configuration;
using ProtectedCatalog.Api.Observability;

namespace ProtectedCatalog.Api.Security;

public enum JwksCacheState
{
    Uninitialized,
    Fresh,
    StaleGrace,
    ExpiredUnavailable
}

public sealed record JwksStatusSnapshot(
    JwksCacheState State,
    int CachedKeyCount,
    DateTimeOffset? LastSuccessUtc,
    DateTimeOffset? LastAttemptUtc,
    string? LastError,
    double? CacheAgeSeconds,
    double GraceRemainingSeconds);

public sealed class ResilientJwksKeyProvider
{
    public const string HttpClientName = "JwksClient";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<AuthOptions> _optionsMonitor;
    private readonly TimeProvider _timeProvider;
    private readonly DevRsaKeyMaterial? _devKeyMaterial;
    private readonly ILogger<ResilientJwksKeyProvider> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private IReadOnlyList<SecurityKey> _cachedRemoteKeys = [];
    private DateTimeOffset? _lastSuccessUtc;
    private DateTimeOffset? _lastAttemptUtc;
    private string? _lastError;
    private JwksCacheState _state = JwksCacheState.Uninitialized;

    public ResilientJwksKeyProvider(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<AuthOptions> optionsMonitor,
        ILogger<ResilientJwksKeyProvider> logger,
        TimeProvider? timeProvider = null,
        DevRsaKeyMaterial? devKeyMaterial = null)
    {
        _httpClientFactory = httpClientFactory;
        _optionsMonitor = optionsMonitor;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _devKeyMaterial = devKeyMaterial;
    }

    public async Task EnsureKeysFreshAsync(CancellationToken cancellationToken = default)
    {
        var opts = _optionsMonitor.CurrentValue;
        var now = _timeProvider.GetUtcNow();

        if (string.IsNullOrWhiteSpace(opts.JwksEndpoint))
        {
            if (opts.IncludeDevKeyInValidation && _devKeyMaterial is not null)
            {
                _state = JwksCacheState.Fresh;
                _lastSuccessUtc ??= now;
            }
            return;
        }

        if (_lastSuccessUtc.HasValue && (now - _lastSuccessUtc.Value).TotalSeconds < opts.JwksCacheTtlSeconds)
        {
            _state = JwksCacheState.Fresh;
            return;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (_lastSuccessUtc.HasValue && (now - _lastSuccessUtc.Value).TotalSeconds < opts.JwksCacheTtlSeconds)
            {
                _state = JwksCacheState.Fresh;
                return;
            }

            await RefreshFromRemoteLockedAsync(opts, now, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public IEnumerable<SecurityKey> ResolveSigningKeys(string? kid)
    {
        var opts = _optionsMonitor.CurrentValue;
        var now = _timeProvider.GetUtcNow();
        var result = new List<SecurityKey>();

        var state = EvaluateState(opts, now);

        if (state is JwksCacheState.Fresh or JwksCacheState.StaleGrace)
        {
            foreach (var key in _cachedRemoteKeys)
            {
                if (string.IsNullOrEmpty(kid) || string.Equals(key.KeyId, kid, StringComparison.Ordinal))
                {
                    result.Add(key);
                }
            }
        }

        if (opts.IncludeDevKeyInValidation && _devKeyMaterial is not null)
        {
            if (string.IsNullOrEmpty(kid) || string.Equals(_devKeyMaterial.SigningKey.KeyId, kid, StringComparison.Ordinal))
            {
                result.Add(_devKeyMaterial.SigningKey);
            }
        }

        return result;
    }

    public JwksStatusSnapshot GetStatus()
    {
        var opts = _optionsMonitor.CurrentValue;
        var now = _timeProvider.GetUtcNow();
        var state = EvaluateState(opts, now);

        double? ageSeconds = _lastSuccessUtc.HasValue
            ? Math.Max(0, (now - _lastSuccessUtc.Value).TotalSeconds)
            : null;

        var totalWindow = opts.JwksCacheTtlSeconds + opts.JwksStaleGraceSeconds;
        var graceRemaining = _lastSuccessUtc.HasValue
            ? Math.Max(0, totalWindow - (now - _lastSuccessUtc.Value).TotalSeconds)
            : 0;

        var keyCount = _cachedRemoteKeys.Count + (opts.IncludeDevKeyInValidation && _devKeyMaterial is not null ? 1 : 0);

        return new JwksStatusSnapshot(
            state,
            keyCount,
            _lastSuccessUtc,
            _lastAttemptUtc,
            _lastError,
            ageSeconds,
            graceRemaining);
    }

    private JwksCacheState EvaluateState(AuthOptions opts, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(opts.JwksEndpoint))
        {
            return opts.IncludeDevKeyInValidation && _devKeyMaterial is not null
                ? JwksCacheState.Fresh
                : JwksCacheState.Uninitialized;
        }

        if (!_lastSuccessUtc.HasValue)
        {
            return JwksCacheState.Uninitialized;
        }

        var elapsed = (now - _lastSuccessUtc.Value).TotalSeconds;
        if (elapsed < opts.JwksCacheTtlSeconds)
        {
            _state = JwksCacheState.Fresh;
            return _state;
        }

        if (elapsed <= opts.JwksCacheTtlSeconds + opts.JwksStaleGraceSeconds)
        {
            _state = JwksCacheState.StaleGrace;
            return _state;
        }

        _state = JwksCacheState.ExpiredUnavailable;
        return _state;
    }

    private async Task RefreshFromRemoteLockedAsync(
        AuthOptions opts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var activity = Telemetry.ActivitySource.StartActivity("jwks.refresh");
        activity?.SetTag("jwks.endpoint", opts.JwksEndpoint);
        _lastAttemptUtc = now;

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(Math.Max(1, opts.JwksFetchTimeoutSeconds));

            using var response = await client.GetAsync(opts.JwksEndpoint, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var jwks = new JsonWebKeySet(payload);
            var keys = jwks.GetSigningKeys().ToList();

            if (keys.Count == 0)
            {
                throw new InvalidOperationException("JWKS endpoint returned zero signing keys.");
            }

            _cachedRemoteKeys = keys;
            _lastSuccessUtc = now;
            _lastError = null;
            _state = JwksCacheState.Fresh;

            Telemetry.JwksRefreshTotal.Add(1, new KeyValuePair<string, object?>("result", "success"));
            activity?.SetTag("jwks.key_count", keys.Count);
            activity?.SetTag("jwks.state", "fresh");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _lastError = ex.Message;
            var fallbackState = EvaluateState(opts, now);

            Telemetry.JwksRefreshTotal.Add(1, new KeyValuePair<string, object?>("result", fallbackState == JwksCacheState.StaleGrace ? "stale_grace" : "failed"));
            activity?.SetTag("jwks.state", fallbackState.ToString());
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);

            if (fallbackState == JwksCacheState.StaleGrace)
            {
                _logger.LogWarning(
                    ex,
                    "JWKS refresh failed ({Endpoint}); serving cached keys inside stale-while-revalidate grace window.",
                    opts.JwksEndpoint);
            }
            else
            {
                _logger.LogError(
                    ex,
                    "JWKS refresh failed ({Endpoint}) and stale grace window is unavailable/expired; failing closed.",
                    opts.JwksEndpoint);
            }
        }
    }
}
