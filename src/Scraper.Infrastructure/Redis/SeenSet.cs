using StackExchange.Redis;

namespace Scraper.Infrastructure.Redis;

public enum Admission
{
    /// <summary>Already seen in this crawl: skip.</summary>
    AlreadySeen = 0,

    /// <summary>New URL, within the page limit: enqueue it.</summary>
    Admitted = 1,

    /// <summary>New URL, but the crawl reached its page limit.</summary>
    OverLimit = 2,
}

/// <summary>
/// The "seen" set shared by all workers: one Redis set per crawl holding URL hashes.
/// SADD tells us atomically whether a URL is new, and a counter enforces the crawl's page limit.
/// (The database's unique (CrawlId, UrlHash) key is the durable backup of this fast check.)
/// </summary>
public sealed class SeenSet(IConnectionMultiplexer redis)
{
    private const string Script = """
        if redis.call('SADD', KEYS[1], ARGV[1]) == 0 then return 0 end
        local n = redis.call('INCR', KEYS[2])
        redis.call('EXPIRE', KEYS[1], ARGV[3])
        redis.call('EXPIRE', KEYS[2], ARGV[3])
        if n > tonumber(ARGV[2]) then return 2 end
        return 1
        """;

    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);

    public async Task<Admission> TryAdmitAsync(Guid crawlId, string urlHash, int maxPages)
    {
        var result = (int)await redis.GetDatabase().ScriptEvaluateAsync(
            Script,
            [new RedisKey($"crawl:{{{crawlId:N}}}:seen"), new RedisKey($"crawl:{{{crawlId:N}}}:admitted")],
            [urlHash, maxPages, (long)Ttl.TotalSeconds]);
        return (Admission)result;
    }

    public async Task<long> CountAsync(Guid crawlId) =>
        await redis.GetDatabase().SetLengthAsync($"crawl:{{{crawlId:N}}}:seen");
}
