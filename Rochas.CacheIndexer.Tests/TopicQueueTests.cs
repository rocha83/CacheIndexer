using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Rochas.CacheIndexer.Helpers;
using Rochas.CacheIndexer.Providers;
using Rochas.Data.Specification.Interfaces;
using Rochas.Data.Specification.Models;
using Xunit;

namespace Rochas.CacheIndexer.Tests
{
    public class TopicQueueTests
    {
        private class Product
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        private static PersistenceChannelCacheProvider.ChannelMessage PutMsg(object key, object item)
        {
            return new PersistenceChannelCacheProvider.ChannelMessage
            {
                Action = PersistenceChannelCacheProvider.ChannelAction.Put,
                CacheKey = key,
                CacheItem = item
            };
        }

        // ── InMemory: tópicos ─────────────────────────────────────────

        [Fact]
        public async Task Topic_Publish_FanOut_EverySubscriberGetsACopy()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var a = new List<PersistenceChannelCacheProvider.ChannelMessage>();
            var b = new List<PersistenceChannelCacheProvider.ChannelMessage>();
            var ra = provider.Subscribe("orders");
            var rb = provider.Subscribe("orders");

            await provider.PublishAsync("orders", PutMsg(new { Id = 1 }, new Product { Id = 1 }));

            using var cts = new CancellationTokenSource(5000);
            a.Add(await ra.ReadAsync(cts.Token));
            b.Add(await rb.ReadAsync(cts.Token));

            a.Should().HaveCount(1);
            b.Should().HaveCount(1);
            a[0].Action.Should().Be(PersistenceChannelCacheProvider.ChannelAction.Put);
        }

        [Fact]
        public async Task Topic_Publish_NullMessage_IsIgnored()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var reader = provider.Subscribe("t");

            await provider.PublishAsync("t", null);

