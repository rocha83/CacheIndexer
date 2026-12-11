using System;
using System.Threading;
using System.Threading.Tasks;
using Rochas.Data.Specification.Interfaces;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Contrato de provedor com canal de persistência assíncrona:
    /// ICacheProvider + barreira de entrega total.
    ///
    /// Detectável por pattern (sem quebrar implementadores de ICacheProvider):
    /// <code>
    /// if (provider is IChannelCacheProvider channel)
    ///     await channel.FlushAsync(TimeSpan.FromSeconds(30));
    /// </code>
    /// </summary>
    public interface IChannelCacheProvider : ICacheProvider
    {
        /// <summary>
        /// Aguarda a entrega total: resolve quando o ÚLTIMO consumidor drenar
        /// tudo publicado até aqui; expira com <see cref="TimeoutException"/>.
        /// </summary>
        Task FlushAsync(TimeSpan timeout);

        /// <summary>
        /// Aguarda a entrega total, com cancelamento externo.
        /// </summary>
        Task FlushAsync(TimeSpan timeout, CancellationToken cancellationToken);
    }
}
