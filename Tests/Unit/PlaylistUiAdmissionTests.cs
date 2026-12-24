using LMP.Tests.Framework;
using LMP.UI.Features.Playlist;

namespace LMP.Tests.Unit;

public static class PlaylistUiAdmissionTests
{
    [TestMethod(TestCategory.Unit, "Playlist sync: delayed dialog must not target a replacement page or owner", Group = TestGroups.Playlists)]
    public static async Task TestPlaylistOperationGenerationAsync()
    {
        var scope = new TrackRegistry.OwnerScope("fixture-A");
        var currentScope = scope;
        string currentPlaylist = "fixture-X";
        using var loadX = new CancellationTokenSource();
        using var loadY = new CancellationTokenSource();
        using var loadReturnedX = new CancellationTokenSource();
        var currentLoad = loadX;
        int commits = 0;

        async Task CommitAfterDialogAsync(Task dialog)
        {
            await dialog.ConfigureAwait(false);
            if (PlaylistViewModel.MatchesPlaylistOperation("fixture-X", scope, loadX,
                    currentPlaylist, currentScope, currentLoad))
                commits++;
        }

        await CommitAfterDialogAsync(Task.CompletedTask).ConfigureAwait(false);
        TestAssert.Equal(1, commits);

        var dialog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = CommitAfterDialogAsync(dialog.Task);
        currentPlaylist = "fixture-Y";
        currentLoad = loadY;
        dialog.SetResult();
        await delayed.ConfigureAwait(false);
        TestAssert.Equal(1, commits);

        currentPlaylist = "fixture-X";
        currentLoad = loadReturnedX;
        await CommitAfterDialogAsync(Task.CompletedTask).ConfigureAwait(false);
        TestAssert.Equal(1, commits);

        currentLoad = loadX;
        currentScope = new TrackRegistry.OwnerScope("fixture-B");
        await CommitAfterDialogAsync(Task.CompletedTask).ConfigureAwait(false);
        currentScope = new TrackRegistry.OwnerScope("fixture-A");
        await CommitAfterDialogAsync(Task.CompletedTask).ConfigureAwait(false);
        TestAssert.Equal(1, commits);
    }
}
