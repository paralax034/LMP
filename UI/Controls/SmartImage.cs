using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.Controls;

/// <summary>
/// Unified attached property for image loading with debounce, quality control,
/// and a unified LRU cache. Fully replaces DebouncedImage and QualityImage.
///
/// <para><b>Problem solved:</b>
/// DebouncedImage → AsyncImageLoader → RamCachedWebImageLoader (unbounded, full-resolution).
/// 574 thumbnails × 280KB = up to 160MB without eviction.
/// SmartImage → ImageCacheService → FNV-1a LRU, MaxMemoryItems=80, DecodeToWidth(120).
/// 80 × 57KB ≈ 4.5MB ceiling.</para>
///
/// <para><b>Debounce:</b>
/// When <see cref="DebounceProperty"/> &gt; 0 — two-phase delay.
/// Phase 1: yield to Background priority (UI completes layout for the current frame).
/// Phase 2: Task.Delay filters out intermediate recyclings.
/// Recycling before delay expires → CTS cancelled → load aborted.</para>
///
/// <para><b>Bitmap lifecycle:</b>
/// HTTP → shared from LRU cache (IsOwned=false, do not dispose — Image.Source holds reference,
/// GC will collect after eviction + Source change).
/// avares:// / local → created for control (IsOwned=true, disposed on Source change).</para>
/// </summary>
public static class SmartImage
{
    #region Constants

    /// <summary>
    /// Default debounce delay for virtualized lists (ms).
    /// 80ms ≈ 5 frames at 60fps — sufficient to filter out
    /// intermediate recyclings during fast scrolling.
    /// </summary>
    public const int DefaultDebounceMs = 80;

    #endregion

    #region Attached Properties

    public static readonly AttachedProperty<string?> SourceProperty =
        AvaloniaProperty.RegisterAttached<Image, string?>("Source", typeof(SmartImage));

    /// <summary>
    /// Decoding quality. Avalonia automatically parses enum from XAML:
    /// <c>ctrl:SmartImage.Quality="Low"</c> → ImageQuality.Low (120px).
    /// </summary>
    public static readonly AttachedProperty<ImageQuality> QualityProperty =
        AvaloniaProperty.RegisterAttached<Image, ImageQuality>("Quality", typeof(SmartImage),
            defaultValue: ImageQuality.Low);

    /// <summary>
    /// Debounce delay in ms. 0 = no debounce (static images outside lists).
    /// Use <see cref="DefaultDebounceMs"/> for ItemsRepeater with recycling.
    /// </summary>
    public static readonly AttachedProperty<int> DebounceProperty =
        AvaloniaProperty.RegisterAttached<Image, int>("Debounce", typeof(SmartImage),
            defaultValue: 0);

    /// <summary>
    /// Internal marker: true if bitmap was created for this control (avares/local).
    /// false = bitmap is from shared LRU cache, do not modify or dispose.
    /// </summary>
    private static readonly AttachedProperty<bool> IsOwnedProperty =
        AvaloniaProperty.RegisterAttached<Image, bool>("IsOwned", typeof(SmartImage));

    #endregion

    #region Pending Operations

    /// <summary>
    /// ConditionalWeakTable does not hold Image from GC —
    /// a recycled control is automatically collected along with its CTS.
    /// </summary>
    private static readonly ConditionalWeakTable<Image, CancellationTokenSource> _pending = [];

    /// <summary>
    /// Cache service statically: GetService&lt;T&gt;() is a dictionary lookup on every invocation.
    /// When scrolling 574 tracks, this results in hundreds of calls without cache. Lazily initialized
    /// after the DI container is ready (first access no earlier than the first load).
    /// </summary>
    private static ImageCacheService? _imageCache;
    private static int _cacheSubscribed;
    private const int MaxAwaitingUrls = 512;
    private const int MaxAwaitingImages = 1024;
    private const long AwaitingLifetimeMs = 120000;
    private static readonly Lock _awaitingLock = new();
    private sealed record AwaitingImage(WeakReference<Image> Target, long ExpiresAt);
    private static readonly Dictionary<string, List<AwaitingImage>> _awaitingImages = new(StringComparer.Ordinal);
    private static int _awaitingCount;
    private static DispatcherTimer? _awaitingCleanup;
    private static readonly ConditionalWeakTable<Image, object> _lifecycle = [];
    private static readonly object LifecycleMarker = new();
    private static readonly AttachedProperty<string?> AwaitingUrlProperty =
        AvaloniaProperty.RegisterAttached<Image, string?>("AwaitingUrl", typeof(SmartImage));

