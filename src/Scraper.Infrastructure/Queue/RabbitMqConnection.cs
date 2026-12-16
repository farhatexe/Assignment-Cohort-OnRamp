using RabbitMQ.Client;

namespace Scraper.Infrastructure.Queue;

/// <summary>
/// One long-lived AMQP connection per process (channels are cheap, connections are not).
/// The first use connects and declares the queues of every job type; the client reconnects automatically.
/// </summary>
public sealed class RabbitMqConnection(string uri, string clientName) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    /// <param name="dispatchConcurrency">How many messages this channel's consumer may handle at the same time.</param>
    public async Task<IChannel> CreateChannelAsync(bool confirms, ushort dispatchConcurrency = 1, CancellationToken ct = default)
    {
        var connection = await GetConnectionAsync(ct);
        var options = new CreateChannelOptions(
            publisherConfirmationsEnabled: confirms,
            publisherConfirmationTrackingEnabled: confirms,
            consumerDispatchConcurrency: dispatchConcurrency);
        return await connection.CreateChannelAsync(options, ct);
    }

    private async Task<IConnection> GetConnectionAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            var factory = new ConnectionFactory
            {
                Uri = new Uri(uri),
                ClientProvidedName = clientName,
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true,
                RequestedHeartbeat = TimeSpan.FromSeconds(15),
            };

            _connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await _connection.CreateChannelAsync(cancellationToken: ct);
            foreach (var topology in QueueTopology.All)
            {
                await topology.DeclareAsync(channel, ct);
            }
            return _connection;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.CloseAsync();
            await _connection.DisposeAsync();
        }

        _lock.Dispose();
    }
}
