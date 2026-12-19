using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Auth;
using WhoopMcp.Server.Caching;
using WhoopMcp.Server.Options;
using WhoopMcp.Server.Webhooks;

// Used by the Docker HEALTHCHECK (the runtime image has no curl).
if (args.Contains("--healthcheck"))
{
    var port = (Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? "8080").Split(';', ',')[0];
    try
    {
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        using var r = await hc.GetAsync($"http://127.0.0.1:{port}/healthz");
        return r.IsSuccessStatusCode ? 0 : 1;
    }
    catch { return 1; }
}

var builder = WebApplication.CreateBuilder(args);
var options = WhoopOptions.FromConfiguration(builder.Configuration);

// In stdio mode stdout carries JSON-RPC, so every log line must go to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = options.IsStdio ? LogLevel.Trace : LogLevel.Error);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning); // don't log URLs with tokens/queries

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ITokenStore>(new FileTokenStore(options.TokenStorePath));
builder.Services.AddSingleton<WebhookEventStore>();

builder.Services.AddSingleton(sp => new WhoopTokenManager(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(30) },
    sp.GetRequiredService<ITokenStore>(), options, sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<WhoopTokenManager>>(), sp.GetRequiredService<IWhoopCache>()));
builder.Services.AddSingleton<IWhoopTokenProvider>(sp => sp.GetRequiredService<WhoopTokenManager>());

builder.Services.AddHttpClient<WhoopApiClient>(c =>
{
    c.BaseAddress = new Uri(options.ApiBaseUrl);
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("whoop-mcp/1.0");
});

// Set at build time from the release tag (-p:Version); drop the "+<commit>" suffix.
var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
    ?.InformationalVersion.Split('+')[0] ?? "0.0.0";

if (options.RedisConnection is { } redis)
{
    RedisDayStore.ParseConnection(redis); // fail at startup, not on first use
    builder.Services.AddSingleton<IDayStore>(sp => new RedisDayStore(
        redis, TimeSpan.FromDays(options.CacheExpiryDays), sp.GetRequiredService<ILogger<RedisDayStore>>()));
    builder.Services.AddSingleton<DayCache>();
    builder.Services.AddSingleton<IWhoopCache>(sp => sp.GetRequiredService<DayCache>());
    builder.Services.AddTransient<IWhoopApiClient>(sp =>
        new CachingWhoopApiClient(sp.GetRequiredService<WhoopApiClient>(), sp.GetRequiredService<DayCache>()));
}
else
{
    builder.Services.AddSingleton<IWhoopCache>(DisabledCache.Instance);
    builder.Services.AddTransient<IWhoopApiClient>(sp => sp.GetRequiredService<WhoopApiClient>());
}

var mcp = builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "whoop-mcp", Version = version };
        o.ServerInstructions =
            "Tools for the user's WHOOP data (recovery, sleep, strain/cycles, workouts, profile). " +
            "If a tool reports no connected account, give the user the login URL from get_auth_status. " +
            "Prefer summarize_trends for questions spanning many days and get_latest_snapshot for 'today'. " +
            "Durations ending in _milli are milliseconds.";
    })
    .WithToolsFromAssembly();

if (options.IsStdio) mcp.WithStdioServerTransport();
else mcp.WithHttpTransport();

var app = builder.Build();

if (!options.HasClientCredentials)
    app.Logger.LogWarning("WHOOP_CLIENT_ID / WHOOP_CLIENT_SECRET not set: login and webhooks will not work.");
if (!options.IsStdio && options.McpApiKey is null)
    app.Logger.LogWarning("MCP_API_KEY not set: /mcp is unauthenticated. Only expose the port on localhost.");

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", transport = options.IsStdio ? "stdio" : "http" }));
app.MapWhoopOAuth();
app.MapWhoopWebhooks();

if (!options.IsStdio)
{
    var mcpEndpoint = app.MapMcp("/mcp");
    if (options.McpApiKey is { } key)
    {
        var expected = Encoding.UTF8.GetBytes("Bearer " + key);
        mcpEndpoint.AddEndpointFilter(async (ctx, next) =>
        {
            var provided = Encoding.UTF8.GetBytes(ctx.HttpContext.Request.Headers.Authorization.ToString());
            if (!CryptographicOperations.FixedTimeEquals(provided, expected))
            {
                ctx.HttpContext.Response.Headers.WWWAuthenticate = "Bearer";
                return Results.Unauthorized();
            }
            return await next(ctx);
        });
    }
}

await app.RunAsync();
return 0;

public partial class Program;
