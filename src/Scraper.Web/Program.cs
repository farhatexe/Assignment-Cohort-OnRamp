using Microsoft.AspNetCore.Authentication.Cookies;
using Scraper.Web;
using Scraper.Web.Api;

// The web UI is its own container. It has no database access: everything goes through the API
// (Api__BaseUrl), using the token of the logged-in user.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient<ApiClient>(c =>
{
    var baseUrl = builder.Configuration["Api:BaseUrl"] ?? "http://localhost:8080/";
    c.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
    c.Timeout = TimeSpan.FromMinutes(12); // an answer: about a minute from Claude, up to 10 from a local model on a busy CPU (the API stops it there)
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/login";
        o.AccessDeniedPath = "/access-denied";
        o.Cookie.Name = "scraper.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("admin", p => p.RequireRole("admin"));

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/");                  // every page needs a login...
    o.Conventions.AllowAnonymousToPage("/Login");        // ...except these
    o.Conventions.AllowAnonymousToPage("/AccessDenied");
    o.Conventions.AllowAnonymousToPage("/Error");
}).AddMvcOptions(o => o.Filters.Add<ApiSessionFilter>());

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapStaticAssets();
app.MapRazorPages().WithStaticAssets();

await app.RunAsync();

/// <summary>Entry point; public so tests can host the UI in memory.</summary>
public partial class Program;
