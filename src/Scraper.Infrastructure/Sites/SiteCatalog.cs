using System.Text.Json;
using System.Text.Json.Serialization;
using Scraper.Core.Sites;

namespace Scraper.Infrastructure.Sites;

/// <summary>The configured sites, read once from config/sites.json.</summary>
public sealed class SiteCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Dictionary<string, SiteDefinition> _sites;

    public SiteCatalog(IEnumerable<SiteDefinition> sites) =>
        _sites = sites.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<SiteDefinition> All => _sites.Values;

    public SiteDefinition? Find(string key) => _sites.GetValueOrDefault(key);

    public static List<SiteDefinition> Load(string path)
    {
        var full = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
        if (!File.Exists(full))
        {
            full = Path.GetFullPath(path);
        }

        return JsonSerializer.Deserialize<List<SiteDefinition>>(File.ReadAllText(full), Json)
            ?? throw new InvalidOperationException($"No sites found in {full}");
    }
}
