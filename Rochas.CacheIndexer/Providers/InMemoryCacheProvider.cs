using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Rochas.Data.Specification.Interfaces;
using System.Text.Json;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Provedor de cache in-memory (padrão), thread-safe via ConcurrentDictionary.
    ///
    /// A chave combina hash do tipo com a chave serializada, permitindo que
    /// tipos diferentes coexistam com a mesma chave de negócio.
    /// </summary>
    public class InMemoryCacheProvider : IAtomicCacheProvider
    {
        private ConcurrentDictionary<KeyValuePair<uint, string>, object> cacheItems =
            new ConcurrentDictionary<KeyValuePair<uint, string>, object>();

        // Expiração por chave (somente itens inseridos via TryAdd). Itens de Put não expiram.
        private readonly ConcurrentDictionary<KeyValuePair<uint, string>, DateTime> _expires =
            new ConcurrentDictionary<KeyValuePair<uint, string>, DateTime>();

        private readonly int _memorySizeLimit;

        /// <summary>memorySizeLimit (MB) esvazia o cache ao ser excedido. 0 desabilita.</summary>
        public InMemoryCacheProvider(int memorySizeLimit = 0)
        {
            _memorySizeLimit = memorySizeLimit;
        }

        public object Get(object cacheKey)
        {
            object result = null;

            if (cacheKey != null)
            {
                var serialCacheKey = BuildCacheKey(cacheKey);

                if (cacheItems.ContainsKey(serialCacheKey) && !IsExpired(serialCacheKey))
                    result = cacheItems[serialCacheKey];
            }

            var listResult = result as IList;
            if ((listResult != null) && (listResult.Count == 1))
                result = ((IList)result)[0];

            return result;
        }

        public void Put(object cacheKey, object cacheItem)
        {
            if ((cacheKey != null) && (cacheItem != null))
            {
                CheckMemoryUsage();

                var serialCacheKey = BuildCacheKey(cacheKey);

                if (!cacheItems.ContainsKey(serialCacheKey) || IsExpired(serialCacheKey))
                    cacheItems.TryAdd(serialCacheKey, cacheItem);
            }
        }

        public void Del(object cacheKey, bool deleteAll = false)
        {
            if (cacheKey != null)
            {
                var serialCacheKey = BuildCacheKey(cacheKey);

                RemoveEntry(serialCacheKey);

                if (deleteAll)
                {
                    var typeKey = ComputeTypeHash(cacheKey.GetType());
                    foreach (var key in cacheItems.Keys.Where(k => k.Key.Equals(typeKey)).ToList())
                        RemoveEntry(key);
                }
            }
        }

        public void Clear()
        {
            cacheItems = new ConcurrentDictionary<KeyValuePair<uint, string>, object>();
            _expires.Clear();
        }

        /// <summary>
        /// Claim atômico com TTL: insere apenas se a chave estiver ausente (ou expirada).
        /// Retorna <c>true</c> somente para o vencedor da corrida.
        /// </summary>
        public bool TryAdd(object cacheKey, object cacheItem, TimeSpan ttl)
        {
            if (cacheKey == null) throw new ArgumentNullException(nameof(cacheKey));
            if (cacheItem == null) throw new ArgumentNullException(nameof(cacheItem));
            if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "TTL deve ser positivo.");

            CheckMemoryUsage();
            var serialCacheKey = BuildCacheKey(cacheKey);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (cacheItems.ContainsKey(serialCacheKey) && !IsExpired(serialCacheKey))
                    return false;

                // Reserva a expiração antes do item: quem perde a corrida desfaz só a própria reserva.
                var reserved = _expires.TryAdd(serialCacheKey, DateTime.UtcNow.Add(ttl));
                if (!reserved)
                    continue; // outra thread está inserindo/expirando: reavalia no topo

                if (cacheItems.TryAdd(serialCacheKey, cacheItem))
                    return true;

                _expires.TryRemove(serialCacheKey, out _);
            }

            return false;
        }

        /// <summary>Indica se a chave existe e está dentro do TTL.</summary>
        public bool Exists(object cacheKey)
        {
            if (cacheKey == null) return false;
            var serialCacheKey = BuildCacheKey(cacheKey);
            return cacheItems.ContainsKey(serialCacheKey) && !IsExpired(serialCacheKey);
        }

        /// <summary>Redefine o TTL de uma chave existente; <c>false</c> se ausente/expirada.</summary>
        public bool TryExpire(object cacheKey, TimeSpan ttl)
        {
            if (cacheKey == null) throw new ArgumentNullException(nameof(cacheKey));
            if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "TTL deve ser positivo.");

            var serialCacheKey = BuildCacheKey(cacheKey);
            if (!cacheItems.ContainsKey(serialCacheKey) || IsExpired(serialCacheKey))
                return false;

            _expires[serialCacheKey] = DateTime.UtcNow.Add(ttl);
            return true;
        }

        private bool IsExpired(KeyValuePair<uint, string> serialCacheKey)
        {
            if (_expires.TryGetValue(serialCacheKey, out var expiresUtc) && expiresUtc <= DateTime.UtcNow)
            {
                RemoveEntry(serialCacheKey);
                return true;
            }

            return false;
        }

        private void RemoveEntry(KeyValuePair<uint, string> serialCacheKey)
        {
            cacheItems.TryRemove(serialCacheKey, out _);
            _expires.TryRemove(serialCacheKey, out _);
        }

        private void CheckMemoryUsage()
        {
            if (_memorySizeLimit > 0)
            {
                var memSize = GC.GetTotalMemory(false) / 1024 / 1024;
                if (memSize > _memorySizeLimit)
                    cacheItems = new ConcurrentDictionary<KeyValuePair<uint, string>, object>();
            }
        }

        private static KeyValuePair<uint, string> BuildCacheKey(object cacheKey)
        {
            var serialKey = JsonSerializer.Serialize(cacheKey);
            return new KeyValuePair<uint, string>(
                ComputeTypeHash(cacheKey.GetType()), serialKey);
        }

        /// <summary>Hash FNV-1a 32 bits do tipo.</summary>
        private static uint ComputeTypeHash(Type type)
        {
            var value = type?.FullName ?? string.Empty;
            if (string.IsNullOrEmpty(value))
                return 0;

            const uint prime = 16777619;
            uint hash = 2166136261;

            foreach (char c in value)
            {
                hash ^= (byte)c;
                hash *= prime;
            }

            return hash;
        }
    }
}
