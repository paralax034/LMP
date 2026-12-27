using LMP.Core.Youtube.Bridge.Common;

namespace LMP.Core.Youtube.Bridge.SigCipher;

/// <summary>
/// YouTube signature decipherer (SigCipher).
/// </summary>
public sealed class SigCipherDecryptor : BaseYoutubeDecryptor
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SigCipherDecryptor"/> class.
    /// </summary>
    public SigCipherDecryptor(JsDecryptionService jsService, string? cacheFilePath = null)
        : base(jsService, cacheFilePath ?? G.FilePath.SigCipherCache, maxMemory: 500, maxDisk: 100)
    {
    }

    /// <summary>
    /// Decrypts a YouTube signature.
    /// </summary>
    public async ValueTask<string> DecipherAsync(string signature, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(signature)) return signature;

        if (DecryptedTokens.ContainsKey(signature))
        {
            Log.Debug($"[SigCipher] Idempotency bypass: already deciphered");
            return signature;
        }

        if (Cache.TryGet(signature, out var cached))
        {
            DecryptedTokens.TryAdd(cached, 0);
            return cached;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            await JsService.EnsureInitializedAsync(ct).ConfigureAwait(false);

            var result = await JsService.CallAsync("sig", signature, ct).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(result) && !string.Equals(result, signature, StringComparison.Ordinal))
            {
                Cache.Set(signature, result);
                DecryptedTokens.TryAdd(result, 0);
                return result;
            }

            if (result is null)
            {
                JsService.InvalidatePlayerContextAndBytecode();
                if (attempt == 0)
                {
                    Log.Warn("[SigCipher] Solver returned null, retrying once with refreshed player context");
                    continue;
                }
            }

            break;
        }

        Log.Error("[SigCipher] Failed to decipher stream signature — refusing to return encrypted signature");
        throw new InvalidOperationException("[SigCipher] Failed to decipher stream signature.");
    }

    /// <inheritdoc />
    public override void InvalidateCache()
    {
        base.InvalidateCache();
        Log.Info("[SigCipher] Cache invalidated");
    }
}