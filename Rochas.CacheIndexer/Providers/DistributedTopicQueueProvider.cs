using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Transporte distribuído de tópicos e filas sobre Garnet ou Redis
    /// (Garnet é Redis-compatible: só troca a connection string).
    /// Padrão Composite: L1 local (<see cref="InMemoryTopicQueueProvider"/>)
    /// + L2 remota (pub/sub para tópicos, LIST para filas), best-effort no
    /// remoto — falha no servidor nunca quebra o fluxo local.
    /// Dual ctor como <see cref="DistributedCacheProvider"/>.
    /// </summary>
    public class DistributedTopicQueueProvider : ITopicQueueProvider
    {
        private readonly InMemoryTopicQueueProvider _local = new();
        private readonly IConnectionMultiplexer _mux;
        private readonly string _instanceName;
        private bool _disposed;

        /// <summary>Usa um multiplexer fornecido pelo host (DI).</summary>
        public DistributedTopicQueueProvider(IConnectionMultiplexer connectionMultiplexer, string instanceName = "cache:")
        {
            _mux = connectionMultiplexer ?? throw new ArgumentNullException(nameof(connectionMultiplexer));
            _instanceName = instanceName ?? string.Empty;
        }

        /// <summary>Conecta internamente a partir da connection string (Garnet ou Redis).</summary>
        public DistributedTopicQueueProvider(string connectionString, string instanceName = "cache:")
            : this(Connect(connectionString), instanceName)
        {
        }

        public async Task PublishAsync(string topic, PersistenceChannelCacheProvider.ChannelMessage message, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(topic))
                throw new ArgumentNullException(nameof(topic));
            if (message == null)
                return;

            await _local.PublishAsync(topic, message, cancellationToken).ConfigureAwait(false);
            TryPublishRemote(topic, message);
        }

        public ChannelReader<PersistenceChannelCacheProvider.ChannelMessage> Subscribe(string topic, int capacity = 1000)
        {
            if (string.IsNullOrWhiteSpace(topic))
                throw new ArgumentNullException(nameof(topic));

            var reader = _local.Subscribe(topic, capacity);
            TrySubscribeRemote(topic);
            return reader;
        }

        public async Task EnqueueAsync(string queue, PersistenceChannelCacheProvider.ChannelMessage message, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(queue))
                throw new ArgumentNullException(nameof(queue));
            if (message == null)
                return;

            await _local.EnqueueAsync(queue, message, cancellationToken).ConfigureAwait(false);
            TryPushRemote(queue, message);
        }

        public async Task<PersistenceChannelCacheProvider.ChannelMessage> DequeueAsync(string queue, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(queue))
                throw new ArgumentNullException(nameof(queue));

            var remote = TryPopRemote(queue);
            if (remote != null)
                return remote;

            return await _local.DequeueAsync(queue, cancellationToken).ConfigureAwait(false);
        }

        public void Stop()
        {
            _local.Stop();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _local.Dispose();
        }

        private static IConnectionMultiplexer Connect(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new ArgumentNullException(nameof(connectionString));

            return ConnectionMultiplexer.Connect(connectionString + ",abortConnect=false");
        }

        private string BuildChannel(string name)
        {
            return _instanceName + name;
        }

        // Seam de integração: exige Garnet/Redis live. Coberta por teste
        // de integração manual; excluída da cobertura unitária.
        [ExcludeFromCodeCoverage]
        private void TryPublishRemote(string topic, PersistenceChannelCacheProvider.ChannelMessage message)
        {
            if (!_mux.IsConnected)
                return;

            try
            {
                var sub = _mux.GetSubscriber();
                sub.Publish(RedisChannel.Literal(BuildChannel("topic:" + topic)), JsonSerializer.Serialize(message));
            }
            catch
            {
                // best-effort: L1 local já entregou
            }
        }

        [ExcludeFromCodeCoverage]
        private void TrySubscribeRemote(string topic)
        {
            if (!_mux.IsConnected)
                return;

            try
            {
                var sub = _mux.GetSubscriber();
                sub.Subscribe(RedisChannel.Literal(BuildChannel("topic:" + topic)), (_, payload) =>
                {
                    try
                    {
                        var msg = JsonSerializer.Deserialize<PersistenceChannelCacheProvider.ChannelMessage>(payload);
                        if (msg != null)
                            _local.PublishAsync(topic, msg).GetAwaiter().GetResult();
                    }
                    catch
                    {
                        // ignora payload inválido
                    }
                });
            }
            catch
            {
                // best-effort: segue só com L1
            }
        }

        [ExcludeFromCodeCoverage]
        private void TryPushRemote(string queue, PersistenceChannelCacheProvider.ChannelMessage message)
        {
            if (!_mux.IsConnected)
                return;

            try
            {
                var db = _mux.GetDatabase();
                db.ListRightPush(BuildChannel("queue:" + queue), JsonSerializer.Serialize(message));
            }
            catch
            {
                // best-effort
            }
        }

        [ExcludeFromCodeCoverage]
        private PersistenceChannelCacheProvider.ChannelMessage TryPopRemote(string queue)
        {
            if (!_mux.IsConnected)
                return null;

            try
            {
                var db = _mux.GetDatabase();
                var value = db.ListLeftPop(BuildChannel("queue:" + queue));
                if (!value.IsNullOrEmpty)
                    return JsonSerializer.Deserialize<PersistenceChannelCacheProvider.ChannelMessage>(value);
            }
            catch
            {
                // best-effort: cai para L1
            }

            return null;
        }
    }
}
