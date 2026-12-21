using Scraper.Web.Api;

namespace Scraper.Web;

/// <summary>What the shared graph view (Pages/_GraphCanvas) draws: the start nodes, the nodes and the edges with their evidence.</summary>
public sealed record GraphCanvasModel(
    IReadOnlyList<string> Start, IReadOnlyList<GraphNodeView> Nodes, IReadOnlyList<GraphEdgeView> Edges, int Depth = 1, string? Types = null);
