using LMP.Core.Youtube.Bridge.Common;
using LMP.Core.Youtube.Bridge.NToken;
using LMP.Core.Youtube.Bridge.PoToken;
using LMP.Core.Youtube.Bridge.SigCipher;
using LMP.Core.Youtube.Utils;
using LMP.Core.Youtube.Videos.Streams;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>
/// Offline unit tests for ABI=3 minimal QuickJS hydration, AST solver inheritance/string tables,
/// fail-loud decryptors, PoToken IT validation, and TVHTML5/VISIONOS headers.
/// </summary>
public static class YoutubeBridgeHardeningTests
{
    [TestMethod(TestCategory.Unit, "PlayerContext: lazy disk hydration when ABI bytecode is missing", Group = TestGroups.System)]
    public static async Task TestLazyHydrationWithoutBytecodeAsync()
    {
        Directory.CreateDirectory(G.Folder.NTokenCache);

        const string prepVersion = "dead0001";
        const string baseVersion = "dead0002";
        const string prepScript = """
            globalThis._result = {
                n: function(x) { return "hyd_" + x; },
                sig: function(x) { return "sig_" + x; }
            };
            """;
        const string syntheticBaseJs = """
            var _yt_player={};
            (function(g){
              var window=this;
              var _sts={signatureTimestamp:20810};
              function Uri(a,b,c){this.m={s:c||""};}
              Uri.prototype.set=function(k,v){this.m[k]=v;};
              Uri.prototype.get=function(k){return this.m[k];};
              Uri.prototype.xform=function(){
                var n=this.get("n");if(n)this.set("n","bas_"+n);
                var s=this.get("s");if(s)this.set("s","bsig_"+s);
              };
              WG=function(a,b,c){var u=new Uri(a,b,c);u.set("alr","yes");return u;};
            })(_yt_player);
            """;

        string[] prepFiles =
        [
            Path.Combine(G.Folder.NTokenCache, $"player_{prepVersion}_preprocessed.js"),
            Path.Combine(G.Folder.NTokenCache, $"player_{prepVersion}_sts.txt"),
            PlayerContext.GetBytecodeCachePath(prepVersion)
        ];
        string[] baseFiles =
        [
            Path.Combine(G.Folder.NTokenCache, $"player_{baseVersion}_basejs.txt"),
            Path.Combine(G.Folder.NTokenCache, $"player_{baseVersion}_preprocessed.js"),
            Path.Combine(G.Folder.NTokenCache, $"player_{baseVersion}_sts.txt"),
            Path.Combine(G.Folder.NTokenCache, $"player_{baseVersion}_cver.txt"),
            PlayerContext.GetBytecodeCachePath(baseVersion)
        ];

        try
        {
            await File.WriteAllTextAsync(prepFiles[0], prepScript).ConfigureAwait(false);
            await File.WriteAllTextAsync(prepFiles[1], "20810").ConfigureAwait(false);
            if (File.Exists(prepFiles[2])) File.Delete(prepFiles[2]);

            var prepMeta = PlayerContext.LoadFromCache(prepVersion);
            TestAssert.NotNull(prepMeta);
            TestAssert.Equal(string.Empty, prepMeta!.BaseJs);
            TestAssert.Null(prepMeta.PreprocessedJs);

            using (var jsPrep = new JsDecryptionService(new FixedManager(prepMeta)))
            {
                await jsPrep.EnsureInitializedAsync().ConfigureAwait(false);
                var nOut = await jsPrep.CallAsync("n", "token1").ConfigureAwait(false);
                TestAssert.Equal("hyd_token1", nOut);
            }

            await File.WriteAllTextAsync(baseFiles[0], syntheticBaseJs).ConfigureAwait(false);
            if (File.Exists(baseFiles[1])) File.Delete(baseFiles[1]);
            if (File.Exists(baseFiles[4])) File.Delete(baseFiles[4]);

            var baseMeta = new PlayerContext(baseVersion, string.Empty, preprocessedJs: null, sts: "20810");
            using (var jsBase = new JsDecryptionService(new FixedManager(baseMeta)))
            {
                await jsBase.EnsureInitializedAsync().ConfigureAwait(false);
                var nOut = await jsBase.CallAsync("n", "token2").ConfigureAwait(false);
                TestAssert.Equal("bas_token2", nOut);
            }

            // Give fire-and-forget cache writes a brief moment before deleting temp artifacts.
            await Task.Delay(100).ConfigureAwait(false);
        }
        finally
        {
            DeleteFiles(prepFiles);
            DeleteFiles(baseFiles);
        }
    }

