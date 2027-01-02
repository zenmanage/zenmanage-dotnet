using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Zenmanage.AspNetCore;

namespace Zenmanage.Tests.AspNetCore;

public class DistributedRulesCacheTests
{
    private readonly MemoryDistributedCache store = new(Options.Create(new MemoryDistributedCacheOptions()));

    [Theory]
    [InlineData("")]
    [InlineData("my-app:")]
    public async Task AValue_IsStoredAsItIs_UnderThePrefixAndTheKey(string prefix)
    {
        var cache = new DistributedRulesCache(store, prefix);
        Assert.Null(await cache.GetAsync("key"));
        Assert.False(await cache.HasAsync("key"));

        await cache.SetAsync("key", "{\"name\":\"é\"}", 60);

        Assert.Equal("{\"name\":\"é\"}", await store.GetStringAsync(prefix + "key"));
        Assert.Equal("{\"name\":\"é\"}", await cache.GetAsync("key"));
        Assert.True(await cache.HasAsync("key"));

        await cache.DeleteAsync("key");
        Assert.Null(await store.GetStringAsync(prefix + "key"));
    }

    [Theory]
    [InlineData(3600, 3600)]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    public async Task TheLifetime_IsPassedOn_OrNone(int ttlSeconds, int? expected)
    {
        var stub = new StubCache();

        await new DistributedRulesCache(stub).SetAsync("key", "value", ttlSeconds);

        var options = Assert.Single(stub.Options);
        Assert.Equal(expected, options.AbsoluteExpirationRelativeToNow?.TotalSeconds);
        Assert.Null(options.AbsoluteExpiration);
        Assert.Null(options.SlidingExpiration);
    }

    [Fact]
    public async Task ClearAsync_RemovesWhatThisObjectReadOrWrote_AndNothingElse()
    {
        foreach (var key in new[] { "p:read", "p:other", "read", "written" })
        {
            await store.SetStringAsync(key, "theirs");
        }

        var cache = new DistributedRulesCache(store, "p:");
        await cache.GetAsync("read");
        await cache.SetAsync("written", "mine", 60);

        await cache.ClearAsync();

        Assert.Null(await store.GetStringAsync("p:read"));
        Assert.Null(await store.GetStringAsync("p:written"));
        foreach (var key in new[] { "p:other", "read", "written" })
        {
            Assert.Equal("theirs", await store.GetStringAsync(key));
        }
    }

    [Fact]
    public async Task AnErrorOfTheDistributedCache_IsThrown()
    {
        var cache = new DistributedRulesCache(new StubCache { Error = new IOException("no connection") });

        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync("key"));
        await Assert.ThrowsAsync<IOException>(() => cache.SetAsync("key", "value", 60));
        await Assert.ThrowsAsync<IOException>(() => cache.HasAsync("key"));
        await Assert.ThrowsAsync<IOException>(() => cache.DeleteAsync("key"));
        await Assert.ThrowsAsync<IOException>(() => cache.ClearAsync());
    }

    [Fact]
    public void Constructor_NeedsACache()
    {
        Assert.Throws<ArgumentNullException>(() => new DistributedRulesCache(null!));
        Assert.Throws<ArgumentNullException>(() => new DistributedRulesCache(store, null!));
    }

    /// <summary>Keeps the options it gets, or fails.</summary>
    private sealed class StubCache : IDistributedCache
    {
        public Exception? Error { get; init; }

        public List<DistributedCacheEntryOptions> Options { get; } = [];

        public byte[]? Get(string key) => throw new NotSupportedException();

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new NotSupportedException();

        public void Refresh(string key) => throw new NotSupportedException();

        public void Remove(string key) => throw new NotSupportedException();

        public Task RefreshAsync(string key, CancellationToken token = default) => throw new NotSupportedException();

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
            => Error is null ? Task.FromResult<byte[]?>(null) : Task.FromException<byte[]?>(Error);

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Options.Add(options);
            return Error is null ? Task.CompletedTask : Task.FromException(Error);
        }

        public Task RemoveAsync(string key, CancellationToken token = default)
            => Error is null ? Task.CompletedTask : Task.FromException(Error);
    }
}
