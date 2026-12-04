using Microsoft.AspNetCore.Mvc;
using Scraper.Web.Api;

namespace Scraper.Web.Pages;

/// <summary>Keyword search on the full-text index, with highlighted snippets and a site filter.</summary>
public sealed class SearchModel(ApiClient api) : ApiPage
{
    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Site { get; set; }

    [BindProperty(SupportsGet = true, Name = "p")]
    public int PageNumber { get; set; } = 1;

    public SearchResult? Result { get; private set; }

    public IReadOnlyList<SiteInfo> Sites { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await TryAsync(async () => Sites = await api.GetSitesAsync(ct));
        if (!string.IsNullOrWhiteSpace(Q))
        {
            await TryAsync(async () => Result = await api.SearchAsync(Q.Trim(), Site, Math.Max(1, PageNumber), ct));
        }
    }
}
