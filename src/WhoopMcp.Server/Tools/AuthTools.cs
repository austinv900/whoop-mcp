using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Auth;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class AuthTools(WhoopTokenManager tokens)
{
    [McpServerTool(Name = "get_auth_status", ReadOnly = true, OpenWorld = false)]
    [Description("Shows whether a WHOOP account is connected, granted scopes and token expiry. If not connected, returns the login URL the user must open in a browser.")]
    public Task<string> GetAuthStatus(CancellationToken ct) =>
        ToolSupport.Run(async () => await tokens.GetStatusAsync(ct));
}
