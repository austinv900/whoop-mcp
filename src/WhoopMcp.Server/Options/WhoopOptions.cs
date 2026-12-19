namespace WhoopMcp.Server.Options;

/// <summary>
/// Configuration bound from environment variables (WHOOP_*, MCP_*). See .env.example.
/// </summary>
public sealed class WhoopOptions
{
    public const string AuthorizeUrl = "https://api.prod.whoop.com/oauth/oauth2/auth";
    public const string TokenUrl = "https://api.prod.whoop.com/oauth/oauth2/token";

    public static readonly string[] Scopes =
    [
        "read:recovery", "read:cycles", "read:workout", "read:sleep",
        "read:profile", "read:body_measurement", "offline",
    ];

    /// <summary>OAuth client id from the WHOOP Developer Dashboard.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>OAuth client secret. Also used to verify webhook signatures.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>Redirect URI registered in the dashboard, e.g. http://localhost:8080/auth/callback.</summary>
    public string RedirectUri { get; set; } = "http://localhost:8080/auth/callback";

    /// <summary>Public base URL of this server, used when telling users where to log in.</summary>
    public string PublicBaseUrl { get; set; } = "http://localhost:8080";

    /// <summary>WHOOP API base, including the /developer segment.</summary>
    public string ApiBaseUrl { get; set; } = "https://api.prod.whoop.com/developer/";

    /// <summary>Where OAuth tokens are persisted (mount a volume here).</summary>
    public string TokenStorePath { get; set; } = "/data/tokens.json";

    /// <summary>Optional bearer key required to call the /mcp HTTP endpoint.</summary>
    public string? McpApiKey { get; set; }

    /// <summary>"http" (default) or "stdio".</summary>
    public string Transport { get; set; } = "http";

    /// <summary>Reject webhooks whose timestamp is older/newer than this.</summary>
    public TimeSpan WebhookTolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>StackExchange.Redis connection string. Caching is off when null.</summary>
    public string? RedisConnection { get; set; }

    /// <summary>Days before today (UTC) that, like today, always come live from WHOOP.</summary>
    public int CacheLiveDays { get; set; } = 2;

    public int CacheExpiryDays { get; set; } = 30;

    public bool IsStdio => string.Equals(Transport, "stdio", StringComparison.OrdinalIgnoreCase);

    public string LoginUrl => PublicBaseUrl.TrimEnd('/') + "/auth/login";

    public bool HasClientCredentials =>
        !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public static WhoopOptions FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration c)
    {
        var o = new WhoopOptions();
        o.ClientId = c["WHOOP_CLIENT_ID"] ?? o.ClientId;
        o.ClientSecret = c["WHOOP_CLIENT_SECRET"] ?? o.ClientSecret;
        o.RedirectUri = c["WHOOP_REDIRECT_URI"] ?? o.RedirectUri;
        o.PublicBaseUrl = c["PUBLIC_BASE_URL"] ?? o.PublicBaseUrl;
        o.ApiBaseUrl = c["WHOOP_API_BASE_URL"] ?? o.ApiBaseUrl;
        o.TokenStorePath = c["WHOOP_TOKEN_STORE_PATH"] ?? o.TokenStorePath;
        o.McpApiKey = string.IsNullOrWhiteSpace(c["MCP_API_KEY"]) ? null : c["MCP_API_KEY"];
        o.Transport = c["MCP_TRANSPORT"] ?? o.Transport;
        o.RedisConnection = string.IsNullOrWhiteSpace(c["REDIS_CONNECTION"]) ? null : c["REDIS_CONNECTION"];
        o.CacheLiveDays = Int(c, "CACHE_LIVE_DAYS", o.CacheLiveDays, 0, 30);
        o.CacheExpiryDays = Int(c, "CACHE_EXPIRY_DAYS", o.CacheExpiryDays, 1, 365);
        if (!o.ApiBaseUrl.EndsWith('/')) o.ApiBaseUrl += "/";
        return o;
    }

    private static int Int(Microsoft.Extensions.Configuration.IConfiguration c, string name, int fallback, int min, int max)
    {
        var raw = c[name];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return int.TryParse(raw, out var v) && v >= min && v <= max
            ? v
            : throw new InvalidOperationException($"{name} must be a whole number from {min} to {max}.");
    }
}
