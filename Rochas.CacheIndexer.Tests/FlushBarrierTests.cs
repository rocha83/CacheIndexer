using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Rochas.CacheIndexer.Helpers;
using Rochas.CacheIndexer.Providers;
using Rochas.Data.Specification.Interfaces;
using Rochas.Data.Specification.Models;
using Xunit;

namespace Rochas.CacheIndexer.Tests
{
    /// <summary>
    /// Barreira de flush: resolve quando o ÚLTIMO consumidor sinaliza;
    /// nunca persiste nada; expira com TimeoutException.
    /// </summary>
    public class FlushBarrierTests
    {
        private class Item
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        private class FakeRepo : IPersistenceRepository<Item>
        {
            public ConcurrentQueue<Item> Added { get; } = new();
            public ConcurrentQueue<(Item entity, Item filter)> Updated { get; } = new();
            public void Initialize(string databaseFileName, string tableScript) { }
            public Task<int> Add(Item entity, bool persistComposition = false)
            {
                Added.Enqueue(entity);
                return Task.FromResult(1);
            }
            public int AddSync(Item entity, bool persistComposition = false) => 1;
            public Task AddRange(IEnumerable<Item> entities, bool persistComposition = false) => Task.CompletedTask;
            public void AddRangeSync(IEnumerable<Item> entities, bool persistComposition = false) { }
            public Task<int> Update(Item entity, Item filterEntity, bool persistComposition = false)
            {
                Updated.Enqueue((entity, filterEntity));
                return Task.FromResult(1);
            }
            public int UpdateSync(Item entity, Item filterEntity, bool persistComposition = false) => 0;
            public Task<int> Remove(Item filterEntity) => Task.FromResult(0);
            public int RemoveSync(Item filterEntity) => 0;
            public Task<int> Count(Item filterEntity) => Task.FromResult(0);
            public int CountSync(Item filterEntity) => 0;
            public Task<Item> Get(object key, bool loadComposition = false) => Task.FromResult<Item>(null);
            public Item GetSync(object key, bool loadComposition = false) => null;
            public Task<Item> Get(Item filter, bool loadComposition = false) => Task.FromResult<Item>(null);
            public Item GetSync(Item filter, bool loadComposition = false) => null;
            public Task<ICollection<Item>> QueryRaw(string sql, Dictionary<string, object> parameters)
                => Task.FromResult<ICollection<Item>>(new List<Item>());
            public ICollection<Item> QueryRawSync(string sql, Dictionary<string, object> parameters) => new List<Item>();
            public Task<PaginatedResult<Item>> QueryRaw(string sql, string countSql, Dictionary<string, object> parameters, int page = 1, int pageSize = 20)
                => Task.FromResult<PaginatedResult<Item>>(new PaginatedResult<Item>());
            public PaginatedResult<Item> QueryRawSync(string sql, string countSql, Dictionary<string, object> parameters, int page = 1, int pageSize = 20)
                => new PaginatedResult<Item>();
            public void Dispose() { }
        }

        private static async Task SpinUntilAsync(Func<bool> condition, TimeSpan timeout)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.Elapsed > timeout)
                    throw new TimeoutException("Condição não atingida no teste.");
                await Task.Delay(10);
            }
        }

        [Fact]
        public async Task Flush_ResolvesAfterLastConsumer()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            var r1 = new FakeRepo();
            var r2 = new FakeRepo();
            var w1 = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(r1));
            var w2 = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(r2));
            await w1.StartAsync(CancellationToken.None);
            await w2.StartAsync(CancellationToken.None);
            try
            {
                for (var i = 0; i < 50; i++)
                    provider.Put(i, new Item { Id = i });

                await provider.FlushAsync(TimeSpan.FromSeconds(15));

                r1.Added.Count.Should().Be(50);
                r2.Added.Count.Should().Be(50);
            }
            finally
            {
                await w1.StopAsync(CancellationToken.None);
                await w2.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Flush_DoesNotPersistAnything()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            var repo = new FakeRepo();
            var worker = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(repo));
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await provider.FlushAsync(TimeSpan.FromSeconds(5));
                repo.Added.Should().BeEmpty();
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Update_PropagatesEntityAndFilter_ToAllConsumers()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            var r1 = new FakeRepo();
            var r2 = new FakeRepo();
            var w1 = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(r1));
            var w2 = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(r2));
            await w1.StartAsync(CancellationToken.None);
            await w2.StartAsync(CancellationToken.None);
            try
            {
                for (var i = 1; i <= 5; i++)
                    provider.Put(i, new Item { Id = i });
                await provider.FlushAsync(TimeSpan.FromSeconds(15));

                for (var i = 1; i <= 5; i++)
                    provider.Update(new Item { Id = i }, new Item { Id = i, Name = $"Upd-{i}" });
                await provider.FlushAsync(TimeSpan.FromSeconds(15));

                foreach (var repo in new[] { r1, r2 })
                {
                    repo.Updated.Count.Should().Be(5);
                    repo.Updated.Select(u => u.filter.Id).OrderBy(x => x)
                        .Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5 });
                    repo.Updated.Select(u => u.entity.Name).OrderBy(x => x)
                        .Should().BeEquivalentTo(new[] { "Upd-1", "Upd-2", "Upd-3", "Upd-4", "Upd-5" });
                }
            }
            finally
            {
                await w1.StopAsync(CancellationToken.None);
                await w2.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Provider_Implements_IChannelCacheProvider()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            var channel = provider as IChannelCacheProvider;
            channel.Should().NotBeNull();

            var worker = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(new FakeRepo()));
            await worker.StartAsync(CancellationToken.None);
            try
            {
                provider.Put(1, new Item { Id = 1 });
                await channel.FlushAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Flush_NoSubscribers_ReturnsImmediately()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            await provider.FlushAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task Flush_StoppedWorker_TimesOut()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            var worker = new PersistenceChannelWorker<Item>(provider, new DataDispatcher<Item>(new FakeRepo()));
            await worker.StartAsync(CancellationToken.None);
            await worker.StopAsync(CancellationToken.None);

            Func<Task> act = () => provider.FlushAsync(TimeSpan.FromMilliseconds(300));
            await act.Should().ThrowAsync<TimeoutException>();
        }

        [Fact]
        public async Task Consume_SkipsBarrierMessages()
        {
            var provider = new PersistenceChannelCacheProvider(new InMemoryCacheProvider());
            using var cts = new CancellationTokenSource();
            var seen = new List<PersistenceChannelCacheProvider.ChannelMessage>();
            var consumer = Task.Run(async () =>
            {
                await foreach (var msg in provider.Consume(cts.Token))
                    seen.Add(msg);
            });
            await Task.Delay(200); // dá tempo do Subscribe dentro do iterador antes do Put

            provider.Put(1, new Item { Id = 1 });
            await provider.FlushAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            cts.Cancel();

            seen.Should().ContainSingle();
            seen.Single().Action.Should().Be(PersistenceChannelCacheProvider.ChannelAction.Put);
        }
    }
}
