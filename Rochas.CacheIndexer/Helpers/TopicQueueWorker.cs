using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rochas.CacheIndexer.Providers;

namespace Rochas.CacheIndexer.Helpers
{
    /// <summary>
    /// Worker Background Service que consome um tópico (fan-out) ou uma fila
    /// (ponto-a-ponto) de <see cref="ITopicQueueProvider"/> e replica cada
    /// evento no SGDB via <see cref="DataDispatcher{T}"/>.
    /// Espelha <see cref="PersistenceChannelWorker{T}"/>: assinatura no ctor,
    /// loop no StartAsync, graceful no StopAsync, falha por mensagem loga e continua.
    /// </summary>
    public class TopicQueueWorker<T> : BackgroundService where T : class
    {
        private readonly ITopicQueueProvider _provider;
        private readonly string _topicOrQueue;
        private readonly bool _isQueue;
        private readonly DataDispatcher<T> _dispatcher;
        private readonly ILogger _logger;

        public TopicQueueWorker(
            ITopicQueueProvider provider,
            string topicOrQueue,
            DataDispatcher<T> dispatcher,
            bool isQueue = false,
            ILogger logger = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _topicOrQueue = !string.IsNullOrWhiteSpace(topicOrQueue)
                ? topicOrQueue
                : throw new ArgumentNullException(nameof(topicOrQueue));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _isQueue = isQueue;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (_isQueue)
            {
                await ConsumeQueueAsync(stoppingToken).ConfigureAwait(false);
                return;
            }

            var reader = _provider.Subscribe(_topicOrQueue);
            await foreach (var msg in reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await _dispatcher.DispatchAsync(msg, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Falha ao replicar mensagem {Action} do tópico {Topic}.", msg.Action, _topicOrQueue);
                }
            }
        }

        private async Task ConsumeQueueAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                PersistenceChannelCacheProvider.ChannelMessage msg = null;
                try
                {
                    msg = await _provider.DequeueAsync(_topicOrQueue, stoppingToken).ConfigureAwait(false);
                    if (msg == null)
                        break;

                    await _dispatcher.DispatchAsync(msg, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Falha ao replicar mensagem {Action} da fila {Queue}.", msg?.Action, _topicOrQueue);
                }
            }
        }
    }
}
