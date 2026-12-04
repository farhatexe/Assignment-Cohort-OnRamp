using System.Text.Json;
using StackExchange.Redis;

namespace Scraper.Infrastructure.Redis;

public sealed record WorkerInfo(string Id, string Host, DateTimeOffset StartedAt, DateTimeOffset LastSeen, long Processed, long Failed, string? CurrentUrl);

/// <summary>
/// Live view of the worker fleet. Each worker writes a heartbeat key that expires after
/// a few seconds; a worker that is killed simply stops refreshing it and drops off the list.
/// Also keeps global counters shown on the dashboard.
/// </summary>
public sealed class WorkerRegistry(IConnectionMultiplexer redis)
{
    public static readonly TimeSpan HeartbeatTtl = TimeSpan.FromSeconds(15);
    private const string Prefix = "worker:";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task HeartbeatAsync(WorkerInfo info) =>
        redis.GetDatabase().StringSetAsync(Prefix + info.Id, JsonSerializer.Serialize(info, Json), HeartbeatTtl);

    public Task RemoveAsync(string workerId) => redis.GetDatabase().KeyDeleteAsync(Prefix + workerId);

    public async Task<IReadOnlyList<WorkerInfo>> GetActiveAsync()
    {
        var db = redis.GetDatabase();
        var workers = new List<WorkerInfo>();
        foreach (var endpoint in redis.GetEndPoints())
        {
            await foreach (var key in redis.GetServer(endpoint).KeysAsync(pattern: Prefix + "*"))
            {
                var value = await db.StringGetAsync(key);
                if (value.HasValue && JsonSerializer.Deserialize<WorkerInfo>(value.ToString(), Json) is { } info)
                {
                    workers.Add(info);
                }
            }
        }

        return workers.OrderBy(w => w.Id, StringComparer.Ordinal).ToList();
    }

    public Task IncrementAsync(string counter) => redis.GetDatabase().StringIncrementAsync("stats:" + counter);

    public async Task<long> GetCounterAsync(string counter) =>
        (long?)await redis.GetDatabase().StringGetAsync("stats:" + counter) ?? 0;
}