    #endregion

    private static ImageCacheService? EnsureImageCache()
    {
        var cache = _imageCache ??= AppEntry.Services.GetService<ImageCacheService>();
        if (cache != null && Interlocked.Exchange(ref _cacheSubscribed, 1) == 0)
        {
            cache.OnImageCached += OnImageCachedByService;
        }
        return cache;
    }

    // All registry mutations and visual-property reads occur on the UI thread;
    // a background cache notification only checks the lock-protected URL index.
    private static void RegisterAwaitingImage(string url, Image image)
    {
        if (!image.IsAttachedToVisualTree()) return;
        UnregisterAwaitingImage(image);
        long now = Environment.TickCount64;
        lock (_awaitingLock)
        {
            if (_awaitingCount >= MaxAwaitingImages || _awaitingImages.Count >= MaxAwaitingUrls)
                PruneAwaitersUnsafe(now);

            while (_awaitingCount >= MaxAwaitingImages ||
                   (_awaitingImages.Count >= MaxAwaitingUrls && !_awaitingImages.ContainsKey(url)))
                EvictEarliestUrlUnsafe();

            if (!_awaitingImages.TryGetValue(url, out var list))
                _awaitingImages[url] = list = new List<AwaitingImage>(1);

            list.Add(new(new WeakReference<Image>(image), now + AwaitingLifetimeMs));
            _awaitingCount++;
            image.SetValue(AwaitingUrlProperty, url);
        }

        _awaitingCleanup ??= new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background,
            static (_, _) => PruneAwaiters(Environment.TickCount64));
        if (!_awaitingCleanup.IsEnabled) _awaitingCleanup.Start();
    }

    private static void UnregisterAwaitingImage(Image image)
    {
        if (image.GetValue(AwaitingUrlProperty) is not { } url) return;
        image.ClearValue(AwaitingUrlProperty);
        lock (_awaitingLock)
        {
            if (_awaitingImages.TryGetValue(url, out var list))
            {
                for (int i = list.Count - 1; i >= 0; i--)
                    if (!list[i].Target.TryGetTarget(out var target) || ReferenceEquals(target, image))
                    {
                        list.RemoveAt(i);
                        _awaitingCount--;
                    }
                if (list.Count == 0) _awaitingImages.Remove(url);
            }
            StopAwaitingCleanupIfEmptyUnsafe();
        }
    }

    private static void PruneAwaiters(long now)
    {
        lock (_awaitingLock)
        {
            PruneAwaitersUnsafe(now);
            StopAwaitingCleanupIfEmptyUnsafe();
        }
    }

    private static void PruneAwaitersUnsafe(long now)
    {
        List<string>? empty = null;
        foreach (var (url, list) in _awaitingImages)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var entry = list[i];
                if (entry.Target.TryGetTarget(out var target) &&
                    entry.ExpiresAt > now && target.IsAttachedToVisualTree() &&
                    string.Equals(GetSource(target), url, StringComparison.Ordinal) &&
                    string.Equals(target.GetValue(AwaitingUrlProperty), url, StringComparison.Ordinal))
                    continue;

                ClearAwaitingMarker(entry, url);
                list.RemoveAt(i);
                _awaitingCount--;
            }
            if (list.Count == 0) (empty ??= []).Add(url);
        }
        if (empty != null)
            foreach (var url in empty) _awaitingImages.Remove(url);
    }

    private static void EvictEarliestUrlUnsafe()
    {
        string? oldestUrl = null;
        long earliest = long.MaxValue;
        foreach (var (url, list) in _awaitingImages)
        {
            if (list.Count == 0) continue;
            if (list[0].ExpiresAt >= earliest) continue;
            oldestUrl = url;
            earliest = list[0].ExpiresAt;
        }

        if (oldestUrl != null && _awaitingImages.Remove(oldestUrl, out var entries))
        {
            foreach (var entry in entries) ClearAwaitingMarker(entry, oldestUrl);
            _awaitingCount -= entries.Count;
        }
    }

    private static void ClearAwaitingMarker(AwaitingImage entry, string url)
    {
        if (entry.Target.TryGetTarget(out var image) &&
            string.Equals(image.GetValue(AwaitingUrlProperty), url, StringComparison.Ordinal))
            image.ClearValue(AwaitingUrlProperty);
    }

    private static void StopAwaitingCleanupIfEmptyUnsafe()
    {
        if (_awaitingCount == 0) _awaitingCleanup?.Stop();
    }

    private static void OnImageCachedByService(string cachedUrl)
    {
        if (string.IsNullOrEmpty(cachedUrl)) return;
        lock (_awaitingLock)
        {
            if (!_awaitingImages.ContainsKey(cachedUrl)) return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            List<Image>? toReload = null;
            long now = Environment.TickCount64;
            lock (_awaitingLock)
            {
                if (!_awaitingImages.Remove(cachedUrl, out var entries)) return;
                _awaitingCount -= entries.Count;
                foreach (var entry in entries)
                {
                    if (!entry.Target.TryGetTarget(out var image) ||
                        !string.Equals(image.GetValue(AwaitingUrlProperty), cachedUrl, StringComparison.Ordinal))
                        continue;

                    image.ClearValue(AwaitingUrlProperty);
                    if (entry.ExpiresAt > now && image.Source == null &&
                        image.IsAttachedToVisualTree() &&
                        string.Equals(GetSource(image), cachedUrl, StringComparison.Ordinal))
                        (toReload ??= []).Add(image);
                }
                StopAwaitingCleanupIfEmptyUnsafe();
            }
            if (toReload != null)
                foreach (var image in toReload) BeginLoad(image);
        });
    }

    private static object ObserveLifecycle(Image image)
    {
        // Static handlers are held by the image, never the other way around.
        image.AttachedToVisualTree += OnImageAttached;
        image.DetachedFromVisualTree += OnImageDetached;
        return LifecycleMarker;
    }

    private static void OnImageAttached(object? sender, VisualTreeAttachmentEventArgs _)
    {
        if (sender is Image image) BeginLoad(image);
    }

    private static void OnImageDetached(object? sender, VisualTreeAttachmentEventArgs _)
    {
        if (sender is not Image image) return;
        UnregisterAwaitingImage(image);
        CancelPending(image);
        DisposeOwned(image);
        image.Source = null;
    }

    static SmartImage()
    {
        SourceProperty.Changed.AddClassHandler<Image>(static (img, _) => BeginLoad(img));
        QualityProperty.Changed.AddClassHandler<Image>(static (img, _) => BeginLoad(img));
    }

    #region Getters / Setters

    public static string? GetSource(Image image) => image.GetValue(SourceProperty);
    public static void SetSource(Image image, string? value) => image.SetValue(SourceProperty, value);

    public static ImageQuality GetQuality(Image image) => image.GetValue(QualityProperty);
    public static void SetQuality(Image image, ImageQuality value) => image.SetValue(QualityProperty, value);

    public static int GetDebounce(Image image) => image.GetValue(DebounceProperty);
    public static void SetDebounce(Image image, int value) => image.SetValue(DebounceProperty, value);

    #endregion

    #region Core Load Logic

    /// <summary>
    /// Initiates image loading for the control. Called when
    /// <see cref="SourceProperty"/> or <see cref="QualityProperty"/> changes.
    /// </summary>
    private static async void BeginLoad(Image image)
    {
        _lifecycle.GetValue(image, ObserveLifecycle);
        UnregisterAwaitingImage(image);

        var url = GetSource(image);

        if (!image.IsAttachedToVisualTree() || GetQuality(image) == 0 || string.IsNullOrEmpty(url))
        {
            CancelPending(image);
            DisposeOwned(image);
            image.Source = null;
            return;
        }

        var decodeWidth = (int)GetQuality(image);

        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var cache = EnsureImageCache();
            if (cache != null && cache.TryGetFromMemory(url, decodeWidth, out var memoryBitmap))
            {
                CancelPending(image);
                DisposeOwned(image);
                image.Source = memoryBitmap;
                image.SetValue(IsOwnedProperty, false);
                return;
            }
        }

        CancelPending(image);
        DisposeOwned(image);
        image.Source = null;

        var cts = new CancellationTokenSource();
        _pending.AddOrUpdate(image, cts);

        try
        {
            var debounceMs = GetDebounce(image);

            if (debounceMs > 0)
            {
                if (!await cts.Token.DelayNoThrowAsync(debounceMs))
                    return;
            }

            if (cts.IsCancellationRequested) return;

            if (GetSource(image) != url) return;

            var urlSpan = url.AsSpan();

            if (urlSpan.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                await LoadHttpAsync(image, url, decodeWidth, cts.Token);
            else if (urlSpan.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
                await LoadAvaresAsync(image, url, decodeWidth, cts.Token);
            else
                await LoadLocalAsync(image, url, decodeWidth, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            Log.Debug($"[SmartImage] Load failed for '{url}': {ex.Message}");
            if (string.Equals(GetSource(image), url, StringComparison.Ordinal))
            {
                DisposeOwned(image);
                image.Source = null;
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (_pending.TryGetValue(image, out var current) && ReferenceEquals(current, cts))
                _pending.Remove(image);

            cts.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CancelPending(Image image)
    {
        if (_pending.TryGetValue(image, out var oldCts))
        {
            _pending.Remove(image);
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    #endregion

    #region Loaders

    /// <summary>
    /// HTTP/HTTPS: bitmap from unified LRU cache ImageCacheService.
    /// Runs on UI thread: caller chain of BeginLoad does not use
    /// ConfigureAwait(false), continuation returns via UI SynchronizationContext.
    /// Shared bitmap — IsOwned=false, do not call Dispose.
    /// </summary>
    private static async Task LoadHttpAsync(Image image, string url, int decodeWidth, CancellationToken ct)
    {
        var cache = EnsureImageCache();
        if (cache == null) return;

        var bitmap = await cache.GetImageAsync(url, decodeWidth, ct);

        if (ct.IsCancellationRequested || GetSource(image) != url) return;

        if (bitmap == null)
        {
            RegisterAwaitingImage(url, image);
            // A successful concurrent decode can publish immediately before this
            // registration. Do not lose that wake-up (or reissue failed HTTP).
            if (!cache.TryGetFromMemory(url, decodeWidth, out bitmap) || bitmap == null)
                return;
        }

        UnregisterAwaitingImage(image);
        DisposeOwned(image);
        image.Source = bitmap;
        image.SetValue(IsOwnedProperty, false);
    }

    /// <summary>
    /// avares:// embedded resource: decoded on threadpool, bitmap is owned by control.
    /// Task.Run is offloaded from UI thread: DecodeToWidth on large resources can
    /// take several ms and cause UI jank if called synchronously.
    /// </summary>
    private static async Task LoadAvaresAsync(Image image, string url, int decodeWidth, CancellationToken ct)
    {
        var bitmap = await Task.Run(() =>
        {
            var uri = new Uri(url);
            if (!Avalonia.Platform.AssetLoader.Exists(uri)) return null;
            using var asset = Avalonia.Platform.AssetLoader.Open(uri);
            using var buffer = asset.CanSeek ? null : new MemoryStream();
            if (buffer != null)
            {
                asset.CopyTo(buffer);
                buffer.Position = 0;
            }
            Stream stream = buffer ?? asset;
            return decodeWidth > 0
                ? Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.MediumQuality)
                : new Bitmap(stream);
        }, ct);

        if (bitmap == null) return;
        if (ct.IsCancellationRequested || GetSource(image) != url)
        {
            bitmap.Dispose();
            return;
        }

        DisposeOwned(image);
        image.Source = bitmap;
        image.SetValue(IsOwnedProperty, true);
    }

    /// <summary>
    /// Local file: decoded on threadpool, bitmap is owned by control.
    /// FileStream with useAsync:false is more efficient on threadpool (no async I/O overhead).
    /// </summary>
    private static async Task LoadLocalAsync(Image image, string url, int decodeWidth, CancellationToken ct)
    {
        var bitmap = await Task.Run(() =>
        {
            var path = ResolveLocalPath(url);
            if (path == null || !File.Exists(path)) return null;
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, useAsync: false);

            return decodeWidth > 0
                ? Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.MediumQuality)
                : new Bitmap(stream);
        }, ct);

        if (bitmap == null) return;
        if (ct.IsCancellationRequested || GetSource(image) != url)
        {
            bitmap.Dispose();
            return;
        }

        DisposeOwned(image);
        image.Source = bitmap;
        image.SetValue(IsOwnedProperty, true);
    }

    #endregion

    #region Cleanup

    /// <summary>
    /// Disposes current bitmap only if it is "owned" (avares/local).
    /// Do not dispose HTTP bitmaps from LRU cache: cache manages lifecycle,
    /// Image.Source holds the last reference until Source changes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void DisposeOwned(Image image)
    {
        if (image.Source is Bitmap old && image.GetValue(IsOwnedProperty))
        {
            image.SetValue(IsOwnedProperty, false);
            old.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string? ResolveLocalPath(string url)
    {
        if (url.StartsWith(Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.LocalPath : null;

        return Path.IsPathRooted(url) ? url : null;
    }

    #endregion
}