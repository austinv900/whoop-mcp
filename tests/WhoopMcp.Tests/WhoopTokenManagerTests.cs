using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using WhoopMcp.Server.Auth;
using WhoopMcp.Server.Options;

namespace WhoopMcp.Tests;

public class WhoopTokenManagerTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly WhoopOptions Options = new()
    {
        ClientId = "client", ClientSecret = "secret",
        RedirectUri = "http://localhost:8080/auth/callback", PublicBaseUrl = "http://localhost:8080",
    };

    private static WhoopTokenManager Create(InMemoryTokenStore store, FakeHandler handler, FakeTime? time = null) =>
        new(new HttpClient(handler), store, Options, time ?? new FakeTime(Now), NullLogger<WhoopTokenManager>.Instance);

    private static FakeHandler TokenEndpoint(string access = "new-access", string refresh = "new-refresh", int delayMs = 0) =>
        new((_, _) =>
        {
            if (delayMs > 0) Thread.Sleep(delayMs);
            return FakeHandler.Json($$"""{"access_token":"{{access}}","expires_in":3600,"refresh_token":"{{refresh}}","scope":"offline read:sleep","token_type":"bearer"}""");
        });

    [Fact]
    public async Task FreshToken_IsReturnedWithoutCallingWhoop()
    {
        var store = new InMemoryTokenStore(new WhoopTokens("access", "refresh", Now.AddMinutes(30), "offline"));
        var handler = TokenEndpoint();
        var token = await Create(store, handler).GetAccessTokenAsync(TestContext.Current.CancellationToken);
        Assert.Equal("access", token);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ExpiredToken_IsRefreshedAndRotatedRefreshTokenPersisted()
    {
        var store = new InMemoryTokenStore(new WhoopTokens("old-access", "old-refresh", Now.AddSeconds(30), "offline"));
        var handler = TokenEndpoint();

        var token = await Create(store, handler).GetAccessTokenAsync(TestContext.Current.CancellationToken);

        Assert.Equal("new-access", token);
        Assert.Equal("new-refresh", store.Tokens!.RefreshToken);
        Assert.NotNull(store.Tokens.CacheId); // logins from before caching existed get an id here
        Assert.Equal(Now.AddSeconds(3600), store.Tokens.ExpiresAt);
        var (req, body) = handler.Requests.Single();
        Assert.Equal(WhoopOptions.TokenUrl, req.RequestUri!.ToString());
        Assert.Contains("grant_type=refresh_token", body);
        Assert.Contains("refresh_token=old-refresh", body);
        Assert.Contains("scope=offline", body);
        Assert.Contains("client_id=client", body);
    }

    [Fact]
    public async Task ConcurrentCallers_TriggerExactlyOneRefresh()
    {
        var store = new InMemoryTokenStore(new WhoopTokens("old-access", "old-refresh", Now.AddSeconds(-1), "offline"));
        var handler = TokenEndpoint(delayMs: 50);
        var manager = Create(store, handler);

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => manager.GetAccessTokenAsync(TestContext.Current.CancellationToken))));

        Assert.All(results, t => Assert.Equal("new-access", t));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RejectedToken_AlreadyReplaced_DoesNotRefreshAgain()
    {
        var store = new InMemoryTokenStore(new WhoopTokens("current", "refresh", Now.AddHours(1), "offline"));
        var handler = TokenEndpoint();
        var token = await Create(store, handler).RefreshAfterRejectionAsync("stale", TestContext.Current.CancellationToken);
        Assert.Equal("current", token);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RejectedRefreshToken_ClearsStoreAndAsksForLogin()
    {
        var store = new InMemoryTokenStore(new WhoopTokens("old", "revoked", Now.AddSeconds(-1), "offline"));
        var handler = new FakeHandler((_, _) => FakeHandler.Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest));

        var ex = await Assert.ThrowsAsync<WhoopNotAuthenticatedException>(() =>
            Create(store, handler).GetAccessTokenAsync(TestContext.Current.CancellationToken));

        Assert.Null(store.Tokens);
        Assert.Contains("http://localhost:8080/auth/login", ex.Message);
    }

    [Fact]
    public async Task NoTokens_ThrowsNotAuthenticatedWithLoginUrl()
    {
        var ex = await Assert.ThrowsAsync<WhoopNotAuthenticatedException>(() =>
            Create(new InMemoryTokenStore(), TokenEndpoint()).GetAccessTokenAsync(TestContext.Current.CancellationToken));
        Assert.Equal("http://localhost:8080/auth/login", ex.LoginUrl);
    }

    [Fact]
    public async Task ExchangeCode_PersistsTokens()
    {
        var store = new InMemoryTokenStore();
        var handler = TokenEndpoint("a1", "r1");
        await Create(store, handler).ExchangeCodeAsync("the-code", TestContext.Current.CancellationToken);

        Assert.Equal("a1", store.Tokens!.AccessToken);
        Assert.Equal("r1", store.Tokens.RefreshToken);
        var body = handler.Requests.Single().Body!;
        Assert.Contains("grant_type=authorization_code", body);
        Assert.Contains("code=the-code", body);
        Assert.Contains("redirect_uri=http%3A%2F%2Flocalhost%3A8080%2Fauth%2Fcallback", body);
    }

    [Fact]
    public async Task CacheId_SurvivesRefreshAndChangesOnLogin()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryTokenStore(new WhoopTokens("old", "r", Now.AddSeconds(-1), null, "id-1"));
        var manager = Create(store, TokenEndpoint());
        await manager.GetAccessTokenAsync(ct);
        Assert.Equal("id-1", store.Tokens!.CacheId);
        await manager.ExchangeCodeAsync("code", ct);
        Assert.NotEqual("id-1", store.Tokens!.CacheId);
        Assert.NotNull(store.Tokens.CacheId);
    }

    [Fact]
    public void AuthorizeUrl_HasEightCharStateAndAllScopes()
    {
        var state = WhoopTokenManager.NewState();
        Assert.Equal(8, state.Length);

        var url = new Uri(Create(new InMemoryTokenStore(), TokenEndpoint()).BuildAuthorizeUrl(state));
        var q = System.Web.HttpUtility.ParseQueryString(url.Query);
        Assert.StartsWith(WhoopOptions.AuthorizeUrl, url.ToString());
        Assert.Equal("code", q["response_type"]);
        Assert.Equal(state, q["state"]);
        Assert.Equal("client", q["client_id"]);
        Assert.Equal(WhoopOptions.Scopes.Order(), q["scope"]!.Split(' ').Order());
        Assert.Contains("offline", q["scope"]!.Split(' '));
    }

    [Fact]
    public async Task FileTokenStore_RoundTripsAndClears()
    {
        var dir = Directory.CreateTempSubdirectory("whoop-tokens-");
        try
        {
            var store = new FileTokenStore(Path.Combine(dir.FullName, "nested", "tokens.json"));
            var ct = TestContext.Current.CancellationToken;
            Assert.Null(await store.LoadAsync(ct));

            var tokens = new WhoopTokens("a", "r", Now, "offline");
            await store.SaveAsync(tokens, ct);
            Assert.Equal(tokens, await store.LoadAsync(ct));

            await using (await store.AcquireRefreshLockAsync(ct)) { }
            await store.ClearAsync(ct);
            Assert.Null(await store.LoadAsync(ct));
        }
        finally { dir.Delete(recursive: true); }
    }
}
