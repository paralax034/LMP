using System.Text.Json;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>
/// Unit tests for the auto-update subsystem and assembly metadata integrity.
/// Verifies parsing of git tags, commit numbers, SourceGen DTOs, and test filtering.
/// </summary>
public static class UpdateTests
{
    [TestMethod(TestCategory.Unit, "Parse Commit Count from Git Tag Formats", Group = TestGroups.System, Order = 1)]
    public static Task TestCommitCountParsingAsync()
    {
        TestAssert.Equal(185, UpdateService.ParseCommitCountFromTag("dev-185"));
        TestAssert.Equal(172, UpdateService.ParseCommitCountFromTag("v0.0.172"));
        TestAssert.Equal(172, UpdateService.ParseCommitCountFromTag("#172"));
        TestAssert.Equal(172, UpdateService.ParseCommitCountFromTag("172"));
        TestAssert.Equal(172, UpdateService.ParseCommitCountFromTag("0.0.172"));
        TestAssert.Equal(172, UpdateService.ParseCommitCountFromTag("0.0.172+abc1234"));
        TestAssert.Equal(0, UpdateService.ParseCommitCountFromTag("invalid-tag"));
        TestAssert.Equal(0, UpdateService.ParseCommitCountFromTag(string.Empty));

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Extract Commit Count from Rolling Release", Group = TestGroups.System, Order = 2)]
    public static Task TestRollingDevReleaseExtractionAsync()
    {
        var release = new GitHubReleaseDto
        {
            TagName = "dev",
            Name = "LMP Dev Build (Latest)",
            Prerelease = true,
            Body = """
            # 🎵 LMP Dev Build (Latest)
            | Parameter | Value |
            |---|---|
            | Latest Version | `190-7f2a1b4` |
            | Commit Number | `190` |
            | Snapshot Tag | [`dev-190`](https://github.com/paralax034/LMP/releases/tag/dev-190) |
            """,
            Assets =
            [
                new GitHubAssetDto
                {
                    Name = "LMP-Release-latest.zip",
                    Size = 19000000,
                    BrowserDownloadUrl = "https://github.com/paralax034/LMP/releases/download/dev/LMP-Release-latest.zip"
                }
            ]
        };

        int extractedCommit = UpdateService.ExtractCommitCountFromRelease(release);
        TestAssert.Equal(190, extractedCommit);

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "GitHubReleaseDto SourceGen Deserialization", Group = TestGroups.System, Order = 3)]
    public static Task TestReleaseDtoDeserializationAsync()
    {
        const string json = """
        {
          "tag_name": "dev",
          "name": "LMP Dev Build (Latest)",
          "prerelease": true,
          "body": "| Commit Number | `205` |",
          "published_at": "2026-10-08T12:00:00Z",
          "assets": [
            {
              "name": "LMP-Release-latest.zip",
              "size": 18456000,
              "browser_download_url": "https://github.com/paralax034/LMP/releases/download/dev/LMP-Release-latest.zip"
            }
          ]
        }
        """;

        var dto = TestAssert.NotNull(JsonSerializer.Deserialize(json, AppJsonContext.Default.GitHubReleaseDto));

        TestAssert.Equal("dev", dto.TagName);
        TestAssert.Equal("LMP Dev Build (Latest)", dto.Name);
        TestAssert.True(dto.Prerelease);
        TestAssert.Equal(1, dto.Assets.Count);
        TestAssert.Equal("LMP-Release-latest.zip", dto.Assets[0].Name);
        TestAssert.Equal(18456000L, dto.Assets[0].Size);

        int commit = UpdateService.ExtractCommitCountFromRelease(dto);
        TestAssert.Equal(205, commit);

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Prune Only Journal-Owned Update Backups", Group = TestGroups.System, Order = 4)]
    public static Task TestCleanupPassAsync()
    {
        // Isolated sandbox: neither the exe directory nor the actual %LOCALAPPDATA%/LMP/Update are touched.
        string root = Path.Combine(Path.GetTempPath(), $"LMP_UpdateCleanupTest_{Guid.NewGuid():N}");
        string baseDir = Path.Combine(root, "app");
        string updateDir = Path.Combine(root, "Update");

        try
        {
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(updateDir);

            string oldFile = Path.Combine(baseDir, "LMP.exe.old");
            string liveFile = Path.Combine(baseDir, "LMP.exe");
            File.WriteAllText(oldFile, "unrelated-old");
            File.WriteAllText(liveFile, "old-binary");
            string payload = Path.Combine(updateDir, "payload.zip");
            File.WriteAllText(payload, "staged-update");

            // No journal: there is no evidence that these files belong to a completed install.
            UpdateService.CleanupPendingOldFiles(baseDir, updateDir, 42);
            TestAssert.True(File.Exists(oldFile));
            TestAssert.True(File.Exists(payload));

            string extracted = Path.Combine(baseDir, "fixture-extracted");
            Directory.CreateDirectory(extracted);
            File.WriteAllText(Path.Combine(extracted, "LMP.exe"), "new-binary");
            UpdateInstaller.InstallExtracted(extracted, baseDir, updateDir, 42, static () => { });
            string journal = Path.Combine(updateDir, UpdateInstaller.JournalName);
            string ownedBackup = Directory.GetFiles(baseDir, "*.lmp-update-*.old").Single();

            // A second portable install of the same version cannot consume our backup journal.
            string otherInstall = Path.Combine(root, "other");
            Directory.CreateDirectory(otherInstall);
            UpdateService.CleanupPendingOldFiles(otherInstall, updateDir, 42);
            TestAssert.True(File.Exists(journal));
            TestAssert.True(File.Exists(ownedBackup));

            UpdateService.CleanupPendingOldFiles(baseDir, updateDir, 42);
            TestAssert.False(File.Exists(ownedBackup), "Only an owned committed backup should be pruned");
            TestAssert.False(File.Exists(journal));
            TestAssert.True(File.Exists(oldFile), "Cleanup touched an unrelated .old file");
            TestAssert.True(File.Exists(payload), "Cleanup touched another update payload");
            TestAssert.Equal("new-binary", File.ReadAllText(liveFile));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "TestRunner canonical groups, exact filters and collection reuse", Group = TestGroups.System, Order = 5)]
    public static Task TestFrameworkGroupsAndFilterPerfAsync()
    {
        TestAssert.Equal(TestGroups.Storage, TestGroups.Normalize("Cache"));
        TestAssert.Equal(TestGroups.Playlists, TestGroups.Normalize("PlaylistOrder"));
        var groups = TestDiscovery.GetAllGroups();
        TestAssert.True(groups.Contains(TestGroups.Storage));
        TestAssert.True(groups.Contains(TestGroups.System));

        using var vm = new UI.Features.Debug.TestRunnerViewModel();
        var initialCollection = vm.FilteredTests;
        var all = vm.AllTests.Select(t => t.Descriptor.Id).ToArray();
        var atomicFiles = vm.AllTests.Where(t => t.Descriptor.ClassName == nameof(AtomicFileTests))
            .Select(t => t.Descriptor.Id).ToArray();
        TestAssert.True(atomicFiles.Length >= 2 && atomicFiles.Length < all.Length, "Expected real filter fixtures");

        void Expect(IEnumerable<string> ids)
        {
            TestAssert.True(ReferenceEquals(initialCollection, vm.FilteredTests), "Filtering replaced the collection");
            TestAssert.True(vm.FilteredTests.Select(t => t.Descriptor.Id).SequenceEqual(ids), "Filter returned incorrect IDs");
        }

        vm.SearchFilter = " atomicfiletests ";
        Expect(atomicFiles);
        vm.SelectedGroup = TestGroups.System;
        Expect([]);
        vm.SelectedGroup = TestGroups.Storage;
        Expect(atomicFiles);
        vm.SelectedCategory = TestCategory.Benchmark;
        Expect([]);
        vm.SelectedCategory = TestCategory.Unit;
        Expect(atomicFiles);

        vm.SearchFilter = "";
        vm.SelectedGroup = null;
        vm.SelectedCategory = null;
        Expect(all);

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "TestRunner: unfinished test prevents overlap and reports unstarted cases", Group = TestGroups.System)]
    public static async Task TestRunnerUnfinishedWorkAsync(IServiceProvider services)
    {
        var runner = new TestRunner(services);
        var started = new List<string>();
        var completed = new List<TestResult>();
        runner.TestStarting += d => started.Add(d.Id);
        runner.TestCompleted += (_, r) => completed.Add(r);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sentinelCalls = 0;
        var held = Descriptor("held", async (_, ct) =>
        {
            entered.SetResult(ct);
            try
            {
                await release.Task.ConfigureAwait(false); // Ignore cancellation deliberately.
                throw new InvalidOperationException("Synthetic late fault");
            }
            finally { exited.TrySetResult(); }
        }, timeoutSeconds: 1);
        var sentinel = Descriptor("sentinel", (_, _) =>
        {
            Interlocked.Increment(ref sentinelCalls);
            return Task.CompletedTask;
        });

        try
        {
            var nextCategory = sentinel with { Id = "another-category", Category = TestCategory.Benchmark };
            var batch = runner.RunBatchAsync([held, sentinel, nextCategory]);
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            var results = await batch.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            TestAssert.Equal(TestRunState.Failed, results[0].State);
            TestAssert.Equal(TestRunState.NotRun, results[1].State);
            TestAssert.Equal(TestRunState.NotRun, results[2].State);
            TestAssert.True(token.WaitHandle.WaitOne(0), "Pending test lost its cancellation source");
            TestAssert.False(exited.Task.IsCompleted);

            var rerun = await runner.RunAsync(sentinel).ConfigureAwait(false);
            TestAssert.Equal(TestRunState.NotRun, rerun.State);
            TestAssert.Equal(0, sentinelCalls);
            TestAssert.True(started.SequenceEqual(["held"]));
            TestAssert.Equal(4, completed.Count);

            // Cancellation before admission also emits a completion, without a false start or pass.
            var fresh = new TestRunner(services);
            int freshStarts = 0, freshCompletions = 0;
            fresh.TestStarting += _ => freshStarts++;
            fresh.TestCompleted += (_, _) => freshCompletions++;
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var notRun = await fresh.RunAsync(sentinel, cancel.Token).ConfigureAwait(false);
            TestAssert.Equal(TestRunState.NotRun, notRun.State);
            TestAssert.Equal(0, freshStarts);
            TestAssert.Equal(1, freshCompletions);
            TestAssert.Equal(0, sentinelCalls);
        }
        finally
        {
            release.TrySetResult();
            if (entered.Task.IsCompleted)
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        }

        static TestDescriptor Descriptor(string id, TestInvoker invoke, int timeoutSeconds = 0) => new()
        {
            Id = id,
            DisplayName = id,
            Category = TestCategory.Unit,
            Group = TestGroups.System,
            ClassName = nameof(UpdateTests),
            Order = 0,
            RequiresNetwork = false,
            TimeoutSeconds = timeoutSeconds,
            Signature = TestParameterSignature.ServicesAndToken,
            Invoke = invoke,
        };
    }
}