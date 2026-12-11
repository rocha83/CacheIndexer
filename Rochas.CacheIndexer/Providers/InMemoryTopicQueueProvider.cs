using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Implementação in-memory de <see cref="ITopicQueueProvider"/>: L1 local,
    /// sem servidor. Tópicos com fan-out real (um canal privado por assinante,
    /// como <see cref="PersistenceChannelCacheProvider"/>); filas ponto-a-ponto
    /// (um canal por fila). Serve como fallback e como base de testes.
    /// </summary>
    public class InMemoryTopicQueueProvider : ITopicQueueProvider
    {
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<PersistenceChannelCacheProvider.ChannelMessage>>> _topics = new();
        private readonly ConcurrentDictionary<string, Channel<PersistenceChannelCacheProvider.ChannelMessage>> _queues = new();
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;

        public Task PublishAsync(string topic, PersistenceChannelCacheProvider.ChannelMessage message, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(topic))
                throw new ArgumentNullException(nameof(topic));
            if (message == null)
                return Task.CompletedTask;

            if (_topics.TryGetValue(topic, out var subscribers))
                foreach (var subscriber in subscribers)
                    subscriber.Value.Writer.TryWrite(message);

            return Task.CompletedTask;
        }

        public ChannelReader<PersistenceChannelCacheProvider.ChannelMessage> Subscribe(string topic, int capacity = 1000)
        {
            if (string.IsNullOrWhiteSpace(topic))
                throw new ArgumentNullException(nameof(topic));

            var channel = capacity > 0
                ? Channel.CreateBounded<PersistenceChannelCacheProvider.ChannelMessage>(new BoundedChannelOptions(capacity)
                {
                    FullMode = BoundedChannelFullMode.Wait
                })
                : Channel.CreateUnbounded<PersistenceChannelCacheProvider.ChannelMessage>();

            var subscribers = _topics.GetOrAdd(topic, _ => new ConcurrentDictionary<Guid, Channel<PersistenceChannelCacheProvider.ChannelMessage>>());
            subscribers.TryAdd(Guid.NewGuid(), channel);
            return channel.Reader;
        }

        public Task EnqueueAsync(string queue, PersistenceChannelCacheProvider.ChannelMessage message, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(queue))
                throw new ArgumentNullException(nameof(queue));
            if (message == null)
                return Task.CompletedTask;

            var channel = _queues.GetOrAdd(queue, _ => Channel.CreateUnbounded<PersistenceChannelCacheProvider.ChannelMessage>());
            channel.Writer.TryWrite(message);
            return Task.CompletedTask;
        }

        public async Task<PersistenceChannelCacheProvider.ChannelMessage> DequeueAsync(string queue, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(queue))
                throw new ArgumentNullException(nameof(queue));

            var channel = _queues.GetOrAdd(queue, _ => Channel.CreateUnbounded<PersistenceChannelCacheProvider.ChannelMessage>());
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            try
            {
                return await channel.Reader.ReadAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public void Stop()
        {
            if (_disposed)
                return;

            _cts.Cancel();
            foreach (var subscribers in _topics.Values)
                foreach (var subscriber in subscribers.Values)
                    subscriber.Writer.TryComplete();
            foreach (var queue in _queues.Values)
                queue.Writer.TryComplete();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Stop();
            _cts.Dispose();
        }
    }
}
