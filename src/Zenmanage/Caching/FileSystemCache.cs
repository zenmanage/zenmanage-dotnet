using System.Text.Json;
using Zenmanage.Exceptions;
using Zenmanage.Internal;

namespace Zenmanage.Caching;

/// <summary>
/// File-backed cache for long-running server processes. Several processes can share a directory.
/// </summary>
public sealed class FileSystemCache : IZenmanageCache
{
    private const string Extension = ".json";
    private const string UnfinishedExtension = Extension + ".tmp";
    private const int WindowsSharingViolation = 32;
    private const int WindowsLockViolation = 33;
    private const int InPlaceAttempts = 20;
    private static readonly TimeSpan InPlaceRetryDelay = TimeSpan.FromMilliseconds(10);

    // On Windows, a file that is open for reading without these can't be replaced or written.
    private const FileShare ShareWithWriters = FileShare.ReadWrite | FileShare.Delete;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { TypeInfoResolver = SdkJsonContext.Default };
    private readonly string directory;
    private readonly TimeProvider time;

    public FileSystemCache(string directory)
        : this(directory, TimeProvider.System)
    {
    }

    /// <summary>With another clock, for tests.</summary>
    internal FileSystemCache(string directory, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        this.directory = directory;
        this.time = time;
        EnsureDirectoryExists();
    }

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = GetPath(key);
        if (!File.Exists(path))
        {
            return null;
        }

        CacheItem? item;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, ShareWithWriters);
            item = await JsonSerializer.DeserializeAsync(stream, JsonOptions.TypeInfo<CacheItem>(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // A corrupted or unreadable cache entry is treated as a cache miss, not a hard
            // failure — the caller falls back to fetching fresh rules from the API.
            return null;
        }

        // An expired file stays until the next SetAsync() replaces it. Another process may have just done
        // that, and deleting it here would cost the new value.
        return item is null || item.IsExpired(time.GetUtcNow()) ? null : item.Value;
    }

    /// <summary>
    /// Saves a value. It is written to a file next to the old one, which then takes its place, so a process that reads
    /// at the same moment gets the old value or the new one, never half of it.
    /// </summary>
    public async Task SetAsync(string key, string value, int ttlSeconds, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsureDirectoryExists();
            var path = GetPath(key);
            var content = JsonSerializer.SerializeToUtf8Bytes(CacheItem.For(value, ttlSeconds, time.GetUtcNow()), JsonOptions.TypeInfo<CacheItem>());
            if (!await TryReplaceAsync(path, content, cancellationToken).ConfigureAwait(false))
            {
                await WriteInPlaceAsync(path, content, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException($"Failed to write cache file for key: {key}", exception);
        }
    }

    private void EnsureDirectoryExists()
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CacheException($"Failed to create cache directory: {directory}", exception);
        }
    }

    public async Task<bool> HasAsync(string key, CancellationToken cancellationToken = default)
        => await GetAsync(key, cancellationToken).ConfigureAwait(false) is not null;

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetPath(key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Directory.Exists(directory))
        {
            // A process that was killed while it saved can have left an unfinished file.
            foreach (var file in Directory.EnumerateFiles(directory, "*" + Extension)
                .Concat(Directory.EnumerateFiles(directory, "*" + UnfinishedExtension)))
            {
                File.Delete(file);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Puts a new file in the place of the old one. False when that is denied: Windows may not replace a file that
    /// another process has open, and a directory can be read-only while the file is not.
    /// </summary>
    private static async Task<bool> TryReplaceAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        var newPath = $"{path[..^Extension.Length]}.{Guid.NewGuid():N}{UnfinishedExtension}";
        try
        {
            await using (var stream = CreateLike(path, newPath))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            }

            File.Move(newPath, path, overwrite: true);
            return true;
        }
        catch (Exception exception)
        {
            DeleteUnfinished(newPath);
            if (IsDenied(exception))
            {
                return false;
            }

            throw;
        }
    }

    /// <summary>
    /// Writes over the old file, with nobody else in it. Without that, a reader could get the start of one value and the
    /// end of the other, which can look like a good file. One that reads at that moment finds nothing instead. Reads are
    /// short, so if one is in the way, this tries again.
    /// </summary>
    private static async Task WriteInPlaceAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (IOException) when (attempt < InPlaceAttempts)
            {
                await Task.Delay(InPlaceRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Creates a file that the same users can read and write as the old one, if there is one.</summary>
    private static FileStream CreateLike(string oldPath, string newPath)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsWindows() || !File.Exists(oldPath))
        {
            return new FileStream(newPath, options);
        }

        options.UnixCreateMode = File.GetUnixFileMode(oldPath);
        var stream = new FileStream(newPath, options);
        try
        {
            // Again, because the process's umask applies to a file that is created.
            File.SetUnixFileMode(stream.SafeFileHandle, options.UnixCreateMode.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not every file system has permissions.
        }

        return stream;
    }

    private static bool IsDenied(Exception exception)
        => exception is UnauthorizedAccessException
            || (OperatingSystem.IsWindows()
                && exception is IOException
                && (exception.HResult & 0xFFFF) is WindowsSharingViolation or WindowsLockViolation);

    private static void DeleteUnfinished(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // ClearAsync() tries again.
        }
    }

    private string GetPath(string key)
    {
        var safeName = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key));
        return Path.Combine(directory, safeName + Extension);
    }
}
