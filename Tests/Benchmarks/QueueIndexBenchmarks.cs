using System.Diagnostics;
using LMP.Tests.Framework;

namespace LMP.Tests.Benchmarks;

public static class QueueIndexBenchmarks
{
    [TestMethod(TestCategory.Benchmark, "Queue index: full rebuild and filter cost", Group = TestGroups.Playlists)]
    public static Task BenchmarkQueueIndexAsync()
    {
        const int samples = 100;
        foreach (int count in new[] { 20, 200, 2_000, 20_000 })
        {
            var tracks = new TrackInfo[count];
            for (int i = 0; i < count; i++)
                tracks[i] = new TrackInfo { Id = $"local_fixture_{i}", Title = $"Synthetic track {i}" };

            var index = new CompactTrackIndex();
            int[] matches = [];
            var timings = new double[samples];
            for (int i = -10; i < samples; i++)
            {
                long start = Stopwatch.GetTimestamp();
                index.Load(tracks, null, null, null);
                int matched = index.Filter("synthetic", ref matches);
                if (i >= 0) timings[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                TestAssert.Equal(count, matched);
            }

            Array.Sort(timings);
            Console.WriteLine($"[Queue index] rows={count} p50={timings[49]:F3}ms p95={timings[94]:F3}ms max={timings[^1]:F3}ms");
        }
        return Task.CompletedTask;
    }
}
