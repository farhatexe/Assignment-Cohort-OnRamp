namespace Scraper.Core.Graph;

/// <summary>
/// One unit of graph extraction on the extract queue: "extract the course records of this document version".
/// </summary>
/// <param name="Model">The model to use; null for the configured extraction model (decision D1). Set by the 50-record comparison.</param>
/// <param name="Courses">Only these course keys (a sample); null for every record of the page.</param>
public sealed record ExtractJob(
    Guid DocumentId,
    int Version,
    Guid CrawlId,
    string SiteKey,
    string Url,
    string? Model = null,
    IReadOnlyList<string>? Courses = null,
    int Attempt = 1,
    string? LastError = null);
