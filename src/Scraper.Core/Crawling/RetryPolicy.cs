using System.Net;

namespace Scraper.Core.Crawling;

/// <summary>
/// Exponential backoff with "full jitter": delay = random(0, min(max, base * 2^attempt)).
/// A server's Retry-After always wins when it asks for a longer wait.
/// Jitter spreads retries out so many workers do not retry at the same instant (no retry storm).
/// </summary>
public sealed class RetryPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan maxDelay)
{
    public int MaxAttempts { get; } = maxAttempts;

    public static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.BadGateway
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError;

    /// <summary>Can attempt number <paramref name="attempt"/> (1-based, already failed) be retried?</summary>
    public bool CanRetry(int attempt) => attempt < MaxAttempts;

    public TimeSpan NextDelay(int attempt, TimeSpan? retryAfter, Random random)
    {
        var exponential = baseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, attempt - 1));
        var cap = Math.Min(maxDelay.TotalMilliseconds, exponential);
        var jittered = TimeSpan.FromMilliseconds(random.NextDouble() * cap);

        if (retryAfter is { } serverDelay && serverDelay > jittered)
        {
            // Honor Retry-After, plus a little jitter so all workers do not come back together.
            return serverDelay + TimeSpan.FromMilliseconds(random.Next(0, 250));
        }

        return jittered < TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : jittered;
    }

    /// <summary>Parses Retry-After, which is either seconds ("120") or an HTTP date.</summary>
    public static TimeSpan? ParseRetryAfter(string? header, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        if (int.TryParse(header, out var seconds))
        {
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        if (DateTimeOffset.TryParse(header, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var date))
        {
            var delta = date - now;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        return null;
    }
}
