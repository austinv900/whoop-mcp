using WhoopMcp.Server.Api.Models;

namespace WhoopMcp.Server.Api;

public static class Pagination
{
    /// <summary>
    /// Follows next_token until exhausted or <paramref name="maxRecords"/> is reached.
    /// Uses the max page size (25) to minimize requests against WHOOP's rate limit.
    /// </summary>
    public static async Task<List<T>> CollectAsync<T>(
        Func<CollectionQuery, CancellationToken, Task<Paged<T>>> fetch,
        DateTimeOffset? start, DateTimeOffset? end, int maxRecords, CancellationToken ct)
    {
        var all = new List<T>();
        string? token = null;
        do
        {
            var page = await fetch(new CollectionQuery(start, end, CollectionQuery.MaxLimit, token), ct);
            all.AddRange(page.Records);
            token = page.NextToken;
        } while (!string.IsNullOrEmpty(token) && all.Count < maxRecords);

        return all.Count > maxRecords ? all[..maxRecords] : all;
    }
}
