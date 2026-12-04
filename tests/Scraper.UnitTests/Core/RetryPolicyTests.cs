using System.Net;
using Scraper.Core.Crawling;

namespace Scraper.UnitTests.Core;

public class RetryPolicyTests
{
    private readonly RetryPolicy _policy = new(maxAttempts: 4, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public void Classifies_transient_status_codes(HttpStatusCode status, bool transient) =>
        Assert.Equal(transient, RetryPolicy.IsTransient(status));

    [Fact]
    public void Stops_after_max_attempts()
    {
        Assert.True(_policy.CanRetry(3));
        Assert.False(_policy.CanRetry(4));
    }

    [Fact]
    public void Delay_grows_exponentially_and_is_capped()
    {
        var random = new Random(42);
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            var cap = Math.Min(30_000, 1000 * Math.Pow(2, attempt - 1));
            var delay = _policy.NextDelay(attempt, null, random);
            Assert.InRange(delay.TotalMilliseconds, 100, cap);
        }
    }

    [Fact]
    public void Retry_after_is_honored_when_longer()
    {
        var delay = _policy.NextDelay(1, TimeSpan.FromSeconds(20), new Random(1));
        Assert.InRange(delay.TotalSeconds, 20, 20.25);
    }

    [Fact]
    public void Parses_retry_after_seconds_and_dates()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromSeconds(5), RetryPolicy.ParseRetryAfter("5", now));
        Assert.Equal(TimeSpan.FromSeconds(30), RetryPolicy.ParseRetryAfter("Thu, 01 Jan 2026 12:00:30 GMT", now));
        Assert.Null(RetryPolicy.ParseRetryAfter("soon", now));
        Assert.Null(RetryPolicy.ParseRetryAfter(null, now));
    }
}
