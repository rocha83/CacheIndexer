using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Rochas.CacheIndexer.Providers;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Abstração enxuta de tópicos (fan-out) e filas (ponto-a-ponto) sobre
    /// Garnet/Redis. O mesmo contrato atende os dois servidores: Garnet é
    /// Redis-compatible, basta trocar a connection string.
    ///
    /// Tópico: cada assinante recebe uma cópia (pub/sub).
    /// Fila: cada mensagem é entregue a um único consumidor (LPUSH/BRPOP).
    /// Reusa <see cref="PersistenceChannelCacheProvider.ChannelMessage"/> para
    /// manter o mapeamento do <see cref="Helpers.DataDispatcher{T}"/>.
    /// </summary>
    public interface ITopicQueueProvider : System.IDisposable
    {
        /// <summary>Publica um evento em um tópico (fan-out).</summary>
        Task PublishAsync(string topic, PersistenceChannelCacheProvider.ChannelMessage message, CancellationToken cancellationToken = default);

        /// <summary>Assina um tópico. Cada chamada cria um canal privado (fan-out real).</summary>
        ChannelReader<PersistenceChannelCacheProvider.ChannelMessage> Subscribe(string topic, int capacity = 1000);

        /// <summary>Enfileira um evento (ponto-a-ponto).</summary>
        Task EnqueueAsync(string queue, PersistenceChannelCacheProvider.ChannelMessage message, CancellationToken cancellationToken = default);

        /// <summary>Remove o próximo evento da fila. Retorna null se cancelado.</summary>
        Task<PersistenceChannelCacheProvider.ChannelMessage> DequeueAsync(string queue, CancellationToken cancellationToken = default);

        /// <summary>Encerra assinaturas e libera recursos.</summary>
        void Stop();
    }
}