    [TestMethod(TestCategory.Unit, "AST Solver: preserves g.z(Sub, Base), resolves nested string table, ignores g.GI decoy, caches key", Group = TestGroups.System)]
    public static Task TestAstSolverInheritanceAndMinimalContextAsync()
    {
        const string syntheticBaseJs = """
            var _yt_player={};
            (function(g){
              var window=this;
              var _cfg={signatureTimestamp:20810};
              var T="unused;alr;yes".split(";");
              g.z=function(Sub,Base){function F(){}F.prototype=Base.prototype;Sub.prototype=new F;Sub.prototype.constructor=Sub;};
              function Base(){this.params={};}
              Base.prototype.addOnDisposeCallback=function(k){return this.params[k];};
              Base.prototype.set=function(k,v){this.params[k]=v;};
              Base.prototype.get=function(k){return this.params[k];};
              function Sub(a){Base.call(this);this.params.s=a||"";}
              g.z(Sub,Base);
              Sub.prototype.decipher=function(){
                var n=this.addOnDisposeCallback("n");
                if(n)this.set("n","ok_"+n);
                var s=this.get("s");
                if(s)this.set("s","sig_"+s);
              };
              g.GI=function(a){var d=new Sub("");d.get("alr")||d.set("alr","yes");return d;};
              WG=function(a,b,c){var u=new Sub(c);if(a){u.set(T[1],T[2]);}return u;};
            })(_yt_player);
            """;

        string preprocessed = YoutubeAstSolver.PreprocessPlayer(syntheticBaseJs);

        TestAssert.True(preprocessed.Contains("g.z(Sub,Base)", StringComparison.Ordinal),
            "Top-level prototype inheritance call g.z(Sub,Base) must be preserved");
        TestAssert.True(preprocessed.Contains("addOnDisposeCallback", StringComparison.Ordinal),
            "Inherited Base.prototype.addOnDisposeCallback must be retained by tree-shaking");
        TestAssert.False(preprocessed.Contains("g.GI=", StringComparison.Ordinal),
            "Decoy LogicalExpression d.get(\"alr\")||d.set(\"alr\",\"yes\") must not be matched as solver");
        TestAssert.True(preprocessed.Contains("cachedNKey", StringComparison.Ordinal)
            && preprocessed.Contains("cachedSigKey", StringComparison.Ordinal),
            "Solver must cache discovered prototype method keys");

        var (handle, bytecode) = QuickJsNative.CreateMinimalContextWithBytecode(preprocessed);
        TestAssert.True(handle != IntPtr.Zero, "Minimal QuickJS context must compile synthetic player");
        TestAssert.True(bytecode is { Length: > 0 }, "Compiled bytecode must be returned");

        try
        {
            TestAssert.Equal("ok_abc123", QuickJsNative.CallFunction(handle, "n", "abc123"));
            TestAssert.Equal("ok_xyz789", QuickJsNative.CallFunction(handle, "n", "xyz789"));
            TestAssert.Equal("sig_s1", QuickJsNative.CallFunction(handle, "sig", "s1"));
            TestAssert.Equal("sig_s2", QuickJsNative.CallFunction(handle, "sig", "s2"));
        }
        finally
        {
            QuickJsNative.DestroyContext(handle);
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "AST Solver: preserves computed, mixed, literal, and aliased prototype methods", Group = TestGroups.System)]
    public static Task TestAstSolverComputedPrototypeAssignmentsAsync()
    {
        const string syntheticBaseJs = """
            var _yt_player={};
            (function(g){
              var window=this;
              var aa;
              aa="prototype{set{get{params{clone".split("{");
              var _cfg={signatureTimestamp:20802};
              g.ur=function(a){this[aa[3]]={s:a||""};};
              AP=function(a,b,c){
                a=new g.ur(c);
                a.set("alr","yes");
                c&&a[aa[1]](b,"sig_"+c);
                return a;
              };
              g.ur[aa[0]][aa[1]]=function(k,v){this[aa[3]][k]=v;};
              g.ur[aa[0]][aa[2]]=function(k){return this[aa[3]][k]||null;};
              g.ur["prototype"]["has"]=function(k){return k in this[aa[3]];};
              g.ur.prototype[aa[4]]=function(){return this[aa[3]];};
              g.k=g.ur.prototype;
              g.k.aliasHelper=function(v){return "ok_"+v;};
              g.k=Object.prototype;
              g.ur[aa[0]].aaaWipe=function(){
                if(this[aa[2]]("n"))this[aa[1]]("n","");
                if(this[aa[2]]("s"))this[aa[1]]("s","");
              };
              g.ur[aa[0]].decipher=function(){
                var n=this[aa[2]]("n");
                if(n&&this.has("n"))this[aa[1]]("n",this.aliasHelper(n));
              };
            })(_yt_player);
            """;

        string preprocessed = YoutubeAstSolver.PreprocessPlayer(syntheticBaseJs);

        TestAssert.True(preprocessed.Contains("g.ur[aa[0]][aa[1]]=", StringComparison.Ordinal),
            "Computed prototype setter g.ur[aa[0]][aa[1]] must be retained by tree-shaking");
        TestAssert.True(preprocessed.Contains("g.ur[aa[0]][aa[2]]=", StringComparison.Ordinal),
            "Computed prototype getter g.ur[aa[0]][aa[2]] must be retained by tree-shaking");
        TestAssert.True(preprocessed.Contains("g.ur[\"prototype\"][\"has\"]=", StringComparison.Ordinal),
            "Literal prototype method g.ur[\"prototype\"][\"has\"] must be retained");
        TestAssert.True(preprocessed.Contains("g.ur.prototype[aa[4]]=", StringComparison.Ordinal),
            "Mixed dot+computed prototype method g.ur.prototype[aa[4]] must be retained");
        TestAssert.True(preprocessed.Contains("g.k=g.ur.prototype;", StringComparison.Ordinal)
            && preprocessed.Contains("g.k.aliasHelper=", StringComparison.Ordinal),
            "Sequential prototype alias setup and method assignment must both be retained");

        var (handle, bytecode) = QuickJsNative.CreateMinimalContextWithBytecode(preprocessed);
        TestAssert.True(handle != IntPtr.Zero, "Minimal QuickJS context must compile computed-prototype player");
        TestAssert.True(bytecode is { Length: > 0 }, "Compiled bytecode must be returned");

        try
        {
            TestAssert.Equal("ok_abc123", QuickJsNative.CallFunction(handle, "n", "abc123"));
            TestAssert.Equal("ok_xyz789", QuickJsNative.CallFunction(handle, "n", "xyz789"));
            TestAssert.Equal("sig_s1", QuickJsNative.CallFunction(handle, "sig", "s1"));
            TestAssert.Equal("sig_s2", QuickJsNative.CallFunction(handle, "sig", "s2"));
        }
        finally
        {
            QuickJsNative.DestroyContext(handle);
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "StreamClient: stops retrying broken sig solver across remaining itags in same response", Group = TestGroups.System)]
    public static async Task TestStreamClientSigFailureMemoizedPerResponseAsync()
    {
        Directory.CreateDirectory(G.Folder.NTokenCache);
        const string brokenVersion = "dead0004";
        string prepPath = Path.Combine(G.Folder.NTokenCache, $"player_{brokenVersion}_preprocessed.js");
        string stsPath = Path.Combine(G.Folder.NTokenCache, $"player_{brokenVersion}_sts.txt");
        string bcPath = PlayerContext.GetBytecodeCachePath(brokenVersion);
        string nCachePath = Path.Combine(Path.GetTempPath(), $"lmp_test_sc_n_{Guid.NewGuid():N}.json");
        string sCachePath = Path.Combine(Path.GetTempPath(), $"lmp_test_sc_s_{Guid.NewGuid():N}.json");
        var prevVisitor = YoutubeClientUtils.VisitorData;
        YoutubeClientUtils.VisitorData = "CgtVbml0VGVzdFZpc2l0b3I%3D";
        Core.Youtube.Videos.VideoController.ResetBotDetectionState();

        try
        {
            await File.WriteAllTextAsync(prepPath, "globalThis._result = { n: () => null, sig: () => null };").ConfigureAwait(false);
            await File.WriteAllTextAsync(stsPath, "20810").ConfigureAwait(false);

            var manager = new CountingManager(brokenVersion);
            using var jsService = new JsDecryptionService(manager);
            using var nDecryptor = new NTokenDecryptor(jsService, nCachePath);
            using var sigDecryptor = new SigCipherDecryptor(jsService, sCachePath);
            using var handler = new MultiSignedAudioHandler();
            using var http = new HttpClient(handler);
            var streamClient = new StreamClient(http, nDecryptor, sigDecryptor, isAuthenticatedCheck: () => true);

            bool threw = false;
            try
            {
                _ = await streamClient.GetManifestAsync(Core.Youtube.Videos.VideoId.Parse("dQw4w9WgXcQ"), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Core.Youtube.Exceptions.VideoUnplayableException)
            {
                threw = true;
            }
            catch (Core.Youtube.Exceptions.BotDetectionException)
            {
                threw = true;
            }

            TestAssert.True(threw, "StreamClient must fail when all signed streams fail decryption");
            // 4 loads total: WEB_REMIX STS (1) + itag=140 sig initial (2) + retry after cache purge (3) + fallback STS (4).
            // Without sigSolverFailed memoization, itag=250 and itag=251 would trigger additional solver loads (8 total).
            TestAssert.Equal(4, manager.Calls,
                $"Expected exactly 4 load calls (STS + itag=140 initial/retry + fallback STS) for 3 signed itags in one response, got {manager.Calls}");
            await Task.Delay(50).ConfigureAwait(false);
        }
        finally
        {
            YoutubeClientUtils.VisitorData = prevVisitor;
            Core.Youtube.Videos.VideoController.ResetBotDetectionState();
            DeleteFiles([prepPath, stsPath, bcPath, nCachePath, sCachePath]);
        }
    }

    private sealed class MultiSignedAudioHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : "";
            string json = body.Contains("\"WEB_REMIX\"", StringComparison.Ordinal)
                ? """
                  {
                    "playabilityStatus": {"status": "OK"},
                    "streamingData": {
                      "adaptiveFormats": [
                        {"itag": 140, "mimeType": "audio/mp4; codecs=\"mp4a.40.2\"", "bitrate": 128000, "signatureCipher": "s=encSig1&sp=sig&url=https%3A%2F%2Frr1.test%2Fvideoplayback%3Fitag%3D140%26clen%3D100000"},
                        {"itag": 250, "mimeType": "audio/webm; codecs=\"opus\"", "bitrate": 70000, "signatureCipher": "s=encSig2&sp=sig&url=https%3A%2F%2Frr1.test%2Fvideoplayback%3Fitag%3D250%26clen%3D80000"},
                        {"itag": 251, "mimeType": "audio/webm; codecs=\"opus\"", "bitrate": 160000, "signatureCipher": "s=encSig3&sp=sig&url=https%3A%2F%2Frr1.test%2Fvideoplayback%3Fitag%3D251%26clen%3D120000"}
                      ]
                    }
                  }
                  """
                : """{"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm you’re not a bot"}}""";

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    [TestMethod(TestCategory.Unit, "Decryptors: fail loudly after retry and block encrypted n-token manifests", Group = TestGroups.System)]
    public static async Task TestDecryptorFailLoudAndEncryptedManifestGuardAsync()
    {
        Directory.CreateDirectory(G.Folder.NTokenCache);
        const string brokenVersion = "dead0003";
        string prepPath = Path.Combine(G.Folder.NTokenCache, $"player_{brokenVersion}_preprocessed.js");
        string stsPath = Path.Combine(G.Folder.NTokenCache, $"player_{brokenVersion}_sts.txt");
        string bcPath = PlayerContext.GetBytecodeCachePath(brokenVersion);
        string nCachePath = Path.Combine(Path.GetTempPath(), $"lmp_test_n_{Guid.NewGuid():N}.json");
        string sCachePath = Path.Combine(Path.GetTempPath(), $"lmp_test_s_{Guid.NewGuid():N}.json");

        try
        {
            await File.WriteAllTextAsync(prepPath, "globalThis._result = { n: () => null, sig: () => null };").ConfigureAwait(false);
            await File.WriteAllTextAsync(stsPath, "20810").ConfigureAwait(false);

            var manager = new CountingManager(brokenVersion);
            using var jsService = new JsDecryptionService(manager);
            using var nDecryptor = new NTokenDecryptor(jsService, nCachePath);

            bool nThrew = false;
            try
            {
                _ = await nDecryptor.DecryptAsync("encNToken12345", CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                nThrew = true;
            }

            TestAssert.True(nThrew, "NTokenDecryptor must throw instead of silently returning encrypted token");
            TestAssert.True(manager.Calls >= 2, $"NTokenDecryptor must retry once after null solver result (got {manager.Calls} load calls)");

            await File.WriteAllTextAsync(prepPath, "globalThis._result = { n: () => null, sig: () => null };").ConfigureAwait(false);
            using var sigDecryptor = new SigCipherDecryptor(jsService, sCachePath);

            bool sigThrew = false;
            try
            {
                _ = await sigDecryptor.DecipherAsync("encSigValue").ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                sigThrew = true;
            }

            TestAssert.True(sigThrew, "SigCipherDecryptor must throw instead of silently returning encrypted signature");

            var encStream = new AudioOnlyStreamInfo(
                251,
                "https://rr1---sn-test.googlevideo.com/videoplayback?itag=251&expire=4102444800",
                new Container("webm"),
                new FileSize(2_000_000),
                new Bitrate(160_000),
                "opus",
                null,
                true,
                hasEncryptedNToken: true);
            var cleanStream = new AudioOnlyStreamInfo(
                140,
                "https://rr1---sn-test.googlevideo.com/videoplayback?itag=140&expire=4102444800",
                new Container("mp4"),
                new FileSize(1_800_000),
                new Bitrate(128_000),
                "mp4a.40.2",
                null,
                true,
                hasEncryptedNToken: false);

            TestAssert.True(YoutubeProvider.HasAnyEncryptedNToken([encStream]));
            TestAssert.False(YoutubeProvider.HasAnyEncryptedNToken([cleanStream]));
            TestAssert.Equal(140, YoutubeProvider.SelectBestStream([encStream, cleanStream], default, AudioQualityPreference.BestAvailable)?.Itag ?? 0);
            TestAssert.Null(YoutubeProvider.SelectBestStream([encStream], default, AudioQualityPreference.BestAvailable));

            await Task.Delay(100).ConfigureAwait(false);
        }
        finally
        {
            DeleteFiles([prepPath, stsPath, bcPath, nCachePath, sCachePath]);
        }
    }

    [TestMethod(TestCategory.Unit, "PoToken, WaaClient & 2026 client headers: IT length guard, Origin, VisitorId, UA", Group = TestGroups.Network)]
    public static Task TestPoTokenGuardsAndClientHeadersAsync()
    {
        TestAssert.True(BotGuardService.IsValidIntegrityToken(new IntegrityTokenData
        {
            IntegrityToken = new string('A', 88),
            IsFallbackToken = false
        }));
        TestAssert.False(BotGuardService.IsValidIntegrityToken(new IntegrityTokenData
        {
            IntegrityToken = new string('A', 92),
            IsFallbackToken = false
        }));
        TestAssert.False(BotGuardService.IsValidIntegrityToken(new IntegrityTokenData
        {
            IntegrityToken = new string('A', 88),
            IsFallbackToken = true
        }));

        TestAssert.True(PoTokenProvider.IsValidContentToken(new string('B', 116)));
        TestAssert.True(PoTokenProvider.IsValidContentToken(new string('B', 122)));
        TestAssert.True(PoTokenProvider.IsValidContentToken(new string('B', 188)));
        TestAssert.False(PoTokenProvider.IsValidContentToken(new string('B', 50)));
        TestAssert.False(PoTokenProvider.IsValidContentToken(new string('B', 250)));
        TestAssert.False(PoTokenProvider.IsValidContentToken(null));

        using var waaReq = WaaClient.BuildRequest("https://offline.invalid/waa", ["k", "v"]);
        TestAssert.Equal(YoutubeClientUtils.UaWeb, string.Join(" ", waaReq.Headers.GetValues("User-Agent")));
        TestAssert.False(waaReq.Headers.Contains("Origin"), "WaaClient must not send Origin (triggers origin-bound wpo=0 challenges)");
        TestAssert.False(waaReq.Headers.Contains("Referer"), "WaaClient must not send Referer (triggers origin-bound wpo=0 challenges)");

        AssertPlayerHeaders(YoutubeClientNames.Web, YoutubeHttpHandler.YoutubeOrigin, YoutubeHttpHandler.WebClientName, YoutubeHttpHandler.WebClientVersion);
        AssertPlayerHeaders(YoutubeClientNames.WebRemix, YoutubeHttpHandler.MusicOrigin, YoutubeHttpHandler.MusicClientName, YoutubeHttpHandler.MusicClientVersion);
        AssertPlayerHeaders(YoutubeClientNames.TvSamsung, YoutubeHttpHandler.YoutubeOrigin, YoutubeHttpHandler.TvClientName, YoutubeHttpHandler.TvClientVersion);

        using var tvCdnReq = new HttpRequestMessage(HttpMethod.Get, "https://rr1.googlevideo.com/videoplayback?c=TVHTML5");
        SharedHttpClient.ApplyUserAgentFromUrl(tvCdnReq, tvCdnReq.RequestUri!.ToString());
        TestAssert.Equal(YoutubeClientUtils.UaTvSamsung, string.Join(" ", tvCdnReq.Headers.GetValues("User-Agent")));

        using var visCdnReq = new HttpRequestMessage(HttpMethod.Get, "https://rr1.googlevideo.com/videoplayback?c=VISIONOS");
        SharedHttpClient.ApplyUserAgentFromUrl(visCdnReq, visCdnReq.RequestUri!.ToString());
        TestAssert.Equal(YoutubeClientUtils.UaVisionOs, string.Join(" ", visCdnReq.Headers.GetValues("User-Agent")));

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Startup TTFA: per-client guest BotDetection cooldown and unchoked 1-RTT cold fetch", Group = TestGroups.Network)]
    public static async Task TestGuestBotCooldownAndColdStartupFetchAsync()
    {
        // 1. TVHTML5 and VISIONOS enter per-client BotDetection cooldown without inflating global throttle
        Core.Youtube.Videos.VideoController.ResetBotDetectionState();
        var prevVisitor = YoutubeClientUtils.VisitorData;
        YoutubeClientUtils.VisitorData = "CgtVbml0VGVzdFZpc2l0b3I%3D";
        try
        {
            var calls = new List<string>();
            using var handler = new BotDetectGuestHandler(calls);
            using var http = new HttpClient(handler);
            var pm = new PlayerContextManager(() => http);
            pm.SetCachedSignatureTimestamp("20810");
            var controller = new Core.Youtube.Videos.VideoController(http, pm);
            var videoId = Core.Youtube.Videos.VideoId.Parse("dQw4w9WgXcQ");

            var (_, c1) = await controller.GetPlayerResponseWithFallbackAsync(videoId, CancellationToken.None).ConfigureAwait(false);
            TestAssert.Equal(YoutubeClientNames.WebRemix, c1);
            TestAssert.Equal(4, calls.Count); // TVHTML5, VISIONOS, ANDROID_VR, WEB_REMIX
            TestAssert.False(Core.Youtube.Videos.VideoController.IsInCooldown, "Guest client BotDetection must not trigger global cooldown");

            calls.Clear();
            var (_, c2) = await controller.GetPlayerResponseWithFallbackAsync(videoId, CancellationToken.None).ConfigureAwait(false);
            TestAssert.Equal(YoutubeClientNames.WebRemix, c2);
            TestAssert.Equal(1, calls.Count, "Second track must skip quarantined TVHTML5/VISIONOS/ANDROID_VR immediately");
            TestAssert.Equal(YoutubeClientNames.WebRemix, calls[0]);
        }
        finally
        {
            YoutubeClientUtils.VisitorData = prevVisitor;
            Core.Youtube.Videos.VideoController.ResetBotDetectionState();
        }

        // 2. Cold network startup fetches StartupPrefetchBytes (128 KB) in 1 Range GET even when ThrottleMultiplier > 0
        using var tempCache = new StreamRefreshResilienceTests.TempCacheManager();
        var ranges = new List<string>();
        byte[] payload = BuildSyntheticWebMPayload(256 * 1024);
        using var cdnHandler = new RangeCaptureHandler(payload, ranges);
        using var cdnHttp = new HttpClient(cdnHandler, disposeHandler: false);

        var config = new StreamingConfig
        {
            RequestAlignmentBytes = 16 * 1024,
            MinRequestSizeBytes = 16 * 1024,
            MaxRequestSizeBytes = 384 * 1024,
            InitialPrebufferBytes = 48 * 1024,
            StartupPrefetchBytes = 128 * 1024,
            PreloadIntervalMs = 500,
            ThrottleMultiplier = 3.0
        };

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var source = new Core.Audio.Sources.CachingStreamSource(
            "yt_cold_ttfa_WebM_128",
            "yt_cold_ttfa",
            $"https://rr1---sn-test.googlevideo.com/videoplayback?expire={nowUnix + 21600}&itag=251&clen={payload.Length}&c=WEB_REMIX",
            payload.Length,
            AudioFormat.WebM,
            Core.Audio.Interfaces.AudioCodec.Opus,
            128,
            tempCache.Manager,
            config,
            httpClient: cdnHttp);

        TestAssert.True(await source.InitializeAsync().ConfigureAwait(false), "Cold startup source must initialize cleanly");
        TestAssert.True(ranges.Count >= 1, "Expected at least one Range request");
        TestAssert.True(ranges[0].StartsWith("bytes=0-", StringComparison.Ordinal), $"Unexpected startup range: {ranges[0]}");
        long firstRangeBytes = long.Parse(ranges[0]["bytes=0-".Length..], System.Globalization.CultureInfo.InvariantCulture) + 1;
        TestAssert.True(firstRangeBytes >= 128 * 1024, $"Critical cold startup GET must fetch at least StartupPrefetchBytes (128 KB) without throttle cap, got {firstRangeBytes} bytes ({ranges[0]})");
    }

    private static byte[] BuildSyntheticWebMPayload(int size)
    {
        var data = new byte[size];
        byte[] header =
        [
            0x1A, 0x45, 0xDF, 0xA3, 0x80,
            0x18, 0x53, 0x80, 0x67, 0xFF,
            0x15, 0x49, 0xA9, 0x66, 0x87, 0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40,
            0x1F, 0x43, 0xB6, 0x75, 0xFF
        ];
        header.CopyTo(data, 0);
        return data;
    }

    private sealed class BotDetectGuestHandler(List<string> calls) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : "";
            string client = body.Contains("\"TVHTML5\"", StringComparison.Ordinal) ? YoutubeClientNames.TvSamsung
                : body.Contains("\"VISIONOS\"", StringComparison.Ordinal) ? YoutubeClientNames.VisionOs
                : body.Contains("\"ANDROID_VR\"", StringComparison.Ordinal) ? YoutubeClientNames.AndroidVr
                : body.Contains("\"WEB_REMIX\"", StringComparison.Ordinal) ? YoutubeClientNames.WebRemix
                : YoutubeClientNames.Web;
            calls.Add(client);

            string json = client == YoutubeClientNames.WebRemix
                ? """{"playabilityStatus":{"status":"OK"},"streamingData":{"adaptiveFormats":[{"itag":251,"url":"https://rr1.test/videoplayback?itag=251","mimeType":"audio/webm; codecs=\"opus\"","bitrate":128000}]}}"""
                : """{"playabilityStatus":{"status":"LOGIN_REQUIRED","reason":"Sign in to confirm you’re not a bot"}}""";

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class RangeCaptureHandler(byte[] data, List<string> ranges) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var rangeHeader = request.Headers.Range;
            long start = rangeHeader?.Ranges.FirstOrDefault()?.From ?? 0;
            long end = rangeHeader?.Ranges.FirstOrDefault()?.To ?? (data.Length - 1);
            end = Math.Min(end, data.Length - 1);
            ranges.Add($"bytes={start}-{end}");

            int len = (int)(end - start + 1);
            var slice = new byte[len];
            Array.Copy(data, start, slice, 0, len);

            var resp = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice)
            };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, end, data.Length);
            resp.Content.Headers.ContentLength = len;
            return Task.FromResult(resp);
        }
    }

    private static void AssertPlayerHeaders(string clientName, string expectedOrigin, string expectedClientId, string expectedVersion)
    {
        const string visitorData = "CgtTestVisitorData";
        using var req = new HttpRequestMessage(HttpMethod.Post, YoutubeClientUtils.GetPlayerEndpoint(clientName));
        YoutubeClientUtils.ConfigurePlayerRequest(req, clientName, visitorData);
        TestAssert.Equal(expectedOrigin, req.Headers.GetValues("Origin").Single());
        TestAssert.Equal(expectedOrigin + "/", req.Headers.GetValues("Referer").Single());
        TestAssert.Equal(expectedClientId, req.Headers.GetValues("X-YouTube-Client-Name").Single());
        TestAssert.Equal(expectedVersion, req.Headers.GetValues("X-YouTube-Client-Version").Single());
        TestAssert.Equal(visitorData, req.Headers.GetValues("X-Goog-Visitor-Id").Single());
    }

    private static void DeleteFiles(string[] paths)
    {
        for (int i = 0; i < paths.Length; i++)
        {
            try { if (File.Exists(paths[i])) File.Delete(paths[i]); } catch { }
        }
    }

    private sealed class FixedManager(PlayerContext context)
        : PlayerContextManager(static () => throw new InvalidOperationException("No network in unit test"))
    {
        public override Task<PlayerContext> GetOrLoadAsync(CancellationToken ct = default) =>
            Task.FromResult(context);
    }

    private sealed class CountingManager(string version)
        : PlayerContextManager(static () => throw new InvalidOperationException("No network in unit test"))
    {
        public int Calls { get; private set; }

        public override Task<PlayerContext> GetOrLoadAsync(CancellationToken ct = default)
        {
            Calls++;
            var ctx = new PlayerContext(version, string.Empty, preprocessedJs: null, sts: "20810");
            return Task.FromResult(ctx);
        }
    }
}
