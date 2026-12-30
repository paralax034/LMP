using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using LMP.Core.Audio.Backends;
using LMP.Core.Audio.Decoders;
using LMP.Core.Audio.Helpers;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Normalization;
using LMP.Core.Audio.Sources;
using LMP.Core.Exceptions;
using LMP.Tests.Framework;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.Tests.Unit;

/// <summary>
/// Offline in-process boundary (seam) tests covering the full audio path from HTTP 206 bytes
/// through CachingStreamSource, WebMContainerParser, real OpusDecoder, LockFreeRingBuffer,
/// DSP chain, AudioPipeline.AudioCallback, NullAudioBackend, AudioPlayer.PlayAsync,
/// DiscordRpcService worker loop, and error mapping into PlaybackErrorOrchestrator.
/// </summary>
public static class AudioEndToEndBoundaryTests
{
    private static readonly byte[] ValidOpusPacket20msStereo = [0xFC, 0xFF, 0xFE];

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "UnwrapException")]
    private static extern Exception CallUnwrapException(PlaybackErrorOrchestrator? instance, Exception ex);

    [TestMethod(TestCategory.Unit, "E2E Audio: HTTP 206 -> CachingStreamSource -> WebM/Opus -> DSP -> AudioCallback -> EOF", Group = TestGroups.Audio)]
    public static async Task TestHttp206FullAudioPipelineToCallbackAsync()
    {
        byte[] webm = BuildSyntheticOpusWebM(clusterCount: 3);
        using var handler = new InMemoryRangeHttpHandler(webm);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var tempCache = new StreamRefreshResilienceTests.TempCacheManager();

        var config = CreateFastStreamingConfig();
        using var source = new CachingStreamSource(
            cacheKey: $"e2e_http206_{Guid.NewGuid():N}_WebM_128",
            trackId: "yt_e2e_http206",
            url: "https://rr1---sn-test.googlevideo.com/videoplayback?expire=4102444800&itag=251",
            contentLength: webm.Length,
            format: AudioFormat.WebM,
            codec: AudioCodec.Opus,
            bitrate: 128,
            cacheManager: tempCache.Manager,
            config: config,
            httpClient: http);

        bool initialized = await source.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        TestAssert.True(initialized, "CachingStreamSource.InitializeAsync must succeed over HTTP 206 WebM");
        TestAssert.Equal(AudioCodec.Opus, source.Codec);
        TestAssert.Equal(48_000, source.SampleRate);
        TestAssert.Equal(2, source.Channels);
        TestAssert.NotNull(source.DecoderConfig);
        TestAssert.Equal(19, source.DecoderConfig!.Length, "OpusHead CodecPrivate (19B) must survive parser seam");
        TestAssert.True(handler.Requests > 0, "HTTP 206 handler must have served stream bytes");

        var decoder = new OpusDecoder(source.SampleRate, source.Channels, source.DecoderConfig);
        var ring = new LockFreeRingBuffer<float>(32_768, source.Channels);
        var backend = new NullAudioBackend();
        var info = new AudioStreamInfo
        {
            TrackId = "yt_e2e_http206",
            Format = AudioFormat.WebM,
            CodecType = AudioCodec.Opus,
            SampleRate = source.SampleRate,
            Channels = source.Channels,
            DurationMs = source.DurationMs
        };

        await using var pipeline = AudioPipelineTestHarness.Create(source, decoder, backend, ring, info);
        pipeline.Equalizer.Configure(
            enabled: true,
            EqualizerPresets.GetPresetBands(EqualizerPresets.BassBoostId),
            preampDb: 0f,
            autoPreamp: true);
        pipeline.Equalizer.SnapToTarget();
        pipeline.Analyzer.Configure(new NormalizationConfig(
            Enabled: true,
            TargetLufs: -14f,
            MaxGain: 2.0f,
            Mode: NormalizationMode.Bidirectional));

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? fatalError = null;
        var options = new AudioPlayerOptions { UseNullBackend = true };

        pipeline.StartDecoding(
            options,
            onTrackEnded: () => ended.TrySetResult(),
            onError: ex => fatalError = ex);

        bool hasPcm = await AudioPipelineTestHarness.WaitUntilAsync(
            () => ring.Count > 0 || fatalError != null,
            timeoutMs: 5_000).ConfigureAwait(false);
        TestAssert.Null(fatalError, $"Pipeline decode failed: {fatalError?.Message}");
        TestAssert.True(hasPcm, "Real OpusDecoder must produce PCM into LockFreeRingBuffer");

        long decodedSamples = AudioPipelineTestHarness.DecodedSamples(pipeline);
        TestAssert.True(decodedSamples > 0, "Decoded sample counter must advance");

        // Pump AudioCallback deterministically (no real-time sleep) through EQ + R128 + Limiter + Spectrum.
        float[] outBuf = new float[1_024];
        int totalRendered = 0;
        long deadline = Environment.TickCount64 + 5_000;
        while (!ended.Task.IsCompleted && Environment.TickCount64 < deadline)
        {
            int rendered = AudioPipelineTestHarness.AudioCallback(pipeline, outBuf);
            for (int i = 0; i < rendered; i++)
            {
                float s = outBuf[i];
                TestAssert.True(float.IsFinite(s), "Rendered PCM sample must be finite");
                TestAssert.True(MathF.Abs(s) <= 0.985f + 1e-4f, $"Sample {s} exceeded limiter ceiling");
            }

            totalRendered += rendered;
            if (rendered == 0)
                await Task.Delay(5).ConfigureAwait(false);
        }

        TestAssert.Null(fatalError, $"Unexpected error during drain: {fatalError?.Message}");
        TestAssert.True(ended.Task.IsCompleted, "Pipeline must reach clean EOF and invoke onTrackEnded");
        TestAssert.True(totalRendered > 0, "AudioCallback must render decoded PCM samples");
    }

    [TestMethod(TestCategory.Unit, "E2E Audio: AudioPlayer.PlayAsync local Opus WebM -> NullAudioBackend -> TrackEnded", Group = TestGroups.Audio)]
    public static async Task TestAudioPlayerPlayAsyncLocalOpusWebmLifecycleAsync()
    {
        byte[] webm = BuildSyntheticOpusWebM(clusterCount: 6);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lmp_e2e_{Guid.NewGuid():N}.webm");
        await File.WriteAllBytesAsync(tempFile, webm).ConfigureAwait(false);

        try
        {
            await using var player = new AudioPlayer(new AudioPlayerOptions { UseNullBackend = true });
            var ended = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? playerError = null;
            player.Events.TrackEndedWithId += id => ended.TrySetResult(id);
            player.Events.ErrorOccurred += err => playerError = err.Exception ?? new InvalidOperationException(err.Message);

            var descriptor = new ResolvedStreamDescriptor
            {
                TrackId = "yt_local_e2e",
                Url = tempFile,
                Format = AudioFormat.WebM,
                Codec = AudioCodec.Opus,
                BitrateKbps = 128,
                ContentLengthBytes = webm.Length,
                Origin = StreamSource.DiskCacheFull
            };

            await player.PlayAsync(descriptor, CancellationToken.None).ConfigureAwait(false);

            TestAssert.Null(playerError, $"AudioPlayer reported error: {playerError?.Message}");
            TestAssert.Equal(AudioFormat.WebM, player.StreamInfo.Format);
            TestAssert.Equal(AudioCodec.Opus, player.StreamInfo.CodecType);
            TestAssert.Equal(48_000, player.StreamInfo.SampleRate);
            TestAssert.Equal(2, player.StreamInfo.Channels);

            bool completed = await AudioPipelineTestHarness.WaitUntilAsync(
                () => ended.Task.IsCompleted || playerError != null,
                timeoutMs: 5_000).ConfigureAwait(false);

            TestAssert.Null(playerError, $"AudioPlayer errored during playback: {playerError?.Message}");
            TestAssert.True(completed, "AudioPlayer must finish synthetic WebM and raise TrackEndedWithId");
            TestAssert.Equal("yt_local_e2e", await ended.Task.ConfigureAwait(false));
        }
        finally
        {
            try { File.Delete(tempFile); } catch (IOException) { }
        }
    }

    [TestMethod(TestCategory.Unit, "E2E Audio: HTTP 206 seek across WebM cluster through real OpusDecoder", Group = TestGroups.Audio)]
    public static async Task TestHttp206SeekAcrossClusterWithRealOpusDecoderAsync()
    {
        byte[] webm = BuildSyntheticOpusWebM(clusterCount: 4);
        using var handler = new InMemoryRangeHttpHandler(webm);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var tempCache = new StreamRefreshResilienceTests.TempCacheManager();

        using var source = new CachingStreamSource(
            cacheKey: $"e2e_seek_{Guid.NewGuid():N}_WebM_128",
            trackId: "yt_e2e_seek",
            url: "https://rr1---sn-test.googlevideo.com/videoplayback?expire=4102444800&itag=251",
            contentLength: webm.Length,
            format: AudioFormat.WebM,
            codec: AudioCodec.Opus,
            bitrate: 128,
            cacheManager: tempCache.Manager,
            config: CreateFastStreamingConfig(),
            httpClient: http);

        TestAssert.True(await source.InitializeAsync(CancellationToken.None).ConfigureAwait(false));
        var firstFrame = await source.ReadFrameAsync(CancellationToken.None).ConfigureAwait(false);
        TestAssert.True(firstFrame.HasValue && firstFrame.Value.TimestampMs == 0);

        bool seeked = await source.SeekAsync(200, CancellationToken.None).ConfigureAwait(false);
        TestAssert.True(seeked, "SeekAsync to cluster 2 (200ms) must succeed");

        var decoder = new OpusDecoder(source.SampleRate, source.Channels, source.DecoderConfig);
        var ring = new LockFreeRingBuffer<float>(32_768, source.Channels);
        await using var pipeline = AudioPipelineTestHarness.Create(
            source,
            decoder,
            new NullAudioBackend(),
            ring,
            new AudioStreamInfo
            {
                TrackId = "yt_e2e_seek",
                Format = AudioFormat.WebM,
                CodecType = AudioCodec.Opus,
                SampleRate = 48_000,
                Channels = 2,
                DurationMs = source.DurationMs
            });

        pipeline.Flush();
        pipeline.PrepareForSeek(200);

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? fatalError = null;
        pipeline.StartDecoding(
            new AudioPlayerOptions { UseNullBackend = true },
            onTrackEnded: () => ended.TrySetResult(),
            onError: ex => fatalError = ex);

        float[] outBuf = new float[1_024];
        int totalRendered = 0;
        long deadline = Environment.TickCount64 + 5_000;
        while (!ended.Task.IsCompleted && fatalError == null && Environment.TickCount64 < deadline)
        {
            int rendered = AudioPipelineTestHarness.AudioCallback(pipeline, outBuf);
            for (int i = 0; i < rendered; i++)
                TestAssert.True(float.IsFinite(outBuf[i]), "Seeked PCM sample must be finite");

            totalRendered += rendered;
            if (rendered == 0)
                await Task.Delay(5).ConfigureAwait(false);
        }

        TestAssert.Null(fatalError, $"Seeked decode failed: {fatalError?.Message}");
        TestAssert.True(ended.Task.IsCompleted, "Seeked pipeline must decode remaining clusters cleanly to EOF");
        TestAssert.True(totalRendered > 0, "Seeked AudioCallback must render decoded PCM");
        TestAssert.True(source.PositionMs >= 200, $"Expected position >= 200ms after cluster seek, got {source.PositionMs}ms");
    }

    [TestMethod(TestCategory.Unit, "E2E Discord: DiscordRpcService worker connects, publishes SET_ACTIVITY, clears on disable, disposes", Group = TestGroups.System)]
    public static async Task TestDiscordRpcWorkerLoopLifecycleAsync()
    {
        var library = AppEntry.Services.GetRequiredService<LibraryService>();
        var playerControl = AppEntry.Services.GetRequiredService<PlaybackController>();

        bool prevEnabled = library.Settings.DiscordRpcEnabled;
        var prevRpc = library.Settings.DiscordRpc;

        var c2s = new Pipe();
        var s2c = new Pipe();
        await using var serverStream = new DuplexPipeStream(c2s.Reader.AsStream(), s2c.Writer.AsStream());

        var handshakeSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var setActivitySeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clearActivitySeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            try
            {
                bool publishedOnce = false;
                while (!serverCts.IsCancellationRequested)
                {
                    var (op, json) = await ReadRawFrameAsync(serverStream, serverCts.Token).ConfigureAwait(false);
                    if (op == DiscordIpcOpcode.Handshake)
                    {
                        handshakeSeen.TrySetResult(json);
                        const string ready = "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\",\"data\":{\"user\":{\"username\":\"E2E\"}}}";
                        await WriteRawFrameAsync(serverStream, DiscordIpcOpcode.Frame, ready, serverCts.Token).ConfigureAwait(false);
                    }
                    else if (op == DiscordIpcOpcode.Frame && json.Contains("\"SET_ACTIVITY\"", StringComparison.Ordinal))
                    {
                        if (!publishedOnce)
                        {
                            publishedOnce = true;
                            setActivitySeen.TrySetResult(json);
                        }
                        else if (json.Contains("\"activity\":null", StringComparison.Ordinal))
                        {
                            clearActivitySeen.TrySetResult(json);
                        }

                        string nonce = ExtractNonce(json);
                        string ack = $"{{\"cmd\":\"SET_ACTIVITY\",\"evt\":null,\"nonce\":\"{nonce}\",\"data\":{{}}}}";
                        await WriteRawFrameAsync(serverStream, DiscordIpcOpcode.Frame, ack, serverCts.Token).ConfigureAwait(false);
                    }
                    else if (op == DiscordIpcOpcode.Close)
                    {
                        closeSeen.TrySetResult();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { }
        });

        try
        {
            library.Settings.DiscordRpcEnabled = true;
            library.Settings.DiscordRpc = new DiscordRpcSettings
            {
                CustomClientId = "1335262308222111815",
                ShowIdleStatus = true
            };

            var ipc = new DiscordIpcClient(_ =>
                ValueTask.FromResult<Stream?>(new DuplexPipeStream(s2c.Reader.AsStream(), c2s.Writer.AsStream())));

            await using var rpc = new DiscordRpcService(
                playerControl,
                library,
                playlistService: null,
                authService: null,
                youtube: null,
                ipcClient: ipc);

            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.StatusChanged += () =>
            {
                if (rpc.ConnectionState == DiscordRpcConnectionState.Connected)
                    connected.TrySetResult();
                else if (rpc.ConnectionState == DiscordRpcConnectionState.Disabled)
                    disabled.TrySetResult();
            };

            rpc.Start();
            await handshakeSeen.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await setActivitySeen.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            library.Settings.DiscordRpcEnabled = false;
            rpc.ApplySettings();

            await clearActivitySeen.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await closeSeen.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await disabled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally
        {
            serverCts.Cancel();
            library.Settings.DiscordRpcEnabled = prevEnabled;
            library.Settings.DiscordRpc = prevRpc;
            await serverTask.ConfigureAwait(false);
        }
    }

    [TestMethod(TestCategory.Unit, "E2E Error Seam: Pipeline 403 fatal -> AudioSourceException -> Orchestrator maps Forbidden403", Group = TestGroups.Audio)]
    public static async Task TestPipelineFatal403MapsThroughOrchestratorAsync()
    {
        var fatal403 = new ChunkDownloadFatalException(
            "Stream URL refresh budget exhausted after HTTP 403 (3/3): CDN rejected freshly issued stream URLs",
            chunkIndex: -1,
            consecutiveFailures: 4,
            reason: ChunkDownloadFailureReason.Forbidden403,
            trackId: "yt_e2e_403",
            httpStatusCode: 403);

        var source = new ThrowingReadAudioSource(fatal403);
        var decoder = new OpusDecoder(48_000, 2);
        var ring = new LockFreeRingBuffer<float>(32_768, 2);
        await using var pipeline = AudioPipelineTestHarness.Create(source, decoder, new NullAudioBackend(), ring);

        var errorTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.StartDecoding(
            new AudioPlayerOptions { UseNullBackend = true, MaxRetryAttempts = 2 },
            onTrackEnded: () => { },
            onError: ex => errorTcs.TrySetResult(ex));

        var pipelineError = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var wrappedLikeCreate = new AudioSourceException("Failed to initialize audio source", pipelineError);
        var wrappedLikeEngine = new AudioException(wrappedLikeCreate.Message, wrappedLikeCreate);

        var unwrapped = CallUnwrapException(null, wrappedLikeEngine);
        TestAssert.Equal(typeof(ChunkDownloadFatalException), unwrapped.GetType(), "403 fatal must survive pipeline/engine wrapping");
        TestAssert.Equal(
            "Error_Stream_Forbidden",
            PlaybackErrorMappingHelper.GetMessageKey(unwrapped),
            "Orchestrator must map wrapped 403 fatal to Error_Stream_Forbidden");
    }

    // --- Helpers ---

    private static StreamingConfig CreateFastStreamingConfig() => new()
    {
        MinRequestSizeBytes = 4_096,
        MaxRequestSizeBytes = 64_000,
        InitialPrebufferBytes = 128,
        StartupPrefetchBytes = 4_096,
        PreloadIntervalMs = 50,
        MaxConcurrentDownloads = 2,
        MaxNetworkRetries = 2
    };

    /// <summary>
    /// Builds a valid WebM container carrying a 19-byte OpusHead CodecPrivate and real Opus 20ms stereo frames.
    /// </summary>
    private static byte[] BuildSyntheticOpusWebM(int clusterCount)
    {
        using var ms = new MemoryStream();

        static void WriteBytes(Stream s, ReadOnlySpan<byte> bytes) => s.Write(bytes);
        static void WriteUInt16BE(Stream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            s.Write(b);
        }
        static void WriteSingleBE(Stream s, float v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteSingleBigEndian(b, v);
            s.Write(b);
        }
        static void WriteVintSize(Stream s, int size) => s.WriteByte((byte)(0x80 | size));

        // 19-byte RFC 7845 OpusHead: magic, version=1, ch=2, pre-skip=0, rate=48000, gain=0, mapping=0
        byte[] opusHead =
        [
            (byte)'O', (byte)'p', (byte)'u', (byte)'s', (byte)'H', (byte)'e', (byte)'a', (byte)'d',
            0x01, 0x02,
            0x00, 0x00,
            0x80, 0xBB, 0x00, 0x00,
            0x00, 0x00,
            0x00
        ];

        // EBML header (size 0)
        WriteBytes(ms, [0x1A, 0x45, 0xDF, 0xA3, 0x80]);

        // Segment (unknown size)
        WriteBytes(ms, [0x18, 0x53, 0x80, 0x67, 0xFF]);
        long segmentStart = ms.Position;

        // Info: TimecodeScale=1_000_000 (7B) + Duration (7B) => 14B
        WriteBytes(ms, [0x15, 0x49, 0xA9, 0x66, 0x8E]);
        WriteBytes(ms, [0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40]);
        WriteBytes(ms, [0x44, 0x89, 0x84]);
        WriteSingleBE(ms, clusterCount * 200.0f);

        // TrackEntry payload: TrackNumber(3) + TrackType(3) + CodecPrivate(2+1+19=22) + Audio(11) = 39B
        using var entry = new MemoryStream();
        WriteBytes(entry, [0xD7, 0x81, 0x01, 0x83, 0x81, 0x02]);
        WriteBytes(entry, [0x63, 0xA2]);
        WriteVintSize(entry, opusHead.Length);
        WriteBytes(entry, opusHead);
        WriteBytes(entry, [0xE1, 0x89, 0xB5, 0x84]);
        WriteSingleBE(entry, 48_000.0f);
        WriteBytes(entry, [0x9F, 0x81, 0x02]);
        byte[] entryBytes = entry.ToArray();

        // Tracks = 0x1654AE6B + size + (0xAE + size + entryBytes)
        WriteBytes(ms, [0x16, 0x54, 0xAE, 0x6B]);
        WriteVintSize(ms, 2 + entryBytes.Length);
        WriteBytes(ms, [0xAE]);
        WriteVintSize(ms, entryBytes.Length);
        WriteBytes(ms, entryBytes);

        // Cues placeholder: 5 + clusterCount * 12 bytes
        int cuesSize = clusterCount * 12;
        long cuesPos = ms.Position;
        WriteBytes(ms, new byte[5 + cuesSize]);

        long[] clusterOffsets = new long[clusterCount];
        for (int c = 0; c < clusterCount; c++)
        {
            clusterOffsets[c] = ms.Position - segmentStart;
            int tsMs = c * 200;
            // Cluster (unknown size) + Timecode (2-byte uint16 BE) + SimpleBlock (track 1, keyframe, 20ms Opus)
            WriteBytes(ms, [0x1F, 0x43, 0xB6, 0x75, 0xFF]);
            WriteBytes(ms, [0xE7, 0x82]);
            WriteUInt16BE(ms, (ushort)tsMs);
            WriteBytes(ms, [0xA3]);
            WriteVintSize(ms, 4 + ValidOpusPacket20msStereo.Length);
            WriteBytes(ms, [0x81, 0x00, 0x00, 0x80]);
            WriteBytes(ms, ValidOpusPacket20msStereo);
        }

        long endPos = ms.Position;
        ms.Position = cuesPos;
        WriteBytes(ms, [0x1C, 0x53, 0xBB, 0x6B]);
        WriteVintSize(ms, cuesSize);
        for (int c = 0; c < clusterCount; c++)
        {
            WriteBytes(ms, [0xBB, 0x8A, 0xB3, 0x82]);
            WriteUInt16BE(ms, (ushort)(c * 200));
            WriteBytes(ms, [0xB7, 0x84, 0xF1, 0x82]);
            WriteUInt16BE(ms, (ushort)clusterOffsets[c]);
        }

        ms.Position = endPos;
        return ms.ToArray();
    }

    private sealed class InMemoryRangeHttpHandler(byte[] data) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is not null)
            {
                long start = Math.Clamp(range.From ?? 0, 0, Math.Max(0, data.Length - 1));
                long end = Math.Clamp(range.To ?? (data.Length - 1), start, data.Length - 1);
                int len = (int)(end - start + 1);
                var slice = new byte[len];
                Buffer.BlockCopy(data, (int)start, slice, 0, len);

                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice),
                    RequestMessage = request
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/webm");
                return Task.FromResult(resp);
            }

            var full = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(data),
                RequestMessage = request
            };
            full.Content.Headers.ContentLength = data.Length;
            full.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/webm");
            return Task.FromResult(full);
        }
    }

    private sealed class ThrowingReadAudioSource(Exception exception) : IAudioSource
    {
        public long DurationMs => 1_000;
        public long PositionMs => 0;
        public bool CanSeek => false;
        public AudioCodec Codec => AudioCodec.Opus;
        public double BufferProgress => 0;
        public bool IsFullyBuffered => false;
        public byte[]? DecoderConfig => null;
        public int SampleRate => 48_000;
        public int Channels => 2;
        public ValueTask<bool> InitializeAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<AudioFrame?> ReadFrameAsync(CancellationToken ct = default) => ValueTask.FromException<AudioFrame?>(exception);
        public ValueTask<bool> SeekAsync(long positionMs, CancellationToken ct = default) => ValueTask.FromResult(false);
        public IReadOnlyList<(double Start, double End)> GetBufferedRanges() => [];
        public void ReleaseRamBuffers() { }
        public void CancelPendingOperations() { }
        public void SetPlaybackActive(bool active) { }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(DiscordIpcOpcode Opcode, string Json)> ReadRawFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[8];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var op = (DiscordIpcOpcode)BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        byte[] payload = new byte[len];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return (op, Encoding.UTF8.GetString(payload));
    }

    private static async Task WriteRawFrameAsync(Stream stream, DiscordIpcOpcode op, string json, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), (int)op);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ExtractNonce(string json)
    {
        const string marker = "\"nonce\":\"";
        int idx = json.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return string.Empty;
        idx += marker.Length;
        int end = json.IndexOf('"', idx);
        return end > idx ? json[idx..end] : string.Empty;
    }

    private sealed class DuplexPipeStream(Stream readStream, Stream writeStream) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writeStream.Flush();
        public override Task FlushAsync(CancellationToken ct) => writeStream.FlushAsync(ct);
        public override int Read(byte[] b, int o, int c) => readStream.Read(b, o, c);
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => readStream.ReadAsync(b, o, c, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) => readStream.ReadAsync(b, ct);
        public override long Seek(long o, SeekOrigin or) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => writeStream.Write(b, o, c);
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => writeStream.WriteAsync(b, o, c, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) => writeStream.WriteAsync(b, ct);
    }
}
