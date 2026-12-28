using Zenmanage.Caching;
using Zenmanage.Exceptions;

namespace Zenmanage.Tests;

public sealed class CacheTests
{
    [Fact]
    public async Task InMemoryCache_RoundTripsValues()
    {
        var cache = new InMemoryCache();

        await cache.SetAsync("rules", "payload", 60);

        var value = await cache.GetAsync("rules");

        Assert.Equal("payload", value);
        Assert.True(await cache.HasAsync("rules"));
    }

    [Fact]
    public async Task NullCache_NeverStoresValues()
    {
        var cache = new NullCache();

        await cache.SetAsync("rules", "payload", 60);

        Assert.Null(await cache.GetAsync("rules"));
        Assert.False(await cache.HasAsync("rules"));
    }

    [Fact]
    public async Task FileSystemCache_RoundTripsValues()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var cache = new FileSystemCache(directory);

        try
        {
            await cache.SetAsync("rules", "payload", 60);

            var value = await cache.GetAsync("rules");

            Assert.Equal("payload", value);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public void FileSystemCache_Constructor_ThrowsCacheException_WhenDirectoryCannotBeCreated()
    {
        // Use a path whose parent segment is a regular file, so CreateDirectory must fail.
        var blockingFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        File.WriteAllText(blockingFile, "not a directory");

        try
        {
            var invalidDirectory = Path.Combine(blockingFile, "cache");

            Assert.Throws<CacheException>(() => new FileSystemCache(invalidDirectory));
        }
        finally
        {
            File.Delete(blockingFile);
        }
    }

    [Fact]
    public async Task FileSystemCache_GetAsync_ReturnsNull_ForCorruptedCacheFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var cache = new FileSystemCache(directory);

        try
        {
            await cache.SetAsync("rules", "payload", 60);

            // Corrupt the cache file on disk.
            var path = Directory.EnumerateFiles(directory).Single();
            await File.WriteAllTextAsync(path, "{ not valid json");

            Assert.Null(await cache.GetAsync("rules"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    /// <summary>Runs a test on a cache in a new directory, which it gets too.</summary>
    internal static async Task InDirectory(Func<string, FileSystemCache, Task> test, TimeProvider? time = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await test(directory, new FileSystemCache(directory, time ?? TimeProvider.System));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task BuiltInCaches_TakeAnyTtl_NearTheLastDate(int ttl)
    {
        var time = new Helpers.FakeTime();
        time.MoveWallClock(DateTimeOffset.MaxValue - time.GetUtcNow() - TimeSpan.FromDays(1));
        var memory = new InMemoryCache(time);
        await memory.SetAsync("rules", "payload", ttl);
        Assert.Equal("payload", await memory.GetAsync("rules"));

        await InDirectory(async (_, files) =>
        {
            await files.SetAsync("rules", "payload", ttl);
            Assert.Equal("payload", await files.GetAsync("rules"));
        }, time);
    }

    [Fact]
    public async Task BuiltInCaches_KeepAnItemForItsTtl()
    {
        var time = new Helpers.FakeTime();
        await InDirectory(async (_, files) =>
        {
            foreach (var cache in new IZenmanageCache[] { files, new InMemoryCache(time) })
            {
                await cache.SetAsync("rules", "payload", 60);
                time.Advance(59);
                Assert.Equal("payload", await cache.GetAsync("rules"));
                time.Advance(1);
                Assert.Null(await cache.GetAsync("rules"));
            }
        }, time);
    }

    [Fact]
    public async Task FileSystemCache_DoesNotDeleteAnExpiredFile_WhenItReadsIt()
    {
        var time = new Helpers.FakeTime();
        await InDirectory(async (directory, cache) =>
        {
            await cache.SetAsync("rules", "payload", 60);
            time.Advance(61);

            Assert.Null(await cache.GetAsync("rules"));
            Assert.Single(Directory.EnumerateFiles(directory));
        }, time);
    }

    [Fact]
    public Task FileSystemCache_ClearAsync_RemovesUnfinishedFilesToo() => InDirectory(async (directory, cache) =>
    {
        await cache.SetAsync("rules", "payload", 60);
        await File.WriteAllTextAsync(Path.Combine(directory, "72756C6573.0123.json.tmp"), "half");
        await File.WriteAllTextAsync(Path.Combine(directory, "mine.txt"), "not the SDK's");

        await cache.ClearAsync();

        Assert.Equal(["mine.txt"], Directory.EnumerateFiles(directory).Select(Path.GetFileName));
    });

    [Fact]
    public Task FileSystemCache_SetAsync_LeavesTheOldValueAndNothingElse_WhenItFails() => InDirectory(async (directory, cache) =>
    {
        await cache.SetAsync("rules", "old", 60);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cache.SetAsync("rules", "new", 60, new CancellationToken(canceled: true)));

        Assert.Equal("old", await cache.GetAsync("rules"));
        Assert.Single(Directory.EnumerateFiles(directory));
    });

    [Fact]
    public Task FileSystemCache_SetAsync_ThrowsCacheException_WhenTheFileCannotBeWritten() => InDirectory(async (directory, cache) =>
    {
        // A directory where the file should be.
        Directory.CreateDirectory(Path.Combine(directory, "72756C6573.json", "x"));

        await Assert.ThrowsAsync<CacheException>(() => cache.SetAsync("rules", "new", 60));
        Assert.Empty(Directory.EnumerateFiles(directory));
    });

    [Fact]
    public Task FileSystemCache_KeepsThePermissionsOfTheFile() => InDirectory(async (directory, cache) =>
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await cache.SetAsync("rules", "old", 60);
        var path = Directory.EnumerateFiles(directory).Single();
        // One that the usual umask would narrow, and one that is narrower than usual.
        foreach (var mode in new[] { (UnixFileMode)0b110_110_110, (UnixFileMode)0b110_000_000 })
        {
            File.SetUnixFileMode(path, mode);
            await cache.SetAsync("rules", "new", 60);
            Assert.Equal(mode, File.GetUnixFileMode(path));
        }
    });

    [Fact]
    public Task FileSystemCache_WritesInPlace_WhenTheDirectoryIsReadOnly() => InDirectory(async (directory, cache) =>
    {
        // Root may write anywhere.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        await cache.SetAsync("rules", "a longer old value", 60);
        var mode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await cache.SetAsync("rules", "new", 60);
            Assert.Equal("new", await cache.GetAsync("rules"));
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
        }
    });

    [Fact]
    public async Task FileSystemCache_CanBeCreatedByManyAtOnce()
    {
        for (var i = 0; i < 20; i++)
        {
            await InDirectory(async (directory, _) =>
            {
                var nested = Path.Combine(directory, "a", "b", "c");
                using var start = new Barrier(4);
                await Task.WhenAll(Enumerable.Range(0, 4).Select(number => Task.Factory.StartNew(
                    () =>
                    {
                        start.SignalAndWait();
                        new FileSystemCache(nested).SetAsync("rules", $"{number}", 60).GetAwaiter().GetResult();
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)));
                Assert.NotNull(await new FileSystemCache(nested).GetAsync("rules"));
            });
        }
    }
}
