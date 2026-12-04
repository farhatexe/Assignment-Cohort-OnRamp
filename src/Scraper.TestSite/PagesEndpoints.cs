using System.Text;
using System.Text.RegularExpressions;

namespace Scraper.TestSite;

/// <summary>
/// Serves the .html files of the pages folder. To demo versioning, edit a file between two
/// crawls (new version) or delete it (the page is marked removed). Unchanged files answer
/// 304 Not Modified to the crawler's conditional request (ETag / Last-Modified).
/// </summary>
internal static partial class PagesEndpoints
{
    public static void Map(WebApplication app, TestSiteOptions options)
    {
        var folder = Path.IsPathRooted(options.PagesPath)
            ? options.PagesPath
            : Path.Combine(app.Environment.ContentRootPath, options.PagesPath);

        app.MapGet("/pages/", (HttpContext http) =>
        {
            var names = Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*.html").Select(Path.GetFileNameWithoutExtension).Order().ToList()
                : [];
            var body = new StringBuilder("<p>Pages read from disk. Edit or delete a file, then re-crawl.</p>\n<ul>\n");
            foreach (var name in names)
            {
                body.Append("  <li><a href=\"/pages/").Append(name).Append("\">").Append(Html.Encode(name!)).Append("</a></li>\n");
            }

            return Html.Page(http, "Editable pages", body.Append("</ul>").ToString());
        });

        app.MapGet("/pages/{name}", async (HttpContext http, string name) =>
        {
            if (!SafeName().IsMatch(name))
            {
                return Results.NotFound();
            }

            var file = new FileInfo(Path.Combine(folder, name + ".html"));
            if (!file.Exists)
            {
                return Results.NotFound();
            }

            var html = await File.ReadAllTextAsync(file.FullName, http.RequestAborted);
            return Html.WithValidators(http, html, "text/html; charset=utf-8", file.LastWriteTimeUtc);
        });
    }

    /// <summary>Only plain names, so a request cannot read files outside the folder.</summary>
    [GeneratedRegex("^[a-z0-9-]{1,64}$")]
    private static partial Regex SafeName();
}
