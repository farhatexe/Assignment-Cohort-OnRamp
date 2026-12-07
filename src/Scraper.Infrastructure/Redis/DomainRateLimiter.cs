using System.Diagnostics;
using StackExchange.Redis;

namespace Scraper.Infrastructure.Redis;

/// <summary>
/// Per-domain token bucket stored in Redis and shared by ALL workers.
/// With 8 workers and 1 request/second, the domain still gets at most 1 request/second in total,
/// because every worker takes its token from the same bucket.
///
/// The Lua script runs atomically inside Redis and uses Redis' own clock (TIME), so worker
/// clocks do not matter. A token is taken only when one is free NOW, right before the request
/// is sent. If none is free, the script says how long until the next one; the caller sleeps that
/// long and asks again. So a worker that wakes up late (busy machine, GC pause) simply takes its
/// token late: late workers can never send a burst together, as they could with tokens reserved
/// in advance.
/// </summary>
public sealed class DomainRateLimiter(IConnectionMultiplexer redis)
{
    // Returns 0 when a token was taken, otherwise the milliseconds until the next token.
    private const string Script = """
        local rate = tonumber(ARGV[1])
        local burst = tonumber(ARGV[2])
        local t = redis.call('TIME')
        local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local data = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(data[1])
        local ts = tonumber(data[2])
        if tokens == nil then tokens = burst; ts = now end
        tokens = math.min(burst, tokens + math.max(0, now - ts) * rate / 1000)
        local wait = 0
        if tokens >= 1 then
          tokens = tokens - 1
        else
          wait = math.max(1, math.ceil((1 - tokens) * 1000 / rate))
        end
        redis.call('HSET', KEYS[1], 'tokens', tostring(tokens), 'ts', tostring(now))
        redis.call('PEXPIRE', KEYS[1], 3600000)
        return wait
        """;

    /// <summary>
    /// Takes a token for <paramref name="host"/> if one is free now. When not granted,
    /// <see cref="RateLimitDecision.Wait"/> is the time until the next token.
    /// </summary>
    public async Task<RateLimitDecision> TryAcquireAsync(string host, double requestsPerSecond, int burst)
    {
        var wait = (long)await redis.GetDatabase().ScriptEvaluateAsync(
            Script,
            [new RedisKey($"ratelimit:{host.ToLowerInvariant()}")],
            [requestsPerSecond, Math.Max(1, burst)]);

        return new RateLimitDecision(wait == 0, TimeSpan.FromMilliseconds(wait));
    }

    /// <summary>
    /// Waits until a token is taken (Granted, Wait = time spent waiting), or gives up when the
    /// next token is further away than <paramref name="maxWait"/> allows (not Granted, Wait = time
    /// until the next token: re-queue the job with that delay instead of holding the worker).
    /// </summary>
    public async Task<RateLimitDecision> WaitTurnAsync(string host, double requestsPerSecond, int burst, TimeSpan maxWait, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var decision = await TryAcquireAsync(host, requestsPerSecond, burst);
            if (decision.Granted)
            {
                return decision with { Wait = waited.Elapsed };
            }

            if (waited.Elapsed + decision.Wait > maxWait)
            {
                return decision;
            }

            // Another worker may take the token first; then we simply ask again.
            await Task.Delay(decision.Wait, ct);
        }
    }
}

/// <param name="Granted">True: a token was taken, send the request now. False: re-queue after <paramref name="Wait"/>.</param>
/// <param name="Wait">Granted: how long the caller waited. Not granted: time until the next token.</param>
public readonly record struct RateLimitDecision(bool Granted, TimeSpan Wait);
