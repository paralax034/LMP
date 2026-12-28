using System.Collections.ObjectModel;
using Avalonia.Threading;
using LMP.Core.Youtube.Search;

namespace LMP.UI.Dialogs;

public enum MergeAction { Skip, Merge, Duplicate, Import }

public sealed record SyncDecision(PlaylistSearchResult Playlist, MergeAction Action);

public sealed record SyncActionOption(MergeAction Action, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed partial class SyncSelectionViewModel : ViewModelBase
{
    private readonly List<SyncItemViewModel> _allItems = [];
    private readonly List<SyncItemViewModel> _conflictingItems = [];
    private readonly List<SyncItemViewModel> _nonConflictingItems = [];

    // Flag to prevent recursion on template change
    private bool _suppressTemplateSync;
    private readonly DispatcherTimer _searchDebounceTimer;

    public ObservableCollection<SyncItemViewModel> Items { get; } = [];

    // Global templates (replaces Toggles)

    public IReadOnlyList<SyncActionOption> ConflictTemplates { get; }
    public IReadOnlyList<SyncActionOption> NewTemplates { get; }

    [ObservableProperty]
    public partial SyncActionOption SelectedConflictTemplate { get; set; }

    [ObservableProperty]
    public partial SyncActionOption SelectedNewTemplate { get; set; }

    // Statistics

    [ObservableProperty]
    public partial string TotalSummary { get; set; } = "";

    [ObservableProperty]
    public partial string SelectedSummary { get; set; } = "";

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = "";

    // Commands

    public IRelayCommand ConfirmCommand { get; }
    public IRelayCommand CancelCommand { get; }

    /// <summary>
    /// Callback to close the dialog with a result.
    /// </summary>
    public Action<List<SyncDecision>>? OnResult { get; set; }

    public SyncSelectionViewModel(
        IEnumerable<PlaylistSearchResult> playlists,
        ISet<string> existingLocalNames,
        IReadOnlyDictionary<string, int>? trackCounts = null)
    {
        var L = LocalizationService.Instance;

        // Initialize template lists
        ConflictTemplates =
        [
            new SyncActionOption(MergeAction.Merge, L["Sync_Action_Merge"]),
            new SyncActionOption(MergeAction.Duplicate, L["Sync_Action_CreateNew"]),
            new SyncActionOption(MergeAction.Skip, L["Sync_Action_Skip"])
        ];

        NewTemplates =
        [
            new SyncActionOption(MergeAction.Import, L["Sync_Action_Import"]),
            new SyncActionOption(MergeAction.Skip, L["Sync_Action_Skip"])
        ];
        SelectedConflictTemplate = ConflictTemplates[0];
        SelectedNewTemplate = NewTemplates[0];

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchDebounceTimer.Tick += (s, e) =>
        {
            _searchDebounceTimer.Stop();
            ApplyFilter();
        };

        // Create items
        foreach (var p in playlists)
        {
            var hasConflict = existingLocalNames.Contains(p.Title);
            int trackCount = 0;
            trackCounts?.TryGetValue(p.Id.Value, out trackCount);

            var item = new SyncItemViewModel(p, hasConflict, trackCount,
                hasConflict ? ConflictTemplates : NewTemplates)
            {
                SelectedOption = hasConflict ? SelectedConflictTemplate : SelectedNewTemplate
            };
            item.PropertyChanged += OnItemPropertyChanged;

            _allItems.Add(item);

            if (hasConflict) _conflictingItems.Add(item);
            else _nonConflictingItems.Add(item);
        }

        // Populate Items already ordered (conflicts first) to avoid O(N^2) Moves on dialog open
        for (int i = 0; i < _conflictingItems.Count; i++)
            Items.Add(_conflictingItems[i]);
        for (int i = 0; i < _nonConflictingItems.Count; i++)
            Items.Add(_nonConflictingItems[i]);

        // Commands
        ConfirmCommand = new RelayCommand(() =>
        {
            var result = _allItems.Where(x => x.SelectedAction != MergeAction.Skip)
                .Select(x => new SyncDecision(x.Original, x.SelectedAction))
                .ToList();
            OnResult?.Invoke(result);
        });

        CancelCommand = new RelayCommand(() =>
        {
            OnResult?.Invoke([]);
        });

        UpdateTotalSummary();
        UpdateSelectedSummary();
    }

    private void OnItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_suppressTemplateSync || e.PropertyName != nameof(SyncItemViewModel.SelectedOption))
            return;

        UpdateSelectedSummary();
        SyncTemplatesFromItems();
    }

    partial void OnSelectedConflictTemplateChanged(SyncActionOption value) =>
        ApplyTemplate(_conflictingItems, ConflictTemplates, value);

    partial void OnSelectedNewTemplateChanged(SyncActionOption value) =>
        ApplyTemplate(_nonConflictingItems, NewTemplates, value);

    private void ApplyTemplate(List<SyncItemViewModel> group, IReadOnlyList<SyncActionOption> options, SyncActionOption value)
    {
        if (_suppressTemplateSync || value == null || group.Count == 0) return;

        var option = options.First(x => x.Action == value.Action);
        _suppressTemplateSync = true;
        try
        {
            foreach (var item in group)
                item.SelectedOption = option;
        }
        finally
        {
            _suppressTemplateSync = false;
        }
        UpdateSelectedSummary();
    }

    partial void OnSearchQueryChanged(string value)
    {
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    /// <summary>
    /// If the user manually changes an item, check if the template is out of sync.
    /// (If all items in the group are identical, set this template; otherwise, do nothing).
    /// </summary>
    private void SyncTemplatesFromItems()
    {
        if (_suppressTemplateSync) return;
        _suppressTemplateSync = true;

        if (_conflictingItems.Count > 0)
        {
            var firstAction = _conflictingItems[0].SelectedAction;
            if (_conflictingItems.All(x => x.SelectedAction == firstAction))
            {
                SelectedConflictTemplate = ConflictTemplates.First(x => x.Action == firstAction);
            }
        }

        if (_nonConflictingItems.Count > 0)
        {
            var firstAction = _nonConflictingItems[0].SelectedAction;
            if (_nonConflictingItems.All(x => x.SelectedAction == firstAction))
            {
                SelectedNewTemplate = NewTemplates.First(x => x.Action == firstAction);
            }
        }

        _suppressTemplateSync = false;
    }

    private void UpdateTotalSummary()
    {
        var totalPlaylists = _allItems.Count;
        var totalConflicts = _conflictingItems.Count;
        var totalTracks = _allItems.Sum(x => x.TrackCount);

        var parts = new List<string>(3) { SL.GetPlural("Library_PlaylistWord", totalPlaylists) };
        if (totalConflicts > 0) parts.Add(string.Format(SL["Sync_ConflictsCount"], totalConflicts));
        if (totalTracks > 0) parts.Add($"~{SL.GetPlural("Library_TrackWord", totalTracks)}");

        TotalSummary = string.Join(" • ", parts);
    }

    private void UpdateSelectedSummary()
    {
        int selectedCount = 0, selectedConflicts = 0, selectedTracks = 0;
        foreach (var item in _allItems)
        {
            if (item.SelectedAction == MergeAction.Skip) continue;
            selectedCount++;
            if (item.HasConflict) selectedConflicts++;
            selectedTracks = checked(selectedTracks + item.TrackCount);
        }
        int selectedNonConflicts = selectedCount - selectedConflicts;

        if (selectedCount == 0)
        {
            SelectedSummary = SL["Sync_NoneSelected"];
            return;
        }

        var main = string.Format(SL["Sync_SelectedDetails"], selectedCount, selectedConflicts, selectedNonConflicts);
        SelectedSummary = selectedTracks > 0 ? $"{main} • ~{SL.GetPlural("Library_TrackWord", selectedTracks)}" : main;
    }

    private void ApplyFilter()
    {
        var query = SearchQuery?.Trim() ?? "";
        List<SyncItemViewModel> desired;

        if (string.IsNullOrEmpty(query))
        {
            desired = [.. _allItems.OrderByDescending(x => x.HasConflict)];
            foreach (var item in _allItems) item.IsHighlighted = false;
        }
        else
        {
            desired = [.. _allItems.OrderByDescending(x => IsMatch(x, query)).ThenByDescending(x => x.HasConflict)];
            foreach (var item in _allItems) item.IsHighlighted = IsMatch(item, query);
        }

        for (int i = 0; i < desired.Count; i++)
        {
            if (ReferenceEquals(Items[i], desired[i])) continue;
            int currentIndex = Items.IndexOf(desired[i]);
            if (currentIndex != i && currentIndex >= 0)
                Items.Move(currentIndex, i);
        }
    }

    private static bool IsMatch(SyncItemViewModel item, string query)
    {
        return item.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrEmpty(item.Author) && item.Author.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _searchDebounceTimer.Stop();
        }
        base.Dispose(disposing);
    }
}

