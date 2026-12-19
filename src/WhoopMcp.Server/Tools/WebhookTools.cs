using System.ComponentModel;
using ModelContextProtocol.Server;
using WhoopMcp.Server.Webhooks;

namespace WhoopMcp.Server.Tools;

[McpServerToolType]
public sealed class WebhookTools(WebhookEventStore store)
{
    [McpServerTool(Name = "get_recent_webhook_events", ReadOnly = true, OpenWorld = false)]
    [Description("Lists webhook notifications WHOOP pushed to this server since it started (newest first): types workout.updated/deleted, sleep.updated/deleted, recovery.updated/deleted. 'id' is the sleep or workout UUID (for recovery events, the associated sleep id); fetch details with get_sleep / get_workout. Events are notifications only and live in memory.")]
    public Task<string> GetRecentEvents(
        [Description("Max events to return (1-200, default 20).")] int limit = 20,
        [Description("Optional type prefix filter, e.g. 'sleep' or 'workout.updated'.")] string? type = null) =>
        ToolSupport.Run(() => Task.FromResult<object?>(store.Recent(Math.Clamp(limit, 1, 200), type)));
}
