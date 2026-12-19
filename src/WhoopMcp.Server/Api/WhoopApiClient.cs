using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using WhoopMcp.Server.Api.Models;
using WhoopMcp.Server.Auth;

namespace WhoopMcp.Server.Api;

public sealed class WhoopApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = status;
}

/// <summary>Query for WHOOP collection endpoints: start inclusive, end exclusive, limit ≤ 25.</summary>
public sealed record CollectionQuery(DateTimeOffset? Start = null, DateTimeOffset? End = null, int? Limit = null, string? NextToken = null)
{
    public const int MaxLimit = 25;

    /// <summary>Go straight to WHOOP even when caching is enabled.</summary>
    public bool BypassCache { get; init; }

    public Dictionary<string, string?> ToQuery()
    {
        var q = new Dictionary<string, string?>();
        if (Start is { } s) q["start"] = s.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        if (End is { } e) q["end"] = e.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        if (Limit is { } l) q["limit"] = Math.Clamp(l, 1, MaxLimit).ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(NextToken)) q["nextToken"] = NextToken;
        return q;
    }
}

public interface IWhoopApiClient
{
    Task<UserProfile> GetProfileAsync(CancellationToken ct = default);
    Task<BodyMeasurement> GetBodyMeasurementAsync(CancellationToken ct = default);
    Task RevokeAccessAsync(CancellationToken ct = default);
    Task<Paged<Cycle>> ListCyclesAsync(CollectionQuery q, CancellationToken ct = default);
    Task<Cycle> GetCycleAsync(long cycleId, CancellationToken ct = default);
    Task<Sleep> GetCycleSleepAsync(long cycleId, CancellationToken ct = default);
    Task<Recovery> GetCycleRecoveryAsync(long cycleId, CancellationToken ct = default);
    Task<Paged<Recovery>> ListRecoveriesAsync(CollectionQuery q, CancellationToken ct = default);
    Task<Paged<Sleep>> ListSleepsAsync(CollectionQuery q, CancellationToken ct = default);
    Task<Sleep> GetSleepAsync(Guid sleepId, CancellationToken ct = default);
    Task<Paged<Workout>> ListWorkoutsAsync(CollectionQuery q, CancellationToken ct = default);
    Task<Workout> GetWorkoutAsync(Guid workoutId, CancellationToken ct = default);
}

public sealed class WhoopApiClient(HttpClient http, IWhoopTokenProvider tokens, ILogger<WhoopApiClient> logger) : IWhoopApiClient
{
    private const int Max429Retries = 2;
    private static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromSeconds(15);

    /// <summary>Overridable for tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public Task<UserProfile> GetProfileAsync(CancellationToken ct = default) => GetAsync<UserProfile>("v2/user/profile/basic", null, ct);
    public Task<BodyMeasurement> GetBodyMeasurementAsync(CancellationToken ct = default) => GetAsync<BodyMeasurement>("v2/user/measurement/body", null, ct);

    public async Task RevokeAccessAsync(CancellationToken ct = default)
    {
        using var _ = await SendAsync(HttpMethod.Delete, "v2/user/access", ct);
    }

    public Task<Paged<Cycle>> ListCyclesAsync(CollectionQuery q, CancellationToken ct = default) => GetAsync<Paged<Cycle>>("v2/cycle", q.ToQuery(), ct);
    public Task<Cycle> GetCycleAsync(long cycleId, CancellationToken ct = default) => GetAsync<Cycle>($"v2/cycle/{cycleId}", null, ct);
    public Task<Sleep> GetCycleSleepAsync(long cycleId, CancellationToken ct = default) => GetAsync<Sleep>($"v2/cycle/{cycleId}/sleep", null, ct);
    public Task<Recovery> GetCycleRecoveryAsync(long cycleId, CancellationToken ct = default) => GetAsync<Recovery>($"v2/cycle/{cycleId}/recovery", null, ct);
    public Task<Paged<Recovery>> ListRecoveriesAsync(CollectionQuery q, CancellationToken ct = default) => GetAsync<Paged<Recovery>>("v2/recovery", q.ToQuery(), ct);
    public Task<Paged<Sleep>> ListSleepsAsync(CollectionQuery q, CancellationToken ct = default) => GetAsync<Paged<Sleep>>("v2/activity/sleep", q.ToQuery(), ct);
    public Task<Sleep> GetSleepAsync(Guid sleepId, CancellationToken ct = default) => GetAsync<Sleep>($"v2/activity/sleep/{sleepId}", null, ct);
    public Task<Paged<Workout>> ListWorkoutsAsync(CollectionQuery q, CancellationToken ct = default) => GetAsync<Paged<Workout>>("v2/activity/workout", q.ToQuery(), ct);
    public Task<Workout> GetWorkoutAsync(Guid workoutId, CancellationToken ct = default) => GetAsync<Workout>($"v2/activity/workout/{workoutId}", null, ct);

    private async Task<T> GetAsync<T>(string path, Dictionary<string, string?>? query, CancellationToken ct)
    {
        var url = query is { Count: > 0 } ? QueryHelpers.AddQueryString(path, query) : path;
        using var resp = await SendAsync(HttpMethod.Get, url, ct);
        return await resp.Content.ReadFromJsonAsync<T>(WhoopJson.Options, ct)
            ?? throw new WhoopApiException(resp.StatusCode, $"WHOOP returned an empty body for {path}.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, CancellationToken ct)
    {
        var accessToken = await tokens.GetAccessTokenAsync(ct);
        var refreshed = false;
        var rateLimitRetries = 0;

        while (true)
        {
            using var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            if (resp.IsSuccessStatusCode) return resp;

            var status = resp.StatusCode;
            if (status == HttpStatusCode.Unauthorized && !refreshed)
            {
                resp.Dispose();
                refreshed = true;
                accessToken = await tokens.RefreshAfterRejectionAsync(accessToken, ct);
                continue;
            }

            if (status == HttpStatusCode.TooManyRequests)
            {
                var wait = RateLimitWait(resp);
                resp.Dispose();
                if (rateLimitRetries < Max429Retries && wait <= MaxRateLimitWait)
                {
                    rateLimitRetries++;
                    logger.LogInformation("WHOOP rate limit hit; retrying in {Wait}", wait);
                    await Delay(wait, ct);
                    continue;
                }
                throw new WhoopApiException(status,
                    $"WHOOP rate limit exceeded (100 req/min, 10,000 req/day by default). Try again in about {Math.Ceiling(wait.TotalSeconds)} seconds.");
            }

            var path = url.Split('?')[0];
            resp.Dispose();
            throw status switch
            {
                HttpStatusCode.NotFound => new WhoopApiException(status, $"WHOOP has no record at {path}."),
                HttpStatusCode.Unauthorized => new WhoopApiException(status, "WHOOP rejected the access token even after refreshing. Reconnect via /auth/login."),
                HttpStatusCode.Forbidden => new WhoopApiException(status, "WHOOP denied access (missing scope?). Reconnect via /auth/login to grant all scopes."),
                _ => new WhoopApiException(status, $"WHOOP API error {(int)status} {status} for {method} {path}."),
            };
        }
    }

    internal static TimeSpan RateLimitWait(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var values)
            && double.TryParse(values.FirstOrDefault()?.Split(',')[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var secs)
            && secs >= 0)
            return TimeSpan.FromSeconds(Math.Max(1, secs));
        if (resp.Headers.RetryAfter?.Delta is { } d) return d;
        return TimeSpan.FromSeconds(5);
    }
}