public sealed partial class SyncItemViewModel : ObservableObject
{
    public PlaylistSearchResult Original { get; }
    public string PlaylistUrl => Original.Url;
    public bool HasConflict { get; }
    public string Name => Original.Title;
    public string Author => Original.Author?.ChannelTitle ?? "";
    public string? ThumbnailUrl => Original.Thumbnails.Count > 0 ? Original.Thumbnails[0].Url : null;
    public bool HasThumbnail => !string.IsNullOrEmpty(ThumbnailUrl);
    public int TrackCount { get; }
    public bool HasTrackCount => TrackCount > 0;

    public string FormattedTrackCount => HasTrackCount
        ? LocalizationService.Instance.GetPlural("Playlist_TracksCount", TrackCount) : "";

    [ObservableProperty]
    public partial bool IsHighlighted { get; set; }
    private IReadOnlyList<SyncActionOption> AvailableActions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedAction), nameof(IsMergeSelected), nameof(IsDuplicateSelected), nameof(IsSkipSelected))]
    public partial SyncActionOption? SelectedOption { get; set; }

    public MergeAction SelectedAction => SelectedOption?.Action ?? MergeAction.Skip;
    public static LocalizationService L => LocalizationService.Instance;

    /// <summary>
    /// Availability flag for merge strategy (conflicted items only).
    /// </summary>
    public bool CanMerge => HasConflict;

    /// <summary>
    /// Indicates whether the merge strategy is active.
    /// </summary>
    public bool IsMergeSelected => SelectedAction == MergeAction.Merge;

    /// <summary>
    /// Indicates whether the create copy / direct import strategy is active.
    /// </summary>
    public bool IsDuplicateSelected => SelectedAction is MergeAction.Duplicate or MergeAction.Import;

    /// <summary>
    /// Indicates whether the skip item strategy is active.
    /// </summary>
    public bool IsSkipSelected => SelectedAction == MergeAction.Skip;

    /// <summary>
    /// Tooltip for the create copy or import button depending on conflict presence.
    /// </summary>
    public string DuplicateActionTooltip => HasConflict
        ? L["Sync_Action_CreateNew"]
        : L["Sync_Action_Import"];

    /// <summary>
    /// Selects the merge action for the playlist.
    /// </summary>
    [RelayCommand]
    public void SelectMerge() => SetActionByKind(MergeAction.Merge);

    /// <summary>
    /// Selects the duplicate / import action for the playlist.
    /// </summary>
    [RelayCommand]
    public void SelectDuplicate() => SetActionByKind(HasConflict ? MergeAction.Duplicate : MergeAction.Import);

    /// <summary>
    /// Selects the skip action for the playlist.
    /// </summary>
    [RelayCommand]
    public void SelectSkip() => SetActionByKind(MergeAction.Skip);

    private void SetActionByKind(MergeAction action)
    {
        for (int i = 0; i < AvailableActions.Count; i++)
        {
            if (AvailableActions[i].Action != action) continue;
            SelectedOption = AvailableActions[i];
            break;
        }
    }

    public SyncItemViewModel(
        PlaylistSearchResult original,
        bool hasConflict,
        int trackCount,
        IReadOnlyList<SyncActionOption> availableActions)
    {
        Original = original;
        HasConflict = hasConflict;
        TrackCount = trackCount;

        AvailableActions = availableActions;
    }
}