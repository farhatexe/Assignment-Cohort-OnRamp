using RabbitMQ.Client;

namespace Scraper.Infrastructure.Queue;

/// <summary>
/// The RabbitMQ layout of one kind of job. Every kind gets the same shape:
///
///   {name} (direct exchange) --"jobs"--> {name}.jobs  (quorum queue, durable)
///                                          | x-delivery-limit reached (a worker crashed on it again and again)
///                                          v
///   {name}.dlx --"poison"--> {name}.poison  (stored in the DeadLetters table by a worker)
///
///   {name}.retry.5s / 30s / 2m / 10m  (delay queues, no consumers)
///        a message waits there until its per-message TTL expires, then is dead-lettered
///        back to "{name}"/"jobs". This is how backoff works without holding a worker.
///
/// <see cref="Crawl"/> carries "fetch this URL" jobs (Phase 1); <see cref="Index"/> carries
/// "index this document version" jobs (Phase 2: chunking and embeddings); <see cref="Extract"/> carries
/// "extract the graph facts of this version" jobs (paid model calls). Slow model calls never hold up crawling.
/// </summary>
public sealed class QueueTopology
{
    public const string JobsRoutingKey = "jobs";
    public const string PoisonRoutingKey = "poison";
    public const int DeliveryLimit = 10;

    public static readonly QueueTopology Crawl = new("crawl");
    public static readonly QueueTopology Index = new("index");
    public static readonly QueueTopology Extract = new("extract");
    public static readonly IReadOnlyList<QueueTopology> All = [Crawl, Index, Extract];

    private QueueTopology(string name)
    {
        Name = name;
        RetryBands =
        [
            ($"{name}.retry.5s", TimeSpan.FromSeconds(5)),
            ($"{name}.retry.30s", TimeSpan.FromSeconds(30)),
            ($"{name}.retry.2m", TimeSpan.FromMinutes(2)),
            ($"{name}.retry.10m", TimeSpan.FromMinutes(10)),
        ];
    }

    public string Name { get; }

    public string Exchange => Name;

    public string JobsQueue => $"{Name}.jobs";

    public string DeadExchange => $"{Name}.dlx";

    public string PoisonQueue => $"{Name}.poison";

    /// <summary>Delay bands. A retry goes to the smallest band that can hold its delay.</summary>
    public IReadOnlyList<(string Name, TimeSpan Max)> RetryBands { get; }

    public string BandFor(TimeSpan delay) =>
        RetryBands.FirstOrDefault(b => delay <= b.Max).Name ?? RetryBands[^1].Name;

    /// <summary>Creates the exchanges and queues. Safe to call many times (declarations are idempotent).</summary>
    public async Task DeclareAsync(IChannel channel, CancellationToken ct = default)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(DeadExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);

        await channel.QueueDeclareAsync(JobsQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = DeliveryLimit,
                ["x-dead-letter-exchange"] = DeadExchange,
                ["x-dead-letter-routing-key"] = PoisonRoutingKey,
            },
            cancellationToken: ct);
        await channel.QueueBindAsync(JobsQueue, Exchange, JobsRoutingKey, cancellationToken: ct);

        await channel.QueueDeclareAsync(PoisonQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
        await channel.QueueBindAsync(PoisonQueue, DeadExchange, PoisonRoutingKey, cancellationToken: ct);

        foreach (var (band, _) in RetryBands)
        {
            await channel.QueueDeclareAsync(band, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-dead-letter-exchange"] = Exchange,
                    ["x-dead-letter-routing-key"] = JobsRoutingKey,
                },
                cancellationToken: ct);
            await channel.QueueBindAsync(band, Exchange, band, cancellationToken: ct);
        }
    }

    public override string ToString() => Name;
}
