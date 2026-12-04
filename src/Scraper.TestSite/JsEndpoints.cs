namespace Scraper.TestSite;

/// <summary>
/// The same catalog, but the HTML is an empty shell: a script fetches JSON and builds the page.
/// A plain HTTP fetch sees no content, so this site needs the browser fetch mode.
/// When rendering is done the script sets data-ready on #app (use it as waitForSelector).
/// </summary>
internal static class JsEndpoints
{
    public const int Items = 30;

    private const string Shell = """
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><title>JavaScript catalog</title></head>
        <body>
        <main id="app"><p>Loading...</p></main>
        <script>
          const app = document.getElementById('app');
          const esc = s => String(s).replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
          const id = location.pathname.match(/\/js\/items\/(\d+)/)?.[1];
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
        </script>
        </body>
        </html>
        """;

    public static void Map(WebApplication app)
    {
        app.MapGet("/js/", (HttpContext http) => Html.WithValidators(http, Shell, "text/html; charset=utf-8"));
        app.MapGet("/js/items/{id:int}", (HttpContext http, int id) =>
            id is >= 1 and <= Items ? Html.WithValidators(http, Shell, "text/html; charset=utf-8") : Results.NotFound());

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
