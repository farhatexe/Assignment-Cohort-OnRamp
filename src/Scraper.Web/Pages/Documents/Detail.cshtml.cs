using System.Net;
using Microsoft.AspNetCore.Mvc;
using Scraper.Core.Content;
using Scraper.Web.Api;

namespace Scraper.Web.Pages.Documents;

/// <summary>One document: cleaned structured content, source URL, fields, links and version history.
/// "?version=N" shows an older version.</summary>
public sealed class DetailModel(ApiClient api) : ApiPage
{
    public DocumentDetail? Document { get; private set; }

    public IReadOnlyList<VersionSummary> Versions { get; private set; } = [];

    public IReadOnlyList<LinkInfo> Links { get; private set; } = [];

    /// <summary>The version being shown (the current one unless ?version= is given).</summary>
    public int ShownVersion { get; private set; }

    public string ShownTitle { get; private set; } = string.Empty;

    public IReadOnlyList<ContentBlock> Blocks { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Fields { get; private set; } = new Dictionary<string, string>();

    public async Task<IActionResult> OnGetAsync(Guid id, int? version, CancellationToken ct)
    {
        try
        {
            Document = await api.GetDocumentAsync(id, ct);
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return NotFound();
        }

        ShownVersion = Document.Version;
        ShownTitle = Document.Title;
        Blocks = Document.Blocks;
        Fields = Document.Fields;

        await TryAsync(async () =>
        {
            Versions = await api.GetVersionsAsync(id, ct);
            Links = await api.GetLinksAsync(id, ct);
            if (version is { } v && v != Document.Version)
            {
                var old = await api.GetVersionAsync(id, v, ct);
                ShownVersion = old.Version;
                ShownTitle = old.Title;
                Blocks = old.Blocks;
                Fields = old.Fields;
            }
        });

        return Page();
    }
}
