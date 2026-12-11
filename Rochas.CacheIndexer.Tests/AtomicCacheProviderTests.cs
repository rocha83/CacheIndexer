using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Rochas.CacheIndexer.Providers;
using Rochas.Data.Specification.Interfaces;
using Xunit;

namespace Rochas.CacheIndexer.Tests
{
    public class AtomicCacheProviderTests
    {
        private class Widget
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        // ── InMemoryCacheProvider ───────────────────────────────────────

        [Fact]
        public void InMemory_TryAdd_FirstWins_SecondLoses_AndVisibleViaGet()
        {
            var provider = new InMemoryCacheProvider();
            var key = new { Id = 1 };
            var widget = new Widget { Id = 1, Name = "claim" };

            provider.TryAdd(key, widget, TimeSpan.FromMinutes(1)).Should().BeTrue();
            provider.TryAdd(key, new Widget { Id = 1, Name = "other" }, TimeSpan.FromMinutes(1)).Should().BeFalse();

            provider.Exists(key).Should().BeTrue();
            provider.Get(key).Should().BeSameAs(widget);
        }

        [Fact]
        public void InMemory_TryAdd_ExpiresAfterTtl_ThenAllowsAgain()
        {
            var provider = new InMemoryCacheProvider();
            var key = new { Id = 2 };

            provider.TryAdd(key, new Widget { Id = 2 }, TimeSpan.FromMilliseconds(80)).Should().BeTrue();
            Thread.Sleep(160);

            provider.Exists(key).Should().BeFalse();
            provider.Get(key).Should().BeNull();
            provider.TryAdd(key, new Widget { Id = 2 }, TimeSpan.FromMinutes(1)).Should().BeTrue();
        }

        [Fact]
        public void InMemory_TryAdd_ConcurrentExactlyOneWins()
        {
            var provider = new InMemoryCacheProvider();
            var key = new { Id = 3 };
            var wins = 0;

            Parallel.For(0, 64, _ =>
            {
                if (provider.TryAdd(key, new Widget { Id = 3 }, TimeSpan.FromMinutes(1)))
                    Interlocked.Increment(ref wins);
            });

            wins.Should().Be(1);
        }

        [Fact]
        public void InMemory_TryExpire_ExtendsLife_AndMissingKeyReturnsFalse()
        {
            var provider = new InMemoryCacheProvider();
            var key = new { Id = 4 };

            provider.TryAdd(key, new Widget { Id = 4 }, TimeSpan.FromMilliseconds(80)).Should().BeTrue();
            provider.TryExpire(key, TimeSpan.FromMinutes(1)).Should().BeTrue();
            provider.TryExpire(new { Id = 404 }, TimeSpan.FromMinutes(1)).Should().BeFalse();

            Thread.Sleep(160);
            provider.Exists(key).Should().BeTrue();
        }

        [Fact]
        public void InMemory_LegacyPut_BlocksTryAdd()
        {
            var provider = new InMemoryCacheProvider();
            var key = new { Id = 5 };

            provider.Put(key, new Widget { Id = 5 });

            provider.TryAdd(key, new Widget { Id = 5 }, TimeSpan.FromMinutes(1)).Should().BeFalse();
            provider.Exists(key).Should().BeTrue();
        }

        [Fact]
        public void InMemory_TryAdd_InvalidArgumentsThrow()
        {
            var provider = new InMemoryCacheProvider();

            Action nullKey = () => provider.TryAdd(null, new Widget(), TimeSpan.FromMinutes(1));
            Action badTtl = () => provider.TryAdd(new { Id = 6 }, new Widget(), TimeSpan.Zero);

            nullKey.Should().Throw<ArgumentNullException>();
            badTtl.Should().Throw<ArgumentOutOfRangeException>();
        }

        // ── CompositeCacheProvider ──────────────────────────────────────

        [Fact]
        public void Composite_TryAdd_ExactlyOnce_AndExistsInBothLayers()
        {
            var l1 = new InMemoryCacheProvider();
            var l2 = new InMemoryCacheProvider();
            var composite = new CompositeCacheProvider(l1, l2);
            var key = new { Id = 7 };

            composite.TryAdd(key, new Widget { Id = 7 }, TimeSpan.FromMinutes(1)).Should().BeTrue();
            composite.TryAdd(key, new Widget { Id = 7 }, TimeSpan.FromMinutes(1)).Should().BeFalse();

            composite.Exists(key).Should().BeTrue();
            l1.Exists(key).Should().BeTrue();
            l2.Exists(key).Should().BeTrue();
            composite.TryExpire(key, TimeSpan.FromMinutes(2)).Should().BeTrue();
        }

