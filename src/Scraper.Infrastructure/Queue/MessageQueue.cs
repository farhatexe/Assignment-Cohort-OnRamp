using System.Globalization;
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Scraper.Infrastructure.Queue;

/// <summary>
/// Publishing and consuming jobs of one <see cref="QueueTopology"/>.
///
/// Every message is persistent and every publish waits for the broker's confirm.
/// Workers ack only after the result is committed to the database, so a killed worker's
/// unacked message goes back to the queue and another worker picks it up.
/// </summary>
public abstract class MessageQueue<TJob>(RabbitMqConnection connection, QueueTopology topology) : IAsyncDisposable
    where TJob : class
{
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private IChannel? _publishChannel;

    public QueueTopology Topology => topology;

    /// <summary>Identifies one delivery attempt of a job (shown in the broker's tools).</summary>
    protected abstract string MessageId(TJob job);

    /// <summary>Publishes a job now, or after <paramref name="delay"/> through a retry band.</summary>
    public async Task PublishAsync(TJob job, TimeSpan? delay = null, CancellationToken ct = default)
    {
        var props = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = MessageId(job),
        };

        var routingKey = QueueTopology.JobsRoutingKey;
        if (delay is { } d && d > TimeSpan.Zero)
        {
            routingKey = topology.BandFor(d);
            props.Expiration = ((long)d.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        }

        await PublishCoreAsync(topology.Exchange, routingKey, props, job, ct);
    }

    /// <summary>Sends a job straight to the poison queue (a worker then records it in the dead-letter table).</summary>
    public Task PublishPoisonAsync(TJob job, CancellationToken ct = default) =>
        PublishCoreAsync(topology.DeadExchange, QueueTopology.PoisonRoutingKey,
            new BasicProperties { Persistent = true, ContentType = "application/json" }, job, ct);

    private async Task PublishCoreAsync(string exchange, string routingKey, BasicProperties props, TJob job, CancellationToken ct)
    {
        var body = JobJson.SerializeToUtf8Bytes(job);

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

    /// <summary>Jobs waiting: ready in the main queue plus those waiting in retry bands.</summary>
    public async Task<QueueStats> GetStatsAsync(CancellationToken ct = default)
    {
        await using var channel = await connection.CreateChannelAsync(confirms: false, ct: ct);
        var jobs = await channel.QueueDeclarePassiveAsync(topology.JobsQueue, ct);
        var retrying = 0u;
        foreach (var (name, _) in topology.RetryBands)
        {
            retrying += (await channel.QueueDeclarePassiveAsync(name, ct)).MessageCount;
        }

        var poison = await channel.QueueDeclarePassiveAsync(topology.PoisonQueue, ct);
        return new QueueStats(jobs.MessageCount, retrying, poison.MessageCount, jobs.ConsumerCount);
    }

    /// <summary>
    /// Starts consuming <paramref name="queue"/> with manual acks. The handler returns true to ack;
    /// an exception or false leaves the message to be requeued.
    /// </summary>
    public async Task<ConsumerHandle> ConsumeAsync(
        string queue,
        ushort prefetch,
        Func<TJob, BasicDeliverEventArgs, CancellationToken, Task<bool>> handler,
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
                ack = await handler(JobJson.Deserialize<TJob>(ea.Body), ea, ct);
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
        GC.SuppressFinalize(this);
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

/// <summary>How jobs are written on the wire (and in the dead-letter table): camelCase JSON.</summary>
public static class JobJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static byte[] SerializeToUtf8Bytes<TJob>(TJob job) => JsonSerializer.SerializeToUtf8Bytes(job, Options);

    public static string Serialize<TJob>(TJob job) => JsonSerializer.Serialize(job, Options);

    public static TJob Deserialize<TJob>(ReadOnlyMemory<byte> body) =>
        JsonSerializer.Deserialize<TJob>(body.Span, Options) ?? throw new InvalidOperationException("Empty job message");

    public static TJob Deserialize<TJob>(string json) =>
        JsonSerializer.Deserialize<TJob>(json, Options) ?? throw new InvalidOperationException("Empty job message");
}

public sealed record QueueStats(uint Ready, uint Retrying, uint Poison, uint Consumers)
{
    public uint Total => Ready + Retrying;
}
