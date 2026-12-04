using System.Collections.Concurrent;

namespace Scraper.TestSite;

/// <summary>
/// Failures on demand, for the fault-tolerance scenarios.
/// "?times=N" makes a URL fail N times and then succeed once; the cycle then repeats,
/// so every new crawl sees the same behavior. Without "times" the URL always fails.
/// </summary>
internal static class FaultEndpoints
{
    public static readonly (string Url, string Description)[] Scenarios =
    [
        ("/faults/fail/429?times=2&retryAfter=3", "Throttled (429 + Retry-After: 3) twice, then OK"),
        ("/faults/fail/503?times=2", "Unavailable (503) twice, then OK"),
        ("/faults/slow/30000?times=1", "Times out once (30 s), then OK"),
        ("/faults/fail/500", "Always fails with 500: ends in the dead-letter queue"),
        ("/faults/slow/60000", "Always times out: ends in the dead-letter queue"),
        ("/faults/moved", "Permanent redirect to /faults/ok"),
        ("/faults/missing", "Does not exist (404)"),
        ("/private/hidden", "Disallowed by robots.txt: never fetched"),
    ];

    public static void Map(WebApplication app)
    {
        app.MapGet("/faults/", (HttpContext http) =>
            Html.Page(http, "Fault scenarios", "<ul>\n" + string.Concat(Scenarios.Select(s =>
                $"  <li><a href=\"{Html.Encode(s.Url)}\">{Html.Encode(s.Url)}</a>: {Html.Encode(s.Description)}</li>\n")) + "</ul>"));

        app.MapGet("/faults/ok", (HttpContext http) => Html.Page(http, "OK", "<p>This page always works.</p>"));
        app.MapGet("/faults/moved", () => Results.Redirect("/faults/ok", permanent: true));

        app.MapGet("/faults/fail/{code:int}", (HttpContext http, FaultCounters counters, int code, int? times, int? retryAfter) =>
        {
            if (!counters.ShouldFail(http, times))
            {
                return Html.Page(http, $"Recovered from {code}", "<p>This request succeeded after the planned failures.</p>");
            }

            if (retryAfter is { } seconds)
            {
                http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return Results.StatusCode(code);
        });

        app.MapGet("/faults/slow/{ms:int}", async (HttpContext http, FaultCounters counters, int ms, int? times) =>
        {
            if (counters.ShouldFail(http, times))
            {
                await Task.Delay(ms, http.RequestAborted);
            }

            return Html.Page(http, "Slow page", "<p>This page answered.</p>");
        });
    }
}

/// <summary>Counts requests per URL (path + query) to decide which ones fail.</summary>
public sealed class FaultCounters
{
    private readonly ConcurrentDictionary<string, int> _hits = new();

    public bool ShouldFail(HttpContext http, int? times)
    {
        if (times is null)
        {
            return true;
        }

        var key = http.Request.Path + http.Request.QueryString;
        var hit = _hits.AddOrUpdate(key, 1, (_, n) => n + 1);
        return (hit - 1) % (times.Value + 1) < times.Value;
    }

    public void Clear() => _hits.Clear();
}

/// <summary>Read the request log: proves the shared rate limit and the retry delays.</summary>
internal static class ControlEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/_control/requests", (RequestLog log, string? host, int? last) =>
            Filter(log, host).TakeLast(Math.Clamp(last ?? 200, 1, 5000)));

        app.MapGet("/_control/stats", (RequestLog log, string? host) =>
        {
            var entries = Filter(log, host).ToList();
            return new
            {
                total = entries.Count,
                first = entries.FirstOrDefault()?.At,
                last = entries.LastOrDefault()?.At,
                maxRequestsInOneSecond = MaxInOneSecond(entries.Select(e => e.At).ToList()),
                byHost = entries.GroupBy(e => e.Host).ToDictionary(g => g.Key, g => g.Count()),
                byStatus = entries.GroupBy(e => e.Status).ToDictionary(g => g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), g => g.Count()),
            };
        });

        app.MapPost("/_control/reset", (RequestLog log, FaultCounters counters) =>
        {
            log.Clear();
            counters.Clear();
            return Results.NoContent();
        });
    }

    private static IEnumerable<LoggedRequest> Filter(RequestLog log, string? host) =>
        log.Entries.Where(e => host is null || string.Equals(e.Host, host, StringComparison.OrdinalIgnoreCase));

    /// <summary>The most requests that arrived within any one-second window.</summary>
    public static int MaxInOneSecond(List<DateTimeOffset> times)
    {
        times.Sort();
        var best = 0;
        for (int start = 0, end = 0; end < times.Count; end++)
        {
            while (times[end] - times[start] >= TimeSpan.FromSeconds(1))
            {
                start++;
            }

            best = Math.Max(best, end - start + 1);
        }

        return best;
    }
}
