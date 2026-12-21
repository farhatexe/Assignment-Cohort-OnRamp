namespace Scraper.Core.Search;

/// <summary>
/// Reciprocal rank fusion (Cormack et al., 2009): an item's score is the sum over the ranked lists
/// of 1 / (k + rank), rank counted from 1. It needs only positions, never raw scores, so a keyword
/// rank (ts_rank) and a cosine distance can be combined without tuning weights. An item found by
/// both lists beats one found high in only one. k = 60 is the value from the paper.
/// </summary>
public static class RankFusion
{
    public const int DefaultK = 60;

    /// <summary>
    /// Fuses ranked lists (best first) into one, best first. Ties are broken by the item's best
    /// single rank, then by the item itself, so the same inputs always give the same order.
    /// </summary>
    public static IReadOnlyList<(T Item, double Score)> Fuse<T>(IReadOnlyList<IReadOnlyList<T>> lists, int k = DefaultK)
        where T : notnull, IComparable<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(k);
        var scores = new Dictionary<T, (double Score, int BestRank)>();
        foreach (var list in lists)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var rank = i + 1;
                scores[list[i]] = scores.TryGetValue(list[i], out var s)
                    ? (s.Score + (1.0 / (k + rank)), Math.Min(s.BestRank, rank))
                    : (1.0 / (k + rank), rank);
            }
        }

        return [.. scores
            .OrderByDescending(p => p.Value.Score)
            .ThenBy(p => p.Value.BestRank)
            .ThenBy(p => p.Key)
            .Select(p => (p.Key, p.Value.Score))];
    }
}
