using System.Collections.Concurrent;

namespace Scraper.Infrastructure.Fetching;

/// <summary>A script response kept by <see cref="ScriptCache"/>.</summary>
public sealed record CachedScript(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

/// <summary>
/// Script files that browser pages loaded, kept in the worker's memory and served to later pages
/// without sending a request. Playwright turns off the browser's own HTTP cache when it routes
/// requests (we route them all, for the rate limit), and a JavaScript app can load dozens of
/// script files on every page. Without this cache, each page would download them all again.
/// Only successful responses that the server allows to be stored are kept, up to a size limit.
/// </summary>
public sealed class ScriptCache(long maxBytes = ScriptCache.DefaultMaxBytes)
{
    public const long DefaultMaxBytes = 64 * 1024 * 1024;

    // Headers that described the original transfer, not the body we keep (already decoded).
    private static readonly HashSet<string> TransferHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-encoding", "content-length", "transfer-encoding", "connection", "set-cookie",
    };

    private readonly ConcurrentDictionary<string, CachedScript> _items = new();
    private long _bytes;

    public int Count => _items.Count;

    public long Bytes => Interlocked.Read(ref _bytes);

    public bool TryGet(string url, out CachedScript script) => _items.TryGetValue(url, out script!);

    /// <summary>Keeps the response if it may be cached and fits; returns whether it was kept.</summary>
    public bool TryAdd(string url, int status, IEnumerable<KeyValuePair<string, string>> headers, byte[] body)
    {
        var kept = Cleaned(headers);
        if (status != 200 || !MayStore(kept) || _items.ContainsKey(url))
        {
            return false;
        }

        if (Interlocked.Add(ref _bytes, body.LongLength) > maxBytes)
        {
            Interlocked.Add(ref _bytes, -body.LongLength);
            return false;
        }

        if (!_items.TryAdd(url, new CachedScript(status, kept, body)))
        {
            Interlocked.Add(ref _bytes, -body.LongLength); // another page added it first
            return false;
        }

        return true;
    }

    /// <summary>The headers to send back with a cached or fetched body.</summary>
    public static List<KeyValuePair<string, string>> Cleaned(IEnumerable<KeyValuePair<string, string>> headers) =>
        headers.Where(h => !TransferHeaders.Contains(h.Key)).ToList();

    private static bool MayStore(IEnumerable<KeyValuePair<string, string>> headers)
    {
        var cacheControl = headers.FirstOrDefault(h => h.Key.Equals("cache-control", StringComparison.OrdinalIgnoreCase)).Value ?? "";
        return !cacheControl.Contains("no-store", StringComparison.OrdinalIgnoreCase) &&
               !cacheControl.Contains("no-cache", StringComparison.OrdinalIgnoreCase) &&
               !cacheControl.Contains("private", StringComparison.OrdinalIgnoreCase);
    }
}
