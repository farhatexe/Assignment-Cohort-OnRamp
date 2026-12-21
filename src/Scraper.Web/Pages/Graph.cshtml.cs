using Microsoft.AspNetCore.Mvc;
using Scraper.Web.Api;

namespace Scraper.Web.Pages;

/// <summary>
/// The graph view (Phase 2): search a node by code or name, see its neighborhood (Cytoscape.js),
/// click an edge to see the pages that state it, click a node to move there.
/// </summary>
public sealed class GraphModel(ApiClient api) : ApiPage
{
    public static readonly string[] EdgeTypes = ["REQUIRES", "EXCLUDES", "CROSS_LISTED_AS", "REPLACES", "COVERS", "IN_DEPARTMENT", "PART_OF", "COUNTS_FOR", "LINKS_TO"];

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Node { get; set; }

    [BindProperty(SupportsGet = true)]
    public int Depth { get; set; } = 1;

    [BindProperty(SupportsGet = true)]
    public string? Types { get; set; }

    public IReadOnlyList<GraphNodeView> Found { get; private set; } = [];

    public Subgraph? Subgraph { get; private set; }

    public bool Missing { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        Depth = Math.Clamp(Depth, 1, 3);
        Types = EdgeTypes.Contains(Types) ? Types : null;
        if (!string.IsNullOrWhiteSpace(Q))
        {
            await TryAsync(async () => Found = (await api.FindNodesAsync(Q.Trim(), ct)).Nodes);
            if (Node is null && Found.Count == 1)
            {
                Node = Found[0].Key;
            }
        }

        if (!string.IsNullOrWhiteSpace(Node))
        {
            try
            {
                Subgraph = await api.GetNeighborsAsync(Node, Depth, Types, ct);
            }
            catch (ApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
            {
                Missing = true;
            }
            catch (ApiException ex) when (ex.Status is not (System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden))
            {
                Error = ex.Message;
            }
        }
    }
}
