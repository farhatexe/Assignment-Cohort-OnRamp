using System.Text.Json.Serialization;
using Microsoft.OpenApi;
using Scraper.Api;
using Scraper.Api.Auth;
using Scraper.Api.Endpoints;
using Scraper.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddScraperInfrastructure(builder.Configuration, "api");
builder.Services.AddScraperAuth(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.AddAskRateLimit();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Distributed Web Scraper API",
        Version = "v1",
        Description = "Log in with POST /auth/token, then click Authorize and paste the token. " +
                      "Roles: admin (manage crawls and failed jobs) and viewer (read-only).",
    });
    o.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Paste the accessToken from POST /auth/token",
    });
    o.AddSecurityRequirement(doc => new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", doc)] = [] });
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseSwagger();
app.UseSwaggerUI(o => o.DocumentTitle = "Scraper API");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
app.MapAuthEndpoints();
app.MapCrawlEndpoints();
app.MapDocumentEndpoints();
app.MapDlqEndpoints();
app.MapSystemEndpoints();
app.MapAiEndpoints();
app.MapIndexEndpoints();
app.MapHybridSearchEndpoints();
app.MapAskEndpoints();
app.MapGraphEndpoints();

await DatabaseInitializer.InitializeAsync(app.Services);
await app.RunAsync();

/// <summary>Entry point; public so integration tests can host the API in memory.</summary>
public partial class Program;
