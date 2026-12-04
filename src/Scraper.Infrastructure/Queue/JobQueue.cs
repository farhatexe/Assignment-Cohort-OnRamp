using System.Globalization;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Scraper.Core.Crawling;

namespace Scraper.Infrastructure.Queue;

/// <summary>
/// RabbitMQ topology:
///
///   crawl (direct exchange) --"jobs"--> crawl.jobs  (quorum queue, durable)
///                                         | x-delivery-limit reached (worker crashed on it again and again)
///                                         v
///   crawl.dlx --"poison"--> crawl.poison  (stored in the DeadLetters table by a worker)
///
///   crawl.retry.5s / 30s / 2m / 10m  (delay queues, no consumers)
///        a message waits there until its per-message TTL expires, then is dead-lettered
///        back to "crawl"/"jobs". This is how backoff works without holding a worker.
///
/// Every message is persistent and every publish waits for the broker's confirm.
/// Workers ack only after the result is committed to the database, so a killed worker's
/// unacked message goes back to the queue and another worker picks it up.
/// </summary>
public sealed class JobQueue(RabbitMqConnection connection) : IJobPublisher, IAsyncDisposable
{
    public const string Exchange = "crawl";
    public const string JobsQueue = "crawl.jobs";
    public const string JobsRoutingKey = "jobs";
    public const string DeadExchange = "crawl.dlx";
    public const string PoisonQueue = "crawl.poison";
    public const int DeliveryLimit = 10;

    /// <summary>Delay bands. A retry goes to the smallest band that can hold its delay.</summary>
    public static readonly IReadOnlyList<(string Name, TimeSpan Max)> RetryBands =
    [
        ("crawl.retry.5s", TimeSpan.FromSeconds(5)),
        ("crawl.retry.30s", TimeSpan.FromSeconds(30)),
        ("crawl.retry.2m", TimeSpan.FromMinutes(2)),
        ("crawl.retry.10m", TimeSpan.FromMinutes(10)),
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private IChannel? _publishChannel;

    public static string BandFor(TimeSpan delay) =>
        RetryBands.FirstOrDefault(b => delay <= b.Max).Name ?? RetryBands[^1].Name;

    /// <summary>Creates exchanges and queues. Safe to call many times (declarations are idempotent).</summary>
    public static async Task DeclareTopologyAsync(IChannel channel, CancellationToken ct = default)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(DeadExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);

        await channel.QueueDeclareAsync(JobsQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = DeliveryLimit,
                ["x-dead-letter-exchange"] = DeadExchange,
                ["x-dead-letter-routing-key"] = "poison",
            },
            cancellationToken: ct);
        await channel.QueueBindAsync(JobsQueue, Exchange, JobsRoutingKey, cancellationToken: ct);