            reader.TryRead(out _).Should().BeFalse();
        }

        [Fact]
        public async Task Topic_Publish_NullTopic_Throws()
        {
            using var provider = new InMemoryTopicQueueProvider();

            Func<Task> act = () => provider.PublishAsync(null, PutMsg(1, 1));
            await act.Should().ThrowAsync<ArgumentNullException>();

            Func<Task> blank = () => provider.PublishAsync("  ", PutMsg(1, 1));
            await blank.Should().ThrowAsync<ArgumentNullException>();
        }

        [Fact]
        public void Topic_Subscribe_NullTopic_Throws()
        {
            using var provider = new InMemoryTopicQueueProvider();

            Action act = () => provider.Subscribe(null);
            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public async Task Topic_UnboundedSubscribe_ReceivesEvents()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var reader = provider.Subscribe("t", capacity: 0);

            await provider.PublishAsync("t", PutMsg(1, 1));

            using var cts = new CancellationTokenSource(5000);
            var msg = await reader.ReadAsync(cts.Token);
            msg.Action.Should().Be(PersistenceChannelCacheProvider.ChannelAction.Put);
        }

        [Fact]
        public async Task Topic_DifferentTopics_AreIsolated()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var ra = provider.Subscribe("a");
            var rb = provider.Subscribe("b");

            await provider.PublishAsync("a", PutMsg(1, 1));

            using var cts = new CancellationTokenSource(5000);
            (await ra.ReadAsync(cts.Token)).Should().NotBeNull();
            rb.TryRead(out _).Should().BeFalse();
        }

        // ── InMemory: filas ───────────────────────────────────────────

        [Fact]
        public async Task Queue_EnqueueDequeue_FIFO_PointToPoint()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var first = PutMsg(new { Id = 1 }, new Product { Id = 1 });
            var second = PutMsg(new { Id = 2 }, new Product { Id = 2 });

            await provider.EnqueueAsync("q", first);
            await provider.EnqueueAsync("q", second);

            using var cts = new CancellationTokenSource(5000);
            (await provider.DequeueAsync("q", cts.Token)).Should().BeSameAs(first);
            (await provider.DequeueAsync("q", cts.Token)).Should().BeSameAs(second);
        }

        [Fact]
        public async Task Queue_Enqueue_NullMessage_IsIgnored()
        {
            using var provider = new InMemoryTopicQueueProvider();

            await provider.EnqueueAsync("q", null);

            using var cts = new CancellationTokenSource(200);
            (await provider.DequeueAsync("q", cts.Token)).Should().BeNull();
        }

        [Fact]
        public async Task Queue_NullQueue_Throws()
        {
            using var provider = new InMemoryTopicQueueProvider();

            Func<Task> enq = () => provider.EnqueueAsync(null, PutMsg(1, 1));
            await enq.Should().ThrowAsync<ArgumentNullException>();

            Func<Task> deq = () => provider.DequeueAsync("  ");
            await deq.Should().ThrowAsync<ArgumentNullException>();
        }

        [Fact]
        public async Task Queue_Dequeue_Cancelled_ReturnsNull()
        {
            using var provider = new InMemoryTopicQueueProvider();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            (await provider.DequeueAsync("empty", cts.Token)).Should().BeNull();
        }

        [Fact]
        public void TopicQueue_StopAndDispose_DoNotThrow()
        {
            var provider = new InMemoryTopicQueueProvider();
            provider.Subscribe("t");
            provider.Stop();

            Action act = () => provider.Dispose();
            act.Should().NotThrow();
            provider.Stop(); // segundo Stop após Dispose não quebra
        }

        [Fact]
        public void TopicQueueConfig_Defaults_AreSane()
        {
            var config = new TopicQueueConfig();

            config.InstanceName.Should().Be("cache:");
            config.Capacity.Should().Be(1000);
            config.ConnectionString.Should().BeNull();
            config.DefaultExpiration.Should().BeNull();

            config.ConnectionString = "localhost:6379";
            config.InstanceName = "app:";
            config.Capacity = 10;
            config.DefaultExpiration = TimeSpan.FromMinutes(1);

            config.ConnectionString.Should().Be("localhost:6379");
            config.InstanceName.Should().Be("app:");
            config.Capacity.Should().Be(10);
            config.DefaultExpiration.Should().Be(TimeSpan.FromMinutes(1));
        }

        // ── Distributed (fallback local, sem servidor) ─────────────────────

        [Fact]
        public void Distributed_NullMultiplexer_Throws()
        {
            Action act = () => new DistributedTopicQueueProvider((StackExchange.Redis.IConnectionMultiplexer)null);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public void Distributed_NullConnectionString_Throws()
        {
            Action act = () => new DistributedTopicQueueProvider((string)null);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public async Task Distributed_PublishSubscribe_FallsBackToLocal_WithoutServer()
        {
            using var provider = new DistributedTopicQueueProvider("localhost:6399", instanceName: "test:");
            var reader = provider.Subscribe("orders");
            var item = new Product { Id = 9, Name = "Local" };

            await provider.PublishAsync("orders", PutMsg(item, item));

            using var cts = new CancellationTokenSource(5000);
            var msg = await reader.ReadAsync(cts.Token);
            msg.Action.Should().Be(PersistenceChannelCacheProvider.ChannelAction.Put);
        }

        [Fact]
        public async Task Distributed_EnqueueDequeue_FallsBackToLocal_WithoutServer()
        {
            using var provider = new DistributedTopicQueueProvider("localhost:6399", instanceName: "test:");
            var msg = PutMsg(new { Id = 3 }, new Product { Id = 3 });

            await provider.EnqueueAsync("q", msg);

            using var cts = new CancellationTokenSource(5000);
            (await provider.DequeueAsync("q", cts.Token)).Should().BeSameAs(msg);
        }

        [Fact]
        public async Task Distributed_NullGuards_ThrowBeforeTouchingServer()
        {
            using var provider = new DistributedTopicQueueProvider("localhost:6399");

            Func<Task> pub = () => provider.PublishAsync(null, PutMsg(1, 1));
            await pub.Should().ThrowAsync<ArgumentNullException>();

            Action sub = () => provider.Subscribe("  ");
            sub.Should().Throw<ArgumentNullException>();

            Func<Task> enq = () => provider.EnqueueAsync(null, PutMsg(1, 1));
            await enq.Should().ThrowAsync<ArgumentNullException>();

            Func<Task> deq = () => provider.DequeueAsync(null);
            await deq.Should().ThrowAsync<ArgumentNullException>();
        }

        [Fact]
        public async Task Distributed_NullMessage_IsIgnored()
        {
            using var provider = new DistributedTopicQueueProvider("localhost:6399");

            await provider.PublishAsync("t", null);
            await provider.EnqueueAsync("q", null);
        }

        [Fact]
        public void Distributed_StopAndDispose_DoNotThrow()
        {
            var provider = new DistributedTopicQueueProvider("localhost:6399");
            provider.Stop();

            Action act = () => provider.Dispose();
            act.Should().NotThrow();
        }

        // ── TopicDispatcher ───────────────────────────────────────────

        [Fact]
        public void TopicDispatcher_NullRepository_Throws()
        {
            Action act = () => new TopicDispatcher<Product>(null);

            act.Should().Throw<ArgumentNullException>();
        }

        [Fact]
        public async Task TopicDispatcher_Put_CallsAdd()
        {
            var repo = new FakeRepo<Product>();
            var dispatcher = new TopicDispatcher<Product>(repo);
            var item = new Product { Id = 1 };

            await dispatcher.DispatchAsync(PutMsg(item, item));

            repo.Added.Should().ContainSingle().Which.Should().BeSameAs(item);
        }

        [Fact]
        public async Task TopicDispatcher_Del_CallsRemove()
        {
            var repo = new FakeRepo<Product>();
            var dispatcher = new TopicDispatcher<Product>(repo);
            var key = new Product { Id = 7 };

            await dispatcher.DispatchAsync(new PersistenceChannelCacheProvider.ChannelMessage
            {
                Action = PersistenceChannelCacheProvider.ChannelAction.Del,
                CacheKey = key
            });

            repo.Removed.Should().ContainSingle().Which.Id.Should().Be(7);
        }

        [Fact]
        public async Task TopicDispatcher_Clear_ThrowsNotSupported()
        {
            var dispatcher = new TopicDispatcher<Product>(new FakeRepo<Product>());

            Func<Task> act = () => dispatcher.DispatchAsync(new PersistenceChannelCacheProvider.ChannelMessage
            {
                Action = PersistenceChannelCacheProvider.ChannelAction.Clear
            });

            await act.Should().ThrowAsync<NotSupportedException>();
        }

        [Fact]
        public async Task TopicDispatcher_NullMessage_Returns()
        {
            var dispatcher = new TopicDispatcher<Product>(new FakeRepo<Product>());

            await dispatcher.DispatchAsync(null);
        }

        // ── TopicQueueWorker ──────────────────────────────────────────

        [Fact]
        public void Worker_NullArguments_Throw()
        {
            var provider = new InMemoryTopicQueueProvider();
            var dispatcher = new TopicDispatcher<Product>(new FakeRepo<Product>());

            Action p = () => new TopicQueueWorker<Product>(null, "t", dispatcher);
            Action t = () => new TopicQueueWorker<Product>(provider, null, dispatcher);
            Action d = () => new TopicQueueWorker<Product>(provider, "t", null);

            p.Should().Throw<ArgumentNullException>();
            t.Should().Throw<ArgumentNullException>();
            d.Should().Throw<ArgumentNullException>();
            provider.Dispose();
        }

        [Fact]
        public async Task Worker_Topic_ReplicatesPutEvent()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var repo = new FakeRepo<Product>();
            var worker = new TopicQueueWorker<Product>(provider, "orders", new TopicDispatcher<Product>(repo));
            var item = new Product { Id = 42, Name = "Caderno" };

            await worker.StartAsync(CancellationToken.None);
            try
            {
                await provider.PublishAsync("orders", PutMsg(new { Id = 42 }, item));

                var received = await repo.WaitForAddAsync(TimeSpan.FromSeconds(5));
                received.Should().BeSameAs(item);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Worker_Queue_ReplicatesEnqueuedEvent()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var repo = new FakeRepo<Product>();
            var worker = new TopicQueueWorker<Product>(provider, "jobs", new TopicDispatcher<Product>(repo), isQueue: true);
            var item = new Product { Id = 77 };

            await worker.StartAsync(CancellationToken.None);
            try
            {
                await provider.EnqueueAsync("jobs", PutMsg(new { Id = 77 }, item));

                var received = await repo.WaitForAddAsync(TimeSpan.FromSeconds(5));
                received.Should().BeSameAs(item);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }

        [Fact]
        public async Task Worker_MessageFailure_LogsAndContinues()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var repo = new FakeRepo<Product>();
            var logger = new FakeLogger();
            var dispatcher = new FlakyDispatcher(repo);
            var worker = new TopicQueueWorker<Product>(provider, "t", dispatcher, logger: logger);
            var good = new Product { Id = 2 };

            await worker.StartAsync(CancellationToken.None);
            try
            {
                await provider.PublishAsync("t", PutMsg(new { Id = 1 }, new Product { Id = 1 }));
                await provider.PublishAsync("t", PutMsg(new { Id = 2 }, good));

                var received = await repo.WaitForAddAsync(TimeSpan.FromSeconds(5));
                received.Should().BeSameAs(good);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }

            logger.Errors.Should().BeGreaterOrEqualTo(1);
        }

        [Fact]
        public async Task Worker_Queue_MessageFailure_LogsAndContinues()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var repo = new FakeRepo<Product>();
            var logger = new FakeLogger();
            var dispatcher = new FlakyDispatcher(repo);
            var worker = new TopicQueueWorker<Product>(provider, "jobs", dispatcher, isQueue: true, logger: logger);
            var good = new Product { Id = 2 };

            await worker.StartAsync(CancellationToken.None);
            try
            {
                await provider.EnqueueAsync("jobs", PutMsg(new { Id = 1 }, new Product { Id = 1 }));
                await provider.EnqueueAsync("jobs", PutMsg(new { Id = 2 }, good));

                var received = await repo.WaitForAddAsync(TimeSpan.FromSeconds(5));
                received.Should().BeSameAs(good);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }

            logger.Errors.Should().BeGreaterOrEqualTo(1);
        }

        [Fact]
        public async Task Worker_Queue_StopsCleanly_OnCancellation()
        {
            using var provider = new InMemoryTopicQueueProvider();
            var repo = new FakeRepo<Product>();
            var worker = new TopicQueueWorker<Product>(
                provider, "jobs", new TopicDispatcher<Product>(repo), isQueue: true);

            await worker.StartAsync(CancellationToken.None);
            await worker.StopAsync(CancellationToken.None);

            (await provider.DequeueAsync("jobs", new CancellationToken(true))).Should().BeNull();
        }

        // ── Fakes ─────────────────────────────────────────────────────

        private class FakeRepo<T> : IPersistenceRepository<T> where T : class
        {
            public ConcurrentQueue<T> Added { get; } = new();
            public ConcurrentQueue<T> Removed { get; } = new();

            private readonly TaskCompletionSource<T> _addSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Initialize(string databaseFileName, string tableScript) { }

            public Task<int> Add(T entity, bool persistComposition = false)
            {
                Added.Enqueue(entity);
                _addSignal.TrySetResult(entity);
                return Task.FromResult(1);
            }

            public int AddSync(T entity, bool persistComposition = false) => Add(entity).GetAwaiter().GetResult();
            public Task AddRange(IEnumerable<T> entities, bool persistComposition = false) => Task.CompletedTask;
            public void AddRangeSync(IEnumerable<T> entities, bool persistComposition = false) { }

            public Task<int> Remove(T filterEntity)
            {
                Removed.Enqueue(filterEntity);
                return Task.FromResult(1);
            }

            public int RemoveSync(T filterEntity) => 1;
            public Task<int> Update(T entity, T filterEntity, bool persistComposition = false) => Task.FromResult(1);
            public int UpdateSync(T entity, T filterEntity, bool persistComposition = false) => 1;
            public Task<int> Count(T filterEntity) => Task.FromResult(0);
            public int CountSync(T filterEntity) => 0;
            public Task<T> Get(object key, bool loadComposition = false) => Task.FromResult<T>(null);
            public T GetSync(object key, bool loadComposition = false) => null;
            public Task<T> Get(T filter, bool loadComposition = false) => Task.FromResult<T>(null);
            public T GetSync(T filter, bool loadComposition = false) => null;
            public Task<ICollection<T>> QueryRaw(string sql, Dictionary<string, object> parameters)
                => Task.FromResult<ICollection<T>>(new List<T>());
            public ICollection<T> QueryRawSync(string sql, Dictionary<string, object> parameters) => new List<T>();
            public Task<PaginatedResult<T>> QueryRaw(string sql, string countSql, Dictionary<string, object> parameters, int page = 1, int pageSize = 20)
                => Task.FromResult(new PaginatedResult<T>());
            public PaginatedResult<T> QueryRawSync(string sql, string countSql, Dictionary<string, object> parameters, int page = 1, int pageSize = 20)
                => new PaginatedResult<T>();

            public async Task<T> WaitForAddAsync(TimeSpan timeout)
            {
                var completed = await Task.WhenAny(_addSignal.Task, Task.Delay(timeout));
                completed.Should().Be(_addSignal.Task, "worker deveria ter replicado o evento");
                return await _addSignal.Task;
            }

            public void Dispose() { }
        }

        private class FlakyDispatcher : TopicDispatcher<Product>
        {
            private bool _failed;

            public FlakyDispatcher(FakeRepo<Product> repo) : base(repo) { }

            public override async Task DispatchAsync(PersistenceChannelCacheProvider.ChannelMessage msg, CancellationToken ct = default)
            {
                if (!_failed)
                {
                    _failed = true;
                    throw new InvalidOperationException("falha simulada");
                }

                await base.DispatchAsync(msg, ct);
            }
        }

        private class FakeLogger : ILogger
        {
            public int Errors { get; private set; }

            IDisposable ILogger.BeginScope<TState>(TState state) => null;
            bool ILogger.IsEnabled(LogLevel logLevel) => true;

            void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                    Errors++;
            }
        }
    }
}
