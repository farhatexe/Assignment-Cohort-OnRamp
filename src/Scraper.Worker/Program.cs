using Scraper.Infrastructure;
using Scraper.Worker;

// A worker is a stateless container: it shares only the queue (RabbitMQ), the database and
// the cache (Redis) with the other workers. Scale with: docker compose up --scale worker=4
var builder = Host.CreateApplicationBuilder(args);

builder.Services
    .AddScraperInfrastructure(builder.Configuration, $"worker-{Environment.MachineName}")
    .AddCrawlerPipeline();

builder.Services.AddSingleton<WorkerState>();
builder.Services.AddHostedService<HeartbeatService>();
builder.Services.AddHostedService<PoisonQueueWorker>();
builder.Services.AddHostedService<CrawlWorker>();
builder.Services.AddHostedService<IndexWorker>(); // Phase 2: only when Indexing__Enabled
builder.Services.AddHostedService<ExtractWorker>(); // Phase 2: only when Extraction__Enabled
builder.Services.AddHostedService<GraphBuildService>(); // Phase 2: rebuilds the graph tables when the facts change (PostgreSQL)
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

builder.Build().Run();
