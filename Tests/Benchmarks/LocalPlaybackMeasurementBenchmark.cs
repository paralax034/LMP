using System.Diagnostics;
using LMP.Core.Audio.Cache;
using LMP.Core.Audio.Interfaces;
using LMP.Tests.Framework;

namespace LMP.Tests.Benchmarks;

/// <summary>Opt-in process measurement for local synthetic WebM/Opus playback through WASAPI.</summary>
public static class LocalPlaybackMeasurementBenchmark
{
    [TestMethod(TestCategory.Benchmark, "Local synthetic playback process measurement", Group = TestGroups.Audio, TimeoutSeconds = 45)]
    public static async Task MeasureLocalPlaybackAsync()
    {
        string? path = Environment.GetEnvironmentVariable("LMP_BENCHMARK_LOCAL_AUDIO");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
        {
            TestAssert.Skip("Set LMP_BENCHMARK_LOCAL_AUDIO to an existing absolute path to a synthetic WebM/Opus file");
            return;
        }

        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LMP_BENCHMARK_WASAPI") != "1")
        {
            TestAssert.Skip("Set LMP_BENCHMARK_WASAPI=1 on Windows to use the audio device");
            return;
        }

        AudioHotPathBenchmarks.SkipIfUnoptimizedCodegen();
        string cachePath = Path.Combine(Path.GetTempPath(), "LMP-playback-benchmark-" + Guid.NewGuid().ToString("N"));
        var previousCache = AudioSourceFactory.GlobalCache;
        try
        {
            await using var cache = new AudioCacheManager(cachePath);
            AudioSourceFactory.InitializeGlobalCache(cache);
            await using var player = new AudioPlayer(new AudioPlayerOptions());
            using var process = Process.GetCurrentProcess();
            var baseline = await MeasureAsync(process, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var descriptor = new ResolvedStreamDescriptor
            {
                TrackId = "synthetic_local_benchmark",
                Url = path,
                Format = AudioFormat.WebM,
                Codec = AudioCodec.Opus,
                BitrateKbps = 128,
                ContentLengthBytes = new FileInfo(path).Length,
                Origin = StreamSource.DiskCacheFull
            };
            await player.PlayAsync(descriptor).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            TimeSpan positionStart = player.Position;
            var playback = await MeasureAsync(process, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            TimeSpan positionEnd = player.Position;
            Log.Info($"[LocalPlaybackBenchmark] Runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, dynamicCode={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled}, source=local WebM/Opus, backend={player.GetActivePipeline()?.Backend.Name}");
            Log.Info($"[LocalPlaybackBenchmark] Baseline: {baseline}");
            Log.Info($"[LocalPlaybackBenchmark] Playback: {playback}, positionStartSeconds={positionStart.TotalSeconds:F3}, positionEndSeconds={positionEnd.TotalSeconds:F3}, state={player.DetailedState}");
            TestAssert.Equal("WASAPI-ZeroCopy", player.GetActivePipeline()?.Backend.Name);
            TestAssert.Equal(PlayerState.Playing, player.DetailedState);
            TestAssert.True((positionEnd - positionStart).TotalSeconds >= 8, "Playback must advance throughout the measurement");
            await player.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            AudioSourceFactory.InitializeGlobalCache(previousCache);
            try { Directory.Delete(cachePath, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<string> MeasureAsync(Process process, TimeSpan duration)
    {
        process.Refresh();
        TimeSpan cpuStart = process.TotalProcessorTime;
        long allocatedStart = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        long peakWorkingSet = 0;
        long peakPrivate = 0;
        while (sw.Elapsed < duration)
        {
            process.Refresh();
            peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
            peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
            await Task.Delay(100).ConfigureAwait(false);
        }

        process.Refresh();
        double cpuSeconds = (process.TotalProcessorTime - cpuStart).TotalSeconds;
        long allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedStart;
        return $"wallSeconds={sw.Elapsed.TotalSeconds:F3}, cpuSeconds={cpuSeconds:F3}, sampledPeakWorkingSetBytes={peakWorkingSet}, sampledPeakPrivateBytes={peakPrivate}, managedAllocatedBytes={allocatedBytes}, managedHeapBytes={GC.GetTotalMemory(forceFullCollection: false)}";
    }
}
