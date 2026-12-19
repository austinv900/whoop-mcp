using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Auth;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class ProfileTools(IWhoopApiClient whoop, WhoopTokenManager tokens)
{
    [McpServerTool(Name = "get_profile", ReadOnly = true)]
    [Description("Gets the WHOOP user's basic profile: user_id, email, first_name, last_name.")]
    public Task<string> GetProfile(CancellationToken ct) =>
        ToolSupport.Run(async () => await whoop.GetProfileAsync(ct));

    [McpServerTool(Name = "get_body_measurements", ReadOnly = true)]
    [Description("Gets body measurements: height_meter, weight_kilogram and max_heart_rate (bpm).")]
    public Task<string> GetBodyMeasurements(CancellationToken ct) =>
        ToolSupport.Run(async () => await whoop.GetBodyMeasurementAsync(ct));

    [McpServerTool(Name = "revoke_whoop_access", Destructive = true, Idempotent = true)]
    [Description("Disconnects this server from the user's WHOOP account: revokes the OAuth grant at WHOOP (also stops webhooks) and deletes stored tokens and cached data. Only call when the user explicitly asks to disconnect.")]
    public Task<string> RevokeAccess(
        [Description("Must be true to confirm the user really wants to disconnect.")] bool confirm,
        CancellationToken ct) =>
        ToolSupport.Run(async () =>
        {
            if (!confirm) throw new ArgumentException("Set confirm=true to revoke WHOOP access.");
            await whoop.RevokeAccessAsync(ct);
            var cacheDeleted = await tokens.DisconnectAsync(ct);
            return new
            {
                revoked = true,
                message = "WHOOP access revoked and local tokens deleted." + (cacheDeleted
                    ? ""
                    : " Cached health data could not be deleted because Redis is unreachable; it will expire on its own."),
            };
        });
}
