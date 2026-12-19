using System.Text.Json;
using System.Text.Json.Serialization;

namespace WhoopMcp.Server.Webhooks;

public sealed record WhoopWebhookEvent
{
    [JsonPropertyName("user_id")] public long UserId { get; init; }
    /// <summary>UUID (v2) of the sleep/workout; for recovery.* this is the associated sleep id.</summary>
    [JsonPropertyName("id")] public JsonElement Id { get; init; }
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("trace_id")] public string TraceId { get; init; } = "";
    [JsonPropertyName("received_at")] public DateTimeOffset ReceivedAt { get; init; }
}

/// <summary>Bounded in-memory buffer of recent webhook events, de-duplicated by trace_id.</summary>
public sealed class WebhookEventStore(int capacity = 200)
{
    private readonly LinkedList<WhoopWebhookEvent> _events = new();
    private readonly HashSet<string> _traceIds = [];
    private readonly Lock _lock = new();

    /// <returns>false if this trace_id was already seen.</returns>
    public bool TryAdd(WhoopWebhookEvent e)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(e.TraceId) && !_traceIds.Add(e.TraceId)) return false;
            _events.AddFirst(e);
            while (_events.Count > capacity)
            {
                var last = _events.Last!.Value;
                _events.RemoveLast();
                _traceIds.Remove(last.TraceId);
            }
            return true;
        }
    }

    public IReadOnlyList<WhoopWebhookEvent> Recent(int max, string? typePrefix = null)
    {
        lock (_lock)
        {
            return _events
                .Where(e => typePrefix is null || e.Type.StartsWith(typePrefix, StringComparison.OrdinalIgnoreCase))
                .Take(max)
                .ToList();
        }
    }
}
