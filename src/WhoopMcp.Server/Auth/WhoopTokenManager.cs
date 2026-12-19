using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using WhoopMcp.Server.Caching;
using WhoopMcp.Server.Options;

namespace WhoopMcp.Server.Auth;

/// <summary>Thrown when there is no usable WHOOP session; message tells the user how to log in.</summary>
public sealed class WhoopNotAuthenticatedException(string loginUrl, string reason)
    : Exception($"{reason} Open {loginUrl} in a browser to connect your WHOOP account.")
{
    public string LoginUrl { get; } = loginUrl;
}

public sealed record AuthStatus(bool Connected, string? Scope, DateTimeOffset? AccessTokenExpiresAt, bool HasRefreshToken, string LoginUrl);

public interface IWhoopTokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken ct = default);

    /// <summary>Called after a 401: refreshes unless another caller already replaced <paramref name="rejectedAccessToken"/>.</summary>
    Task<string> RefreshAfterRejectionAsync(string rejectedAccessToken, CancellationToken ct = default);
}

public sealed class WhoopTokenManager(
    HttpClient http,
    ITokenStore store,
    WhoopOptions options,
    TimeProvider time,
    ILogger<WhoopTokenManager> logger,
    IWhoopCache? cache = null) : IWhoopTokenProvider
{
    private static readonly TimeSpan ExpirySkew = TimeSpan.FromSeconds(60);
    private readonly IWhoopCache _cache = cache ?? DisabledCache.Instance;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // ---------- Authorization code flow ----------

    /// <summary>WHOOP requires an 8-character state value.</summary>
    public static string NewState()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return RandomNumberGenerator.GetString(alphabet, 8);
    }

    public string BuildAuthorizeUrl(string state) =>
        QueryHelpers.AddQueryString(WhoopOptions.AuthorizeUrl, new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = options.ClientId,
            ["redirect_uri"] = options.RedirectUri,
            ["scope"] = string.Join(' ', WhoopOptions.Scopes),
            ["state"] = state,
        });

    public async Task ExchangeCodeAsync(string code, CancellationToken ct = default)
    {
        var tokens = await RequestTokensAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = options.RedirectUri,
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
        }, previousRefreshToken: null, ct);
        // The new login may be a different account: give it its own cache and drop the old one.
        var previous = await store.LoadAsync(ct);
        await store.SaveAsync(tokens with { CacheId = NewCacheId() }, ct);
        await _cache.PurgeAccountAsync(previous?.CacheId);
        logger.LogInformation("WHOOP account connected; scopes: {Scope}", tokens.Scope);
    }

    // ---------- Access token retrieval ----------

    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
    {
        var tokens = await store.LoadAsync(ct)
            ?? throw NotAuthenticated("No WHOOP account is connected.");
        if (IsFresh(tokens)) return tokens.AccessToken;
        return await RefreshAsync(tokens.AccessToken, ct);
    }

    public Task<string> RefreshAfterRejectionAsync(string rejectedAccessToken, CancellationToken ct = default) =>
        RefreshAsync(rejectedAccessToken, ct);

    public async Task<AuthStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var t = await store.LoadAsync(ct);
        return new AuthStatus(t is not null, t?.Scope, t?.ExpiresAt, !string.IsNullOrEmpty(t?.RefreshToken), options.LoginUrl);
    }

    /// <returns>false if cached health data could not be deleted and will remain until it expires.</returns>
    public async Task<bool> DisconnectAsync(CancellationToken ct = default)
    {
        var tokens = await store.LoadAsync(ct);
        await store.ClearAsync(ct);
        return await _cache.PurgeAccountAsync(tokens?.CacheId);
    }

    private static string NewCacheId() => Guid.NewGuid().ToString("N");

    private bool IsFresh(WhoopTokens t) => t.ExpiresAt - ExpirySkew > time.GetUtcNow();

    private async Task<string> RefreshAsync(string staleAccessToken, CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            await using var _ = await store.AcquireRefreshLockAsync(ct);

            // Re-read inside the lock: someone (this process or another container) may have refreshed already.
            var current = await store.LoadAsync(ct)
                ?? throw NotAuthenticated("No WHOOP account is connected.");
            if (current.AccessToken != staleAccessToken && IsFresh(current))
                return current.AccessToken;

            if (string.IsNullOrEmpty(current.RefreshToken))
                throw NotAuthenticated("The WHOOP access token expired and no refresh token is stored.");

            WhoopTokens refreshed;
            try
            {
                refreshed = (await RequestTokensAsync(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = current.RefreshToken,
                    ["client_id"] = options.ClientId,
                    ["client_secret"] = options.ClientSecret,
                    ["scope"] = "offline",
                }, current.RefreshToken, ct)) with { CacheId = current.CacheId ?? NewCacheId() };
            }
            catch (TokenEndpointException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                logger.LogWarning("WHOOP rejected the refresh token ({Status}); clearing stored session.", (int)ex.StatusCode);
                await store.ClearAsync(ct);
                await _cache.PurgeAccountAsync(current.CacheId);
                throw NotAuthenticated("The WHOOP session expired or was revoked.");
            }

            // Persist immediately: the old refresh token is now invalid.
            await store.SaveAsync(refreshed, ct);
            logger.LogInformation("Refreshed WHOOP access token; expires {ExpiresAt:o}", refreshed.ExpiresAt);
            return refreshed.AccessToken;
        }
        finally { _refreshGate.Release(); }
    }

    private async Task<WhoopTokens> RequestTokensAsync(
        Dictionary<string, string> form, string? previousRefreshToken, CancellationToken ct)
    {
        if (!options.HasClientCredentials)
            throw new InvalidOperationException("WHOOP_CLIENT_ID and WHOOP_CLIENT_SECRET must be configured.");

        using var resp = await http.PostAsync(WhoopOptions.TokenUrl, new FormUrlEncodedContent(form), ct);
        if (!resp.IsSuccessStatusCode)
        {
            // Never log the body verbatim; it may echo credentials.
            throw new TokenEndpointException(resp.StatusCode);
        }
        var body = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct)
            ?? throw new TokenEndpointException(resp.StatusCode);
        return new WhoopTokens(
            body.AccessToken,
            body.RefreshToken ?? previousRefreshToken,
            time.GetUtcNow().AddSeconds(body.ExpiresIn > 0 ? body.ExpiresIn : 3600),
            body.Scope);
    }

    private WhoopNotAuthenticatedException NotAuthenticated(string reason) => new(options.LoginUrl, reason);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("scope")] string? Scope,
        [property: JsonPropertyName("token_type")] string? TokenType);
}

public sealed class TokenEndpointException(HttpStatusCode statusCode)
    : Exception($"WHOOP token endpoint returned {(int)statusCode} {statusCode}.")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}
