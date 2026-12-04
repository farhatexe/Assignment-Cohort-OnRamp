using Microsoft.AspNetCore.Mvc;
using Scraper.Web.Api;

namespace Scraper.Web.Pages.Documents;

/// <summary>Browse all cleaned documents, filtered by site.</summary>
public sealed class IndexModel(ApiClient api) : ApiPage
{
    [BindProperty(SupportsGet = true)]
    public string? Site { get; set; }

    [BindProperty(SupportsGet = true, Name = "p")]
    public int PageNumber { get; set; } = 1;

    public Paged<DocumentSummary>? Documents { get; private set; }

    public IReadOnlyList<SiteInfo> Sites { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await TryAsync(async () =>
        {
            Sites = await api.GetSitesAsync(ct);
            Documents = await api.GetDocumentsAsync(Site, Math.Max(1, PageNumber), ct);
        });
    }
}