        await channel.QueueDeclareAsync(PoisonQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
        await channel.QueueBindAsync(PoisonQueue, DeadExchange, "poison", cancellationToken: ct);

        foreach (var (name, _) in RetryBands)
        {
            await channel.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-dead-letter-exchange"] = Exchange,
                    ["x-dead-letter-routing-key"] = JobsRoutingKey,
                },
                cancellationToken: ct);
            await channel.QueueBindAsync(name, Exchange, name, cancellationToken: ct);
        }
    }

    /// <summary>Publishes a job now, or after <paramref name="delay"/> through a retry band.</summary>
    public async Task PublishAsync(CrawlJob job, TimeSpan? delay = null, CancellationToken ct = default)
    {
        var props = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = $"{job.CrawlId:N}:{job.Url}:{job.Attempt}",
        };

        var routingKey = JobsRoutingKey;
        if (delay is { } d && d > TimeSpan.Zero)
        {
            routingKey = BandFor(d);
            props.Expiration = ((long)d.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        }

        await PublishCoreAsync(Exchange, routingKey, props, job, ct);
    }

    /// <summary>Sends a job straight to crawl.poison (a worker then records it in the dead-letter table).</summary>
    public Task PublishPoisonAsync(CrawlJob job, CancellationToken ct = default) =>
        PublishCoreAsync(DeadExchange, "poison", new BasicProperties { Persistent = true, ContentType = "application/json" }, job, ct);

    private async Task PublishCoreAsync(string exchange, string routingKey, BasicProperties props, CrawlJob job, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(job, Json);

        await _publishLock.WaitAsync(ct);
        try
        {
            _publishChannel ??= await connection.CreateChannelAsync(confirms: true, ct: ct);
            // With publisher confirms enabled, this completes only when the broker has stored the message.
            await _publishChannel.BasicPublishAsync(exchange, routingKey, mandatory: true, basicProperties: props, body: body, cancellationToken: ct);
        }
        catch
        {
            // Channel may be broken; open a fresh one next time.
            _publishChannel = null;
            throw;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public static CrawlJob Deserialize(ReadOnlyMemory<byte> body) =>
        JsonSerializer.Deserialize<CrawlJob>(body.Span, Json) ?? throw new InvalidOperationException("Empty job message");

    /// <summary>Jobs waiting: ready in the main queue plus those waiting in retry bands.</summary>
    public async Task<QueueStats> GetStatsAsync(CancellationToken ct = default)
    {
        await using var channel = await connection.CreateChannelAsync(confirms: false, ct: ct);
        var jobs = await channel.QueueDeclarePassiveAsync(JobsQueue, ct);
        var retrying = 0u;
        foreach (var (name, _) in RetryBands)
        {
            retrying += (await channel.QueueDeclarePassiveAsync(name, ct)).MessageCount;
        }

        var poison = await channel.QueueDeclarePassiveAsync(PoisonQueue, ct);
        return new QueueStats(jobs.MessageCount, retrying, poison.MessageCount, jobs.ConsumerCount);
    }

    /// <summary>
    /// Starts consuming <paramref name="queue"/> with manual acks. The handler returns true to ack;
    /// an exception or false leaves the message to be requeued.
    /// </summary>
    public async Task<ConsumerHandle> ConsumeAsync(
        string queue,
        ushort prefetch,
        Func<CrawlJob, BasicDeliverEventArgs, CancellationToken, Task<bool>> handler,
        CancellationToken ct)
    {
        var channel = await connection.CreateChannelAsync(confirms: false, dispatchConcurrency: prefetch, ct: ct);
        await channel.BasicQosAsync(0, prefetch, global: false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            bool ack;
            try
            {
                ack = await handler(Deserialize(ea.Body), ea, ct);
            }
            catch (JsonException)
            {
                // A message we cannot even read will never succeed: drop it to the poison queue.
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, CancellationToken.None);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Worker is stopping: neither ack nor nack. When the channel closes, the broker
                // returns the message to the queue (Redelivered = true), exactly as after a crash.
                return;
            }
            catch
            {
                ack = false;
            }

            if (ack)
            {
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, CancellationToken.None);
            }
            else
            {
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
            }
        };

        var tag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer: consumer, cancellationToken: ct);
        return new ConsumerHandle(channel, tag);
    }

    public async ValueTask DisposeAsync()
    {
        if (_publishChannel is not null)
        {
            await _publishChannel.DisposeAsync();
        }

        _publishLock.Dispose();
    }
}

/// <summary>A running consumer. <see cref="StopReceivingAsync"/> stops new deliveries but keeps the channel open
/// so in-flight jobs can still ack; disposing closes the channel and returns unacked messages to the queue.</summary>
public sealed class ConsumerHandle(IChannel channel, string consumerTag) : IAsyncDisposable
{
    public Task StopReceivingAsync() => channel.BasicCancelAsync(consumerTag);

    public async ValueTask DisposeAsync()
    {
        if (channel.IsOpen)
        {
            await channel.CloseAsync();
        }

        await channel.DisposeAsync();
    }
}

public sealed record QueueStats(uint Ready, uint Retrying, uint Poison, uint Consumers)
{
    public uint Total => Ready + Retrying;
}
