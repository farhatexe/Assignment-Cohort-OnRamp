using Microsoft.AspNetCore.Mvc;
using Scraper.Web.Api;

namespace Scraper.Web.Pages;

/// <summary>
/// Dashboard. Everyone sees crawl progress, queue length, active workers and errors
/// (refreshed every few seconds by polling the "Live" handler). Admins can also start
/// crawls and retry failed jobs; those handlers re-check the role server-side.
/// </summary>
public sealed class IndexModel(ApiClient api) : ApiPage
{
    public StatsResponse? Stats { get; private set; }

    public IReadOnlyList<CrawlProgress> Crawls { get; private set; } = [];

    public IReadOnlyList<DeadLetterInfo> DeadLetters { get; private set; } = [];

    public IReadOnlyList<SiteInfo> Sites { get; private set; } = [];

    [BindProperty]
    public StartCrawlForm Start { get; set; } = new();

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (IsAdmin)
        {
            await TryAsync(async () => Sites = await api.GetSitesAsync(ct));
        }
    }

    /// <summary>Polled by site.js: returns only the live part of the page.</summary>
    public async Task<IActionResult> OnGetLiveAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        return Partial("_Live", this);
    }

    public async Task<IActionResult> OnPostStartAsync(CancellationToken ct)
    {
        if (!IsAdmin)
        {
            return Forbid();
        }

        if (await TryAsync(async () =>
            {
                var crawl = await api.StartCrawlAsync(Start.Site, Start.Mode, Start.MaxPages, Start.MaxDepth, ct);
                Message = $"Started {crawl.Mode.ToLowerInvariant()} crawl of '{crawl.Site}'.";
            }))
        {
            return RedirectToPage();
        }

        await OnGetAsync(ct); // show the error next to the form
        return Page();
    }

    public async Task<IActionResult> OnPostRetryAsync(long id, CancellationToken ct)
    {
        if (!IsAdmin)
        {
            return Forbid();
        }

        if (await TryAsync(() => api.RetryDeadLetterAsync(id, ct)))
        {
            Message = "Job sent back to the queue.";
        }
        else
        {
            Message = Error;
        }

        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        await TryAsync(async () =>
        {
            Stats = await api.GetStatsAsync(ct);
            var progress = await Task.WhenAll(Stats.RecentCrawls.Take(5).Select(c => api.GetCrawlAsync(c.Id, ct)));
            Crawls = progress;
            if (IsAdmin)
            {
                DeadLetters = (await api.GetDeadLettersAsync(ct)).Items;
            }
        });
    }

    public sealed class StartCrawlForm
    {
        public string Site { get; set; } = string.Empty;

        public string Mode { get; set; } = "Full";

        public int? MaxPages { get; set; }

        public int? MaxDepth { get; set; }
    }
}
