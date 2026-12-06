using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgendaBuddy.Library.Tools;
using Microsoft.Extensions.Caching.Distributed;
using Xunit;

namespace Common.Tests.Tools;

public class CacheAsideTest
{
    private sealed class InMemoryCache : IDistributedCache
    {
        private readonly ConcurrentDictionary<string, byte[]> _entries = new();

        public byte[]? Get(string key) => _entries.TryGetValue(key, out var value) ? value : null;

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _entries[key] = value;

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options,
            CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }

        public void Refresh(string key) { }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key) => _entries.TryRemove(key, out _);

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AMissComputesTheValueAndCachesIt()
    {
        var cache = new InMemoryCache();
        var key = $"miss-{Guid.NewGuid()}";

        var value = await cache.GetOrCreateAsync(key, _ => Task.FromResult("fresh"));

        Assert.Equal("fresh", value);
        Assert.Equal("\"fresh\"", Encoding.UTF8.GetString(cache.Get(key)!));
    }

    [Fact]
    public async Task AHitDoesNotCallTheFactory()
    {
        var cache = new InMemoryCache();
        var key = $"hit-{Guid.NewGuid()}";
        await cache.GetOrCreateAsync(key, _ => Task.FromResult("first"));

        var value = await cache.GetOrCreateAsync<string>(key, _ => throw new InvalidOperationException("called"));

        Assert.Equal("first", value);
    }

    /// <summary>
    /// A caller that cannot take the lock in time still gets the real value. It used to get <c>default</c>, which
    /// the routes rendered as 404/204 for data that exists — so a few slow concurrent misses made every other read
    /// report its record missing.
    /// </summary>
    [Fact]
    public async Task ALockTimeoutReadsThroughToTheFactoryInsteadOfReturningDefault()
    {
        var cache = new InMemoryCache();
        var key = $"contended-{Guid.NewGuid()}";
        var holding = new TaskCompletionSource();
        var release = new TaskCompletionSource<string>();

        var slow = cache.GetOrCreateAsync(key, async _ =>
        {
            holding.SetResult();
            return await release.Task;
        });
        await holding.Task;

        var contended = await cache.GetOrCreateAsync(key, _ => Task.FromResult("read-through"));

        release.SetResult("slow");
        Assert.Equal("read-through", contended);
        Assert.Equal("slow", await slow);
    }
}
