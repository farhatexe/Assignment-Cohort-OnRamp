namespace Scraper.Worker;

/// <summary>In-memory counters of this worker container, published by the heartbeat.</summary>
public sealed class WorkerState
{
    private long _processed;
    private long _failed;
    private int _inFlight;

    public string Id { get; } = Environment.MachineName; // the container id in Docker: unique per replica

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    public long Processed => Interlocked.Read(ref _processed);

    public long Failed => Interlocked.Read(ref _failed);

    public int InFlight => Volatile.Read(ref _inFlight);

    public string? CurrentUrl { get; set; }

    public void Begin(string url)
    {
        Interlocked.Increment(ref _inFlight);
        CurrentUrl = url;
    }

    public void End(bool failed)
    {
        Interlocked.Decrement(ref _inFlight);
        Interlocked.Increment(ref _processed);
        if (failed)
        {
            Interlocked.Increment(ref _failed);
        }

        if (InFlight == 0)
        {
            CurrentUrl = null;
        }
    }
}
