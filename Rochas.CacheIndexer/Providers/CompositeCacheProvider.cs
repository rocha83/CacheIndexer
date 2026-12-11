using System;
using Rochas.Data.Specification.Interfaces;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Provedor composto L1 (in-memory) + L2 (distribuído) para alta disponibilidade
    /// em cenários com múltiplas instâncias.
    ///
    /// Leitura: L1 local → em miss, busca na L2 e promove o item para a L1.
    /// Escrita: L1 e L2 juntas (write-through).
    /// </summary>
    public class CompositeCacheProvider : IAtomicCacheProvider
    {
        private readonly ICacheProvider _l1;
        private readonly ICacheProvider _l2;

        public CompositeCacheProvider(ICacheProvider l1, ICacheProvider l2)
        {
            _l1 = l1 ?? throw new ArgumentNullException(nameof(l1));
            _l2 = l2 ?? throw new ArgumentNullException(nameof(l2));
        }

        public object Get(object cacheKey)
        {
            var hit = _l1.Get(cacheKey);
            if (hit != null)
                return hit;

            var remote = _l2.Get(cacheKey);
            if (remote != null)
            {
                _l1.Put(cacheKey, remote);
                return remote;
            }

            return null;
        }

        public void Put(object cacheKey, object cacheItem)
        {
            _l1.Put(cacheKey, cacheItem);
            _l2.Put(cacheKey, cacheItem);
        }

        public void Del(object cacheKey, bool deleteAll = false)
        {
            _l1.Del(cacheKey, deleteAll);
            _l2.Del(cacheKey, deleteAll);
        }

        public void Clear()
        {
            _l1.Clear();
            _l2.Clear();
        }

        /// <summary>
        /// Claim atômico com TTL: exige L1 e L2 como <see cref="IAtomicCacheProvider"/>.
        /// A reivindicação nasce na L2 (global); se a L1 já tinha a chave, a marca
        /// recém-criada na L2 é desfeita e o resultado é <c>false</c>.
        /// </summary>
        public bool TryAdd(object cacheKey, object cacheItem, TimeSpan ttl)
        {
            var a1 = _l1 as IAtomicCacheProvider;
            var a2 = _l2 as IAtomicCacheProvider;
            if (a1 == null || a2 == null)
                throw new NotSupportedException(
                    "CompositeCacheProvider.TryAdd requer L1 e L2 como IAtomicCacheProvider.");

            if (!a2.TryAdd(cacheKey, cacheItem, ttl))
                return false;

            if (!a1.TryAdd(cacheKey, cacheItem, ttl))
            {
                a2.Del(cacheKey);
                return false;
            }

            return true;
        }

        /// <summary>Indica se a chave existe em L1 ou L2 e está dentro do TTL.</summary>
        public bool Exists(object cacheKey)
        {
            var a1 = _l1 as IAtomicCacheProvider;
            var a2 = _l2 as IAtomicCacheProvider;

            var inL1 = a1 != null ? a1.Exists(cacheKey) : _l1.Get(cacheKey) != null;
            var inL2 = a2 != null ? a2.Exists(cacheKey) : _l2.Get(cacheKey) != null;
            return inL1 || inL2;
        }

        /// <summary>
        /// Redefine o TTL nas camadas atômicas que contêm a chave.
        /// Camada sem <see cref="IAtomicCacheProvider"/> não tem TTL controlável e é ignorada.
        /// </summary>
        public bool TryExpire(object cacheKey, TimeSpan ttl)
        {
            var a1 = _l1 as IAtomicCacheProvider;
            var a2 = _l2 as IAtomicCacheProvider;
            if (a1 == null && a2 == null)
                throw new NotSupportedException(
                    "CompositeCacheProvider.TryExpire requer ao menos uma camada IAtomicCacheProvider.");

            var expired = false;
            if (a1 != null) expired |= a1.TryExpire(cacheKey, ttl);
            if (a2 != null) expired |= a2.TryExpire(cacheKey, ttl);
            return expired;
        }
    }
}
