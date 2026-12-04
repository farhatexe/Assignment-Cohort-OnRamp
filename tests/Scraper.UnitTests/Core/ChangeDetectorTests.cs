using Scraper.Core.Content;

namespace Scraper.UnitTests.Core;

public class ChangeDetectorTests
{
    private const string Url = "https://books.example/item";

    [Fact]
    public void Same_content_with_different_noise_has_the_same_hash()
    {
        var a = HtmlCleaner.Clean("<body><h1>Title</h1><p>Body</p><script>ts=1</script><div class='ad'>Ad A</div></body>", Url);
        var b = HtmlCleaner.Clean("<body><h1>Title</h1>  <p>Body</p><script>ts=2</script><div class='ad'>Ad B</div></body>", Url);

        Assert.Equal(ChangeDetector.ComputeHash(a), ChangeDetector.ComputeHash(b));
    }

    [Fact]
    public void Changed_text_changes_the_hash()
    {
        var a = HtmlCleaner.Clean("<body><h1>Title</h1><p>Price 10</p></body>", Url);
        var b = HtmlCleaner.Clean("<body><h1>Title</h1><p>Price 12</p></body>", Url);

        Assert.NotEqual(ChangeDetector.ComputeHash(a), ChangeDetector.ComputeHash(b));
    }

    [Theory]
    [InlineData(null, "h1", false, ChangeKind.New)]
    [InlineData("h1", "h1", false, ChangeKind.Unchanged)]
    [InlineData("h1", "h2", false, ChangeKind.Changed)]
    [InlineData("h1", null, true, ChangeKind.Unchanged)] // HTTP 304 Not Modified
    public void Detects_change_kind(string? previous, string? current, bool notModified, ChangeKind expected) =>
        Assert.Equal(expected, ChangeDetector.Detect(previous, current, notModified));
}
