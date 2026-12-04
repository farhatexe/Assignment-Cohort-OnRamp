using System.Globalization;
using System.Text;

namespace Scraper.TestSite;

/// <summary>
/// A paginated catalog with 500+ pages (600 items + 24 listing pages by default).
/// Content is generated from the item number, so every run serves the same pages.
/// Each listing page links to every other listing page, so all items are at depth 2.
/// </summary>
internal static class CatalogEndpoints
{
    private static readonly string[] Adjectives = ["Compact", "Classic", "Smart", "Portable", "Heavy-duty", "Silent", "Modular", "Solar"];
    private static readonly string[] Nouns = ["Lamp", "Kettle", "Backpack", "Speaker", "Desk", "Bicycle", "Camera", "Tent", "Clock", "Fan"];
    private static readonly string[] Categories = ["Home", "Outdoor", "Electronics", "Office", "Travel"];

    public static void Map(WebApplication app, TestSiteOptions options)
    {
        var pageCount = (options.CatalogItems + options.ItemsPerPage - 1) / options.ItemsPerPage;

        app.MapGet("/catalog", (HttpContext http, int? page) =>
        {
            var current = page ?? 1;
            if (current < 1 || current > pageCount)
            {
                return Results.NotFound();
            }

            var body = new StringBuilder();
            body.Append(CultureInfo.InvariantCulture, $"<p>Page {current} of {pageCount}.</p>\n<ul class=\"items\">\n");
            var first = ((current - 1) * options.ItemsPerPage) + 1;
            var last = Math.Min(current * options.ItemsPerPage, options.CatalogItems);
            for (var id = first; id <= last; id++)
            {
                body.Append(CultureInfo.InvariantCulture, $"  <li><a href=\"/catalog/items/{id}\">{Html.Encode(Name(id))}</a> - {Price(id)}</li>\n");
            }

            body.Append("</ul>\n<nav class=\"pager\">");
            for (var p = 1; p <= pageCount; p++)
            {
                body.Append(CultureInfo.InvariantCulture, $" <a href=\"{PageUrl(p)}\">{p}</a>");
            }

            body.Append("</nav>\n<p><a href=\"/private/admin\">Staff area</a> (blocked by robots.txt)</p>");
            return Html.Page(http, $"Catalog - page {current}", body.ToString());
        });

        app.MapGet("/catalog/items/{id:int}", (HttpContext http, int id) =>
        {
            if (id < 1 || id > options.CatalogItems)
            {
                return Results.NotFound();
            }

            var listingPage = ((id - 1) / options.ItemsPerPage) + 1;
            var related = Enumerable.Range(1, 3).Select(n => ((id + (n * 97) - 1) % options.CatalogItems) + 1);
            var body = new StringBuilder();
            body.Append(CultureInfo.InvariantCulture, $"""
                <p class="category">{Categories[id % Categories.Length]}</p>
                <p class="price">{Price(id)}</p>
                <p class="stock">{(id % 7 == 0 ? "Out of stock" : "In stock")}</p>
                <h2>Description</h2>
                <p>The {Html.Encode(Name(id))} is item number {id} of the test catalog. It is generated, so its text never changes between runs.</p>
                <h2>Specifications</h2>
                <table>
                  <tr><th>SKU</th><th>Weight</th><th>Warranty</th></tr>
                  <tr><td>SKU-{id:D5}</td><td>{(id % 50) + 1}.{id % 10} kg</td><td>{(id % 3) + 1} years</td></tr>
                </table>
                <h2>Features</h2>
                <ul><li>Feature A{id % 5}</li><li>Feature B{id % 4}</li></ul>
                <h2>Related</h2>
                <ul>
                """);
            foreach (var other in related)
            {
                body.Append(CultureInfo.InvariantCulture, $"<li><a href=\"/catalog/items/{other}\">{Html.Encode(Name(other))}</a></li>");
            }

            body.Append(CultureInfo.InvariantCulture, $"</ul>\n<p><a href=\"{PageUrl(listingPage)}\">Back to page {listingPage}</a></p>");
            return Html.Page(http, Name(id), body.ToString());
        });
    }

    /// <summary>Page 1 is always "/catalog", so the same page never has two URLs.</summary>
    public static string PageUrl(int page) => page == 1 ? "/catalog" : string.Create(CultureInfo.InvariantCulture, $"/catalog?page={page}");

    public static string Name(int id) =>
        $"{Adjectives[id % Adjectives.Length]} {Nouns[(id / Adjectives.Length) % Nouns.Length]} {id}";

    public static string Price(int id) => string.Create(CultureInfo.InvariantCulture, $"${(id * 37 % 9000 + 500) / 100m:0.00}");
}
