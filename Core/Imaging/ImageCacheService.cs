using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;

namespace LMP.Core.Imaging;

public enum ImageQuality
{
    Low = 120,
    Medium = 200,
    High = 400,
    Ultra = 800
}

/// <summary>
/// Ultra-optimized image caching service.
/// Direct-to-disk with atomic writes and an O(1) LRU.
///
/// <para><b>Memory Architecture:</b></para>
/// <list type="bullet">
///   <item>Memory cache: Dictionary{ulong} (under lock) + LinkedList for O(1) LRU.
///     Key is ulong FNV-1a hash: zero-alloc lookup, 8 bytes vs 40+ bytes string.</item>
///   <item>ConcurrentDictionary removed: all access to it was under _lruLock
///     (double synchronization = pure overhead).</item>
///   <item>Disk cache: direct write via FileStream without MemoryStream.</item>
///   <item>Deduplication: exact-owner single flight for downloads and decodes.</item>
/// </list>
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly NetworkManager _networkManager;
    private readonly LibraryService _library;
    private readonly SemaphoreSlim _downloadSemaphore = new(6);

    // App-level CTS: manages background download lifecycle.
    // Control-level tokens cancel only the caller's wait, never shared downloads or decodes.
    private readonly CancellationTokenSource _appCts = new();

    /// <summary>
    /// Memory cache. Key is FNV-1a hash (ulong), not string.
    /// Zero-alloc lookup on hot path: hash is computed arithmetically,
    /// Dictionary{ulong} uses GetHashCode() = (int)key, without boxing.
    /// All operations are under _lruLock.
    /// </summary>
    private readonly Dictionary<ulong, RefCountedBitmap> _memoryCache = [];
    private readonly LinkedList<ulong> _lruOrder = new();
    private readonly Dictionary<ulong, LinkedListNode<ulong>> _lruIndex = [];
    private readonly Lock _lruLock = new();

    /// <summary>
    /// One shared decode for each URL and normalized width; callers own only their wait.
    /// </summary>
    private readonly ImageLoadFlights<ulong, Bitmap?> _pendingLoads = new();

    /// <summary>
    /// Deduplication of parallel network downloads to disk by file hash (independent of decodeWidth).
    /// </summary>
    private readonly ImageLoadFlights<ulong, bool> _pendingDiskDownloads = new();

    private long _currentDiskCacheBytes;
    private int _currentDiskFileCount;
    private long _currentMemoryCacheBytes;
    private volatile bool _isDisposed;
    private readonly Lock _diskStatsLock = new();
    private bool _diskStatsInitialized;
    private int _loadCounter;

    /// <summary>
    /// Raised when an image for the specified URL has been downloaded or added to the memory cache.
    /// </summary>
    public event Action<string>? OnImageCached;
    private const int CleanupInterval = 50;

    /// <summary>
    /// Minimum cache size covers two track screens (~20 visible × 2) + buffer.
    /// At Low quality (120px): 80 × 57KB ≈ 4.5MB — a reasonable default.
    /// Configured via Settings.Storage.MaxBitmapCacheItems.
    /// </summary>
    private int MaxMemoryItems => _library.Settings.Storage.MaxBitmapCacheItems > 0
        ? _library.Settings.Storage.MaxBitmapCacheItems
        : 80;

    // Actual byte limit:
    // Low (120px):  120×120×4 = 57.6KB × 25 items ≈ 1.4MB — correct
    // High (400px): 400×400×4 = 640KB × 25 items ≈ 16MB — must account for
    private long MaxMemoryBytes => MaxMemoryItems * 400L * 400 * 4; // margin for High quality

    public ImageCacheService(NetworkManager networkManager, LibraryService library)
    {
        _networkManager = networkManager;
        _library = library;

        if (!Directory.Exists(G.Folder.ImageCache))
            Directory.CreateDirectory(G.Folder.ImageCache);

        _ = Task.Run(InitializeDiskCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NormalizeDecodeWidth(int decodeWidth) => decodeWidth switch
    {
        <= 0 => 0,
        <= 120 => 120,
        <= 200 => 200,
        <= 400 => 400,
        _ => 800
    };

    /// <summary>
    /// Synchronously provides a bitmap from RAM without delays or Task allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetFromMemory(string url, int decodeWidth, out Bitmap? bitmap)
    {
        bitmap = null;
        if (_isDisposed || string.IsNullOrEmpty(url)) return false;

        int normalizedWidth = NormalizeDecodeWidth(decodeWidth);

        var memKey = ComputeMemoryKeyHash(url, normalizedWidth);

        lock (_lruLock)
        {
            if (_memoryCache.TryGetValue(memKey, out var cached) && cached.Bitmap is { } liveBitmap)
            {
                TouchLruUnsafe(memKey);
                bitmap = liveBitmap;
                return true;
            }
        }

        return false;
    }

    public Task<Bitmap?> GetImageAsync(string url, ImageQuality quality = ImageQuality.Low, CancellationToken ct = default)
        => GetImageAsync(url, (int)quality, ct);

    /// <summary>
    /// Normalizes <paramref name="decodeWidth"/> once at entry.
    /// The normalized value is used as both the cache key and the actual decode width —
    /// guarantees that all callers with different raw values in the same bucket get
    /// an identical bitmap of the required quality.
    /// </summary>
    public async Task<Bitmap?> GetImageAsync(string url, int decodeWidth, CancellationToken ct = default)
    {
        if (_isDisposed || ct.IsCancellationRequested || string.IsNullOrEmpty(url)) return null;

        // Normalization in ONE place: cache key and actual decode use the same value.
        // Without this: width=44 → key=120, decode=44 → cache contains 44px bitmap under key 120.
        // Next request width=100 → key=120 → hit → gets 44px instead of 100px.
        int normalizedWidth = NormalizeDecodeWidth(decodeWidth);

        var memKey = ComputeMemoryKeyHash(url, normalizedWidth);

        // 1. Hot path: Memory cache
        lock (_lruLock)
        {
            if (_memoryCache.TryGetValue(memKey, out var cached))
            {
                TouchLruUnsafe(memKey);
                return cached.Bitmap;
            }
        }

        // 2. Cold path: deduplication
        if (!TryGetAppToken(out var appToken)) return null;
        var waiter = _pendingLoads.GetOrStartAsync(memKey,
            // The winning flight starts with synchronous filesystem checks. Run only
            // that cold owner on the pool; hot RAM and joined waiters stay allocation-light.
            () => Task.Run(() => LoadSharedImageAsync(url, memKey, normalizedWidth, appToken)), ct);
        // Task.WaitAsync detaches a recycled control promptly from the shared load.
        // Suppress throwing here: cancellation is expected during rapid scrolling.
        await ((Task)waiter).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!waiter.IsCompletedSuccessfully || ct.IsCancellationRequested) return null;
        return await waiter.ConfigureAwait(false);
    }

    private async Task<Bitmap?> LoadSharedImageAsync(string url, ulong memKey, int width, CancellationToken ct)
    {
        try
        {
            // A preceding flight may have finished between the caller's cache check and
            // publication of the new owner. Re-check the cache to avoid a second decode.
            lock (_lruLock)
            {
                if (_memoryCache.TryGetValue(memKey, out var cached))
                {
                    TouchLruUnsafe(memKey);
                    return cached.Bitmap;
                }
            }

            return await LoadImageInternalAsync(url, memKey, width, ct).ConfigureAwait(false);
        }
        finally
        {
            // Maintenance is tied to work, not the number of cancelled or joined waiters.
            if (Interlocked.Increment(ref _loadCounter) % CleanupInterval == 0)
                _ = Task.Run(PerformMaintenanceAsync, CancellationToken.None);
        }
    }

    /// <summary>
    /// Prefetches images to disk without decoding into RAM.
    /// Useful for pre-caching cover art (e.g., top-10 search results).
    /// </summary>
    public Task PrefetchAsync(IEnumerable<string> urls, CancellationToken ct = default)
    {
        if (_isDisposed || ct.IsCancellationRequested) return Task.CompletedTask;

        // Snapshot the bounded caller sequence before handing off; its iterator may
        // close over UI-owned collection state. Disk existence checks run on the pool.
        var candidates = urls
            .Where(static u => !string.IsNullOrEmpty(u))
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        if (candidates.Length == 0) return Task.CompletedTask;

        return Task.Run(async () =>
        {
            if (_isDisposed || ct.IsCancellationRequested) return;
            try { await Task.WhenAll(candidates.Select(u => EnsureDiskCachedAsync(u, ct))).ConfigureAwait(false); }
            catch { /* Prefetch errors are silently ignored; this is a background optimization. */ }
        });
    }

    /// <summary>
    /// Downloads a file to disk if it is not already present. Nothing is retained in RAM.
    /// </summary>
    private async Task EnsureDiskCachedAsync(string url, CancellationToken ct)
    {
        var diskHash = ComputeDiskKeyHash(url);
        var diskPath = Path.Combine(G.Folder.ImageCache, diskHash.ToString("X16"));

        if (File.Exists(diskPath)) return;

        try
        {
            await EnsureDiskDownloadTaskAsync(url, diskHash, diskPath).WaitAsync(ct).ConfigureAwait(false);
            if (File.Exists(diskPath))
                OnImageCached?.Invoke(url);
        }
        catch { }
    }

    private Task EnsureDiskDownloadTaskAsync(string url, ulong diskHash, string diskPath)
    {
        if (File.Exists(diskPath)) return Task.CompletedTask;

        return _pendingDiskDownloads.GetOrStartAsync(diskHash, async () =>
        {
            await DownloadThrottledAsync(url, diskPath).ConfigureAwait(false);
            return true;
        });
    }

    private async Task DownloadThrottledAsync(string url, string diskPath)
    {
        bool acquired = false;
        try
        {
            if (_isDisposed) return;

            await _downloadSemaphore.WaitAsync(_appCts.Token).ConfigureAwait(false);
            acquired = true;

            if (!_isDisposed && !File.Exists(diskPath))
                await DownloadDirectToDiskAsync(url, diskPath, _appCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_isDisposed)
        {
        }
        catch (ObjectDisposedException) when (_isDisposed)
        {
        }
        finally
        {
            if (acquired)
            {
                try { _downloadSemaphore.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Internal fetch pipeline: disk-check → download → decode → memory cache.
    /// Accepts an app-level <paramref name="ct"/> (not control-level):
    /// file download is not interrupted when a list item is recycled.
    /// </summary>
    /// <param name="url">Image web address.</param>
    /// <param name="memKey">Hash key for RAM cache.</param>
    /// <param name="decodeWidth">Target decode width.</param>
    /// <param name="ct">App-level cancellation token.</param>
    /// <returns>Decoded <see cref="Bitmap"/> or <see langword="null"/> on cancellation.</returns>
    private async Task<Bitmap?> LoadImageInternalAsync(string url, ulong memKey, int decodeWidth, CancellationToken ct)
    {
        var diskHash = ComputeDiskKeyHash(url);
        var diskPath = Path.Combine(G.Folder.ImageCache, diskHash.ToString("X16"));

        if (!File.Exists(diskPath))
        {
            try
            {
                await EnsureDiskDownloadTaskAsync(url, diskHash, diskPath).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return null; }
            catch { return null; }
        }

        if (!File.Exists(diskPath)) return null;

        Bitmap? bitmap = null;
        try
        {
            bitmap = await Task.Run(() =>
            {
                if (ct.IsCancellationRequested) return null;

                try
                {
                    using var stream = new FileStream(
                        diskPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read | FileShare.Delete,
                        bufferSize: 4096,
                        useAsync: false);

                    return decodeWidth > 0
                        ? Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.LowQuality)
                        : new Bitmap(stream);
                }
                catch (Exception ex)
                {
                    Log.Debug($"[ImageCache] Decode failed: {ex.Message}");
                    try
                    {
                        if (File.Exists(diskPath))
                        {
                            string deleteTmpPath = $"{diskPath}.{Guid.NewGuid():N}.del.tmp";
                            long fileLen;
                            lock (_diskStatsLock)
                            {
                                File.Move(diskPath, deleteTmpPath, overwrite: false);
                                fileLen = new FileInfo(deleteTmpPath).Length;
                                if (_diskStatsInitialized)
                                {
                                    if (fileLen > 0)
                                        Interlocked.Add(ref _currentDiskCacheBytes, -fileLen);
                                    Interlocked.Decrement(ref _currentDiskFileCount);
                                }
                            }
                            File.Delete(deleteTmpPath);
                        }
                    }
                    catch { }
                    return null;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (bitmap != null)
        {
            if (!ct.IsCancellationRequested)
            {
                AddToMemoryCache(memKey, bitmap);
                OnImageCached?.Invoke(url);
            }
            else
            {
                bitmap.Dispose();
                return null;
            }
        }

        return bitmap;
    }

    /// <summary>
    /// Downloads a file to disk via isolated ImageClient from <see cref="NetworkManager"/> with a single retry on transient failure.
    /// </summary>
    private async Task DownloadDirectToDiskAsync(string url, string finalPath, CancellationToken ct)
    {
        var tmpPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var response = await _networkManager.ImageClient
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode) return;

                await using (var fs = new FileStream(
                    tmpPath, FileMode.Create, FileAccess.Write,
                    FileShare.None, 81920, useAsync: true))
                await using (var net = await response.Content
                    .ReadAsStreamAsync(ct)
                    .ConfigureAwait(false))
                {
                    await net.CopyToAsync(fs, ct).ConfigureAwait(false);
                }

                try
                {
                    bool moved = false;
                    lock (_diskStatsLock)
                    {
                        if (!File.Exists(finalPath))
                        {
                            File.Move(tmpPath, finalPath, overwrite: false);
                            if (_diskStatsInitialized)
                            {
                                Interlocked.Add(ref _currentDiskCacheBytes, new FileInfo(finalPath).Length);
                                Interlocked.Increment(ref _currentDiskFileCount);
                            }
                            moved = true;
                        }
                    }

                    if (!moved)
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && File.Exists(finalPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }

                return;
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                if (attempt == 0 && !ct.IsCancellationRequested)
                {
                    if (await ct.DelayNoThrowAsync(300, continueOnCapturedContext: false).ConfigureAwait(false))
                        continue;
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Adds a bitmap to the memory cache with LRU eviction.
    /// Releasing evicted native buffers and GC pressure calls are moved OUTSIDE <c>_lruLock</c>:
    /// p/invoke into CLR runtime and Skia must not block concurrent cache readers.
    /// </summary>
    private void AddToMemoryCache(ulong key, Bitmap bitmap)
    {
        var entry = new RefCountedBitmap(bitmap);
        long estimatedBytes = entry.EstimatedBytes;
        bool added = false;
        long evictedBytes = 0;
        RefCountedBitmap? firstEvicted = null;
        List<RefCountedBitmap>? extraEvicted = null;

        lock (_lruLock)
        {
            while ((_memoryCache.Count >= MaxMemoryItems ||
                    _currentMemoryCacheBytes + estimatedBytes > MaxMemoryBytes)
                && _lruOrder.Last != null)
            {
                evictedBytes += EvictLastUnsafe(out var removed);
                if (removed != null)
                {
                    if (firstEvicted == null)
                        firstEvicted = removed;
                    else
                        (extraEvicted ??= new List<RefCountedBitmap>(4)).Add(removed);
                }
            }

            if (!_memoryCache.ContainsKey(key))
            {
                _memoryCache[key] = entry;
                var node = _lruOrder.AddFirst(key);
                _lruIndex[key] = node;
                Interlocked.Add(ref _currentMemoryCacheBytes, estimatedBytes);
                added = true;
            }
        }

        firstEvicted?.Dispose();
        if (extraEvicted != null)
        {
            for (int i = 0; i < extraEvicted.Count; i++)
                extraEvicted[i].Dispose();
        }

        if (!added)
            entry.Dispose();

        if (evictedBytes > 0)
            GC.RemoveMemoryPressure(evictedBytes);

        if (added)
            GC.AddMemoryPressure(estimatedBytes);
    }

    /// <summary>
    /// Called with <c>_lruLock</c> held.
    /// Returns the size of the evicted entry and unlinks it for subsequent cleanup.
    /// </summary>
    private long EvictLastUnsafe(out RefCountedBitmap? removed)
    {
        var lastNode = _lruOrder.Last!;
        var key = lastNode.Value;
        _lruOrder.RemoveLast();
        _lruIndex.Remove(key);

        if (_memoryCache.Remove(key, out removed) && removed != null)
        {
            var bytes = removed.EstimatedBytes;
            Interlocked.Add(ref _currentMemoryCacheBytes, -bytes);
            return bytes;
        }

        removed = null;
        return 0;
    }

    /// <summary>
    /// Called with _lruLock already held.
    /// Moves key to the head of LRU. O(1).
    /// </summary>
    private void TouchLruUnsafe(ulong key)
    {
        if (_lruIndex.TryGetValue(key, out var node))
        {
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
        }
    }

    /// <summary>
    /// Forcefully brings RAM image cache within specified <see cref="MaxMemoryItems"/> and <see cref="MaxMemoryBytes"/> limits.
    /// </summary>
    /// <param name="aggressive">If <c>true</c>, additionally halves RAM cache under high memory pressure.</param>
    private void EnforceMemoryLimits(bool aggressive = false)
    {
        long evictedBytes = 0;
        List<RefCountedBitmap>? evicted = null;

        lock (_lruLock)
        {
            int targetItems = MaxMemoryItems;
            long targetBytes = MaxMemoryBytes;

            if (aggressive)
                targetItems = Math.Min(targetItems, _memoryCache.Count / 2);

            while ((_memoryCache.Count > targetItems || _currentMemoryCacheBytes > targetBytes)
                   && _lruOrder.Last != null)
            {
                evictedBytes += EvictLastUnsafe(out var removed);
                if (removed != null)
                    (evicted ??= new List<RefCountedBitmap>(8)).Add(removed);
            }
        }

        if (evicted != null)
        {
            for (int i = 0; i < evicted.Count; i++)
                evicted[i].Dispose();
        }

        if (evictedBytes > 0)
            GC.RemoveMemoryPressure(evictedBytes);
    }

    private async Task PerformMaintenanceAsync()
    {
        if (_isDisposed) return;

        var memInfo = GC.GetGCMemoryInfo();
        bool highLoad = memInfo.MemoryLoadBytes > memInfo.HighMemoryLoadThresholdBytes * 0.85;
        EnforceMemoryLimits(aggressive: highLoad);

        long limitBytes = (long)_library.Settings.Storage.ImageCacheLimitMb * 1024 * 1024;
        if (Volatile.Read(ref _currentDiskCacheBytes) > limitBytes)
            await CleanupDiskCacheAsync(limitBytes).ConfigureAwait(false);
    }

    /// <summary>
    /// Cleans up disk cache by file modification time down to 70% of configured quota.
    /// </summary>
    private async Task CleanupDiskCacheAsync(long limitBytes)
    {
        await Task.Run(() =>
        {
            try
            {
                lock (_diskStatsLock)
                {
                    if (!_diskStatsInitialized) return;
                }

                var files = new DirectoryInfo(G.Folder.ImageCache)
                    .GetFiles()
                    .Where(static f => !f.Extension.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(static f => f.LastWriteTimeUtc)
                    .ToList();

                long targetSize = (long)(limitBytes * 0.7);
                long deletedBytes = 0;
                int deletedCount = 0;

                foreach (var file in files)
                {
                    if (Volatile.Read(ref _currentDiskCacheBytes) - deletedBytes <= targetSize) break;

                    try
                    {
                        var size = file.Length;
                        file.Delete();
                        deletedBytes += size;
                        deletedCount++;
                    }
                    catch { }
                }

                if (deletedBytes > 0)
                    Interlocked.Add(ref _currentDiskCacheBytes, -deletedBytes);
                if (deletedCount > 0)
                    Interlocked.Add(ref _currentDiskFileCount, -deletedCount);
            }
            catch { }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Completely clears memory cache and deterministically disposes all native Skia buffers.
    /// </summary>
    public void ClearMemoryCache()
    {
        long totalBytes;

        lock (_lruLock)
        {
            totalBytes = _currentMemoryCacheBytes;
            foreach (var entry in _memoryCache.Values)
                entry.Dispose();

            _memoryCache.Clear();
            _lruOrder.Clear();
            _lruIndex.Clear();
            Volatile.Write(ref _currentMemoryCacheBytes, 0);
        }

        if (totalBytes > 0)
            GC.RemoveMemoryPressure(totalBytes);
    }

    public async Task ClearDiskCacheAsync()
    {
        ClearMemoryCache();
        await Task.Run(() =>
        {
            lock (_diskStatsLock)
            {
                foreach (var f in Directory.GetFiles(G.Folder.ImageCache))
                    try { File.Delete(f); } catch { }

                Volatile.Write(ref _currentDiskCacheBytes, 0);
                Volatile.Write(ref _currentDiskFileCount, 0);
                _diskStatsInitialized = true;
            }
        });
    }

    private void InitializeDiskCache()
    {
        try
        {
            lock (_diskStatsLock)
            {
                if (_isDisposed || _diskStatsInitialized) return;

                var files = new DirectoryInfo(G.Folder.ImageCache)
                    .GetFiles()
                    .Where(static f => !f.Extension.EndsWith(".tmp"))
                    .ToArray();

                long total = 0;
                for (int i = 0; i < files.Length; i++)
                    total += files[i].Length;

                Volatile.Write(ref _currentDiskCacheBytes, total);
                Volatile.Write(ref _currentDiskFileCount, files.Length);
                _diskStatsInitialized = true;
            }
        }
        catch { }
    }

    /// <summary>
    /// Returns the full path to the disk cache file for the specified URL (using a unified FNV-1a 64-bit key).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string GetDiskCachePath(ReadOnlySpan<char> url)
    {
        var diskHash = ComputeDiskKeyHash(url);
        return Path.Combine(G.Folder.ImageCache, diskHash.ToString("X16"));
    }

    /// <summary>
    /// Ensures the cover image file is downloaded to disk without decoding the raster into RAM.
    /// </summary>
    public Task EnsureDiskFileAsync(string url, CancellationToken ct = default)
        => EnsureDiskCachedAsync(url, ct);

    /// <summary>
    /// Synchronously returns the disk cache path if the cover image file is already cached on disk; otherwise <see langword="null"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string? TryGetCachedDiskPath(string? url)
    {
        if (_isDisposed || string.IsNullOrEmpty(url))
            return null;

        string diskPath = GetDiskCachePath(url);
        return File.Exists(diskPath) ? diskPath : null;
    }

    public ValueTask<string?> EnsureCoverDiskPathAsync(string? url, CancellationToken ct = default)
    {
        if (_isDisposed || string.IsNullOrEmpty(url))
            return ValueTask.FromResult<string?>(null);

        string diskPath = GetDiskCachePath(url);
        if (File.Exists(diskPath))
            return ValueTask.FromResult<string?>(diskPath);

        return ResolveCoverDiskPathSlowAsync(url, diskPath, ct);
    }

    private async ValueTask<string?> ResolveCoverDiskPathSlowAsync(string url, string diskPath, CancellationToken ct)
    {
        await EnsureDiskCachedAsync(url, ct).ConfigureAwait(false);
        return !ct.IsCancellationRequested && File.Exists(diskPath) ? diskPath : null;
    }

    #region Cache Key Hashing (FNV-1a 64-bit → ulong)

    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>
    /// FNV-1a 64-bit hash of the URL. Used as a disk cache key.
    /// Zero-alloc: returns ulong, string is created only for the file name on disk (cold path).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeDiskKeyHash(ReadOnlySpan<char> url)
    {
        ulong hash = FnvOffsetBasis;
        foreach (char c in url)
        {
            hash ^= (byte)c;
            hash *= FnvPrime;
            hash ^= (byte)(c >> 8);
            hash *= FnvPrime;
        }
        return hash;
    }

    /// <summary>
    /// FNV-1a 64-bit hash of the URL + width. Width normalization is performed by the calling code
    /// once: <see cref="GetImageAsync(string, int, CancellationToken)"/> normalizes before calling this method.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ComputeMemoryKeyHash(ReadOnlySpan<char> url, int normalizedWidth)
    {
        ulong hash = ComputeDiskKeyHash(url);

        hash ^= (byte)'_';
        hash *= FnvPrime;
        hash ^= (byte)(normalizedWidth & 0xFF);
        hash *= FnvPrime;
        hash ^= (byte)((normalizedWidth >> 8) & 0xFF);
        hash *= FnvPrime;

        return hash;
    }

    #endregion

    public (int MemoryItems, long MemoryMb, int DiskFiles, long DiskMb) GetStats()
    {
        int memItems;
        lock (_lruLock) memItems = _memoryCache.Count;
        return (memItems, _currentMemoryCacheBytes / 1024 / 1024, Volatile.Read(ref _currentDiskFileCount), _currentDiskCacheBytes / 1024 / 1024);
    }

    /// <summary>
    /// Immediately applies the RAM element limit and triggers a background disk quota check.
    /// </summary>
    public void EnforceLimits()
    {
        EnforceMemoryLimits(aggressive: false);
        _ = PerformMaintenanceAsync();
    }

    private bool TryGetAppToken(out CancellationToken token)
    {
        if (_isDisposed)
        {
            token = default;
            return false;
        }

        try
        {
            token = _appCts.Token;
            return !token.IsCancellationRequested;
        }
        catch (ObjectDisposedException)
        {
            token = default;
            return false;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try { _appCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _appCts.Dispose(); } catch (ObjectDisposedException) { }
        ClearMemoryCache();
        try { _downloadSemaphore.Dispose(); } catch (ObjectDisposedException) { }
    }
}