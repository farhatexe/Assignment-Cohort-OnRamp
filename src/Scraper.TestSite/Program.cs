using Scraper.TestSite;

// A small local website used to demo and test the crawler without stressing real sites:
//   /catalog  500+ paginated pages (scaling benchmark)
//   /js       content rendered by JavaScript (browser fetch mode)
//   /pages    pages read from disk; edit or delete a file between crawls (versioning)
//   /faults   429, 503, timeouts, always-failing URLs (fault tolerance)
//   /_control request log, to check rate limits and retries
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTestSite(builder.Configuration);

var app = builder.Build();
app.MapTestSite();
app.Run();
