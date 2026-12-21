using System.Text.Json;
using Scraper.Core.Content;
using Scraper.Core.Graph;

namespace Scraper.UnitTests.Graph;

/// <summary>The crawled pages in samples/*.jsonl (exported from the database), read into course records.</summary>
internal static class Samples
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<SampleDoc> Load(string site)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "samples")))
        {
            dir = dir.Parent;
        }

        var file = Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("samples/ not found"), "samples", $"{site}.jsonl");
        return [.. File.ReadLines(file).Select(l => JsonSerializer.Deserialize<SampleDoc>(l, Json)!)];
    }

    public static IReadOnlyList<CourseRecord> Records(SampleDoc doc, string site) =>
        CourseRecords.Read(Ontology.Default, site, doc.Title, doc.Fields ?? [], doc.Blocks);

    public static List<CourseRecord> Records(string site) => [.. Load(site).SelectMany(d => Records(d, site))];

    public static CourseRecord Record(string site, string key) => Records(site).Single(r => r.Key == key);

    internal sealed record SampleDoc(string Url, string Title, List<ContentBlock> Blocks, Dictionary<string, string>? Fields);
}
