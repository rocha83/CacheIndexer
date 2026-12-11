using System;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Rochas.Data.Specification.Interfaces;
using StackExchange.Redis;

namespace Rochas.CacheIndexer.Providers
{
    /// <summary>
    /// Provedor de cache distribuído para Redis ou Microsoft Garnet, via IDistributedCache.
    /// Pode receber uma instância configurada (DI) ou uma connection string
    /// (Garnet é Redis-compatible e usa o mesmo caminho).
    /// </summary>
    public class DistributedCacheProvider : IAtomicCacheProvider
    {
        private readonly IDistributedCache _cache;
        private readonly string _instanceName;
        private readonly TimeSpan? _defaultExpiration;
        private readonly object _claimLock = new object();
        private readonly object _initLock = new object();
        private readonly string _connectionString;
        private IDatabase _redisDb;

        /// <summary>Usa uma instância de IDistributedCache fornecida pelo host (DI).</summary>
        public DistributedCacheProvider(IDistributedCache cache, string instanceName = "",
            TimeSpan? defaultExpiration = null)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _instanceName = instanceName;
            _defaultExpiration = defaultExpiration ?? TimeSpan.FromMinutes(5);
        }

        /// <summary>Cria um RedisCache internamente a partir da connection string.</summary>
        public DistributedCacheProvider(string connectionString, string instanceName = "cache:",
            TimeSpan? defaultExpiration = null)
            : this(CreateRedisCache(connectionString, instanceName), instanceName, defaultExpiration)
        {
            // Caminho atômico real (SET NX PX): conexão lazy no primeiro uso atômico,
            // para não mudar o contrato do ctor (construir nunca conecta).
            _connectionString = connectionString;
        }

        public object Get(object cacheKey)
        {
            if (cacheKey == null)
                return null;

            var bytes = _cache.Get(BuildKey(cacheKey));
            if (bytes == null)
                return null;

            return JsonSerializer.Deserialize<object>(bytes);
        }

        public void Put(object cacheKey, object cacheItem)
        {
            if (cacheKey == null || cacheItem == null)
                return;

            var options = new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = _defaultExpiration
            };
            _cache.Set(BuildKey(cacheKey), JsonSerializer.SerializeToUtf8Bytes(cacheItem), options);
        }

        public void Del(object cacheKey, bool deleteAll = false)
        {
            if (cacheKey == null)
                return;

            _cache.Remove(BuildKey(cacheKey));

            if (deleteAll)
                throw new NotSupportedException(
                    "deleteAll requer varredura de chaves; use o flush do host.");
        }

        public void Clear()
        {
            throw new NotSupportedException(
                "IDistributedCache não expõe limpeza global; use o flush do host.");
        }

        /// <summary>
        /// Claim atômico com TTL. Com connection string (Redis/Garnet) usa SET NX PX
        /// (atômico entre instâncias). Com <see cref="IDistributedCache"/> externo,
        /// a atomicidade é apenas local ao processo (lock + get/set): o contrato
        /// <see cref="IDistributedCache"/> não expõe insert-if-absent.
        /// </summary>
        public bool TryAdd(object cacheKey, object cacheItem, TimeSpan ttl)
        {
            if (cacheKey == null) throw new ArgumentNullException(nameof(cacheKey));
            if (cacheItem == null) throw new ArgumentNullException(nameof(cacheItem));
            if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "TTL deve ser positivo.");

            var key = BuildKey(cacheKey);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(cacheItem);

            var db = RedisDbOrNull;
            if (db != null)
                return db.StringSet(key, (RedisValue)bytes, ttl, When.NotExists);

            lock (_claimLock)
            {
                if (_cache.Get(key) != null)
                    return false;

                _cache.Set(key, bytes, new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = ttl
                });
                return true;
            }
        }

        /// <summary>Indica se a chave existe e está dentro do TTL.</summary>
        public bool Exists(object cacheKey)
        {
            if (cacheKey == null) return false;

            var key = BuildKey(cacheKey);
            var db = RedisDbOrNull;
            return db != null ? db.KeyExists(key) : _cache.Get(key) != null;
        }

        /// <summary>Redefine o TTL de uma chave existente; <c>false</c> se ausente/expirada.</summary>
        public bool TryExpire(object cacheKey, TimeSpan ttl)
        {
            if (cacheKey == null) throw new ArgumentNullException(nameof(cacheKey));
            if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl), "TTL deve ser positivo.");

            var key = BuildKey(cacheKey);

            var db = RedisDbOrNull;
            if (db != null)
                return db.KeyExpire(key, ttl);

            lock (_claimLock)
            {
                var bytes = _cache.Get(key);
                if (bytes == null)
                    return false;

                _cache.Set(key, bytes, new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = ttl
                });
                return true;
            }
        }

        /// <summary>
        /// Banco Redis direto (SET NX PX / KeyExists / KeyExpire) ou <c>null</c> quando
        /// o provider foi construído com <see cref="IDistributedCache"/> externo.
        /// Conecta lazily com AbortOnConnectFail=false: construir nunca lança por servidor ausente.
        /// </summary>
        private IDatabase RedisDbOrNull
        {
            get
            {
                if (_redisDb != null || _connectionString == null)
                    return _redisDb;

                lock (_initLock)
                {
                    if (_redisDb == null)
                    {
                        var options = ConfigurationOptions.Parse(_connectionString);
                        options.AbortOnConnectFail = false;
                        _redisDb = ConnectionMultiplexer.Connect(options).GetDatabase();
                    }
                }

                return _redisDb;
            }
        }

        private static IDistributedCache CreateRedisCache(string connectionString, string instanceName)
        {
            return new RedisCache(new RedisCacheOptions
            {
                Configuration = connectionString,
                InstanceName = instanceName
            });
        }

        private string BuildKey(object cacheKey)
        {
            return _instanceName + JsonSerializer.Serialize(cacheKey);
        }
    }
}
