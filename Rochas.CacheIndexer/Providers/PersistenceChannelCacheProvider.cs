using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using Rochas.Data.Specification.Interfaces;
using System.Threading.Tasks;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Canal de persistência assíncrona para replicação de dados por evento a um ou
    /// mais SGDBs (worker/client consumer).
    ///
    /// O master grava no cache local e publica no canal; cada consumidor (slave)
    /// se inscreve via Subscribe()/Consume() e recebe uma cópia de cada evento
    /// (fan-out real: um canal privado por assinante), persistindo no seu banco.
    ///
    /// Backpressure: canais bounded (FullMode.Wait); se um consumidor ficar lento
    /// além da capacidade, eventos são descartados só para ele. Capacity &lt;= 0 cria
    /// canal unbounded (nenhuma perda).
    /// </summary>
    public class PersistenceChannelCacheProvider : ICacheProvider, IChannelCacheProvider, IAtomicCacheProvider, IDisposable
    {
        private readonly ICacheProvider _inner;
        private readonly ConcurrentDictionary<Guid, Channel<ChannelMessage>> _subscribers = new();
        private readonly CancellationTokenSource _cts = new();

        public PersistenceChannelCacheProvider(ICacheProvider innerProvider)
        {
            _inner = innerProvider ?? throw new ArgumentNullException(nameof(innerProvider));
        }

        /// <summary>Mensagem de replicação com a ação e os dados para persistir no SGDB consumidor.</summary>
        public class ChannelMessage
        {
            public ChannelAction Action { get; set; }
            public object CacheKey { get; set; }
            public object CacheItem { get; set; }
            public bool DeleteAll { get; set; }
            public DateTime Timestamp { get; set; } = DateTime.UtcNow;

            /// <summary>Estado da barreira (só em mensagens <see cref="ChannelAction.Barrier"/>).</summary>
            internal FlushState Barrier { get; set; }
        }

        public enum ChannelAction
        {
            Put,
            Del,
            Clear,
            /// <summary>Atualização: CacheItem = entidade cheia (SET), CacheKey = filtro (WHERE).</summary>
            Update,
            /// <summary>Barreira de flush: nunca chega ao repositório; cada consumidor sinaliza e segue.</summary>
            Barrier
        }

        /// <summary>Contagem regressiva de uma barreira de flush (um sinal por consumidor).</summary>
        internal sealed class FlushState
        {
            private int _remaining;
            private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public FlushState(int consumers) => _remaining = consumers;
            public Task Task => _tcs.Task;

            public void Signal()
            {
                if (Interlocked.Decrement(ref _remaining) == 0)
                    _tcs.TrySetResult(true);
            }
        }

        public object Get(object cacheKey)
            => _inner.Get(cacheKey);

        public void Put(object cacheKey, object cacheItem)
        {
            _inner.Put(cacheKey, cacheItem);
            Broadcast(new ChannelMessage
            {
                Action = ChannelAction.Put,
                CacheKey = cacheKey,
                CacheItem = cacheItem
            });
        }

        public void Del(object cacheKey, bool deleteAll = false)
        {
            _inner.Del(cacheKey, deleteAll);
            Broadcast(new ChannelMessage
            {
                Action = ChannelAction.Del,
                CacheKey = cacheKey,
                CacheItem = null,
                DeleteAll = deleteAll
            });
        }

        /// <summary>
        /// Publica uma atualização: CacheItem leva a entidade cheia (SET) e
        /// CacheKey o filtro (WHERE). Exige entidade cheia (load-modify-write),
        /// parcial esparsa quebra NOT NULL como no repositório direto.
        /// </summary>
        public void Update(object cacheKey, object cacheItem)
        {
            _inner.Put(cacheKey, cacheItem);
            Broadcast(new ChannelMessage
            {
                Action = ChannelAction.Update,
                CacheKey = cacheKey,
                CacheItem = cacheItem
            });
        }

        /// <summary>
        /// Claim atômico com TTL sobre o provider interno (requer
        /// <see cref="IAtomicCacheProvider"/>). Somente o vencedor publica o evento
        /// <see cref="ChannelAction.Put"/> no canal (replicação).
        /// </summary>
        public bool TryAdd(object cacheKey, object cacheItem, TimeSpan ttl)
        {
            if (!(_inner is IAtomicCacheProvider atomic))
                throw new NotSupportedException(
                    "PersistenceChannelCacheProvider.TryAdd requer inner IAtomicCacheProvider.");

            var won = atomic.TryAdd(cacheKey, cacheItem, ttl);
            if (won)
            {
                Broadcast(new ChannelMessage
                {
                    Action = ChannelAction.Put,
                    CacheKey = cacheKey,
                    CacheItem = cacheItem
                });
            }

            return won;
        }

        /// <summary>Indica se a chave existe no inner e está dentro do TTL.</summary>
        public bool Exists(object cacheKey)
            => _inner is IAtomicCacheProvider atomic
                ? atomic.Exists(cacheKey)
                : _inner.Get(cacheKey) != null;

        /// <summary>
        /// Redefine o TTL no nó local. A expiração NÃO é replicada pelo canal
        /// (ChannelMessage não carrega TTL): consumidores mantêm o item até
        /// Del/Clear explícito.
        /// </summary>
        public bool TryExpire(object cacheKey, TimeSpan ttl)
        {
            if (!(_inner is IAtomicCacheProvider atomic))
                throw new NotSupportedException(
                    "PersistenceChannelCacheProvider.TryExpire requer inner IAtomicCacheProvider.");

            return atomic.TryExpire(cacheKey, ttl);
        }

        public void Clear()
        {
            _inner.Clear();
            Broadcast(new ChannelMessage
            {
                Action = ChannelAction.Clear,
                CacheKey = string.Empty,
                CacheItem = null
            });
        }

        /// <summary>
        /// Inscreve um consumidor (slave) no canal. Cada assinatura cria um canal
        /// privado e recebe uma cópia de todos os eventos publicados.
        /// </summary>
        public ChannelReader<ChannelMessage> Subscribe(int capacity = 1000)
        {
            var channel = capacity > 0
                ? Channel.CreateBounded<ChannelMessage>(new BoundedChannelOptions(capacity)
                {
                    FullMode = BoundedChannelFullMode.Wait
                })
                : Channel.CreateUnbounded<ChannelMessage>();

            _subscribers.TryAdd(Guid.NewGuid(), channel);
            return channel.Reader;
        }

        /// <summary>
        /// Consome o canal de forma assíncrona (conveniência de um único consumidor):
        /// cada chamada cria uma assinatura privada, portanto múltiplos consumidores
        /// recebem cópias independentes dos eventos.
        /// </summary>
        public async IAsyncEnumerable<ChannelMessage> Consume(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var reader = Subscribe();

            CancellationTokenSource linkedCts = null;
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _cts.Token);
            }
            catch (ObjectDisposedException)
            {
                // Dispose venceu a corrida: enumeração tardia encerra limpa, sem vazar exceção.
            }

            if (linkedCts == null)
                yield break;

            using (linkedCts)
            while (!linkedCts.Token.IsCancellationRequested)
            {
                ChannelMessage msg;
                try
                {
                    msg = await reader.ReadAsync(linkedCts.Token);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                // Barreira de flush: sinaliza e NÃO vaza para o consumidor.
                if (msg.Action == ChannelAction.Barrier)
                {
                    msg.Barrier?.Signal();
                    continue;
                }

                yield return msg;
            }
        }

        private void Broadcast(ChannelMessage msg)
        {
            foreach (var subscriber in _subscribers)
                subscriber.Value.Writer.TryWrite(msg);
        }

        /// <summary>
        /// Aguarda a entrega total: publica uma barreira que cada consumidor
        /// sinaliza ao alcançar (após processar tudo que veio antes). Resolve
        /// quando o ÚLTIMO consumidor sinaliza; expira com TimeoutException
        /// (falha alto — sem perda silenciosa). Não persiste nada.
        /// </summary>
        public Task FlushAsync(TimeSpan timeout) => FlushAsync(timeout, CancellationToken.None);

        public async Task FlushAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var writers = new List<Channel<ChannelMessage>>();
            foreach (var subscriber in _subscribers)
                writers.Add(subscriber.Value);
            if (writers.Count == 0)
                return;

            var barrier = new FlushState(writers.Count);
            var msg = new ChannelMessage { Action = ChannelAction.Barrier, Barrier = barrier };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            cts.CancelAfter(timeout);
            try
            {
                foreach (var channel in writers)
                    await channel.Writer.WriteAsync(msg, cts.Token).ConfigureAwait(false);
                // netstandard2.1 não tem Task.WaitAsync: WhenAny + Delay com o mesmo token.
                var winner = await Task.WhenAny(barrier.Task,
                    Task.Delay(timeout, cts.Token)).ConfigureAwait(false);
                if (!ReferenceEquals(winner, barrier.Task) || !barrier.Task.IsCompletedSuccessfully)
                    throw new TimeoutException(
                        $"Flush timeout após {timeout.TotalMilliseconds}ms: nem todos os consumidores drenaram.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Flush timeout após {timeout.TotalMilliseconds}ms: nem todos os consumidores drenaram.");
            }
        }

        /// <summary>Encerra o canal e interrompe todos os consumidores.</summary>
        public void Stop()
        {
            _cts.Cancel();

            foreach (var subscriber in _subscribers)
                subscriber.Value.Writer.Complete();
        }

        public void Dispose()
        {
            Stop();
            _cts.Dispose();
        }
    }
}
