using System.Net;
using WhoopMcp.Server.Options;

namespace WhoopMcp.Server.Auth;

public static class OAuthEndpoints
{
    private const string StateCookie = "whoop_oauth_state";

    public static IEndpointRouteBuilder MapWhoopOAuth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/auth/login", (HttpContext ctx, WhoopTokenManager tokens, WhoopOptions options) =>
        {
            if (!options.HasClientCredentials)
                return Results.Problem("WHOOP_CLIENT_ID / WHOOP_CLIENT_SECRET are not configured.", statusCode: 500);

            var state = WhoopTokenManager.NewState();
            ctx.Response.Cookies.Append(StateCookie, state, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = ctx.Request.IsHttps,
                MaxAge = TimeSpan.FromMinutes(10),
                Path = "/auth",
            });
            return Results.Redirect(tokens.BuildAuthorizeUrl(state));
        });

        app.MapGet("/auth/callback", async (HttpContext ctx, WhoopTokenManager tokens, ILoggerFactory lf, CancellationToken ct) =>
        {
            var log = lf.CreateLogger("WhoopMcp.OAuth");
            var q = ctx.Request.Query;
            if (q.TryGetValue("error", out var error))
                return Page("WHOOP authorization failed", $"WHOOP returned: {error} {q["error_description"]}", 400);

            var expected = ctx.Request.Cookies[StateCookie];
            ctx.Response.Cookies.Delete(StateCookie, new CookieOptions { Path = "/auth" });
            if (string.IsNullOrEmpty(expected) || expected != q["state"])
                return Page("Invalid state", "The login session expired or the state did not match. Start again at /auth/login.", 400);

            string? code = q["code"];
            if (string.IsNullOrEmpty(code))
                return Page("Missing code", "No authorization code was returned.", 400);

            try
            {
                await tokens.ExchangeCodeAsync(code, ct);
            }
            catch (Exception ex) when (ex is TokenEndpointException or HttpRequestException)
            {
                log.LogWarning(ex, "Authorization code exchange failed");
                return Page("Token exchange failed", ex.Message, 502);
            }
            return Page("WHOOP connected", "Your WHOOP account is connected. You can close this tab and return to your MCP client.", 200);
        });

        app.MapGet("/auth/status", async (WhoopTokenManager tokens, CancellationToken ct) =>
            Results.Ok(await tokens.GetStatusAsync(ct)));

        return app;
    }

    private static IResult Page(string title, string message, int status) =>
        Results.Content(
            $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><title>{{WebUtility.HtmlEncode(title)}}</title>
            <style>body{font-family:system-ui,sans-serif;max-width:36rem;margin:4rem auto;padding:0 1rem;line-height:1.5}</style>
            </head><body><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{WebUtility.HtmlEncode(message)}}</p></body></html>
            """,
            "text/html; charset=utf-8", statusCode: status);
}
