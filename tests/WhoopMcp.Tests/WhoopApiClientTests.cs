using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using WhoopMcp.Server.Api;
using WhoopMcp.Server.Api.Models;

namespace WhoopMcp.Tests;

public class WhoopApiClientTests
{
    private static (WhoopApiClient Client, FakeHandler Handler, StubTokenProvider Tokens) Create(
        Func<HttpRequestMessage, int, HttpResponseMessage> respond, params string[] tokens)
    {
        var handler = new FakeHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.prod.whoop.com/developer/") };
        var provider = new StubTokenProvider(tokens.Length == 0 ? ["tok-1"] : tokens);
        var client = new WhoopApiClient(http, provider, NullLogger<WhoopApiClient>.Instance)
        {
            Delay = (_, _) => Task.CompletedTask,
        };
        return (client, handler, provider);
    }

    private const string CyclePage = """
        {"records":[{"id":93845,"user_id":10129,"created_at":"2022-04-24T11:25:44.774Z","updated_at":"2022-04-24T14:25:44.774Z",
          "start":"2022-04-24T02:25:44.774Z","end":"2022-04-24T10:25:44.774Z","timezone_offset":"-05:00","score_state":"SCORED",
          "score":{"strain":5.2951527,"kilojoule":8288.297,"average_heart_rate":68,"max_heart_rate":141},"step_count":null}],
         "next_token":"MTIzOjEyMzEyMw"}
        """;

    [Fact]
    public async Task ListCycles_BuildsQueryAndParsesPage()
    {
        var (client, handler, _) = Create((_, _) => FakeHandler.Json(CyclePage));
        var q = new CollectionQuery(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 8, 0, 0, 0, TimeSpan.FromHours(-5)),
            Limit: 99, NextToken: "abc");

        var page = await client.ListCyclesAsync(q, TestContext.Current.CancellationToken);

        var req = handler.Requests.Single().Request;
        Assert.Equal("/developer/v2/cycle", req.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
        Assert.Equal("2026-01-01T00:00:00.000Z", query["start"]);
        Assert.Equal("2026-01-08T05:00:00.000Z", query["end"]);
        Assert.Equal("25", query["limit"]); // clamped to WHOOP max
        Assert.Equal("abc", query["nextToken"]);
        Assert.Equal("Bearer tok-1", req.Headers.Authorization!.ToString());

        var cycle = Assert.Single(page.Records);
        Assert.Equal(93845, cycle.Id);
        Assert.Equal("SCORED", cycle.ScoreState);
        Assert.Equal(5.2951527, cycle.Score!.Strain!.Value, 5);
        Assert.Equal(141, cycle.Score.MaxHeartRate);
        Assert.Equal("MTIzOjEyMzEyMw", page.NextToken);
    }

    [Fact]
    public async Task Recovery_ParsesRecoveryScoreField()
    {
        const string json = """
            {"records":[{"cycle_id":93845,"sleep_id":"123e4567-e89b-12d3-a456-426614174000","user_id":10129,
              "score_state":"SCORED","score":{"user_calibrating":false,"recovery_score":44,"resting_heart_rate":64,
              "hrv_rmssd_milli":31.813562,"spo2_percentage":95.6875,"skin_temp_celsius":33.7}}]}
            """;
        var (client, _, _) = Create((_, _) => FakeHandler.Json(json));
        var page = await client.ListRecoveriesAsync(new CollectionQuery(), TestContext.Current.CancellationToken);
        var r = Assert.Single(page.Records);
        Assert.Equal(44, r.Score!.RecoveryScoreValue);
        Assert.Equal("123e4567-e89b-12d3-a456-426614174000", r.SleepId);
        Assert.Null(page.NextToken);
    }

    [Fact]
    public async Task Unauthorized_RefreshesOnceAndRetries()
    {
        var (client, handler, tokens) = Create((req, n) => n == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : FakeHandler.Json("""{"user_id":1,"email":"a@b.c","first_name":"A","last_name":"B"}"""),
            "old", "new");

        var profile = await client.GetProfileAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, profile.UserId);
        Assert.Equal(1, tokens.Refreshes);
        Assert.Equal("Bearer new", handler.Requests[1].Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Unauthorized_Twice_Throws()
    {
        var (client, _, tokens) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized), "old", "new");
        var ex = await Assert.ThrowsAsync<WhoopApiException>(() => client.GetProfileAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal(1, tokens.Refreshes);
    }

    [Fact]
    public async Task RateLimited_RetriesThenSucceeds()
    {
        var waits = new List<TimeSpan>();
        var (client, handler, _) = Create((_, n) =>
        {
            if (n == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "3");
                return r;
            }
            return FakeHandler.Json("""{"height_meter":1.8,"weight_kilogram":80.5,"max_heart_rate":190}""");
        });
        client.Delay = (d, _) => { waits.Add(d); return Task.CompletedTask; };

        var body = await client.GetBodyMeasurementAsync(TestContext.Current.CancellationToken);

        Assert.Equal(190, body.MaxHeartRate);
        Assert.Equal(2, handler.Calls);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task RateLimited_LongReset_ThrowsWithoutWaiting()
    {
        var (client, handler, _) = Create((_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "3600");
            return r;
        });
        var ex = await Assert.ThrowsAsync<WhoopApiException>(() => client.GetBodyMeasurementAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task NotFound_ThrowsReadableError()
    {
        var (client, _, _) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        var ex = await Assert.ThrowsAsync<WhoopApiException>(() =>
            client.GetWorkoutAsync(Guid.Parse("ecfc6a15-4661-442f-a9a4-f160dd7afae8"), TestContext.Current.CancellationToken));
        Assert.Contains("v2/activity/workout/ecfc6a15-4661-442f-a9a4-f160dd7afae8", ex.Message);
    }

    [Fact]
    public async Task Pagination_FollowsTokensAndCapsRecords()
    {
        var queries = new List<CollectionQuery>();
        Task<Paged<int>> Fetch(CollectionQuery q, CancellationToken _)
        {
            queries.Add(q);
            var n = queries.Count;
            return Task.FromResult(new Paged<int> { Records = Enumerable.Range(n * 100, 25).ToList(), NextToken = n < 10 ? $"t{n}" : null });
        }

        var all = await Pagination.CollectAsync<int>(Fetch, null, null, 60, TestContext.Current.CancellationToken);

        Assert.Equal(60, all.Count);
        Assert.Equal(3, queries.Count);
        Assert.Null(queries[0].NextToken);
        Assert.Equal("t1", queries[1].NextToken);
        Assert.All(queries, q => Assert.Equal(25, q.Limit));
    }
}
