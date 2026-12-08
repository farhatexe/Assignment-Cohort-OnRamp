namespace Scraper.Infrastructure;

/// <summary>Crawler settings, bound from the "Crawler" config section (env: Crawler__UserAgent, ...).</summary>
public sealed class CrawlerOptions
{
    public const string Section = "Crawler";

    /// <summary>Descriptive User-Agent with a contact address, as the assignment requires.</summary>
    public string UserAgent { get; set; } = "CohortScraper/1.0 (+https://github.com/farhatexe/Assignment-Cohort-OnRamp)";

    /// <summary>Attempts per URL before it goes to the dead-letter queue.</summary>
    public int MaxAttempts { get; set; } = 4;

    public double BaseDelaySeconds { get; set; } = 1;

    public double MaxDelaySeconds { get; set; } = 60;

    public int RequestTimeoutSeconds { get; set; } = 20;

    /// <summary>
    /// Browser mode: time to load one page with everything it needs. A JavaScript app can load
    /// over a hundred script files, each waiting for a rate-limit token of its host.
    /// </summary>
    public int BrowserTimeoutSeconds { get; set; } = 120;

    /// <summary>Messages processed at the same time by ONE worker container (scale out with more containers).</summary>
    public int Concurrency { get; set; } = 1;

    /// <summary>Waits for the shared rate limiter longer than this are not slept: the job is re-queued with a delay.</summary>
    public double MaxRateLimitWaitSeconds { get; set; } = 10;

    /// <summary>How long a downloaded robots.txt is trusted (RFC 9309 suggests up to 24h).</summary>
    public int RobotsCacheMinutes { get; set; } = 1440;

    /// <summary>Largest HTML body we accept.</summary>
    public int MaxBodyBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Playwright browser server used for JavaScript sites.</summary>
    public string BrowserWsEndpoint { get; set; } = "ws://browser:3000/";

    /// <summary>JSON file with the site definitions.</summary>
    public string SitesPath { get; set; } = "config/sites.json";
}
