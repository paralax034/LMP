using LMP.UI.Dialogs;

namespace LMP.UI.Services;

/// <summary>
/// UI service for playlist editing: displays dialogs and coordinates UI flow.
/// Domain logic (cloning, linking, unlinking) is strictly delegated to <see cref="PlaylistService"/>.
/// </summary>
public sealed class PlaylistEditService
{
    private readonly PlaylistService _playlistService;
    private readonly CookieAuthService _auth;
    private readonly DialogService _dialog;
    private readonly NotificationService _notifications;

    private static LocalizationService SL => LocalizationService.Instance;

    public PlaylistEditService(
        PlaylistService playlistService,
        CookieAuthService auth,
        NotificationService notifications,
        DialogService dialog)
    {
        _playlistService = playlistService;
        _auth = auth;
        _notifications = notifications;
        _dialog = dialog;
    }

    public sealed record EditResult(bool Changed, Playlist Playlist);

    /// <summary>
    /// Displays the create-playlist dialog, persists the new playlist with optional initial tracks,
    /// and optionally links it to the authenticated YouTube Music account.
    /// </summary>
    public Task<Playlist?> CreatePlaylistAsync(
        IReadOnlyList<TrackInfo>? initialTracks = null,
        CancellationToken ct = default) =>
        CreatePlaylistAsync(initialTracks, CaptureOwnerScope(), ct);

    internal TrackRegistry.OwnerScope CaptureOwnerScope() => _playlistService.CaptureOwnerScope();

    internal async Task<Playlist?> CreatePlaylistAsync(IReadOnlyList<TrackInfo>? initialTracks,
        TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (!_playlistService.IsOwnerScopeCurrent(scope, ct)) return null;
        var result = await _dialog.ShowCreatePlaylistDialogAsync();
        if (result == null || string.IsNullOrWhiteSpace(result.Name) || !_playlistService.IsOwnerScopeCurrent(scope, ct))
            return null;

        var trimmedName = result.Name.Trim();
        var playlist = await _playlistService.CreatePlaylistForOwnerAsync(
            name: trimmedName,
            description: result.Description,
            thumbnailUrl: result.ThumbnailUrl,
            customColor: result.CustomColor,
            computedColor: result.ComputedColor,
            scope: scope,
            ct: ct).ConfigureAwait(false);
        if (playlist == null || !_playlistService.IsOwnerScopeCurrent(scope, ct)) return null;

        if (initialTracks is { Count: > 0 })
        {
            await _playlistService.AddTracksToPlaylistAsync(playlist.Id, initialTracks, scope, ct)
                .ConfigureAwait(false);
            if (!_playlistService.IsOwnerScopeCurrent(scope, ct)) return null;
        }

        if (result.SyncToCloud && _auth.IsAuthenticated)
        {
            await _playlistService.LinkToCloudAsync(playlist.Id, scope, ct).ConfigureAwait(false);
            if (!_playlistService.IsOwnerScopeCurrent(scope, ct)) return null;
        }

        return playlist;
    }

    /// <summary>
    /// Coordinates the process of editing playlist metadata and cloud linking.
    /// </summary>
    /// <param name="playlistId">The identifier of the playlist being edited.</param>
    /// <param name="lockNavigation">Delegate to lock UI navigation during long-running network operations.</param>
    /// <param name="unlockNavigation">Delegate to unlock UI navigation.</param>
    /// <returns>The editing result containing the updated playlist model, or <c>null</c> if canceled.</returns>
    public Task<EditResult?> EditPlaylistAsync(string playlistId,
        Action<string> lockNavigation, Action unlockNavigation) =>
        EditPlaylistAsync(playlistId, lockNavigation, unlockNavigation, CaptureOwnerScope());

