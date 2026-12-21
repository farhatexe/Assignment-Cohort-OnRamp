using Scraper.Core.Search;

namespace Scraper.UnitTests.Core;

public sealed class RankFusionTests
{
    [Fact]
    public void Item_found_by_both_lists_beats_items_found_by_one()
    {
        IReadOnlyList<string>[] lists = [["a", "b", "c"], ["d", "c", "e"]];

        var fused = RankFusion.Fuse(lists);

        Assert.Equal("c", fused[0].Item); // 3rd and 2nd: 1/63 + 1/62
        Assert.Equal(1.0 / 63 + 1.0 / 62, fused[0].Score, precision: 12);
        Assert.Equal(["c", "a", "d", "b", "e"], fused.Select(f => f.Item)); // a and d tie (both first once): broken by name
    }

    [Fact]
    public void Same_input_gives_the_same_order_and_empty_lists_are_fine()
    {
        IReadOnlyList<int>[] lists = [[3, 1, 2], [], [2, 3]];

        Assert.Equal(RankFusion.Fuse(lists).Select(f => f.Item), RankFusion.Fuse(lists).Select(f => f.Item));
        Assert.Equal([3, 2, 1], RankFusion.Fuse(lists).Select(f => f.Item));
        Assert.Empty(RankFusion.Fuse(new IReadOnlyList<int>[] { [], [] }));
    }

    [Fact]
    public void Smaller_k_gives_more_weight_to_the_top_ranks()
    {
        // x is first in one list; y is second in both.
        IReadOnlyList<string>[] lists = [["x", "y"], ["z", "y"]];

        Assert.Equal("y", RankFusion.Fuse(lists, k: 60)[0].Item); // 2/62 > 1/61
        Assert.Equal(["x", "z", "y"], RankFusion.Fuse(lists, k: 0).Select(f => f.Item)); // all score 1: best single rank, then name
    }
}
