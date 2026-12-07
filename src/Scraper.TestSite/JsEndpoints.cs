namespace Scraper.TestSite;

/// <summary>
/// The same catalog, but the HTML is an empty shell: a script fetches JSON and builds the page.
/// A plain HTTP fetch sees no content, so this site needs the browser fetch mode.
/// When rendering is done the script sets data-ready on #app (use it as waitForSelector).
/// </summary>
internal static class JsEndpoints
{
    public const int Items = 30;

    // The page loads its code from a separate file (like a real JavaScript app), so a crawl can
    // show that the worker downloads it once, not once per page. It also calls a "tracker" host,
    // which the site config blocks: the test site's request log should never show that host.
    private const string Shell = """
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><title>JavaScript catalog</title></head>
        <body>
        <main id="app"><p>Loading...</p></main>
        <script src="/js/app.js"></script>
        </body>
        </html>
        """;

    private const string AppScript = """
        const app = document.getElementById('app');
        const esc = s => String(s).replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
        const id = location.pathname.match(/\/js\/items\/(\d+)/)?.[1];
        fetch('http://testsite-tracker:8080/beacon', { method: 'POST', mode: 'no-cors' }).catch(() => {});
        fetch(id ? '/js/api/items/' + id : '/js/api/items')
          .then(r => r.json())
          .then(data => {
            app.innerHTML = id
              ? `<h1>${esc(data.name)}</h1><p class="price">${esc(data.price)}</p><p>${esc(data.description)}</p>
                 <table><tr><th>SKU</th><td>${esc(data.sku)}</td></tr></table>
                 <p><a href="/js/">All items</a></p>`
              : `<h1>JavaScript catalog</h1><ul>${data.map(i => `<li><a href="/js/items/${i.id}">${esc(i.name)}</a></li>`).join('')}</ul>`;
            app.setAttribute('data-ready', 'true');
          });
        """;

    public static void Map(WebApplication app)
    {
        app.MapGet("/js/", (HttpContext http) => Html.WithValidators(http, Shell, "text/html; charset=utf-8"));
        app.MapGet("/js/items/{id:int}", (HttpContext http, int id) =>
            id is >= 1 and <= Items ? Html.WithValidators(http, Shell, "text/html; charset=utf-8") : Results.NotFound());

        app.MapGet("/js/app.js", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.Text(AppScript, "text/javascript; charset=utf-8");
        });
        app.MapPost("/beacon", () => Results.NoContent()); // the "tracker"; should never be called

        app.MapGet("/js/api/items", () => Enumerable.Range(1, Items).Select(id => new { id, name = CatalogEndpoints.Name(id) }));
        app.MapGet("/js/api/items/{id:int}", (int id) => id is >= 1 and <= Items
            ? Results.Ok(new
            {
                id,
                name = CatalogEndpoints.Name(id),
                price = CatalogEndpoints.Price(id),
                sku = $"SKU-{id:D5}",
                description = $"Item {id}, rendered in the browser from JSON.",
            })
            : Results.NotFound());
    }
}
