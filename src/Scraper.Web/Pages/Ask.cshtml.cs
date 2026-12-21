using System.Net;
using Microsoft.AspNetCore.Mvc;
using Scraper.Web.Api;

namespace Scraper.Web.Pages;

/// <summary>
/// Ask a question (Phase 2): the answer with numbered citations that open the source page, in mode
/// "rag" (hybrid search) or "graph" (GraphRAG, with the subgraph it used). Asking is a POST: every
/// question is a paid model call, so a reload or a link never asks again by itself.
/// </summary>
public sealed class AskModel(ApiClient api) : ApiPage
{
    public static readonly string[] Modes = ["rag", "graph"];

    [BindProperty]
    public string? Question { get; set; }

    [BindProperty]
    public string Mode { get; set; } = "graph";

    [BindProperty]
    public string? Site { get; set; }

    public Answer? Answer { get; private set; }

    public IReadOnlyList<SiteInfo> Sites { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) => await TryAsync(async () => Sites = await api.GetSitesAsync(ct));

    public async Task OnPostAsync(CancellationToken ct)
    {
        await TryAsync(async () => Sites = await api.GetSitesAsync(ct));
        if (string.IsNullOrWhiteSpace(Question))
        {
            Error = "Type a question.";
            return;
        }

        Mode = Modes.Contains(Mode) ? Mode : "graph";
        try
        {
            Answer = await api.AskAsync(Question.Trim(), Mode, Site, ct);
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
        {
            Error = "Too many questions in the last minute; please wait a moment.";
        }
        catch (ApiException ex) when (ex.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            Error = ex.Message;
        }
    }

    /// <summary>The citation with this number, for the [n] links in the answer.</summary>
    public AnswerCitation? Citation(int number) => Answer?.Citations.FirstOrDefault(c => c.Number == number);
}