        // ── DistributedCacheProvider (caminho IDistributedCache) ───────

        [Fact]
        public void Distributed_TryAddOnce_ExistsAndTryExpire()
        {
            var provider = new DistributedCacheProvider(new ExpiringFakeCache(), instanceName: "t:");
            var key = new { Id = 8 };

            provider.TryAdd(key, new Widget { Id = 8 }, TimeSpan.FromMinutes(1)).Should().BeTrue();
            provider.TryAdd(key, new Widget { Id = 8 }, TimeSpan.FromMinutes(1)).Should().BeFalse();

            provider.Exists(key).Should().BeTrue();
            provider.TryExpire(key, TimeSpan.FromMinutes(2)).Should().BeTrue();
            provider.TryExpire(new { Id = 404 }, TimeSpan.FromMinutes(1)).Should().BeFalse();
        }

        [Fact]
        public void Distributed_TryAdd_ExpiresAfterTtl()
        {
            var provider = new DistributedCacheProvider(new ExpiringFakeCache(), instanceName: "t:");
            var key = new { Id = 9 };

            provider.TryAdd(key, new Widget { Id = 9 }, TimeSpan.FromMilliseconds(80)).Should().BeTrue();
            Thread.Sleep(160);

            provider.Exists(key).Should().BeFalse();
            provider.TryAdd(key, new Widget { Id = 9 }, TimeSpan.FromMinutes(1)).Should().BeTrue();
        }

        // ── PersistenceChannelCacheProvider ─────────────────────────────

        [Fact]
        public void PersistenceChannel_TryAdd_BroadcastsPutOnlyForWinner()
        {
            var inner = new InMemoryCacheProvider();
            var provider = new PersistenceChannelCacheProvider(inner);
            var reader = provider.Subscribe();
            var key = new { Id = 10 };

            provider.TryAdd(key, new Widget { Id = 10 }, TimeSpan.FromMinutes(1)).Should().BeTrue();
            provider.TryAdd(key, new Widget { Id = 10 }, TimeSpan.FromMinutes(1)).Should().BeFalse();

            reader.TryRead(out var message).Should().BeTrue();
            message.Action.Should().Be(PersistenceChannelCacheProvider.ChannelAction.Put);
            reader.TryRead(out _).Should().BeFalse("somente o vencedor publica no canal");

            provider.Exists(key).Should().BeTrue();
            inner.Exists(key).Should().BeTrue();
        }

        [Fact]
        public void AllProviders_AreIAtomicCacheProvider()
        {
            new InMemoryCacheProvider().Should().BeAssignableTo<IAtomicCacheProvider>();
            new CompositeCacheProvider(new InMemoryCacheProvider(), new InMemoryCacheProvider())
                .Should().BeAssignableTo<IAtomicCacheProvider>();
            new DistributedCacheProvider(new ExpiringFakeCache())
                .Should().BeAssignableTo<IAtomicCacheProvider>();
            new PersistenceChannelCacheProvider(new InMemoryCacheProvider())
                .Should().BeAssignableTo<IAtomicCacheProvider>();
        }

        // Fake distribuído que honra AbsoluteExpirationRelativeToNow (como um cache real).
        private class ExpiringFakeCache : IDistributedCache
        {
            private readonly ConcurrentDictionary<string, (byte[] Value, DateTime? ExpiresUtc)> _store = new();

            public byte[] Get(string key)
            {
                if (!_store.TryGetValue(key, out var entry))
                    return null;
                if (entry.ExpiresUtc.HasValue && entry.ExpiresUtc.Value <= DateTime.UtcNow)
                {
                    _store.TryRemove(key, out _);
                    return null;
                }
                return entry.Value;
            }

            public Task<byte[]> GetAsync(string key, CancellationToken token = default)
                => Task.FromResult(Get(key));

            public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
            {
                DateTime? expires = null;
                if (options.AbsoluteExpirationRelativeToNow.HasValue)
                    expires = DateTime.UtcNow.Add(options.AbsoluteExpirationRelativeToNow.Value);
                else if (options.AbsoluteExpiration.HasValue)
                    expires = options.AbsoluteExpiration.Value.UtcDateTime;

                _store[key] = (value, expires);
            }

            public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options,
                CancellationToken token = default)
            {
                Set(key, value, options);
                return Task.CompletedTask;
            }

            public void Refresh(string key) { }

            public Task RefreshAsync(string key, CancellationToken token = default)
                => Task.CompletedTask;

            public void Remove(string key) => _store.TryRemove(key, out _);

            public Task RemoveAsync(string key, CancellationToken token = default)
            {
                Remove(key);
                return Task.CompletedTask;
            }

            public void Dispose() { }
        }
    }
}
