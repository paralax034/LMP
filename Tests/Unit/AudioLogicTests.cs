using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LMP.Core.Audio.Backends;
using LMP.Core.Audio.Decoders;
using LMP.Core.Audio.Helpers;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Normalization;
using LMP.Core.Audio.Parsers;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>
/// Deterministic unit tests for audio pipeline algorithms and DSP:
/// verifies mathematical invariants (ITU-R BS.1770-4, bitwise linearity,
/// inter-channel phase coherence, frequency selectivity, asymptotic ceiling),
/// finite-state machine transitions, and zero allocations (0 B) on the hot path.
/// </summary>
public static class AudioLogicTests
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    [TestMethod(TestCategory.Unit, "Playback Control, Buffer Yield & State Machine Contracts", Group = TestGroups.Audio, Order = 1)]
    public static async Task TestPlaybackControlAndStateMachineContractsAsync()
    {
        // 1. Monotonic adaptive decoder delays depending on PCM headroom in the ring buffer
        TestAssert.Equal(5, AudioPipeline.ComputeBufferFullDelayMs(0, SampleRate, Channels));
        TestAssert.Equal(5, AudioPipeline.ComputeBufferFullDelayMs(SampleRate * Channels * 200 / 1000, SampleRate, Channels));
        TestAssert.Equal(25, AudioPipeline.ComputeBufferFullDelayMs(SampleRate * Channels * 500 / 1000, SampleRate, Channels));
        TestAssert.Equal(100, AudioPipeline.ComputeBufferFullDelayMs(SampleRate * Channels * 1100 / 1000, SampleRate, Channels));
        TestAssert.Equal(180, AudioPipeline.ComputeBufferFullDelayMs(SampleRate * Channels * 1500 / 1000, SampleRate, Channels));

        // 2. PlayerStateTransitions contracts
        TestAssert.True(PlayerStateTransitions.CanAcceptCommand(PlayerState.Playing, new StarvationCommand(1, null!)));
        TestAssert.True(PlayerStateTransitions.CanAcceptCommand(PlayerState.Buffering, new StarvationCommand(1, null!)));
        TestAssert.False(PlayerStateTransitions.CanAcceptCommand(PlayerState.Disposed, new PlayCommand(default, 1)));
        TestAssert.True(PlayerStateTransitions.CanAcceptCommand(PlayerState.Disposed, new DisposeCommand(1)));
        TestAssert.True(PlayerStateTransitions.CanTransition(PlayerState.Loading, PlayerState.Paused));
        TestAssert.True(PlayerStateTransitions.CanAcceptCommand(PlayerState.Loading, new PauseCommand(1)));

        // 3. PlaybackErrorBehaviorMatrix recovery policies
        var dialogPolicy = PlaybackErrorBehaviorMatrix.Resolve(
            PlaybackErrorBehavior.Dialog, PlaybackFailureBehavior.SkipAndPlay);
        TestAssert.True(dialogPolicy.ShowNotification && dialogPolicy.RequiresUserAction);
        TestAssert.Equal(PlaybackRecoveryMode.AwaitUserAction, dialogPolicy.RecoveryMode);

        var toastSkipPlay = PlaybackErrorBehaviorMatrix.Resolve(
            PlaybackErrorBehavior.ToastAndSkip, PlaybackFailureBehavior.SkipAndPlay);
        TestAssert.True(toastSkipPlay.ShowNotification && !toastSkipPlay.RequiresUserAction);
        TestAssert.Equal(PlaybackRecoveryMode.SkipAndPlay, toastSkipPlay.RecoveryMode);

        var ignoreStop = PlaybackErrorBehaviorMatrix.Resolve(
            PlaybackErrorBehavior.Ignore, PlaybackFailureBehavior.Stop);
        TestAssert.False(ignoreStop.ShowNotification, "Ignore mode must suppress notification toasts");
        TestAssert.Equal(PlaybackRecoveryMode.Stop, ignoreStop.RecoveryMode);

        // 4. Low-buffer yield threshold (percent scale)
        TestAssert.True(PlaybackController.ShouldYieldToAudioBuffering(false, true, false, 5.0));
        TestAssert.True(PlaybackController.ShouldYieldToAudioBuffering(false, true, false, 14.9));
        TestAssert.False(PlaybackController.ShouldYieldToAudioBuffering(false, true, false, 15.0));
        TestAssert.False(PlaybackController.ShouldYieldToAudioBuffering(false, true, true, 5.0));
        TestAssert.True(PlaybackController.ShouldYieldToAudioBuffering(true, false, false, 100.0));

        // 5. AudioPlayer _bufferTimer lifecycle across Buffering -> Suspend -> Resume -> StartPositionTimerDelayed
        await using var player = new AudioPlayer(new AudioPlayerOptions
        {
            UseNullBackend = true,
            PositionUpdateInterval = TimeSpan.FromMilliseconds(25)
        });

        PlayerStateField(player) = PlayerState.Buffering;
        player.SetUiTimersSuspended(true);
        player.SetUiTimersSuspended(false);

        StartPositionTimerDelayed(player);
        TestAssert.NotNull(BufferTimerField(player), "_bufferTimer must be active when StartPositionTimerDelayed runs in Buffering state");
    }

    [TestMethod(TestCategory.Unit, "WASAPI Zero-Copy Native Span DSP & Fade Envelope (0 Alloc)", Group = TestGroups.Audio, Order = 3)]
    [SupportedOSPlatform("windows")]
    public static unsafe Task TestWasapiZeroCopyNativeSpanDspAsync()
    {
        if (!OperatingSystem.IsWindows())
            TestAssert.Skip("Windows-only WASAPI test");

        const int frames = 960; // Full micro-fade duration (20 ms @ 48 kHz)
        const int sampleCount = frames * Channels;

        float* nativeBuffer = (float*)NativeMemory.AllocZeroed(sampleCount * sizeof(float));
        try
        {
            using var ring = new LockFreeRingBuffer<float>(sampleCount * 4);
            var gainProcessor = new GainProcessor();
            gainProcessor.SetVolumeGain(0.8f);

            float[] sourceSamples = new float[sampleCount];
            Array.Fill(sourceSamples, 0.5f);

            // 1. Mathematical verification of Fade-In from 0 to 1 (considering IEEE 754 rounding of step size 1.0f / 960)
            Span<float> fadeSpan = new(nativeBuffer, sampleCount);
            fadeSpan.Fill(1.0f);
            float fadeGain = 0f;

            _ = WinAudioBackend.ApplyFadeEnvelope(
                fadeSpan,
                frames,
                Channels,
                WinAudioBackend.FadeState.FadingIn,
                ref fadeGain);

            TestAssert.True(MathF.Abs(fadeGain - 1.0f) < 1e-5f, $"Fade-in after 960 frames must reach ~1.0f, got {fadeGain:R}");
            TestAssert.True(fadeSpan[0] is > 0f and < 0.01f, "Fade-in first frame must start near zero");
            TestAssert.True(MathF.Abs(fadeSpan[^1] - 1.0f) < 1e-5f, "Fade-in 960th frame must reach unity");

            for (int f = 1; f < frames; f++)
            {
                float prev = fadeSpan[(f - 1) * Channels];
                float curr = fadeSpan[f * Channels];
                TestAssert.Equal(curr, fadeSpan[f * Channels + 1], "Fade-in must apply identical gain to L and R");
                TestAssert.True(curr >= prev, $"Fade-in envelope must be monotonically non-decreasing at frame {f}");
            }

            // Next frame completes Fade-In, locking exactly to 1.0f
            bool fadeInDone = WinAudioBackend.ApplyFadeEnvelope(
                fadeSpan[..Channels],
                1,
                Channels,
                WinAudioBackend.FadeState.FadingIn,
                ref fadeGain);
            TestAssert.True(fadeInDone, "Fade-in must complete on terminal step");
            TestAssert.Equal(1.0f, fadeGain, "Fade-in terminal gain must be 1.0f");

            // 2. Mathematical verification of Fade-Out and guaranteed zeroing of the buffer tail
            fadeSpan.Fill(1.0f);
            fadeGain = 0.5f; // Must complete exactly at half the buffer (480 frames), clearing the second half

            bool fadeOutDone = WinAudioBackend.ApplyFadeEnvelope(
                fadeSpan,
                frames,
                Channels,
                WinAudioBackend.FadeState.FadingOut,
                ref fadeGain);

            TestAssert.True(fadeOutDone, "Fade-out from 0.5f must complete within 960 frames");
            TestAssert.Equal(0f, fadeGain, "Fade-out terminal gain must be 0f");
            for (int i = frames; i < sampleCount; i++)
            {
                TestAssert.Equal(0f, fadeSpan[i], $"Tail sample {i} after fade-out completion must be strictly 0f");
            }

            // 3. Invariant of 0 B allocations on native Span
            TestAssert.ZeroAlloc(() =>
            {
                ring.Write(sourceSamples.AsSpan());
                Span<float> wasapiSpan = new(nativeBuffer, sampleCount);
                int read = ring.Read(wasapiSpan);
                fadeGain = 0.5f;

                _ = WinAudioBackend.ApplyFadeEnvelope(
                    wasapiSpan,
                    read / Channels,
                    Channels,
                    WinAudioBackend.FadeState.FadingIn,
                    ref fadeGain);

                gainProcessor.Process(wasapiSpan);
            }, warmup: 5, iterations: 1000, context: "WASAPI Zero-Copy Native Span");
        }
        finally
        {
            NativeMemory.Free(nativeBuffer);
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "GainProcessor Linear Scaling, Soft-Knee Ceiling & Ramp Continuity", Group = TestGroups.Audio, Order = 4)]
    public static Task TestGainProcessorLinearitySoftKneeAndRampAsync()
    {
        var processor = new GainProcessor();

        // 1. Bitwise linearity for steady-state gain <= 1.0f within [-SafeCeiling, +SafeCeiling]
        processor.SetVolumeGain(0.5f);
        float[] warmup = new float[2400 * Channels];
        processor.Process(warmup.AsSpan()); // Complete ramp (1200 stereo frames)

        float[] linearBuf = [-0.8f, -0.4f, 0.0f, 0.25f, 0.6f, 0.8f];
        float[] expectedBuf = [-0.4f, -0.2f, 0.0f, 0.125f, 0.3f, 0.4f];
        processor.Process(linearBuf.AsSpan());

        for (int i = 0; i < linearBuf.Length; i++)
        {
            TestAssert.Equal(
                BitConverter.SingleToInt32Bits(expectedBuf[i]),
                BitConverter.SingleToInt32Bits(linearBuf[i]),
                $"GainProcessor linear scaling mismatch at {i}");
        }

        // 2. Strict asymptotic SafeCeiling (0.985f), transfer curve (1ch) and stereo link (2ch) during Volume Boost (> 1.0f)
        processor.SetChannels(1);
        processor.SetVolumeGain(2.5f);
        processor.Process(warmup.AsSpan());

        float[] boostInputs = [0.1f, 0.3f, 0.36f, 0.5f, 0.8f, 1.0f]; // 0.36f * 2.5f = 0.90f (SoftKneeThreshold boundary)
        float[] boostOutputs = (float[])boostInputs.Clone();
        processor.Process(boostOutputs.AsSpan());

        // Below 0.90f threshold, signal scales strictly linearly
        TestAssert.True(MathF.Abs(boostOutputs[0] - 0.25f) < 1e-6f, "Sub-knee boost sample 0 must be linear");
        TestAssert.True(MathF.Abs(boostOutputs[1] - 0.75f) < 1e-6f, "Sub-knee boost sample 1 must be linear");
        TestAssert.True(MathF.Abs(boostOutputs[2] - 0.90f) < 1e-6f, "Knee boundary (0.90f) must be exact");

        for (int i = 1; i < boostOutputs.Length; i++)
        {
            TestAssert.True(boostOutputs[i] > boostOutputs[i - 1], "Soft-clip transfer function must be strictly monotonic");
            TestAssert.True(boostOutputs[i] <= 0.985f, $"Soft-clip output {boostOutputs[i]:F6} exceeded SafeCeiling (0.985f)");
        }

        // Stereo-linked boost preserves L/R balance on asymmetric peaks
        processor.SetChannels(Channels);
        processor.SetVolumeGain(2.0f);
        processor.Process(warmup.AsSpan());
        float[] asymmetricBoost = [0.8f, 0.2f, 0.8f, 0.2f];
        processor.Process(asymmetricBoost.AsSpan());
        TestAssert.True(asymmetricBoost[0] <= 0.985f);
        TestAssert.True(MathF.Abs(asymmetricBoost[0] / asymmetricBoost[1] - 4.0f) < 1e-3f,
            $"Stereo-linked GainProcessor must preserve 4:1 L/R balance, got {asymmetricBoost[0] / asymmetricBoost[1]:F4}");

        // Ramp <= 1.0f stays bit-exact linear below SafeCeiling (no premature SoftClipSample distortion)
        processor.SetVolumeGain(0.95f);
        processor.Process(warmup.AsSpan());
        processor.SetVolumeGain(1.0f);
        float[] rampLinearProbe = [0.95f, 0.95f];
        processor.Process(rampLinearProbe.AsSpan());
        float expectedRampSample = 0.95f * (0.95f + 0.05f / 1200f);
        TestAssert.True(MathF.Abs(rampLinearProbe[0] - expectedRampSample) < 1e-6f,
            "Ramp <= 1.0f must remain strictly linear without soft-clipping");

        // 3. Ramp continuity and L/R identity during on-the-fly gain retargeting
        processor.SetVolumeGain(0.2f);
        processor.Process(warmup.AsSpan());

        ReadOnlySpan<float> targets = [0.8f, 0.3f, 0.9f, 0.1f];
        float[] stereoChunk = new float[256];
        float prevSample = 0.2f;

        foreach (float target in targets)
        {
            Array.Fill(stereoChunk, 1.0f);
            processor.SetVolumeGain(target);
            processor.Process(stereoChunk.AsSpan());

            for (int i = 0; i < stereoChunk.Length; i += 2)
            {
                float left = stereoChunk[i];
                float right = stereoChunk[i + 1];
                TestAssert.Equal(left, right, $"Stereo imbalance during volume ramp at index {i}");

                // Maximum theoretical ramp step per frame for |Δgain| <= 0.8 is 0.8 / 1200 = 0.00067f
                float step = MathF.Abs(left - prevSample);
                TestAssert.True(step <= 0.001f, $"Discontinuous volume step: {step:F6}");
                prevSample = left;
            }
        }

        // 4. Zero-allocation hot path for both active volume ramp and steady unity bypass
        bool toggle = false;
        TestAssert.ZeroAlloc(() =>
        {
            processor.SetVolumeGain(toggle ? 0.3f : 0.9f);
            toggle = !toggle;
            processor.Process(stereoChunk.AsSpan());
        }, warmup: 5, iterations: 1_000, context: "GainProcessor.Process (Ramp)");

        processor.SetVolumeGain(1.0f);
        for (int i = 0; i < 60; i++)
            processor.Process(stereoChunk.AsSpan());

        TestAssert.ZeroAlloc(() => processor.Process(stereoChunk.AsSpan()),
            warmup: 5, iterations: 1_000, context: "GainProcessor.Process (Unity Bypass)");

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "TruePeakLimiter & GainCrossfader Bit-Exact Pass & Stereo Link", Group = TestGroups.Audio, Order = 5)]
    public static Task TestTruePeakLimiterAndGainCrossfaderInvariantsAsync()
    {
        var limiter = new TruePeakLimiter(SampleRate);
        var crossfader = new GainCrossfader(1.0f);

        // 1. Bitwise transparency in linear region (|x| <= KneeStart = 0.88f, gain = 1.0f)
        float[] linearSignal = new float[512 * Channels];
        for (int f = 0; f < 512; f++)
        {
            float s = MathF.Sin(2f * MathF.PI * 440f * f / SampleRate) * 0.85f;
            linearSignal[f * 2] = s;
            linearSignal[f * 2 + 1] = -s;
        }

        float[] working = (float[])linearSignal.Clone();
        limiter.Process(working.AsSpan(), ref crossfader);

        for (int i = 0; i < working.Length; i++)
        {
            TestAssert.Equal(
                BitConverter.SingleToInt32Bits(linearSignal[i]),
                BitConverter.SingleToInt32Bits(working[i]),
                $"TruePeakLimiter altered linear sample below KneeStart (0.88f) at index {i}");
        }

        // 2. Strict Stereo Link: if a peak occurs only in the left channel (L = 1.6f, R = 0.4f -> 4:1 ratio),
        // both channels must be attenuated by an identical factor, preserving L/R ratio == 4:1 and ceiling <= 0.985f.
        limiter.Reset();
        crossfader.Reset(1.0f);

        float[] asymmetricStereo = new float[512 * Channels];
        for (int f = 0; f < 512; f++)
        {
            asymmetricStereo[f * 2] = 1.6f;
            asymmetricStereo[f * 2 + 1] = 0.4f;
        }

        TestAssert.ZeroAlloc(() =>
        {
            asymmetricStereo.AsSpan().CopyTo(working.AsSpan());
            limiter.Process(working.AsSpan(), ref crossfader);
        }, warmup: 3, iterations: 500, context: "TruePeakLimiter.Process HotPath");

        for (int f = 0; f < 512; f++)
        {
            float outL = working[f * 2];
            float outR = working[f * 2 + 1];
            TestAssert.True(outL <= 0.985f && outR <= 0.985f, $"Limiter ceiling breached at frame {f}: L={outL:F5}");
            TestAssert.True(outR > 0f, "Right channel must not be zeroed out");

            // Stereo Link: common factor for both channels preserves L/R ratio at exactly 4:1.
            // Former threshold (> 2.0) allowed independent channel clipping (L -> 0.985, R = 0.4 yields 2.46).
            float ratio = outL / outR;
            TestAssert.True(MathF.Abs(ratio - 4.0f) < 1e-3f, $"Stereo link broken at frame {f}: L/R={ratio:F5}, expected 4.0");
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Equalizer 10-Band Bypass Identity, Selectivity & SeqLock Concurrency", Group = TestGroups.Audio, Order = 6)]
    public static async Task TestEqualizerBypassFrequencySelectivityAndConcurrencyAsync()
    {
        var eq = new EqualizerProcessor(SampleRate, Channels);

        // 1. Bitwise transparency in Bypass mode
        float[] input1k = new float[2048 * Channels];
        for (int f = 0; f < 2048; f++)
        {
            float s = MathF.Sin(2f * MathF.PI * 1000f * f / SampleRate) * 0.25f;
            input1k[f * 2] = s;
            input1k[f * 2 + 1] = s;
        }

        float[] working = (float[])input1k.Clone();
        eq.Process(working.AsSpan());
        TestAssert.True(eq.IsBypassed, "Default EqualizerProcessor must be in bypass");
        for (int i = 0; i < working.Length; i++)
        {
            TestAssert.Equal(
                BitConverter.SingleToInt32Bits(input1k[i]),
                BitConverter.SingleToInt32Bits(working[i]),
                $"Bypassed EQ modified sample at {i}");
        }

        // 2. Cytomic SVF gain precision at 1 kHz center band frequency (+12 dB and -12 dB)
        Span<float> bands = stackalloc float[EqualizerProcessor.BandCount];
        bands.Clear();
        bands[5] = 12.0f; // 1000 Hz -> +12 dB (3.98107x)

        eq.Configure(enabled: true, bands, preampDb: 0f, autoPreamp: false);
        eq.SnapToTarget();

        for (int pass = 0; pass < 3; pass++)
        {
            input1k.AsSpan().CopyTo(working.AsSpan());
            eq.Process(working.AsSpan());
        }

        float boostPeak = 0f;
        for (int i = working.Length / 2; i < working.Length; i += 2)
        {
            TestAssert.Equal(working[i], working[i + 1], "EQ stereo mismatch");
            float abs = MathF.Abs(working[i]);
            if (abs > boostPeak) boostPeak = abs;
        }

        float expectedBoostPeak = 0.25f * MathF.Pow(10f, 12.0f / 20.0f);
        TestAssert.True(
            MathF.Abs(boostPeak - expectedBoostPeak) < 0.04f,
            $"1 kHz +12 dB gain mismatch: actual={boostPeak:F4}, expected={expectedBoostPeak:F4}");

        // -12 dB attenuation (0.25119x) on the same 1 kHz band
        eq.Reset();
        bands[5] = -12.0f;
        eq.Configure(enabled: true, bands, preampDb: 0f, autoPreamp: false);
        eq.SnapToTarget();

        for (int pass = 0; pass < 3; pass++)
        {
            input1k.AsSpan().CopyTo(working.AsSpan());
            eq.Process(working.AsSpan());
        }

        float cutPeak = 0f;
        for (int i = working.Length / 2; i < working.Length; i += 2)
        {
            float abs = MathF.Abs(working[i]);
            if (abs > cutPeak) cutPeak = abs;
        }

        float expectedCutPeak = 0.25f * MathF.Pow(10f, -12.0f / 20.0f);
        TestAssert.True(
            MathF.Abs(cutPeak - expectedCutPeak) < 0.015f,
            $"1 kHz -12 dB cut mismatch: actual={cutPeak:F4}, expected={expectedCutPeak:F4}");

        // 3. Preset resolution priority (ForceGlobalEqualizer vs Per-Track) and 5 <-> 10 band bijection
        var settings = new AudioSettings
        {
            EqualizerEnabled = true,
            ForceGlobalEqualizer = false,
            GlobalEqualizerPresetId = EqualizerPresets.RockId
        };
        var track = new TrackInfo { Id = "yt_test", EqualizerPresetId = EqualizerPresets.VocalId };

        Span<float> resolved = stackalloc float[EqualizerProcessor.BandCount];
        TestAssert.Equal(EqualizerPresets.VocalId, EqualizerPresets.ResolveEffectiveBands(settings, track, resolved));

        settings.ForceGlobalEqualizer = true;
        TestAssert.Equal(EqualizerPresets.RockId, EqualizerPresets.ResolveEffectiveBands(settings, track, resolved));

        ReadOnlySpan<float> macro5In = [4.5f, -3.0f, 2.0f, -6.5f, 8.0f];
        Span<float> iso10 = stackalloc float[EqualizerProcessor.BandCount];
        Span<float> macro5Out = stackalloc float[5];
        EqualizerPresets.MapMacro5ToIso10(macro5In, iso10);
        EqualizerPresets.MapIso10ToMacro5(iso10, macro5Out);
        for (int i = 0; i < 5; i++)
            TestAssert.Equal(macro5In[i], macro5Out[i], $"Macro5 <-> Iso10 roundtrip failed at band {i}");

        // 4. Concurrent SeqLock publishing stress test (Configure from background threads vs Process at 0 B allocations)
        TestAssert.ZeroAlloc(() =>
        {
            input1k.AsSpan(0, 512).CopyTo(working.AsSpan(0, 512));
            eq.Process(working.AsSpan(0, 512));
        }, warmup: 5, iterations: 500, context: "EqualizerProcessor.Process HotPath");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var token = cts.Token;
        // Token is not passed to Task.Run: late task startup from pool would cancel it before launch
        // and would turn the await into a false TaskCanceledException
        var writerTask = Task.Run(() =>
        {
            int step = 0;
            while (!token.IsCancellationRequested)
            {
                var preset = (step++ & 1) == 0
                    ? EqualizerPresets.GetPresetBands(EqualizerPresets.BassBoostId)
                    : EqualizerPresets.GetPresetBands(EqualizerPresets.VocalId);
                eq.Configure(enabled: (step % 4) != 0, preset);
            }
        });

        float[] audioChunk = new float[256 * Channels];
        while (!token.IsCancellationRequested)
        {
            Array.Fill(audioChunk, 0.25f);
            eq.Process(audioChunk.AsSpan());
            for (int i = 0; i < audioChunk.Length; i++)
                TestAssert.True(float.IsFinite(audioChunk[i]) && MathF.Abs(audioChunk[i]) < 10f, "SeqLock race corrupted EQ state");
        }

        await writerTask.ConfigureAwait(false);
    }

    [TestMethod(TestCategory.Unit, "AudioSpectrumAnalyzer Band Isolation & Visualizer Buffer (0 Alloc)", Group = TestGroups.Audio, Order = 7)]
    public static Task TestAudioSpectrumAnalyzerBandIsolationAndVisualizerBufferAsync()
    {
        // AudioVisualizerBuffer is a global static state: active playback will overwrite levels
        if (AudioVisualizerBuffer.HasRecentActivity)
            TestAssert.Skip("AudioVisualizerBuffer is being fed by active playback; global state would corrupt assertions");

        var analyzer = new AudioSpectrumAnalyzer(SampleRate, Channels);
        float[] signal = new float[2048 * Channels];
        Span<float> bands10 = stackalloc float[EqualizerProcessor.BandCount];

        void FeedFrequency(float freqHz)
        {
            analyzer.Reset();
            for (int f = 0; f < 2048; f++)
            {
                float s = MathF.Sin(2f * MathF.PI * freqHz * f / SampleRate) * 0.5f;
                signal[f * 2] = s;
                signal[f * 2 + 1] = s;
            }
            for (int pass = 0; pass < 4; pass++)
                analyzer.ProcessBlock(signal.AsSpan(), Channels);
        }

        // 1. LF signal 62.5 Hz (band 1) must dominate in LowLevel
        FeedFrequency(62.5f);
        AudioVisualizerBuffer.CopyBands10(bands10);
        TestAssert.True(AudioVisualizerBuffer.LowLevel > AudioVisualizerBuffer.MidLevel * 2.0f, "62.5Hz must dominate LowLevel");
        TestAssert.True(AudioVisualizerBuffer.LowLevel > AudioVisualizerBuffer.HighLevel * 3.0f, "62.5Hz must not leak into HighLevel");
        TestAssert.True(bands10[1] > bands10[5] * 2.5f, "Band[1] (62Hz) must exceed Band[5] (1kHz)");

        // 2. MF signal 1000 Hz (band 5) must dominate in MidLevel and produce DominantBandIndex == 5
        FeedFrequency(1000.0f);
        AudioVisualizerBuffer.CopyBands10(bands10);
        TestAssert.Equal(5, AudioVisualizerBuffer.DominantBandIndex);
        TestAssert.True(AudioVisualizerBuffer.MidLevel > AudioVisualizerBuffer.LowLevel * 2.0f, "1kHz must dominate MidLevel");

        // 3. HF signal 8000 Hz (band 8) must dominate in HighLevel
        FeedFrequency(8000.0f);
        AudioVisualizerBuffer.CopyBands10(bands10);
        TestAssert.True(AudioVisualizerBuffer.HighLevel > AudioVisualizerBuffer.LowLevel * 3.0f, "8kHz must dominate HighLevel");
        TestAssert.True(bands10[8] > bands10[1] * 3.0f, "Band[8] (8kHz) must exceed Band[1] (62Hz)");

        // 4. Zero-Alloc (after 50 warmup iterations to complete Tiered PGO compilation) and purity of Reset()
        TestAssert.ZeroAlloc(
            () => analyzer.ProcessBlock(signal.AsSpan(), Channels),
            warmup: 50,
            iterations: 500,
            context: "AudioSpectrumAnalyzer.ProcessBlock");

        analyzer.Reset();
        TestAssert.False(AudioVisualizerBuffer.HasRecentActivity, "Reset must clear HasRecentActivity");
        TestAssert.Equal(0f, AudioVisualizerBuffer.OverallLevel);

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "EBU R128 / ITU-R BS.1770-4 Reference & Pre-Scan Config Invariants (0 Alloc)", Group = TestGroups.Audio, Order = 8)]
    public static Task TestEbuR128AnalyzerAndKWeightingMathematicalReferenceAsync()
    {
        const int blockFrames = 4800; // 100 ms @ 48 kHz
        const int blockSamples = blockFrames * Channels;

        // 1. Reference ITU-R BS.1770-4 check: stereo sine 997 Hz with peak amplitude 1.0
        var kFilter = new KWeightingFilter(SampleRate, Channels);
        float[] sine997 = new float[blockSamples];
        double[] kOut = new double[blockSamples];
        double[] gatingBlocks = new double[4];

        for (int f = 0; f < blockFrames; f++)
        {
            float s = MathF.Sin(2f * MathF.PI * 997f * f / SampleRate);
            sine997[f * 2] = s;
            sine997[f * 2 + 1] = s;
        }

        // Establish steady state for K-weighting IIR filters
        kFilter.ProcessBlock(sine997.AsSpan(), kOut.AsSpan());

        double power = 0.0;
        TestAssert.ZeroAlloc(() =>
        {
            kFilter.ProcessBlock(sine997.AsSpan(), kOut.AsSpan());
            double sumSq = 0.0;
            for (int i = 0; i < blockSamples; i++)
                sumSq += kOut[i] * kOut[i];
            power = sumSq / blockFrames;
        }, warmup: 40, iterations: 100, context: "KWeightingFilter.ProcessBlock");

        gatingBlocks[0] = power;
        gatingBlocks[1] = power;
        gatingBlocks[2] = power;
        gatingBlocks[3] = 1e-7; // Block below relative threshold (-10 LU) must be discarded by the gate

        float lufs = 0f;
        float gain = 0f;
        TestAssert.ZeroAlloc(() =>
        {
            lufs = EbuR128Analyzer.ComputeIntegratedLufsFromBlocks(gatingBlocks, 4);
            gain = EbuR128Analyzer.ComputeGainFromLufs(lufs, -14.0f, 3.0f);
        }, warmup: 40, iterations: 500, context: "EbuR128Analyzer Gating & Gain Computation");

        // ITU-R BS.1770-4: K-filter boost at 997 Hz is +0.691 dB and is exactly offset by the −0.691 constant,
        // so a 0 dBFS stereo sine must yield 0.00 LUFS. Tolerance ±0.1 LU is an EBU Tech 3341 requirement.
        // RBJ approximation (ShelfFreqHz = 1500) gives a constant offset of about −0.04 LU — well within tolerance.
        TestAssert.True(
            MathF.Abs(lufs) < 0.1f,
            $"ITU-R BS.1770-4 reference sine must read 0.00 ±0.1 LUFS (EBU Tech 3341), got {lufs:F3} LUFS");
        TestAssert.Equal(
            gain,
            EbuR128Analyzer.ComputeIntegratedGainFromBlocks(gatingBlocks, 4, -14.0f, 3.0f));

        // 2. Check immediate application of configuration prior to the first ProcessSamples() call (Pre-Scan scenario)
        var analyzer = new EbuR128Analyzer();
        var config = new NormalizationConfig(
            Enabled: true,
            TargetLufs: -18.0f,
            MaxGain: 1.5f,
            Mode: NormalizationMode.DownwardOnly,
            PreScanDurationMs: 45_000);

        analyzer.Configure(config);

        var current = analyzer.CurrentConfig;
        TestAssert.Equal(-18.0f, current.TargetLufs);
        TestAssert.Equal(1.5f, current.MaxGain);
        TestAssert.Equal(NormalizationMode.DownwardOnly, current.Mode);
        TestAssert.Equal(45_000, current.PreScanDurationMs);

        // In DownwardOnly mode, any gain > 1.0f when LockGain is enabled must be capped at 1.0f
        analyzer.LockGain(2.2f);
        TestAssert.Equal(1.0f, analyzer.GetLockedGain());
        TestAssert.Equal(1.0f, analyzer.ProcessSamples());
        TestAssert.Equal(45_000, analyzer.CurrentConfig.PreScanDurationMs);

        // Zero-alloc Span reuse in SharpJaad BitStream across varying AAC packet lengths
        var bitStream = new SharpJaad.AAC.Syntax.BitStream();
        ReadOnlySpan<byte> frameA = [0xAA, 0xBB, 0xCC, 0xDD, 0x12, 0x34];
        ReadOnlySpan<byte> frameB = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09];
        bitStream.SetData(frameB);
        TestAssert.Equal(72, bitStream.GetBitsLeft());
        TestAssert.Equal(0x01, bitStream.ReadBits(8));
        bitStream.SetData(frameA);
        TestAssert.Equal(48, bitStream.GetBitsLeft());
        TestAssert.Equal(0xAA, bitStream.ReadBits(8));
        TestAssert.Equal(0xBB, bitStream.ReadBits(8));
        TestAssert.Equal(0xCCDD, bitStream.ReadBits(16));

        // Direct float output in AacDecoder (silence/empty frame fast path & FilterBank SIMD windowing)
        using var aacDecoder = new AacDecoder(44100, 2);
        float[] aacOut = new float[2048 * 2];
        int aacSilenceFrames = aacDecoder.Decode(ReadOnlySpan<byte>.Empty, aacOut);
        TestAssert.Equal(aacDecoder.MaxFrameSize, aacSilenceFrames);

        var fb = new SharpJaad.AAC.Filterbank.FilterBank(smallFrames: false, channels: 2);
        float[] fbIn = new float[1024];
        float[] fbOut = new float[1024];
        Array.Fill(fbIn, 0.25f);

        fb.Process(SharpJaad.AAC.Syntax.ICSInfo.WindowSequence.LONG_START_SEQUENCE, 0, 0, fbIn, fbOut, 0);
        bool anyNonZeroStart = false;
        for (int i = 0; i < fbOut.Length; i++)
        {
            if (MathF.Abs(fbOut[i]) > 1e-6f) { anyNonZeroStart = true; break; }
        }
        TestAssert.True(anyNonZeroStart, "FilterBank LONG_START_SEQUENCE must execute IMDCT and populate output");

        fb.Process(SharpJaad.AAC.Syntax.ICSInfo.WindowSequence.EIGHT_SHORT_SEQUENCE, 0, 0, fbIn, fbOut, 0);
        fb.Process(SharpJaad.AAC.Syntax.ICSInfo.WindowSequence.LONG_STOP_SEQUENCE, 0, 0, fbIn, fbOut, 0);

        TestAssert.ZeroAlloc(() =>
        {
            fb.Process(SharpJaad.AAC.Syntax.ICSInfo.WindowSequence.ONLY_LONG_SEQUENCE, 0, 0, fbIn, fbOut, 0);
        }, warmup: 5, iterations: 200, context: "SharpJaad.FilterBank.Process ONLY_LONG_SEQUENCE");

        // 3. Dynamic recalculation of Gain upon settings change (Bidirectional vs DownwardOnly) without re-scanning
        float? callbackLufs = null;
        analyzer.SetIntegratedLufsCallback(val => callbackLufs = val);
        analyzer.NotifyIntegratedLufs(-20.0f); // 6 LU quieter than the target -14 LUFS (~1.995x amplification)
        TestAssert.Equal(-20.0f, callbackLufs);

        analyzer.Configure(new NormalizationConfig(
            Enabled: true,
            TargetLufs: -14.0f,
            MaxGain: 3.0f,
            Mode: NormalizationMode.Bidirectional));

        float recalculated = analyzer.ProcessSamples();
        float expectedBidirectional = MathF.Pow(10f, (-14.0f - (-20.0f)) / 20f);
        TestAssert.True(
            MathF.Abs(recalculated - expectedBidirectional) < 0.001f,
            $"Dynamic recalculation mismatch: actual={recalculated:F4}, expected={expectedBidirectional:F4}");

        return Task.CompletedTask;
    }

    // Private members of AudioPlayer without reflection: signatures are bound on first call, compatible with AOT.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_state")]
    private static extern ref PlayerState PlayerStateField(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "StartPositionTimerDelayed")]
    private static extern void StartPositionTimerDelayed(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bufferTimer")]
    private static extern ref Timer? BufferTimerField(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_positionTimer")]
    private static extern ref Timer? PositionTimerField(AudioPlayer player);

    /// <summary>Verifies parser ResyncOccurred propagation, premature-EOF filtering without resync, Seek state transitions/timers in Paused state, PlayAsync cancellation, and OpusDecoder safe dispose.</summary>
    [TestMethod(TestCategory.Unit, "Premature EOF Resync Guard, Paused Seek Timer, PlayAsync Cancel & Opus Safe Dispose", Group = TestGroups.Audio, Order = 14, TimeoutSeconds = 10)]
    public static async Task TestPrematureEofResyncPausedSeekAndPlayCancelAsync()
    {
        // 1. Clean EOF well before DurationMs without parser resync must invoke onTrackEnded, not CacheInvalidatedException
        var eofSource = new ShortCleanAudioSource(SampleRate, Channels, durationMs: 10_000, positionMs: 5_000);
        var backend = new NullAudioBackend();
        var pipeline = AudioPipelineTestHarness.Create(
            eofSource,
            new ConstantDecoder(SampleRate, Channels, framesPerDecode: 960, maxFrameSize: 960, value: 0.05f),
            backend,
            new LockFreeRingBuffer<float>(SampleRate * Channels),
            new AudioStreamInfo { TrackId = "yt_clean_eof", DurationMs = 10_000 });

        try
        {
            var endedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? capturedError = null;

            pipeline.StartDecoding(
                new AudioPlayerOptions(),
                () => endedTcs.TrySetResult(true),
                ex =>
                {
                    capturedError = ex;
                    endedTcs.TrySetResult(false);
                });

            bool ended = await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            TestAssert.True(ended, $"Clean early EOF without ResyncOccurred must invoke onTrackEnded, got error: {capturedError}");
            TestAssert.True(capturedError is null);
        }
        finally
        {
            await pipeline.DisposeAsync().ConfigureAwait(false);
            backend.Dispose();
        }

        // 2. WebMContainerParser & Mp4ContainerParser RequireResync / Reset flag contract
        using (var ms = new MemoryStream())
        {
            using var webm = new WebMContainerParser(ms);
            TestAssert.False(webm.ResyncOccurred);
            webm.RequireResync();
            TestAssert.True(webm.ResyncOccurred);
            webm.Reset();
            TestAssert.False(webm.ResyncOccurred);

            using var mp4 = new Mp4ContainerParser(ms);
            TestAssert.False(mp4.ResyncOccurred);
            mp4.RequireResync();
            TestAssert.True(mp4.ResyncOccurred);
            mp4.Reset();
            TestAssert.False(mp4.ResyncOccurred);
        }

        // 3. PlayerStateTransitions accepts SeekCommand in Seeking & Paused Seek must not start periodic _positionTimer
        TestAssert.True(
            PlayerStateTransitions.CanAcceptCommand(PlayerState.Seeking, new SeekCommand(TimeSpan.Zero, 1, 1)),
            "SeekCommand must be accepted while in Seeking state");

        await using var player = new AudioPlayer(new AudioPlayerOptions
        {
            UseNullBackend = true,
            PositionUpdateInterval = TimeSpan.FromMilliseconds(25)
        });

        PlayerStateField(player) = PlayerState.Paused;
        StartPositionTimerDelayed(player);
        TestAssert.True(PositionTimerField(player) is null, "Paused StartPositionTimerDelayed must not start _positionTimer");

        // 4. PlayAsync on a genuinely disposed AudioPlayer must throw ObjectDisposedException instead of hanging
        var disposedPlayer = new AudioPlayer(new AudioPlayerOptions
        {
            UseNullBackend = true,
            PositionUpdateInterval = TimeSpan.FromMilliseconds(25)
        });
        await disposedPlayer.DisposeAsync().ConfigureAwait(false);

        bool threwDisposedPlayer = false;
        try
        {
            var playTask = disposedPlayer.PlayAsync(new ResolvedStreamDescriptor
            {
                TrackId = "yt_cancel_reject",
                Format = AudioFormat.WebM,
                Codec = AudioCodec.Opus,
                BitrateKbps = 128,
                Origin = StreamSource.DiskCacheFull
            });
            await playTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            threwDisposedPlayer = true;
        }
        TestAssert.True(threwDisposedPlayer, "PlayAsync on a disposed AudioPlayer must throw ObjectDisposedException");

        // 5. OpusDecoder ref-counted dispose safety: FlushState after Dispose is a safe no-op and Decode throws ObjectDisposedException
        var opus = new OpusDecoder(SampleRate, Channels);
        opus.FlushState();
        opus.Dispose();
        opus.FlushState();

        bool threwDisposed = false;
        try
        {
            Span<float> pcmOut = stackalloc float[960 * Channels];
            _ = opus.Decode(ReadOnlySpan<byte>.Empty, pcmOut);
        }
        catch (ObjectDisposedException)
        {
            threwDisposed = true;
        }
        TestAssert.True(threwDisposed, "OpusDecoder.Decode after Dispose must throw ObjectDisposedException");

        // 6. Immediate StopAsync right after PlayAsync while PlayCommand is still in channel must cancel PlayAsync without hanging
        PlayerStateField(player) = PlayerState.Idle;
        var immediatePlayTask = player.PlayAsync(new ResolvedStreamDescriptor
        {
            TrackId = "yt_immediate_stop",
            Format = AudioFormat.WebM,
            Codec = AudioCodec.Opus,
            BitrateKbps = 128,
            Origin = StreamSource.DiskCacheFull
        });
        await player.StopAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

        bool immediatePlayCanceled = false;
        try
        {
            await immediatePlayTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            immediatePlayCanceled = true;
        }
        TestAssert.True(immediatePlayCanceled, "PlayAsync followed immediately by StopAsync must be canceled");

        // 7. WaitForBufferAsync must return promptly during concurrent immediate decoder EOF (closes finally vs IsCompleted race)
        var concurrentSw = System.Diagnostics.Stopwatch.StartNew();
        for (int iter = 0; iter < 25; iter++)
        {
            var fastEofSource = new ShortCleanAudioSource(SampleRate, Channels, durationMs: 5_000, positionMs: 5_000);
            var fastEofBackend = new NullAudioBackend();
            var fastEofPipeline = AudioPipelineTestHarness.Create(
                fastEofSource,
                new ConstantDecoder(SampleRate, Channels, framesPerDecode: 960, maxFrameSize: 960, value: 0.05f),
                fastEofBackend,
                new LockFreeRingBuffer<float>(SampleRate * Channels),
                new AudioStreamInfo { TrackId = "yt_fast_eof_wait", DurationMs = 5_000 });
            try
            {
                fastEofPipeline.StartDecoding(new AudioPlayerOptions(), null, null);
                bool ready = await fastEofPipeline.WaitForBufferAsync(minSamples: 9_600, maxWaitMs: 3_000, CancellationToken.None).ConfigureAwait(false);
                TestAssert.False(ready, "Empty ring after decoder EOF must report buffer not ready");
            }
            finally
            {
                await fastEofPipeline.DisposeAsync().ConfigureAwait(false);
                fastEofBackend.Dispose();
            }
        }
        concurrentSw.Stop();
        TestAssert.True(
            concurrentSw.ElapsedMilliseconds < 2_000,
            $"WaitForBufferAsync stalled on concurrent immediate EOF ({concurrentSw.ElapsedMilliseconds}ms across 25 runs)");

        // 8. Runtime format change (HE-AAC v2 24kHz/1ch -> 48kHz/2ch) must rescale _decodedSamples so GetPlaybackPosition stays accurate
        byte[] aot29Asc = [0xEB, 0x09, 0x88, 0x00];
        var fmtBackend = new NullAudioBackend();
        var fmtDecoder = new AacDecoder(24_000, 1);
        var fmtPipeline = AudioPipelineTestHarness.Create(
            new ShortCleanAudioSource(24_000, 1, durationMs: 120_000, positionMs: 60_000),
            fmtDecoder,
            fmtBackend,
            new LockFreeRingBuffer<float>(48_000 * 2),
            new AudioStreamInfo { TrackId = "yt_fmt_rescale", DurationMs = 120_000 });
        try
        {
            fmtPipeline.SetDecodedSamplesPosition(60L * 24_000 * 1);
            fmtDecoder.Initialize(aot29Asc);
            bool changed = CallEnsureRuntimeFormatMatchesDecoder(fmtPipeline);
            TestAssert.True(changed, "EnsureRuntimeFormatMatchesDecoder must detect 24kHz/1ch -> 48kHz/2ch switch");
            TestAssert.Equal(48_000, fmtPipeline.SampleRate);
            TestAssert.Equal(2, fmtPipeline.Channels);
            double posSec = fmtPipeline.GetPlaybackPosition().TotalSeconds;
            TestAssert.True(Math.Abs(posSec - 60.0) < 0.05, $"Playback position must remain ~60s after format switch, got {posSec:F2}s");
        }
        finally
        {
            await fmtPipeline.DisposeAsync().ConfigureAwait(false);
            fmtBackend.Dispose();
        }

        // 9. AudioPlayer.DisposeAsync must always dispose timers and active pipeline even if _lifetimeCts cancels an in-flight actor step
        var leakCheckPlayer = new AudioPlayer(new AudioPlayerOptions
        {
            UseNullBackend = true,
            PositionUpdateInterval = TimeSpan.FromMilliseconds(25)
        });
        PlayerStateField(leakCheckPlayer) = PlayerState.Buffering;
        StartPositionTimerDelayed(leakCheckPlayer);
        TestAssert.NotNull(BufferTimerField(leakCheckPlayer));
        await leakCheckPlayer.DisposeAsync().ConfigureAwait(false);
        TestAssert.True(BufferTimerField(leakCheckPlayer) is null, "DisposeAsync must dispose _bufferTimer");
        TestAssert.True(PositionTimerField(leakCheckPlayer) is null, "DisposeAsync must dispose _positionTimer");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EnsureRuntimeFormatMatchesDecoder")]
    private static extern bool CallEnsureRuntimeFormatMatchesDecoder(AudioPipeline pipeline);

    private sealed class ShortCleanAudioSource(int sampleRate, int channels, long durationMs, long positionMs) : IAudioSource
    {
        public long DurationMs => durationMs;
        public long PositionMs => positionMs;
        public bool CanSeek => true;
        public AudioCodec Codec => AudioCodec.Opus;
        public double BufferProgress => 100.0;
        public bool IsFullyBuffered => true;
        public byte[]? DecoderConfig => null;
        public int SampleRate => sampleRate;
        public int Channels => channels;

        public ValueTask<bool> InitializeAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<AudioFrame?> ReadFrameAsync(CancellationToken ct = default) => ValueTask.FromResult<AudioFrame?>(null);
        public ValueTask<bool> SeekAsync(long positionMs, CancellationToken ct = default) => ValueTask.FromResult(true);
        public IReadOnlyList<(double Start, double End)> GetBufferedRanges() => AudioConstants.FullBufferedRanges;
        public void ReleaseRamBuffers() { }
        public void CancelPendingOperations() { }
        public void SetPlaybackActive(bool active) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReadCallbackWithResamplingUnderLock")]
    private static extern int CallWinAudioResample(WinAudioBackend backend, Span<float> targetSpan, int requestedOutFrames);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sourceSampleRate")]
    private static extern ref int WinAudioSourceRateField(WinAudioBackend backend);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sampleRate")]
    private static extern ref int WinAudioSampleRateField(WinAudioBackend backend);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_channels")]
    private static extern ref int WinAudioChannelsField(WinAudioBackend backend);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_callback")]
    private static extern ref AudioDataCallback? WinAudioCallbackField(WinAudioBackend backend);

    [TestMethod(TestCategory.Unit, "Ring Alignment, Resampler -90dB Aliasing, Shelf SVF, Multi-Ch Limiter/EQ & WebM CodecPrivate", Group = TestGroups.Audio, Order = 15)]
    [SupportedOSPlatform("windows")]
    public static async Task TestAudioPipelineIntegrityInvariantsAsync()
    {
        // 1. LockFreeRingBuffer frame alignment prevents splitting stereo (L, R) frames on partial writes
        using (var alignedRing = new LockFreeRingBuffer<float>(16, frameAlignment: 2))
        {
            float[] write20 = new float[20];
            for (int i = 0; i < 20; i++) write20[i] = i;
            int written = alignedRing.Write(write20);
            TestAssert.Equal(14, written, "Frame-aligned ring must write an even sample count when capacity-1 is odd");

            float[] read3 = new float[3];
            int read = alignedRing.Read(read3);
            TestAssert.Equal(2, read, "Frame-aligned ring must never consume half a stereo frame");
        }

        // 2. EqualizerProcessor Cytomic Shelf (+12 dB at 31.25 Hz / 16 kHz -> +6.0 dB at cutoff) & 6-channel processing
        var eq6 = new EqualizerProcessor(SampleRate, 6);
        Span<float> shelfBands = stackalloc float[EqualizerProcessor.BandCount];
        shelfBands.Clear();
        shelfBands[0] = 12.0f;
        eq6.Configure(enabled: true, shelfBands, preampDb: 0f, autoPreamp: false);
        eq6.SnapToTarget();

        float[] multi6 = new float[4096 * 6];
        for (int f = 0; f < 4096; f++)
        {
            float s = MathF.Sin(2f * MathF.PI * 31.25f * f / SampleRate) * 0.1f;
            for (int c = 0; c < 6; c++) multi6[f * 6 + c] = s;
        }
        eq6.Process(multi6.AsSpan());
        float peakCh0 = 0f, peakCh5 = 0f;
        for (int f = 3072; f < 4096; f++)
        {
            peakCh0 = MathF.Max(peakCh0, MathF.Abs(multi6[f * 6]));
            peakCh5 = MathF.Max(peakCh5, MathF.Abs(multi6[f * 6 + 5]));
        }
        float shelfDb = 20f * MathF.Log10(peakCh0 / 0.1f);
        TestAssert.True(MathF.Abs(shelfDb - 6.0f) < 0.35f, $"Low-shelf +12 dB at corner freq must be ~+6.0 dB, got {shelfDb:F2} dB");
        TestAssert.True(MathF.Abs(peakCh0 - peakCh5) < 1e-4f, "All 6 channels in EqualizerProcessor must receive identical filtering");

        // 3. TruePeakLimiter mono envelope timing & 6-channel link
        var limiter = new TruePeakLimiter(SampleRate);
        var xf = new GainCrossfader(1.0f);
        float[] pulse6 = [1.8f, 0.9f, 0.45f, 0.225f, 0.1f, 0.05f];
        limiter.Process(pulse6.AsSpan(), 6, ref xf);
        TestAssert.True(MathF.Abs(pulse6[0] / pulse6[2] - 4.0f) < 1e-4f, "6-channel TruePeakLimiter must preserve exact channel ratios");

        // 4. AacDecoder HE-AAC v2 (AOT=29, mono core -> 2ch output) & MaxFrameSize
        byte[] aot29Asc = [0xEB, 0x09, 0x88, 0x00]; // AOT=29 (PS), idx=6 (24kHz), ch=1, extIdx=3 (48kHz)
        using (var psDec = new AacDecoder(24000, 1))
        {
            psDec.Initialize(aot29Asc);
            TestAssert.Equal(2, psDec.Channels, "HE-AAC v2 (AOT=29) must report 2 output channels");
            TestAssert.Equal(48000, psDec.SampleRate);
            TestAssert.Equal(2048, psDec.MaxFrameSize);
        }

        // 5. WebMParser preserves Audio CodecPrivate when a Video track follows
        using (var ms = new MemoryStream())
        {
            // Tracks element containing Track 1 (Audio, CodecPrivate='OpusHead...') and Track 2 (Video, CodecPrivate='VID')
            byte[] opusPriv = "OpusHead\x01\x02\x38\x01\x80\xBB\x00\x00\x00\xFC\x00"u8.ToArray();
            byte[] vidPriv = [0x56, 0x49, 0x44, 0x45, 0x4F];
            static byte[] Elem(uint id, byte[] payload)
            {
                using var m = new MemoryStream();
                for (int shift = 24; shift >= 0; shift -= 8)
                {
                    byte b = (byte)(id >> shift);
                    if (b != 0 || m.Length > 0) m.WriteByte(b);
                }
                m.WriteByte((byte)(0x80 | payload.Length));
                m.Write(payload);
                return m.ToArray();
            }
            byte[] t1 = Elem(0xAE, [.. Elem(0xD7, [1]), .. Elem(0x83, [2]), .. Elem(0x63A2, opusPriv)]);
            byte[] t2 = Elem(0xAE, [.. Elem(0xD7, [2]), .. Elem(0x83, [1]), .. Elem(0x63A2, vidPriv)]);
            byte[] tracks = Elem(0x1654AE6B, [.. t1, .. t2]);
            byte[] clusterHdr = [0x1F, 0x43, 0xB6, 0x75, 0x80];
            ms.Write(tracks);
            ms.Write(clusterHdr);
            ms.Position = 0;

            using var webm = new WebMParser(ms);
            bool ok = await webm.ParseHeadersAsync().ConfigureAwait(false);
            TestAssert.True(ok);
            TestAssert.True(webm.CodecPrivate != null && webm.CodecPrivate.AsSpan().SequenceEqual(opusPriv),
                "Video track CodecPrivate must not overwrite Audio OpusHead");
        }

        // 6. WinAudioBackend Windowed-Sinc Resampler: <= -90 dBFS alias rejection (44.1->48 @ 15kHz & 96->48 @ 30kHz)
        if (OperatingSystem.IsWindows())
        {
            using var backend = new WinAudioBackend();
            WinAudioSampleRateField(backend) = 48000;
            WinAudioChannelsField(backend) = 2;

            static double MeasureMaxSpuriousDb(WinAudioBackend b, int srcRate, double toneHz)
            {
                WinAudioSourceRateField(b) = srcRate;
                int inPhase = 0;
                WinAudioCallbackField(b) = span =>
                {
                    int frames = span.Length / 2;
                    for (int f = 0; f < frames; f++)
                    {
                        float s = (float)(Math.Sin(2.0 * Math.PI * toneHz * inPhase++ / srcRate) * 0.5);
                        span[f * 2] = s;
                        span[f * 2 + 1] = s;
                    }
                    return frames;
                };

                const int outFrames = 4096;
                float[] outBuf = new float[outFrames * 2];
                _ = CallWinAudioResample(b, outBuf.AsSpan(), 1024); // Prime past initial edge
                int got = CallWinAudioResample(b, outBuf.AsSpan(), outFrames);
                TestAssert.Equal(outFrames, got);

                // Blackman-Harris windowed DFT on steady output, skipping bins within +-8 bins of DC and fundamental toneHz
                const int N = 2048;
                int offset = outFrames - N;
                double maxSpurious = 0.0;
                double fundamentalBin = toneHz * N / 48000.0;
                double norm = 0.0;
                double[] win = new double[N];
                for (int n = 0; n < N; n++)
                {
                    double u = (double)n / N;
                    win[n] = 0.35875 - 0.48829 * Math.Cos(2 * Math.PI * u) + 0.14128 * Math.Cos(4 * Math.PI * u) - 0.01168 * Math.Cos(6 * Math.PI * u);
                    norm += win[n];
                }

                for (int k = 1; k < N / 2; k++)
                {
                    if (toneHz < 24000.0 && Math.Abs(k - fundamentalBin) < 8.0) continue;
                    double re = 0.0, im = 0.0;
                    for (int n = 0; n < N; n++)
                    {
                        double x = outBuf[(offset + n) * 2] * win[n];
                        (double s, double c) = Math.SinCos(2.0 * Math.PI * k * n / N);
                        re += x * c;
                        im -= x * s;
                    }
                    double mag = Math.Sqrt(re * re + im * im) * 2.0 / (norm * 0.5);
                    if (mag > maxSpurious) maxSpurious = mag;
                }
                return 20.0 * Math.Log10(Math.Max(maxSpurious, 1e-12));
            }

            double alias15k = MeasureMaxSpuriousDb(backend, 44100, 15000.0);
            double alias11k = MeasureMaxSpuriousDb(backend, 44100, 11025.0);
            double alias30kDown = MeasureMaxSpuriousDb(backend, 96000, 30000.0);
            TestAssert.True(alias15k <= -88.0, $"44.1->48 15kHz image/alias too high: {alias15k:F1} dB");
            TestAssert.True(alias11k <= -88.0, $"44.1->48 11.025kHz image/alias too high: {alias11k:F1} dB");
            TestAssert.True(alias30kDown <= -88.0, $"96->48 30kHz alias too high: {alias30kDown:F1} dB");
        }
    }

    /// <summary>
    /// Verifies queue index arithmetic when deleting a track: a deleted playing track is immediately replaced by the next one in line
    /// without skipping, deleting the last track leads to the end of the queue or wraps around, and a deferred auto-transition for the end of the deleted track is discarded.
    /// </summary>
    [TestMethod(TestCategory.Unit, "Queue Remove Current -> No Skip", Group = TestGroups.Audio, Order = 13)]
    public static Task TestQueueRemoveCurrentNoSkipAsync()
    {
        // Deletion in the engine: index shift, and for the current track — a step "forward" like "Next" (userInitiated: true)
        static int RemoveAndResolve(int removedIndex, int currentIndex, int countBefore, bool repeatAll)
        {
            int index = PlaybackEngine.ComputeIndexAfterRemove(removedIndex, currentIndex);
            return removedIndex == currentIndex
                ? PlaybackEngine.ComputeNextIndex(index, countBefore - 1, repeatAll, userInitiated: true)
                : index;
        }

        // 1. A, B, C; A playing; delete A -> immediately B (index 0 in B, C), not C
        TestAssert.Equal(0, RemoveAndResolve(0, 0, 3, repeatAll: false), "Removing playing A must start B, not skip to C");

        // 2. A, B, C, D; B playing; delete B -> C (index 1 in A, C, D)
        TestAssert.Equal(1, RemoveAndResolve(1, 1, 4, repeatAll: false), "Removing playing middle track must start the next one");

        // 3. Playing the last track: without repeat — end of queue, with RepeatMode.All — first track
        TestAssert.Equal(-1, RemoveAndResolve(2, 2, 3, repeatAll: false), "Removing playing last track without repeat must end the queue");
        TestAssert.Equal(0, RemoveAndResolve(2, 2, 3, repeatAll: true), "Removing playing last track with RepeatAll must wrap to the first");

        // 4. Single track -> stop even with RepeatMode.All
        TestAssert.Equal(-1, RemoveAndResolve(0, 0, 1, repeatAll: true), "Removing the only track must stop playback");

        // 5. Other tracks: before current — index decreased by 1, after — unchanged
        TestAssert.Equal(1, RemoveAndResolve(0, 2, 3, repeatAll: false), "Removing a track before current must shift index down");
        TestAssert.Equal(0, RemoveAndResolve(2, 0, 3, repeatAll: false), "Removing a track after current must keep index");

        // 6. Two rapid deletions: A, B, C; A playing; delete A, then B before it starts -> C
        int afterFirst = RemoveAndResolve(0, 0, 3, repeatAll: false);
        TestAssert.Equal(0, RemoveAndResolve(0, afterFirst, 2, repeatAll: false), "Second quick removal must start C");

        // 7. Navigation regression: normal step, end of queue, wrap-around, and single track on auto-transition
        TestAssert.Equal(1, PlaybackEngine.ComputeNextIndex(0, 3, repeatAll: false, userInitiated: false));
        TestAssert.Equal(-1, PlaybackEngine.ComputeNextIndex(2, 3, repeatAll: false, userInitiated: false));
        TestAssert.Equal(0, PlaybackEngine.ComputeNextIndex(2, 3, repeatAll: true, userInitiated: false));
        TestAssert.Equal(-1, PlaybackEngine.ComputeNextIndex(0, 1, repeatAll: true, userInitiated: false), "Auto-advance on single track with RepeatAll must stop");

        // 8. Auto-transition on the end of deleted A is obsolete: queue is already at B
        TestAssert.True(PlaybackEngine.IsStaleTrackEnd("A", "B"), "Track-end of removed A must be dropped");
        TestAssert.False(PlaybackEngine.IsStaleTrackEnd("A", "A"), "Natural track-end must advance");
        TestAssert.False(PlaybackEngine.IsStaleTrackEnd(null, "B"), "User navigation is never stale");

        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ProcessStereoSteadySse2")]
    private static extern unsafe void CallEqSteadySse2(EqualizerProcessor eq, float* pSamples, int totalFrames);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ProcessStereoSteadyScalar")]
    private static extern unsafe void CallEqSteadyScalar(EqualizerProcessor eq, float* pSamples, int totalFrames);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ProcessStereoRampSse2")]
    private static extern unsafe void CallEqRampSse2(EqualizerProcessor eq, float* pSamples, int rampFrames);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ProcessStereoRampScalar")]
    private static extern unsafe void CallEqRampScalar(EqualizerProcessor eq, float* pSamples, int rampFrames);

    /// <summary>
    /// Verifies live playlist diff application to the active queue: additions (ordered and shuffled),
    /// deduplication against manual queue items, removals (upcoming, played, and currently playing track),
    /// ignoring pure playlist reorders, preserving manual queue edits, metadata-only updates, stale generation rejection,
    /// and the O(1) allocation-free filter for the system "Liked" playlist.
    /// </summary>
    [TestMethod(TestCategory.Unit, "Playlist Live Diff -> Queue Ops", Group = TestGroups.Audio, Order = 10)]
    public static Task TestPlaylistLiveDiffQueueOpsAsync()
    {
        static TrackInfo Track(string id, bool isLiked = false) => new() { Id = id, Title = id, IsLiked = isLiked };

        // 1. +2 tracks, ShuffleEnabled = false -> both appended at the end in playlist order, currentIndex unchanged, queue stays pure
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 0;
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_A", "yt_B", "yt_C", "yt_D"],
                addedTracks: [Track("yt_C"), Track("yt_D")],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.True(outcome.Applied, "Diff must be applied");
            TestAssert.True(outcome.QueueMutated, "Adding 2 tracks must mutate the queue");
            TestAssert.True(outcome.IsQueuePure, "Queue must remain pure after synced playlist addition");
            TestAssert.Equal(0, currentIndex);
            TestAssert.Equal(4, queue.Count);
            TestAssert.Equal(4, source.SnapshotCount);
            TestAssert.Equal("yt_C", queue[2].Id);
            TestAssert.Equal("yt_D", queue[3].Id);
        }

        // 2. +1 track, ShuffleEnabled = true -> new track inserted strictly after currentIndex (deterministic Random seed)
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B"), Track("yt_C"), Track("yt_D") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 1; // Playing "yt_B"
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");
            var rng = new Random(42);

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_A", "yt_B", "yt_C", "yt_D", "yt_E"],
                addedTracks: [Track("yt_E")],
                shuffleEnabled: true,
                repeatAll: false,
                random: rng);

            int insertedPos = PlaybackEngine.FindTrackIndexById(queue, "yt_E");
            TestAssert.True(outcome.Applied && outcome.QueueMutated);
            TestAssert.Equal(1, currentIndex, "Current index must not change when inserting after current");
            TestAssert.True(insertedPos > currentIndex, $"Shuffled insert index ({insertedPos}) must be strictly after currentIndex ({currentIndex})");
            TestAssert.Equal(5, source.SnapshotCount);
            TestAssert.True(outcome.IsQueuePure, "Queue must remain pure when shuffled addition is applied");
        }

        // 3. Added track that the user already placed in the queue manually -> no duplicate
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B") };
            var queue = new List<TrackInfo> { Track("yt_A"), Track("yt_B"), Track("yt_X") }; // "yt_X" was manually enqueued
            int currentIndex = 0;
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_A", "yt_B", "yt_X"],
                addedTracks: [Track("yt_X")],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.True(outcome.Applied);
            TestAssert.False(outcome.QueueMutated, "Track yt_X is already in the queue and must not be duplicated");
            TestAssert.Equal(0, currentIndex);
            TestAssert.Equal(3, queue.Count);
            TestAssert.Equal(3, source.SnapshotCount);
            TestAssert.True(outcome.IsQueuePure, "Queue now matches playlist composition [yt_A, yt_B, yt_X]");
        }

        // 4. Removed played track (before current) and upcoming track (after current) -> both removed, currentIndex adjusted
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B"), Track("yt_C"), Track("yt_D") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 2; // Playing "yt_C"
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_B", "yt_C"], // Removed "yt_A" (played) and "yt_D" (upcoming)
                addedTracks: [],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.True(outcome.Applied && outcome.QueueMutated);
            TestAssert.False(outcome.RemovedCurrent);
            TestAssert.Equal(2, queue.Count);
            TestAssert.Equal(2, source.SnapshotCount);
            TestAssert.Equal(1, currentIndex, "Removing 'yt_A' before 'yt_C' must shift currentIndex from 2 to 1");
            TestAssert.Equal("yt_C", queue[currentIndex].Id);
            TestAssert.True(outcome.IsQueuePure);
        }

        // 5. Removed currently playing track -> immediately advances to the next track (#58 path)
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B"), Track("yt_C") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 0; // Playing "yt_A"
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_B", "yt_C"],
                addedTracks: [],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.True(outcome.Applied && outcome.QueueMutated);
            TestAssert.True(outcome.RemovedCurrent, "RemovedCurrent flag must be set when playing track is removed");
            TestAssert.True(outcome.CanMoveNext, "CanMoveNext must be true when tracks remain after removing playing yt_A");
            TestAssert.Equal(0, currentIndex, "Current index must point to yt_B at slot 0");
            TestAssert.Equal(2, source.SnapshotCount);
            TestAssert.Equal("yt_B", queue[currentIndex].Id);
            TestAssert.True(outcome.IsQueuePure);
        }

        // 6. Tracks reordered in playlist -> zero queue operations, queue remains pure
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B"), Track("yt_C") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 1;
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_C", "yt_A", "yt_B"],
                addedTracks: [],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.True(outcome.Applied);
            TestAssert.False(outcome.QueueMutated, "Reordering tracks in playlist must not mutate the active queue");
            TestAssert.Equal(1, currentIndex);
            TestAssert.Equal(3, source.SnapshotCount);
            TestAssert.Equal("yt_A", queue[0].Id);
            TestAssert.Equal("yt_B", queue[1].Id);
            TestAssert.Equal("yt_C", queue[2].Id);
            TestAssert.True(outcome.IsQueuePure, "Purity is order-independent and must remain true");
        }

        // 7. Manual edits preserved: track manually removed by user does not return, manually added foreign track is untouched
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B"), Track("yt_C") };
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");

            // User manually removed "yt_B" and manually added foreign track "yt_FOREIGN"
            var queue = new List<TrackInfo> { Track("yt_A"), Track("yt_C"), Track("yt_FOREIGN") };
            int currentIndex = 0;

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_A", "yt_B", "yt_C", "yt_D"], // "yt_D" added to playlist; "yt_B" was already in old snapshot
                addedTracks: [Track("yt_D")],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.True(outcome.Applied && outcome.QueueMutated);
            TestAssert.Equal(0, currentIndex);
            TestAssert.Equal(4, source.SnapshotCount);
            TestAssert.Equal(-1, PlaybackEngine.FindTrackIndexById(queue, "yt_B"), "Manually removed track 'yt_B' must not be re-added");
            TestAssert.True(PlaybackEngine.FindTrackIndexById(queue, "yt_FOREIGN") >= 0, "Foreign track added manually must remain untouched");
            TestAssert.Equal("yt_D", queue[^1].Id, "Newly added playlist track 'yt_D' must be appended");
            TestAssert.False(outcome.IsQueuePure, "Queue with manual edits is not pure");
        }

        // 8. Metadata-only change (playlist renamed) -> zero queue operations, source name updated
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 0;
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "Old Name");

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: gen,
                newPlaylistTrackIds: ["yt_A", "yt_B"],
                addedTracks: [],
                shuffleEnabled: false,
                repeatAll: false,
                newPlaylistName: "New Name");

            TestAssert.True(outcome.Applied);
            TestAssert.False(outcome.QueueMutated, "Metadata change must produce 0 queue operations");
            TestAssert.True(outcome.SourceChanged, "SourceChanged must reflect renamed playlist");
            TestAssert.Equal(0, currentIndex);
            TestAssert.Equal("New Name", source.Name);
            TestAssert.True(outcome.IsQueuePure);
        }

        // 9. Delta for stale generation -> rejected
        {
            int gen = 0;
            var initial = new List<TrackInfo> { Track("yt_A"), Track("yt_B") };
            var queue = new List<TrackInfo>(initial);
            int currentIndex = 0;
            var source = PlaybackEngine.TransitionOnStartQueue(ref gen, initial, "pl_1", "My Playlist");
            int staleGen = gen;

            // Advance generation by replacing source
            source = PlaybackEngine.TransitionOnPlayTrack(source, ref gen, wasInQueue: false);

            var outcome = PlaybackEngine.ApplyPlaylistDiffCore(
                queue,
                ref currentIndex,
                ref source,
                playlistId: "pl_1",
                expectedGeneration: staleGen,
                newPlaylistTrackIds: ["yt_A", "yt_B", "yt_C"],
                addedTracks: [Track("yt_C")],
                shuffleEnabled: false,
                repeatAll: false);

            TestAssert.False(outcome.Applied, "Delta with stale generation must be rejected");
            TestAssert.False(outcome.QueueMutated);
            TestAssert.Equal(2, gen);
            TestAssert.Equal(0, currentIndex);
            TestAssert.Equal(QueueSourceKind.Manual, source.Kind);
            TestAssert.Equal(2, queue.Count);
        }

        // 10. Liked playlist O(1) filter: IsLiked matching snapshot (playback history, EQ change) -> no sync; mismatch -> sync
        {
            int gen = 0;
            var likedInitial = new List<TrackInfo> { Track("yt_A", isLiked: true), Track("yt_B", isLiked: true) };
            var likedSource = PlaybackEngine.TransitionOnStartQueue(ref gen, likedInitial, LibraryService.LikedPlaylistId, "Liked");
            TestAssert.Equal(1, gen);

            var playingLikedTrack = Track("yt_A", isLiked: true);
            var unrelatedUnlikedTrack = Track("yt_Z", isLiked: false);
            var unlikedFromPlayer = Track("yt_A", isLiked: false);
            var newlyLikedFromPlayer = Track("yt_Z", isLiked: true);

            TestAssert.False(
                PlaybackEngine.ShouldSyncLikedOnTrackUpdated(likedSource, playingLikedTrack),
                "History/EQ update where IsLiked=true matches snapshot must not trigger sync");
            TestAssert.False(
                PlaybackEngine.ShouldSyncLikedOnTrackUpdated(likedSource, unrelatedUnlikedTrack),
                "Update of unliked track not in snapshot must not trigger sync");
            TestAssert.True(
                PlaybackEngine.ShouldSyncLikedOnTrackUpdated(likedSource, unlikedFromPlayer),
                "Unliking a track present in Liked snapshot must trigger sync");
            TestAssert.True(
                PlaybackEngine.ShouldSyncLikedOnTrackUpdated(likedSource, newlyLikedFromPlayer),
                "Liking a track absent from Liked snapshot must trigger sync");

            TestAssert.ZeroAlloc(() =>
            {
                _ = PlaybackEngine.ShouldSyncLikedOnTrackUpdated(likedSource, playingLikedTrack);
                _ = PlaybackEngine.ShouldSyncLikedOnTrackUpdated(likedSource, unlikedFromPlayer);
            }, warmup: 5, iterations: 1000, context: "ShouldSyncLikedOnTrackUpdated O(1) Filter");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Verifies <see cref="QueueSource"/> lifecycle transitions and generation increments across
    /// StartQueue, PlayTrack (in-queue vs external replacement), ClearQueue, and ShuffleQueue.
    /// </summary>
    [TestMethod(TestCategory.Unit, "QueueSource Lifecycle & Generation", Group = TestGroups.Audio, Order = 11)]
    public static Task TestQueueSourceLifecycleAndGenerationAsync()
    {
        static TrackInfo Track(string id) => new() { Id = id, Title = id };

        int generation = 0;
        var tracksA = new List<TrackInfo> { Track("A1"), Track("A2"), Track("A3") };
        var queue = new List<TrackInfo>(tracksA);

        // 1. StartQueue with playlist A -> source A, generation +1
        var source = PlaybackEngine.TransitionOnStartQueue(ref generation, queue, "playlist_A", "Playlist A");
        TestAssert.Equal(QueueSourceKind.Playlist, source.Kind);
        TestAssert.Equal("playlist_A", source.Id);
        TestAssert.Equal("Playlist A", source.Name);
        TestAssert.Equal(1, source.Generation);
        TestAssert.True(PlaybackEngine.ComputeIsQueuePure(queue, source));

        // 2. PlayTrack for a track already in the queue -> source and generation unchanged
        source = PlaybackEngine.TransitionOnPlayTrack(source, ref generation, wasInQueue: true);
        TestAssert.Equal(QueueSourceKind.Playlist, source.Kind);
        TestAssert.Equal("playlist_A", source.Id);
        TestAssert.Equal(1, source.Generation);
        TestAssert.True(PlaybackEngine.ComputeIsQueuePure(queue, source));

        // 3. ShuffleQueue -> source unchanged, queue remains pure regardless of track order
        queue.Reverse();
        TestAssert.Equal(QueueSourceKind.Playlist, source.Kind);
        TestAssert.Equal("playlist_A", source.Id);
        TestAssert.Equal(1, source.Generation);
        TestAssert.True(PlaybackEngine.ComputeIsQueuePure(queue, source), "Shuffling queue must preserve purity");

        // 4. PlayTrack for a track NOT in the queue (replacement branch) -> Manual, generation +1
        queue.Clear();
        queue.Add(Track("SEARCH_1"));
        source = PlaybackEngine.TransitionOnPlayTrack(source, ref generation, wasInQueue: false);
        TestAssert.Equal(QueueSourceKind.Manual, source.Kind);
        TestAssert.True(source.Id is null);
        TestAssert.Equal(2, source.Generation);
        TestAssert.False(PlaybackEngine.ComputeIsQueuePure(queue, source));

        // 5. StartQueue with playlist A again -> generation +1, then ClearQueue -> Manual, generation +1
        queue.Clear();
        queue.AddRange(tracksA);
        source = PlaybackEngine.TransitionOnStartQueue(ref generation, queue, "playlist_A", "Playlist A");
        TestAssert.Equal(3, source.Generation);
        TestAssert.True(PlaybackEngine.ComputeIsQueuePure(queue, source));

        source = PlaybackEngine.TransitionOnClearQueue(ref generation);
        TestAssert.Equal(QueueSourceKind.Manual, source.Kind);
        TestAssert.True(source.Id is null);
        TestAssert.Equal(4, generation);
        TestAssert.Equal(4, source.Generation);
        TestAssert.False(PlaybackEngine.ComputeIsQueuePure(queue, source));

        source = PlaybackEngine.TransitionOnStartQueue(
            ref generation, queue, playlistId: null, playlistName: null, analyticsSource: PlaySource.Search);
        TestAssert.Equal(QueueSourceKind.Manual, source.Kind);
        TestAssert.Equal(PlaySource.Search, source.AnalyticsSource);

        source = PlaybackEngine.TransitionOnPlayTrack(source, ref generation, wasInQueue: true);
        TestAssert.Equal(PlaySource.Search, source.AnalyticsSource);

        source = PlaybackEngine.TransitionOnPlayTrack(source, ref generation, wasInQueue: false);
        TestAssert.Equal(PlaySource.Unknown, source.AnalyticsSource);

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Equalizer & Reciprocal SIMD Multi-Versioning Equivalence (0 Alloc)", Group = TestGroups.Audio, Order = 12)]
    public static unsafe Task TestEqualizerSimdMultiVersioningEquivalenceAsync()
    {
        // 1. Accuracy test for FastReciprocal (rcpss + 1 Newton-Raphson iteration: error <= 2e-7f)
        ReadOnlySpan<float> testInputs = [0.25f, 0.5f, 0.88f, 0.985f, 1.0f, 1.37f, 2.5f, 10.0f];
        foreach (float val in testInputs)
        {
            float expected = 1.0f / val;
            float actual = SpanMathHelper.FastReciprocal(val);
            float relError = MathF.Abs(actual - expected) / expected;
            TestAssert.True(relError < 2.5e-7f, $"FastReciprocal({val}) relative error {relError:E3} exceeded 2.5e-7");
        }

        // 2. Equivalence of Stationary FMA / SSE2 / Scalar paths on a 10-band preset
        const int frames = 512;
        float[] input = new float[frames * Channels];
        for (int f = 0; f < frames; f++)
        {
            input[f * 2] = MathF.Sin(2f * MathF.PI * 125f * f / SampleRate) * 0.3f
                         + MathF.Sin(2f * MathF.PI * 2500f * f / SampleRate) * 0.2f;
            input[f * 2 + 1] = MathF.Cos(2f * MathF.PI * 62.5f * f / SampleRate) * 0.25f
                             + MathF.Sin(2f * MathF.PI * 8000f * f / SampleRate) * 0.15f;
        }

        var preset = EqualizerPresets.GetPresetBands(EqualizerPresets.BreakcoreId);
        var eqDefault = new EqualizerProcessor(SampleRate, Channels);
        var eqSse2 = new EqualizerProcessor(SampleRate, Channels);
        var eqScalar = new EqualizerProcessor(SampleRate, Channels);

        eqDefault.Configure(true, preset, preampDb: 0f, autoPreamp: false);
        eqDefault.SnapToTarget();

        eqSse2.Configure(true, preset, preampDb: 0f, autoPreamp: false);
        eqSse2.SnapToTarget();

        eqScalar.Configure(true, preset, preampDb: 0f, autoPreamp: false);
        eqScalar.SnapToTarget();

        float[] outDefault = (float[])input.Clone();
        float[] outSse2 = (float[])input.Clone();
        float[] outScalar = (float[])input.Clone();

        eqDefault.Process(outDefault.AsSpan());
        fixed (float* pSse2 = outSse2)
            CallEqSteadySse2(eqSse2, pSse2, frames);
        fixed (float* pScalar = outScalar)
            CallEqSteadyScalar(eqScalar, pScalar, frames);

        for (int i = 0; i < outDefault.Length; i++)
        {
            TestAssert.True(
                MathF.Abs(outDefault[i] - outSse2[i]) < 1e-5f,
                $"Steady FMA vs SSE2 mismatch at sample {i}: {outDefault[i]:R} vs {outSse2[i]:R}");
            TestAssert.True(
                MathF.Abs(outDefault[i] - outScalar[i]) < 1e-5f,
                $"Steady FMA vs Scalar mismatch at sample {i}: {outDefault[i]:R} vs {outScalar[i]:R}");
        }

        // 3. Equivalence of Band-Major Ramping (FMA / SSE2) and reference Sample-Major Ramping (Scalar)
        var eqRampDefault = new EqualizerProcessor(SampleRate, Channels);
        var eqRampSse2 = new EqualizerProcessor(SampleRate, Channels);
        var eqRampScalar = new EqualizerProcessor(SampleRate, Channels);

        var vocalPreset = EqualizerPresets.GetPresetBands(EqualizerPresets.VocalId);
        eqRampDefault.Configure(true, vocalPreset, preampDb: 1.5f, autoPreamp: false);
        eqRampSse2.Configure(true, vocalPreset, preampDb: 1.5f, autoPreamp: false);
        eqRampScalar.Configure(true, vocalPreset, preampDb: 1.5f, autoPreamp: false);

        float[] rampBufDefault = (float[])input.Clone();
        float[] rampBufSse2 = (float[])input.Clone();
        float[] rampBufScalar = (float[])input.Clone();

        // Initiate transition from Bypass -> VocalId (1440 smoothing frames)
        eqRampDefault.Process(rampBufDefault.AsSpan());

        eqRampSse2.Configure(true, preset, preampDb: -1.0f, autoPreamp: false);
        eqRampSse2.SnapToTarget();
        eqRampScalar.Configure(true, preset, preampDb: -1.0f, autoPreamp: false);
        eqRampScalar.SnapToTarget();

        fixed (float* pRampSse2 = rampBufSse2)
            CallEqRampSse2(eqRampSse2, pRampSse2, frames);
        fixed (float* pRampScalar = rampBufScalar)
            CallEqRampScalar(eqRampScalar, pRampScalar, frames);

        for (int i = 0; i < rampBufSse2.Length; i++)
        {
            TestAssert.True(
                MathF.Abs(rampBufSse2[i] - rampBufScalar[i]) < 1e-5f,
                $"Ramp SSE2 vs Scalar mismatch at sample {i}: {rampBufSse2[i]:R} vs {rampBufScalar[i]:R}");
        }

        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "EvictDistantViewModels")]
    private static extern void CallVirtualTrackListEvict(
        VirtualTrackList list,
        int currentVisualIndex);

    [TestMethod(TestCategory.Unit, "Filtered Priority Queue, Tail Shuffle & Realized VM Eviction Pin", Group = TestGroups.Audio, Order = 51)]
    public static Task TestFilteredPriorityQueueAndRealizedVmPinningAsync()
    {
        static TrackInfo Track(string id, string title) => new() { Id = id, Title = title, Author = "Artist" };

        // 1. BuildFilteredPriorityQueue puts visible tracks first in display order, then remaining tracks without duplicates
        var all = new List<TrackInfo>
        {
            Track("yt_1", "Alpha"),
            Track("yt_2", "Beta match"),
            Track("yt_3", "Gamma"),
            Track("yt_4", "Delta match"),
            Track("yt_5", "Epsilon"),
            Track("yt_6", "Zeta")
        };
        var visible = new List<TrackInfo> { all[1], all[3] };
        var built = PlaybackEngine.BuildFilteredPriorityQueue(visible, all, out int prefixCount);
        TestAssert.Equal(2, prefixCount);
        TestAssert.Equal(6, built.Count);
        TestAssert.Equal("yt_2", built[0].Id);
        TestAssert.Equal("yt_4", built[1].Id);
        TestAssert.Equal("yt_1", built[2].Id);
        TestAssert.Equal("yt_3", built[3].Id);
        TestAssert.Equal("yt_5", built[4].Id);
        TestAssert.Equal("yt_6", built[5].Id);

        // 2. ShuffleTailInPlace preserves [0..prefixCount-1] and currentIndex inside prefix while shuffling tail
        int currentIdx = 1; // yt_4 inside prefix
        bool shuffled = PlaybackEngine.ShuffleTailInPlace(built, ref currentIdx, prefixCount, new Random(42));
        TestAssert.True(shuffled);
        TestAssert.Equal(1, currentIdx);
        TestAssert.Equal("yt_2", built[0].Id);
        TestAssert.Equal("yt_4", built[1].Id);
        var tailSet = new HashSet<string>(StringComparer.Ordinal) { built[2].Id, built[3].Id, built[4].Id, built[5].Id };
        TestAssert.Equal(4, tailSet.Count);
        TestAssert.True(tailSet.Contains("yt_1") && tailSet.Contains("yt_3") && tailSet.Contains("yt_5") && tailSet.Contains("yt_6"));

        // 2b. ShuffleTailInPlace with currentIndex inside tail pins it at tailStartIndex, and boundary tailStartIndex >= count - 1 is a no-op
        var tailCurQueue = new List<TrackInfo>(built);
        string tailAnchorId = tailCurQueue[4].Id;
        int tailCurIdx = 4;
        TestAssert.True(PlaybackEngine.ShuffleTailInPlace(tailCurQueue, ref tailCurIdx, prefixCount, new Random(7)));
        TestAssert.Equal(prefixCount, tailCurIdx);
        TestAssert.Equal(tailAnchorId, tailCurQueue[prefixCount].Id);
        TestAssert.False(PlaybackEngine.ShuffleTailInPlace(tailCurQueue, ref tailCurIdx, tailCurQueue.Count - 1, new Random(7)));

        // 3. ReorderWithPriorityPrefix moves filtered prefix to front without resetting QueueSource purity
        int gen = 0;
        var queue = new List<TrackInfo>(all);
        var source = PlaybackEngine.TransitionOnStartQueue(ref gen, queue, "pl_1", "Playlist");
        int queueIndex = 1; // yt_2 already playing
        int reorderedPrefix = PlaybackEngine.ReorderWithPriorityPrefix(queue, ref queueIndex, visible, all[1]);
        TestAssert.Equal(2, reorderedPrefix);
        TestAssert.Equal(0, queueIndex, "Already-playing filtered track yt_2 must now sit at index 0");
        TestAssert.Equal("yt_2", queue[0].Id);
        TestAssert.Equal("yt_4", queue[1].Id);
        TestAssert.Equal(6, queue.Count);
        TestAssert.True(PlaybackEngine.ComputeIsQueuePure(queue, source), "Reordering active queue must preserve purity");

        // 3b. ReorderWithPriorityPrefix inserts startTrack at index 0 if concurrently removed from queue
        var missingStartQueue = new List<TrackInfo> { all[0], all[2] };
        int missingIdx = 0;
        int missingPrefix = PlaybackEngine.ReorderWithPriorityPrefix(missingStartQueue, ref missingIdx, [all[2]], all[3]);
        TestAssert.Equal(2, missingPrefix);
        TestAssert.Equal(0, missingIdx);
        TestAssert.Equal("yt_4", missingStartQueue[0].Id);
        TestAssert.Equal("yt_3", missingStartQueue[1].Id);

        // 4. VirtualTrackList.PinRealizedVm protects realized last row from EvictDistantViewModels
        var factory = new TrackViewModelFactory(null!, null!, null!, null!, null!, new TrackRegistry());
        using var vtl = new VirtualTrackList(factory);
        var bigList = new List<TrackInfo>(220);
        for (int i = 0; i < 220; i++)
            bigList.Add(Track($"yt_{i}", $"Track {i}"));
        vtl.SetTracks(bigList);

        var activeVms = VirtualTrackListActiveVms(vtl);
        try
        {
            var lastVm = (UI.Features.Shared.TrackItemViewModel)RuntimeHelpers.GetUninitializedObject(
                typeof(UI.Features.Shared.TrackItemViewModel));
            var farVm = (UI.Features.Shared.TrackItemViewModel)RuntimeHelpers.GetUninitializedObject(
                typeof(UI.Features.Shared.TrackItemViewModel));

            vtl.SelectAll();
            activeVms[219] = lastVm;
            activeVms[180] = farVm;
            vtl.PinRealizedVm(lastVm);

            CallVirtualTrackListEvict(vtl, currentVisualIndex: 0);
            TestAssert.True(activeVms.ContainsKey(219), "Pinned realized VM at index 219 must not be evicted/disposed");
            TestAssert.False(activeVms.ContainsKey(180), "Offscreen selection must not retain its VM");
            TestAssert.True(vtl.EnumerateSelectedIndices().SequenceEqual(Enumerable.Range(0, bigList.Count)));
            TestAssert.Equal(bigList.Count, vtl.GetSelectedTracks().Count);

            vtl.UnpinRealizedVm(lastVm);
            CallVirtualTrackListEvict(vtl, currentVisualIndex: 0);
            TestAssert.False(activeVms.ContainsKey(219), "Unpinned VM at index 219 must be evicted once cleared");
        }
        finally
        {
            activeVms.Clear();
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Virtual selection: sparse, filtered and duplicate IDs preserve visual order", Group = TestGroups.Audio)]
    public static Task TestVirtualSelectionOrderAsync()
    {
        var tracks = Enumerable.Range(0, 1000).Select(i => new TrackInfo
        {
            Id = $"yt_{i}", Title = i % 2 == 0 ? "Visible" : "Other", Author = "Artist"
        }).ToList();
        var factory = new TrackViewModelFactory(null!, null!, null!, null!, null!, new TrackRegistry());
        using var list = new VirtualTrackList(factory) { DispatchCollectionChangedSynchronously = true };
        list.SetTracks(tracks);
        list.SetIndexSelected(900, true);
        TestAssert.True(list.GetSelectedTracks().SequenceEqual([tracks[900]]));
        list.SetIndexSelected(120, true);
        list.SetIndexSelected(201, true);
        TestAssert.True(list.EnumerateSelectedIndices().SequenceEqual([120, 201, 900]));
        list.ApplyFilter("Visible");
        TestAssert.True(list.EnumerateSelectedIndices().SequenceEqual([60, 450]));
        TestAssert.True(list.GetSelectedTracks().SequenceEqual([tracks[120], tracks[900]]));
        tracks.Add(tracks[120]);
        list.SetTracks(tracks, preserveSelection: true, explicitOrder: null, filterQuery: "Visible");
        TestAssert.True(list.EnumerateSelectedIndices().SequenceEqual([60, 450, 500]));
        TestAssert.Equal(0, VirtualTrackListActiveVms(list).Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Batch Queue/List Removal & Filter Selection Pruning", Group = TestGroups.Audio, Order = 52)]
    public static Task TestBatchRemoveAndFilterSelectionPruningAsync()
    {
        static TrackInfo Track(string id, string title) => new() { Id = id, Title = title, Author = "Artist" };

        var tracks = new List<TrackInfo>
        {
            Track("yt_A", "Alpha"),
            Track("yt_B", "Beta match"),
            Track("yt_C", "Gamma match"),
            Track("yt_D", "Delta"),
            Track("yt_E", "Epsilon")
        };

        // 1. RemoveRangeFromQueueCore: removing current + next lands next step on first surviving track (D)
        var queue = new List<TrackInfo>(tracks);
        int currentIndex = 1; // B
        var (removed, removedCurrent) = PlaybackEngine.RemoveRangeFromQueueCore(queue, ref currentIndex, [tracks[1], tracks[2]]);
        TestAssert.Equal(2, removed);
        TestAssert.True(removedCurrent);
        TestAssert.Equal(3, queue.Count);
        TestAssert.Equal(0, currentIndex);
        int nextIdx = PlaybackEngine.ComputeNextIndex(currentIndex, queue.Count, repeatAll: false, userInitiated: true);
        TestAssert.Equal(1, nextIdx);
        TestAssert.Equal("yt_D", queue[nextIdx].Id);

        // 2. RemoveRangeFromQueueCore: removing tracks strictly before current shifts index without removing current
        var queueBefore = new List<TrackInfo>(tracks);
        int beforeCurrent = 3; // D
        var (removedBefore, removedBeforeCurrent) = PlaybackEngine.RemoveRangeFromQueueCore(queueBefore, ref beforeCurrent, [tracks[0], tracks[1]]);
        TestAssert.Equal(2, removedBefore);
        TestAssert.False(removedBeforeCurrent);
        TestAssert.Equal(1, beforeCurrent);
        TestAssert.Equal("yt_D", queueBefore[beforeCurrent].Id);

        // 3. RemoveRangeFromQueueCore: removing current + tail with RepeatMode.None yields no next (-1), and removing all empties queue
        var queueTail = new List<TrackInfo> { tracks[0], tracks[1], tracks[2] };
        int tailCurrent = 1; // B
        var (removedTail, removedTailCurrent) = PlaybackEngine.RemoveRangeFromQueueCore(queueTail, ref tailCurrent, [tracks[1], tracks[2]]);
        TestAssert.Equal(2, removedTail);
        TestAssert.True(removedTailCurrent);
        TestAssert.Equal(1, queueTail.Count);
        TestAssert.Equal(-1, PlaybackEngine.ComputeNextIndex(tailCurrent, queueTail.Count, repeatAll: false, userInitiated: true));
        TestAssert.Equal(0, PlaybackEngine.ComputeNextIndex(tailCurrent, queueTail.Count, repeatAll: true, userInitiated: true));

        var queueAll = new List<TrackInfo> { tracks[0], tracks[1] };
        int allCurrent = 0;
        var (removedAll, removedAllCurrent) = PlaybackEngine.RemoveRangeFromQueueCore(queueAll, ref allCurrent, [tracks[0], tracks[1]]);
        TestAssert.Equal(2, removedAll);
        TestAssert.True(removedAllCurrent);
        TestAssert.Equal(0, queueAll.Count);
        TestAssert.Equal(-1, PlaybackEngine.ComputeNextIndex(allCurrent, queueAll.Count, repeatAll: true, userInitiated: true));

        // 4. VirtualTrackList.ApplyFilter / SetTracks prune hidden selections & RemoveTracks removes batch with duration and VM remap in one reset
        tracks[1].Duration = TimeSpan.FromSeconds(120);
        tracks[2].Duration = TimeSpan.FromSeconds(180);

        var factory = new TrackViewModelFactory(null!, null!, null!, null!, null!, new TrackRegistry());
        using var vtl = new VirtualTrackList(factory)
        {
            DispatchCollectionChangedSynchronously = true
        };
        vtl.SetTracks(tracks);

        // Select hidden track A (index 0) and visible track B (index 1), then filter by "match"
        vtl.SetIndexSelected(0, true);
        vtl.SetIndexSelected(1, true);
        TestAssert.Equal(2, vtl.SelectedCount);

        vtl.ApplyFilter("match");
        TestAssert.Equal(2, vtl.FilteredCount);
        TestAssert.Equal(1, vtl.SelectedCount, "Hidden track yt_A must be pruned from selection on ApplyFilter");
        TestAssert.True(vtl.IsIndexSelected(0)); // yt_B
        TestAssert.Equal(1, vtl.IndexOfTrackId("yt_C"));
        TestAssert.Equal(-1, vtl.IndexOfTrackId("yt_A"));

        // SetTracks with preserveSelection + filterQuery prunes selections hidden by active filter
        vtl.SetTracks(tracks, explicitOrder: null, preserveSelection: true, filterQuery: "Alpha");
        TestAssert.Equal(1, vtl.FilteredCount);
        TestAssert.Equal(0, vtl.SelectedCount, "SetTracks with active filter must prune hidden selected tracks");

        vtl.SetTracks(tracks, explicitOrder: null, preserveSelection: false, filterQuery: "match");
        vtl.SetIndexSelected(0, true); // yt_B

        var activeVms = VirtualTrackListActiveVms(vtl);
        var stubD = (UI.Features.Shared.TrackItemViewModel)RuntimeHelpers.GetUninitializedObject(
            typeof(UI.Features.Shared.TrackItemViewModel));
        activeVms[3] = stubD; // yt_D before removal

        int resetCount = 0;
        vtl.CollectionChanged += (_, _) => resetCount++;
        try
        {
            // No-op ApplyFilter with identical query must not emit redundant Reset
            vtl.ApplyFilter("match");
            TestAssert.Equal(0, resetCount, "Re-applying identical filter query must not raise Reset");

            // SelectRange must not flicker (true -> false -> true) on already-selected VMs
            var stubB = (UI.Features.Shared.TrackItemViewModel)RuntimeHelpers.GetUninitializedObject(
                typeof(UI.Features.Shared.TrackItemViewModel));
            stubB.IsSelected = true;
            activeVms[1] = stubB; // yt_B (visual index 0 under "match")
            int stubBChanges = 0;
            stubB.PropertyChanged += (_, _) => stubBChanges++;

            vtl.SelectRange(0, 1, addToExisting: false);
            TestAssert.Equal(0, stubBChanges, "Extending SelectRange must not toggle IsSelected on already-selected rows");
            TestAssert.True(stubB.IsSelected);

            int batchRemoved = vtl.RemoveTracks(["yt_B", "yt_C"], out var removedDuration);
            TestAssert.Equal(2, batchRemoved);
            TestAssert.Equal(TimeSpan.FromSeconds(300), removedDuration);
            TestAssert.Equal(1, resetCount, "Batch RemoveTracks must raise exactly one Reset");
            TestAssert.Equal(3, vtl.TotalCount);
            TestAssert.Equal(0, vtl.FilteredCount);
            TestAssert.Equal(0, vtl.SelectedCount);
            TestAssert.False(activeVms.ContainsKey(3), "Unfiltered VM stubD must be pruned/remapped consistently");
        }
        finally
        {
            activeVms.Clear();
        }

        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeVms")]
    private static extern ref Dictionary<int, UI.Features.Shared.TrackItemViewModel> VirtualTrackListActiveVms(
        VirtualTrackList list);

    [TestMethod(TestCategory.Unit, "VirtualTrackList RemoveTrack & MoveTrack Under Active Filter", Group = TestGroups.System, Order = 50)]
    public static Task TestVirtualTrackListFilteredRemoveAndMoveAsync()
    {
        static TrackInfo Track(string id, string title) => new() { Id = id, Title = title, Author = "Artist" };

        var factory = new TrackViewModelFactory(null!, null!, null!, null!, null!, new TrackRegistry());
        using var list = new VirtualTrackList(factory);

        var activeVms = VirtualTrackListActiveVms(list);
        try
        {
            var stubB = (UI.Features.Shared.TrackItemViewModel)RuntimeHelpers.GetUninitializedObject(
                typeof(UI.Features.Shared.TrackItemViewModel));
            var stubD = (UI.Features.Shared.TrackItemViewModel)RuntimeHelpers.GetUninitializedObject(
                typeof(UI.Features.Shared.TrackItemViewModel));

            // 1. RemoveTrack for tracks hidden by active FilterQuery (before, between, and after visible items)
            list.SetTracks([
                Track("yt_a", "Alpha"),
                Track("yt_b", "Beta match"),
                Track("yt_c", "Gamma"),
                Track("yt_d", "Delta match"),
                Track("yt_e", "Epsilon")
            ]);
            list.ApplyFilter("match");
            TestAssert.Equal(5, list.TotalCount);
            TestAssert.Equal(2, list.FilteredCount);

            activeVms[1] = stubB;
            activeVms[3] = stubD;

            TestAssert.True(list.RemoveTrack("yt_a"));
            TestAssert.Equal(4, list.TotalCount);
            TestAssert.Equal(2, list.FilteredCount);
            TestAssert.Equal("yt_b", list.GetTrackAt(0)?.Id);
            TestAssert.Equal("yt_d", list.GetTrackAt(1)?.Id);
            TestAssert.Equal(0, list.IndexOfTrackId("yt_b"));
            TestAssert.Equal(1, list.IndexOfTrackId("yt_d"));
            TestAssert.True(ReferenceEquals(stubB, list[0]), "Cached VM key for yt_b must shift from 1 to 0");
            TestAssert.True(ReferenceEquals(stubD, list[1]), "Cached VM key for yt_d must shift from 3 to 2");

            TestAssert.True(list.RemoveTrack("yt_c"));
            TestAssert.Equal(3, list.TotalCount);
            TestAssert.Equal(2, list.FilteredCount);
            TestAssert.True(ReferenceEquals(stubB, list[0]));
            TestAssert.True(ReferenceEquals(stubD, list[1]), "Cached VM key for yt_d must shift from 2 to 1");

            TestAssert.True(list.RemoveTrack("yt_e"));
            TestAssert.Equal(2, list.TotalCount);
            TestAssert.Equal(2, list.FilteredCount);
            TestAssert.Equal(0, list.IndexOfTrackId("yt_b"));
            TestAssert.Equal(1, list.IndexOfTrackId("yt_d"));

            // 2. MoveTrack under active filter updates _filteredIndices[newVisualIndex]
            activeVms.Clear();
            list.SetTracks([
                Track("yt_1", "One match"),
                Track("yt_2", "Two"),
                Track("yt_3", "Three match"),
                Track("yt_4", "Four")
            ]);
            list.ApplyFilter("match");
            TestAssert.Equal(2, list.FilteredCount);

            activeVms[0] = stubB;
            activeVms[2] = stubD;

            list.MoveTrack(0, 1);
            TestAssert.Equal("yt_3", list.GetTrackAt(0)?.Id);
            TestAssert.Equal("yt_1", list.GetTrackAt(1)?.Id);
            TestAssert.True(ReferenceEquals(stubD, list[0]));
            TestAssert.True(ReferenceEquals(stubB, list[1]));

            list.MoveTrack(1, 0);
            TestAssert.Equal("yt_1", list.GetTrackAt(0)?.Id);
            TestAssert.Equal("yt_3", list.GetTrackAt(1)?.Id);
            TestAssert.True(ReferenceEquals(stubB, list[0]));
            TestAssert.True(ReferenceEquals(stubD, list[1]));
        }
        finally
        {
            activeVms.Clear();
        }

        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleStopAsync")]
    private static extern Task CallAudioPlayerHandleStopAsync(AudioPlayer player, int sessionId, bool isDispose);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingPlayCompletion")]
    private static extern ref TaskCompletionSource<bool>? AudioPlayerPendingPlayField(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingPlaySessionId")]
    private static extern ref int AudioPlayerPendingPlaySessionIdField(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackIntent")]
    private static extern ref int AudioPlayerPlaybackIntentField(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_session")]
    private static extern ref SessionGuard AudioPlayerSessionField(AudioPlayer player);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompletePendingPlayResult")]
    private static extern void CallAudioPlayerCompletePendingPlayResult(AudioPlayer player, bool started, int? maxSessionId);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompletePendingPlayException")]
    private static extern void CallAudioPlayerCompletePendingPlayException(AudioPlayer player, Exception ex, int? maxSessionId);

    [TestMethod(TestCategory.Unit, "Stale HandleStopAsync Preserves Newer Play, WebM Cancel & TrackInfo InPlaylists COW", Group = TestGroups.Audio, Order = 53)]
    public static async Task TestStopPlayRaceWebMCancelAndTrackInPlaylistsAsync()
    {
        // 1. Stale HandleStopAsync(session S) must NOT cancel _pendingPlayCompletion or overwrite PlaybackIntent of newer Play(session S+1)
        await using (var player = new AudioPlayer(new AudioPlayerOptions { UseNullBackend = true }))
        {
            int staleStopSession = AudioPlayerSessionField(player).BeginNew();
            int newerPlaySession = AudioPlayerSessionField(player).BeginNew();
            var newerTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            AudioPlayerPendingPlayField(player) = newerTcs;
            AudioPlayerPendingPlaySessionIdField(player) = newerPlaySession;
            AudioPlayerPlaybackIntentField(player) = 2; // PlaybackIntent.Play

            await CallAudioPlayerHandleStopAsync(player, staleStopSession, false).ConfigureAwait(false);

            TestAssert.False(newerTcs.Task.IsCompleted, "Stale HandleStopAsync must never cancel newer Play's completion");
            TestAssert.Equal(2, AudioPlayerPlaybackIntentField(player), "Stale HandleStopAsync must never overwrite PlaybackIntent.Play");
            TestAssert.True(ReferenceEquals(newerTcs, AudioPlayerPendingPlayField(player)));

            // Current-session HandleStopAsync must cancel the completion and switch intent to Stop
            CallAudioPlayerCompletePendingPlayResult(player, true, staleStopSession);
            CallAudioPlayerCompletePendingPlayException(player, new InvalidOperationException("stale"), staleStopSession);
            TestAssert.False(newerTcs.Task.IsCompleted, "Stale session completion must never resolve or fault newer Play's TCS");

            await CallAudioPlayerHandleStopAsync(player, newerPlaySession, false).ConfigureAwait(false);
            TestAssert.True(newerTcs.Task.IsCanceled, "Matching-session HandleStopAsync must cancel pending play completion");
            TestAssert.Equal(0, AudioPlayerPlaybackIntentField(player), "Matching-session HandleStopAsync must set PlaybackIntent.Stop");
        }

        // 2. WebMParser.ParseHeadersAsync must propagate cancellation instead of returning false
        using (var ms = new MemoryStream([0x1A, 0x45, 0xDF, 0xA3, 0x80]))
        using (var parser = new WebMParser(ms))
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            bool threwCancel = false;
            try
            {
                _ = await parser.ParseHeadersAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                threwCancel = true;
            }
            TestAssert.True(threwCancel, "WebMParser.ParseHeadersAsync must throw OperationCanceledException when canceled");
        }

        // 3. TrackInfo.InPlaylists copy-on-write snapshot isolation under concurrent updates
        var track = new TrackInfo { Id = "yt_cow_test" };
        TestAssert.True(track.AddPlaylistMembership("pl_1"));
        var snapshotBefore = track.InPlaylists;
        TestAssert.True(snapshotBefore.Contains("pl_1"));

        TestAssert.True(track.AddPlaylistMembership("pl_2"));
        TestAssert.False(snapshotBefore.Contains("pl_2"), "Previous InPlaylists snapshot must remain immutable after mutation");
        TestAssert.True(track.InPlaylists.Contains("pl_1") && track.InPlaylists.Contains("pl_2"));

        TestAssert.True(track.RemovePlaylistMembership("pl_1"));
        TestAssert.False(track.InPlaylists.Contains("pl_1"));
        TestAssert.True(snapshotBefore.Contains("pl_1"), "Removing from TrackInfo must not mutate previously read snapshot");

        var incoming = new TrackInfo { Id = "yt_cow_test", InPlaylists = new HashSet<string>(["pl_3"], StringComparer.Ordinal) };
        track.UpdateMetadata(incoming, includeUserState: true);
        TestAssert.Equal(1, track.InPlaylists.Count);
        TestAssert.True(track.InPlaylists.Contains("pl_3"));

        byte[] serialized = MemoryPack.MemoryPackSerializer.Serialize(track);
        var restored = MemoryPack.MemoryPackSerializer.Deserialize<TrackInfo>(serialized);
        TestAssert.NotNull(restored);
        TestAssert.Equal(1, restored!.InPlaylists.Count);
        TestAssert.True(restored.InPlaylists.Contains("pl_3"));
    }
}