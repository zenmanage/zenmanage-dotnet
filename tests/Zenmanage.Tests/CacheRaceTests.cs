using Zenmanage.Caching;

namespace Zenmanage.Tests;

/// <summary>Threads and processes that read a cache while others write it.</summary>
[Collection(BusyTests.Name)]
public sealed class CacheRaceTests
{
    [Fact]
    public async Task InMemoryCache_NeverRemovesAValueThatWasJustSet()
    {
        // Readers find the old item expired and remove it, while the writer has just replaced it.
        var clock = new SteppedClock();
        var cache = new InMemoryCache(clock);
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await cache.GetAsync("rules");
            }
        })).ToArray();

        var lost = 0;
        for (var i = 0; i < 20_000; i++)
        {
            await cache.SetAsync("rules", "old", 1);
            clock.Seconds += 2;
            await cache.SetAsync("rules", "new", 0);
            lost += await cache.GetAsync("rules") is null ? 1 : 0;
        }

        await stop.CancelAsync();
        await Task.WhenAll(readers);
        Assert.Equal(0, lost);
    }

    private sealed class SteppedClock : TimeProvider
    {
        private readonly DateTimeOffset start = DateTimeOffset.UnixEpoch;
        private long seconds;

        public long Seconds
        {
            get => Volatile.Read(ref seconds);
            set => Volatile.Write(ref seconds, value);
        }

        public override DateTimeOffset GetUtcNow() => start.AddSeconds(Seconds);
    }

    [Fact]
    public Task FileSystemCache_NeverShowsAReaderHalfAFile() => CacheTests.InDirectory(async (directory, cache) =>
    {
        var values = new[] { new string('a', 300_000), new string('b', 200_000) };
        await cache.SetAsync("rules", values[0], 60);
        using var stop = new CancellationTokenSource();
        // Each with a cache of its own, as other processes have.
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            var reader = new FileSystemCache(directory);
            var reads = 0;
            for (; !stop.IsCancellationRequested; reads++)
            {
                Assert.Contains(await reader.GetAsync("rules"), values);
            }

            return reads;
        })).ToArray();
        var writers = values.Select(value => Task.Run(async () =>
        {
            var writer = new FileSystemCache(directory);
            for (var i = 0; i < 100; i++)
            {
                await writer.SetAsync("rules", value, 60);
            }
        })).ToArray();

        await Task.WhenAll(writers);
        await stop.CancelAsync();
        Assert.All(await Task.WhenAll(readers), reads => Assert.True(reads > 0));
        Assert.Single(Directory.EnumerateFiles(directory));
    });

    [Fact]
    public Task FileSystemCache_NeverMixesTwoValues_WhenItWritesInPlace() => CacheTests.InDirectory(async (directory, cache) =>
    {
        // Root may write anywhere, so nothing would be written in place.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        // Of one length: the start of one and the end of the other make a file that can be parsed.
        var values = new[] { new string('a', 400_000), new string('b', 400_000) };
        await cache.SetAsync("rules", values[0], 60);
        var mode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(async () =>
            {
                var reads = 0;
                while (!stop.IsCancellationRequested)
                {
                    if (await new FileSystemCache(directory).GetAsync("rules") is { } value)
                    {
                        reads++;
                        Assert.True(values.Contains(value), "The reader got a mix of two values.");
                    }

                    // A gap, as between the reads of an application, or the writer would never get in.
                    await Task.Delay(1);
                }

                return reads;
            });

            for (var i = 0; i < 100; i++)
            {
                await cache.SetAsync("rules", values[i % 2], 60);
            }

            await stop.CancelAsync();
            Assert.True(await reader > 0);
            Assert.Equal(values[1], await cache.GetAsync("rules"));
        }
        finally
        {
            File.SetUnixFileMode(directory, mode);
        }
    });
}
