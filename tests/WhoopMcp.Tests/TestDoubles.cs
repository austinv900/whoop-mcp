using System.Net;
using System.Text;
using WhoopMcp.Server.Auth;

namespace WhoopMcp.Tests;

internal sealed class FakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
{
    private int _calls;
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];
    public int Calls => _calls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        int n;
        lock (Requests) { Requests.Add((request, body)); n = ++_calls; }
        return respond(request, n);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class InMemoryTokenStore(WhoopTokens? initial = null) : ITokenStore
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    public WhoopTokens? Tokens { get; private set; } = initial;
    public int Saves { get; private set; }

    public Task<WhoopTokens?> LoadAsync(CancellationToken ct = default) => Task.FromResult(Tokens);
    public Task SaveAsync(WhoopTokens tokens, CancellationToken ct = default) { Tokens = tokens; Saves++; return Task.CompletedTask; }
    public Task ClearAsync(CancellationToken ct = default) { Tokens = null; return Task.CompletedTask; }

    public async Task<IAsyncDisposable> AcquireRefreshLockAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        return new Releaser(_lock);
    }

    private sealed class Releaser(SemaphoreSlim s) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { s.Release(); return ValueTask.CompletedTask; }
    }
}

internal sealed class StubTokenProvider(params string[] tokens) : IWhoopTokenProvider
{
    private int _index;
    public int Refreshes { get; private set; }
    public Task<string> GetAccessTokenAsync(CancellationToken ct = default) => Task.FromResult(tokens[_index]);
    public Task<string> RefreshAfterRejectionAsync(string rejected, CancellationToken ct = default)
    {
        Refreshes++;
        _index = Math.Min(_index + 1, tokens.Length - 1);
        return Task.FromResult(tokens[_index]);
    }
}