    internal async Task<EditResult?> EditPlaylistAsync(string playlistId,
        Action<string> lockNavigation, Action unlockNavigation, TrackRegistry.OwnerScope scope)
    {
        var playlist = await _playlistService.GetPlaylistAsync(playlistId, scope, CancellationToken.None).ConfigureAwait(false);
        if (playlist == null || !_playlistService.IsOwnerScopeCurrent(scope)) return null;

        if (!playlist.IsEditable)
        {
            var message = !string.IsNullOrEmpty(playlist.Author)
                ? string.Format(SL["Playlist_ReadOnly_ByAuthor"], playlist.Author)
                : SL["Playlist_ReadOnly"];

            await _dialog.ShowInfoAsync(SL["Dialog_Warning_Title"], message);
            return null;
        }

        var tracks = await _playlistService.GetPlaylistTracksAsync(playlistId, scope, CancellationToken.None).ConfigureAwait(false);
        if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
        var result = await _dialog.ShowEditPlaylistDialogAsync(playlist, tracks);
        if (result == null || !_playlistService.IsOwnerScopeCurrent(scope)) return null;

        if (result.ShouldCreateCopy)
            return await CreateCopyAsync(playlist, result, lockNavigation, unlockNavigation, scope).ConfigureAwait(false);

        bool changed = false;
        bool nameChanged = false;
        bool descChanged = false;
        bool thumbChanged = false;
        string baselineName = playlist.Name;
        string? baselineDesc = playlist.Description;

        // 1. Rename
        if (!LibraryService.IsSystemPlaylist(playlistId))
        {
            var newName = result.Name?.Trim();
            if (!string.IsNullOrWhiteSpace(newName) &&
                !string.Equals(newName, playlist.Name, StringComparison.Ordinal))
            {
                playlist.Name = newName;
                changed = true;
                nameChanged = true;
            }
        }

        // 2. Thumbnail
        if (!string.Equals(result.ThumbnailUrl, playlist.ThumbnailUrl, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(result.ThumbnailUrl))
            {
                if (PlaylistEditorViewModel.IsValidUri(result.ThumbnailUrl))
                {
                    playlist.ThumbnailUrl = result.ThumbnailUrl;
                    playlist.ComputedColor = null;
                    changed = true;
                    thumbChanged = true;
                }
                else
                {
                    Log.Warn($"[PlaylistEdit] Invalid thumbnail path: {result.ThumbnailUrl}");

                    await _notifications.ShowToastAsync(
                        titleKey: "Dialog_Warning_Title",
                        messageKey: "Error_InvalidThumbnailUrl",
                        severity: NotificationSeverity.Warning);
                }
            }
            else
            {
                playlist.ThumbnailUrl = null;
                playlist.ComputedColor = null;
                changed = true;
                thumbChanged = true;
            }
        }

        // 3. Description
        if (!string.Equals(result.Description?.Trim(), playlist.Description?.Trim(), StringComparison.Ordinal))
        {
            playlist.Description = result.Description?.Trim();
            changed = true;
            descChanged = true;
        }

        // 4. Custom Color
        if (!string.Equals(result.CustomColor, playlist.CustomColor, StringComparison.Ordinal))
        {
            playlist.CustomColor = result.CustomColor;
            changed = true;
        }

        // 5. Computed Color
        if (result.ComputedColor != null &&
            !string.Equals(result.ComputedColor, playlist.ComputedColor, StringComparison.OrdinalIgnoreCase))
        {
            playlist.ComputedColor = result.ComputedColor;
            changed = true;
        }

        // Save the edited metadata before changing the linking status
        if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
        if (changed)
        {
            playlist.UpdatedAt = DateTime.Now;
            if (!await _playlistService.AddOrUpdatePlaylistAsync(playlist, scope).ConfigureAwait(false)) return null;

            bool staysSynced = playlist.IsCloudBound &&
                               (!result.SyncToCloud.HasValue || result.SyncToCloud.Value);
            if (staysSynced && (nameChanged || descChanged || thumbChanged))
            {
                _playlistService.EnqueueCloudMetadataUpdate(
                    playlist,
                    newName: nameChanged ? playlist.Name : null,
                    baselineName: baselineName,
                    newDescription: descChanged ? (playlist.Description ?? string.Empty) : null,
                    baselineDescription: baselineDesc,
                    newThumbnailUrl: playlist.ThumbnailUrl,
                    thumbnailChanged: thumbChanged,
                    scope: scope);
            }
            if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
        }

        // 6. Sync toggle: executed strictly after committing metadata to avoid overwriting cloud identifiers
        if (result.SyncToCloud.HasValue && result.SyncToCloud.Value != playlist.IsFromAccount)
        {
            bool wantsSync = result.SyncToCloud.Value;

            if (wantsSync && !playlist.IsFromAccount && _auth.IsAuthenticated)
            {
                bool linked = await TryLinkToCloudAsync(playlistId, lockNavigation, unlockNavigation, scope).ConfigureAwait(false);
                if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
                if (linked)
                {
                    var fresh = await _playlistService.GetPlaylistAsync(playlistId, scope, CancellationToken.None).ConfigureAwait(false);
                    if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
                    if (fresh != null)
                    {
                        playlist.YoutubeId = fresh.YoutubeId;
                        playlist.SyncMode = fresh.SyncMode;
                    }
                    changed = true;
                }
            }
            else if (!wantsSync && playlist.IsFromAccount)
            {
                bool unlinked = await TryUnlinkFromCloudAsync(playlist, scope).ConfigureAwait(false);
                if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
                if (unlinked)
                {
                    playlist.YoutubeId = null;
                    playlist.SyncMode = PlaylistSyncMode.LocalOnly;
                    changed = true;
                }
            }
        }

        if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
        if (changed)
        {
            await _notifications.ShowToastAsync(
                titleKey: "EditPlaylist_Saved",
                messageKey: "EditPlaylist_Saved",
                severity: NotificationSeverity.Success,
                durationMs: 2000);

            if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
            NotificationService.PlaySuccessSound();
        }

        return new EditResult(changed, playlist);
    }

