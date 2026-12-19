using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Auth;
using WhoopMcp.Server.Caching;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class AuthTools(WhoopTokenManager tokens, IWhoopCache cache)
{
    [McpServerTool(Name = "get_auth_status", ReadOnly = true, OpenWorld = false)]
    [Description("Shows whether a WHOOP account is connected, granted scopes, token expiry and the state of the optional Redis cache (disabled, connected or unavailable). If not connected, returns the login URL the user must open in a browser.")]
    public Task<string> GetAuthStatus(CancellationToken ct) =>
        ToolSupport.Run(async () =>
        {
            var s = await tokens.GetStatusAsync(ct);
            return new { s.Connected, s.Scope, s.AccessTokenExpiresAt, s.HasRefreshToken, s.LoginUrl, Cache = await cache.GetStatusAsync() };
        });
}
