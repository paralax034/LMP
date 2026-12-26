using Avalonia.Threading;
using LMP.Core.Youtube.Music;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.Features.Queue;

public sealed record RadioSeedCard(string Id, string Title, string Artist, string Cover, int Plays, string Hint, string ActionName);
public sealed record RadioSeedShelf(string Label, RadioSeedCard[] Cards, string EmptyLabel)
{
    public bool IsEmpty => Cards.Length == 0;
}

public sealed partial class QueueViewModel
{
    private ListeningAnalyticsService? _analytics;
    private CancellationTokenSource? _seedLoad;
    private List<YtmFilterToken> _seedFilters = [];
    private RadioOwnerContext _seedOwner;
    private IDisposable? _seedEviction;
    private long _seedCapturedAt;
    private long _seedViewGeneration;
    internal static readonly TimeSpan SeedRetention = TimeSpan.FromSeconds(10);

    [ObservableProperty] public partial IReadOnlyList<RadioSeedShelf> RadioSeeds { get; private set; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(QueueActivity))]
    public partial bool LoadingSeeds { get; private set; }
    [ObservableProperty] public partial bool SeedUnavailable { get; private set; }
    [ObservableProperty] public partial bool SeedsFailed { get; private set; }
    [ObservableProperty] public partial double SeedSize { get; set; } = 128;
    [ObservableProperty] public partial double SeedStride { get; set; } = 144;
    [ObservableProperty] public partial double SeedViewportWidth { get; set; } = double.NaN;
    [ObservableProperty] public partial ImageQuality SeedQuality { get; set; } = ImageQuality.Medium;

    [RelayCommand]
    private void ReloadSeeds() => UpdateDiscovery(refresh: true);

    private void LeaveDiscovery()
    {
        // A pending click belongs to its visit even when the same shelves survive a short tab switch.
        _seedViewGeneration++;
        if (_seedLoad != null || SeedsFailed || !ShowEmpty || RadioSeeds.Count == 0 || IsEffectivelySuspended)
        {
            ResetDiscovery();
            return;
        }

        SeedUnavailable = false;
        // Fast tab switches keep one bounded set of realized tiles. Leaving it hidden
        // does not start any work, and it never pins covers for the lifetime of the app.
        _seedEviction?.Dispose();
        _seedEviction = DispatcherTimer.RunOnce(() =>
        {
            if (!_isPageActive) ResetDiscovery();
        }, SeedRetention);
    }

    private void ResetDiscovery()
    {
        _seedEviction?.Dispose();
        _seedEviction = null;
        _analytics?.StatisticsChanged -= OnStatisticsChanged;
        _analytics = null;
        _seedLoad?.Cancel();
        _seedLoad = null;
        RadioSeeds = [];
        LoadingSeeds = SeedsFailed = SeedUnavailable = false;
    }

    private void OnStatisticsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_analytics != null) UpdateDiscovery(refresh: true);
    });

    private void UpdateDiscovery(bool refresh = false)
    {
        var owner = PlayerControl.CaptureRadioIntent().Owner;
        if (_disposed || !ShowEmpty || IsEffectivelySuspended || (_analytics != null && _seedOwner != owner))
        {
            if (_analytics != null) ResetDiscovery();
            if (_disposed || !ShowEmpty || IsEffectivelySuspended) return;
        }
        if (!_isPageActive)
        {
            // An owner, language or listening-history change invalidates hidden contents
            // immediately. Never fetch replacement data for an inactive page.
            if (refresh && _analytics != null) ResetDiscovery();
            return;
        }

        if (_seedEviction != null)
        {
            _seedEviction.Dispose();
            _seedEviction = null;
            // Do not let repeated quick visits keep a rolling day/week/month snapshot forever.
            refresh |= Environment.TickCount64 - _seedCapturedAt >= 60000;
        }
        if (_analytics == null)
        {
            _analytics = AppEntry.Services.GetRequiredService<ListeningAnalyticsService>();
            _analytics.StatisticsChanged += OnStatisticsChanged;
        }
        else if (!refresh) return;

        _seedLoad?.Cancel();
        _seedLoad = new CancellationTokenSource();
        _seedOwner = owner;
        RadioSeeds = [];
        LoadingSeeds = true;
        SeedsFailed = SeedUnavailable = false;
        _ = LoadSeedsAsync(_analytics, _seedLoad);
    }

    private async Task LoadSeedsAsync(ListeningAnalyticsService analytics, CancellationTokenSource source)
    {
        var ct = source.Token;
        try
        {
            var end = DateTimeOffset.UtcNow;
            var shelves = new List<RadioSeedShelf>(3);
            foreach (var (days, key) in new[] { (1, "Radio_Day"), (7, "Radio_Week"), (30, "Radio_Month") })
            {
                long from = end.AddDays(-days).ToUnixTimeMilliseconds();
                var rows = await Task.Run(() => analytics.GetRadioCandidatesAsync(from, end.ToUnixTimeMilliseconds(), ct), ct);
                if (ct.IsCancellationRequested || _seedOwner != PlayerControl.CaptureRadioIntent().Owner) return;

                var cards = new RadioSeedCard[Math.Min(20, rows.Count)];
                for (int i = 0; i < cards.Length; i++)
                {
                    var row = rows[i];
                    var plays = LocalizationService.Instance.GetPlural("Radio_Plays", row.CompletedCount);
                    var hint = $"{L["Player_Play"]} · {plays}";
                    cards[i] = new(row.TrackId, row.Title, row.Author, row.ThumbnailUrl, row.CompletedCount, hint,
                        $"{hint} · {row.Title} — {row.Author}");
                }
                shelves.Add(new(L[key], cards, L["Radio_NoPlays"]));
            }
            _seedCapturedAt = Environment.TickCount64;
            RadioSeeds = shelves;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) SeedsFailed = true;
            Log.Debug($"[Queue] Failed to load listening statistics: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_seedLoad, source))
            {
                _seedLoad = null;
                LoadingSeeds = false;
            }
            source.Dispose();
        }
    }

    [RelayCommand]
    private Task StartSeedRadioAsync(RadioSeedCard? card) => ActivateSeedAsync(card, radio: true);

    [RelayCommand]
    private Task PlaySeedAsync(RadioSeedCard? card) => ActivateSeedAsync(card, radio: false);

    private async Task ActivateSeedAsync(RadioSeedCard? card, bool radio)
    {
        if (card == null || !ShowEmpty || !_isPageActive || !RadioSeeds.Any(shelf => Array.IndexOf(shelf.Cards, card) >= 0)) return;
        var intent = PlayerControl.CaptureRadioIntent();
        if (intent.Owner != _seedOwner) return;
        var cards = RadioSeeds;
        long generation = _seedViewGeneration;
        SeedUnavailable = false;
        try
        {
            var track = await LibService.GetTrackAsync(card.Id);
            if (generation != _seedViewGeneration || !ReferenceEquals(cards, RadioSeeds) || !ShowEmpty || !_isPageActive ||
                intent != PlayerControl.CaptureRadioIntent()) return;
            if (track == null || !RadioAnchor.IsUsableSeed(track))
            {
                SeedUnavailable = true;
                return;
            }
            if (radio)
                await PlayerControl.StartDiscoveryRadioAsync(track, intent,
                    PlayerControl.CaptureFailedStartFilters(intent.Owner) ?? _seedFilters);
            else
                await PlayerControl.PlayTrackAsync(track);
        }
        catch (Exception ex)
        {
            if (generation == _seedViewGeneration && _isPageActive && ReferenceEquals(cards, RadioSeeds)) SeedUnavailable = true;
            Log.Debug($"[Queue] Failed to activate suggested track: {ex.Message}");
        }
    }
}