    private async Task<EditResult?> CreateCopyAsync(
        Playlist original,
        EditPlaylistResult editorResult,
        Action<string> lockNavigation,
        Action unlockNavigation,
        TrackRegistry.OwnerScope scope)
    {
        _ = lockNavigation;
        _ = unlockNavigation;
        try
        {
            var copyName = string.IsNullOrWhiteSpace(editorResult.Name)
                ? original.Name
                : editorResult.Name.Trim();

            if (string.Equals(copyName, original.Name, StringComparison.Ordinal))
                copyName = $"{copyName} ({SL["Playlist_CopySuffix"]})";

            var copy = await _playlistService.CreateCopyAsync(
                original.Id,
                copyName,
                editorResult.Description,
                editorResult.CustomColor,
                editorResult.ComputedColor,
                editorResult.ThumbnailUrl, scope).ConfigureAwait(false);
            if (copy == null || !_playlistService.IsOwnerScopeCurrent(scope)) return null;

            await _notifications.ShowToastAsync(
                titleKey: "EditPlaylist_CopyCreated",
                messageKey: "EditPlaylist_CopyCreated",
                severity: NotificationSeverity.Success,
                durationMs: 2500);

            if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;
            NotificationService.PlaySuccessSound();
            return new EditResult(true, copy);
        }
        catch (Exception ex)
        {
            Log.Error($"[PlaylistEdit] Copy creation failed: {ex.Message}");
            if (!_playlistService.IsOwnerScopeCurrent(scope)) return null;

            await _notifications.ShowToastAsync(
                titleKey: "Dialog_Error_Title",
                messageKey: "EditPlaylist_CopyFailed",
                messageArgs: [ex.Message],
                severity: NotificationSeverity.Error);

            _notifications.TryPlayErrorSound();
            return null;
        }
    }

    private async Task<bool> TryLinkToCloudAsync(
        string localPlaylistId,
        Action<string> lockNavigation,
        Action unlockNavigation,
        TrackRegistry.OwnerScope scope)
    {
        _ = lockNavigation;
        _ = unlockNavigation;
        try
        {
            bool success = await _playlistService.LinkToCloudAsync(localPlaylistId, scope).ConfigureAwait(false);
            if (!_playlistService.IsOwnerScopeCurrent(scope)) return false;
            if (!success)
            {
                await _notifications.ShowToastAsync(
                    titleKey: "Dialog_Error_Title",
                    messageKey: "Playlist_CloudCreateFailed",
                    severity: NotificationSeverity.Error);

                _notifications.TryPlayErrorSound();
                return false;
            }

            await _notifications.ShowToastAsync(
                titleKey: "EditPlaylist_Linked",
                messageKey: "EditPlaylist_Linked",
                severity: NotificationSeverity.Success,
                durationMs: 3000);

            NotificationService.PlaySuccessSound();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[PlaylistEdit] Cloud link failed: {ex.Message}");
            if (!_playlistService.IsOwnerScopeCurrent(scope)) return false;

            await _notifications.ShowToastAsync(
                titleKey: "Dialog_Error_Title",
                messageKey: "Playlist_CloudLinkFailed",
                messageArgs: [ex.Message],
                severity: NotificationSeverity.Error,
                durationMs: 5000);

            _notifications.TryPlayErrorSound();
            return false;
        }
    }

    private async Task<bool> TryUnlinkFromCloudAsync(Playlist playlist, TrackRegistry.OwnerScope scope)
    {
        var confirm = await _dialog.ConfirmAsync(
            SL["Dialog_Confirm_Title"],
            SL["Playlist_UnlinkConfirm"] +
                   "The playlist will remain in your YouTube account, " +
                   "but local changes will no longer sync.",
            SL["Playlist_Unlink"],
            SL["Button_Cancel"]);

        if (!confirm || !_playlistService.IsOwnerScopeCurrent(scope)) return false;

        if (!await _playlistService.UnlinkFromCloudAsync(playlist.Id, scope).ConfigureAwait(false) ||
            !_playlistService.IsOwnerScopeCurrent(scope)) return false;

        await _notifications.ShowToastAsync(
            titleKey: "EditPlaylist_Unlinked",
            messageKey: "EditPlaylist_Unlinked",
            severity: NotificationSeverity.Info,
            durationMs: 2500);

        return true;
    }
}