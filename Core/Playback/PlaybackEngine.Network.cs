namespace LMP.Core.Playback;

public sealed partial class PlaybackEngine
{
    #region Network Events

    private void SubscribeNetworkManagerEvents()
    {
        _networkManager.NetworkRebuilt += HandleNetworkManagerRebuilt;
    }

    private void UnsubscribeNetworkManagerEvents()
    {
        _networkManager.NetworkRebuilt -= HandleNetworkManagerRebuilt;
    }

    private void HandleNetworkManagerRebuilt()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        Log.Info("[PlaybackEngine] Received NetworkRebuilt from NetworkManager. Pre-warming connections...");
        AudioSourceFactory.PreWarmCdnConnections(
            _networkManager.AudioClient, _lifetimeCts.Token);
    }

    #endregion

    #region Network Starvation Handling

    internal void NotifyNetworkStarvation()
    {
        Log.Info("[PlaybackEngine] Network starvation detected — forcing HTTP client rebuild via NetworkManager");
        _networkManager.RebuildAll("Audio stream starvation", force: false);
    }

    #endregion

    #region Source-Level Network Events

    private void HandleSourceNetworkStalled(string trackId)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        if (!string.Equals(CurrentTrack?.Id, trackId, StringComparison.Ordinal))
            return;

        Log.Warn($"[PlaybackEngine] Source-level stall: track='{trackId}' — " +
                 "triggering proactive HTTP rebuild before PCM underrun");

        NotifyNetworkStarvation();
    }

    private void HandleSourceNetworkRecovered(string trackId)
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        if (!string.Equals(CurrentTrack?.Id, trackId, StringComparison.Ordinal))
            return;

        Log.Info($"[PlaybackEngine] Source-level network recovered: track='{trackId}'");

        AudioSourceFactory.PreWarmCdnConnections(
            _networkManager.AudioClient, _lifetimeCts.Token);
    }

    #endregion

    #region Watchdog & Tunnel Helpers

    private void HandleCdnTunnelDead()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        Log.Warn("[PlaybackEngine] CdnPreWarmer: tunnel dead detected — triggering proactive rebuild");
        NotifyNetworkStarvation();
    }

    #endregion
}