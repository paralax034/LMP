using AsyncImageLoader;
using AsyncImageLoader.Core.Leases;
using AsyncImageLoader.Core.Pipeline;

namespace LMP.Core.Imaging;

/// <summary>
/// Adapts the application image cache to AsyncImageLoader consumer leases.
/// 
/// <para><b>IMPORTANT:</b> Accepts HTTP/HTTPS URLs only.
/// Local paths and invalid strings are rejected to prevent
/// garbage network requests (e.g., hex hashes parsed as URIs).</para>
/// </summary>
public sealed class CachedImageLoader : IAsyncImageLoader
{
    private readonly ImageCacheService _cache;
    private readonly ImageQuality _defaultQuality;

    /// <summary>
    /// Initializes the image loader adapter with the specified default quality.
    /// </summary>
    /// <param name="cache">The image caching service.</param>
    /// <param name="defaultQuality">The bitmap decoding quality.</param>
    public CachedImageLoader(ImageCacheService cache, ImageQuality defaultQuality = ImageQuality.Low)
    {
        _cache = cache;
        _defaultQuality = defaultQuality;
    }

    /// <inheritdoc />
    public async Task<IImageLease?> LoadAsync(ImageLoadRequest request, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return null;

        var url = request.Source;
        // Local paths and resource identifiers are handled by SmartImage, not this HTTP adapter.
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var bitmap = await _cache.GetImageAsync(url, _defaultQuality, cancellationToken).ConfigureAwait(false);
            // Every caller owns a lease, not the shared LRU bitmap. Releasing an image
            // must not dispose a bitmap still used by other controls or retained by the cache.
            return bitmap == null || cancellationToken.IsCancellationRequested
                ? null
                : ImageLease.NonOwning(bitmap);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Debug($"[CachedImageLoader] Image load failed: {ex.Message}");
            return null;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        // Do nothing - ImageCacheService manages its own lifecycle
    }
}