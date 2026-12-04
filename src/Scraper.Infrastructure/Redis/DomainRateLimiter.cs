using StackExchange.Redis;

namespace Scraper.Infrastructure.Redis;

/// <summary>
/// Per-domain token bucket stored in Redis and shared by ALL workers.
/// With 8 workers and 1 request/second, the domain still gets at most 1 request/second in total,
/// because every worker takes its token from the same bucket.
///
/// The Lua script runs atomically inside Redis and uses Redis' own clock (TIME), so worker
/// clocks do not matter. If no token is free, the caller is given a reserved slot in the
/// future (the bucket goes negative) and must wait exactly that long; if that wait is longer
/// than <c>maxWait</c>, nothing is reserved and the caller should re-queue the job instead.
/// </summary>
public sealed class DomainRateLimiter(IConnectionMultiplexer redis)
{
    private const string Script = """
        local rate = tonumber(ARGV[1])
        local burst = tonumber(ARGV[2])
        local maxWait = tonumber(ARGV[3])
        local t = redis.call('TIME')
        local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local data = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(data[1])
        local ts = tonumber(data[2])
        if tokens == nil then tokens = burst; ts = now end
        tokens = math.min(burst, tokens + math.max(0, now - ts) * rate / 1000)
        local wait = 0
        if tokens < 1 then
          wait = math.ceil((1 - tokens) * 1000 / rate)
          if wait > maxWait then
            redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'ts', tostring(now))
            return -wait
          end
        end
        tokens = tokens - 1
        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'ts', tostring(now))
        redis.call('PEXPIRE', KEYS[1], 3600000)
        return wait
        """;

    /// <summary>
    /// Takes a token for <paramref name="host"/>. Returns how long to wait before sending the request,
    /// or null when the wait would exceed <paramref name="maxWait"/> (re-queue the job with that delay instead).
    /// </summary>
    public async Task<RateLimitDecision> AcquireAsync(string host, double requestsPerSecond, int burst, TimeSpan maxWait)
    {
        var result = (long)await redis.GetDatabase().ScriptEvaluateAsync(
            Script,
            [new RedisKey($"ratelimit:{host.ToLowerInvariant()}")],
            [requestsPerSecond, Math.Max(1, burst), (long)maxWait.TotalMilliseconds]);

        return result < 0
            ? new RateLimitDecision(false, TimeSpan.FromMilliseconds(-result))
            : new RateLimitDecision(true, TimeSpan.FromMilliseconds(result));
    }

    /// <summary>Takes a token and sleeps until its slot; false if the slot is too far away.</summary>
    public async Task<RateLimitDecision> WaitTurnAsync(string host, double requestsPerSecond, int burst, TimeSpan maxWait, CancellationToken ct)
    {
        var decision = await AcquireAsync(host, requestsPerSecond, burst, maxWait);
        if (decision.Granted && decision.Wait > TimeSpan.Zero)
        {
            await Task.Delay(decision.Wait, ct);
        }

        return decision;
    }
}

/// <param name="Granted">True: a slot was reserved, go after <paramref name="Wait"/>. False: re-queue after <paramref name="Wait"/>.</param>
public readonly record struct RateLimitDecision(bool Granted, TimeSpan Wait);
