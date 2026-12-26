using System.Collections.ObjectModel;
using Avalonia.Threading;
using LMP.Core.Youtube.Music;

namespace LMP.UI.Features.Queue;

internal enum StylePanelMode { Selection, Catalog, Statistics }

public sealed partial class RadioStyleRow(string label, string category, string count, double barWidth,
    bool available, YtmFilterToken[] filters, Guid stationId, RadioOwnerContext owner) : ObservableObject
{
    public string Label { get; } = label;
    public string Category { get; } = category;
    public string Count { get; } = count;
    public double BarWidth { get; } = barWidth;
    public bool Available { get; } = available;
    public YtmFilterToken[] Filters { get; } = filters;
    public Guid StationId { get; } = stationId;
    public RadioOwnerContext Owner { get; } = owner;
    internal int ExitVersion { get; set; }
    [ObservableProperty] public partial bool IsLeaving { get; internal set; }
    public bool HasCount => Count.Length != 0;
    [ObservableProperty] public partial bool HasGroup { get; internal set; }
    [ObservableProperty] public partial bool Selected { get; internal set; }
    [ObservableProperty] public partial string Detail { get; internal set; } = string.Empty;
}

public sealed partial class QueueViewModel
{
    private IReadOnlyList<YtmFilterToken> _styleSelection = [];
    private RadioOwnerContext? _styleOwner;
    private RadioStyleUsage[] _usage = [];
    private Dictionary<string, RadioStyleUsage> _usageByCode = new(StringComparer.Ordinal);
    private int _styleRead;
    private bool _styleReadFailed;
    private bool _styleReorderDue;
    private StylePanelMode? _panel;
    internal bool StyleStripTouched { get; set; }

    [ObservableProperty] public partial string StyleSearch { get; set; } = string.Empty;
    [ObservableProperty] public partial string PanelTitle { get; private set; } = string.Empty;
    public bool HasPanelMessage => PanelMessage.Length != 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPanelMessage))] public partial string PanelMessage { get; private set; } = string.Empty;
    public double StylePanelWidth => ShowStyleStats ? 352 : 312;
    [ObservableProperty] public partial bool ShowStyleSearch { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StylePanelWidth))] public partial bool ShowStyleStats { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<RadioStyleRow> StyleRows { get; private set; } = [];
    private readonly ObservableCollection<RadioStyleRow> _selectedRows = [];
    private List<RadioStyleRow>? _styleCatalog;
    private string? _catalogQuery;
    private RadioAnchor? _displayAnchor;
    private IReadOnlyList<YtmRadioChip>? _displayServerChips;
    private IReadOnlyList<YtmFilterToken>? _displayCommitted;

    partial void OnStyleSearchChanged(string value) => RefreshStylePanel();

    private string StyleLabel(YtmFilterToken token, string? serverLabel = null)
    {
        if (token.LocalizationKey is { } key) return L[key];
        string label = serverLabel ?? token.FallbackLabel ?? token.Code;
        return token.Axis == YtmFilterAxis.MicroGenre && label.Equals("Russian indie", StringComparison.OrdinalIgnoreCase)
            ? L["Radio_Chip_MicroGenre_RussianIndie"] : label;
    }

    private void ResetStyleHistory()
    {
        if (_styleOwner != null) OnPropertyChanged(nameof(RadioIdentity));
        _styleOwner = null;
        _displayAnchor = null;
        _displayServerChips = null;
        _displayCommitted = null;
        _styleSelection = [];
        _styleRead++;
        _usage = [];
        _usageByCode.Clear();
        _styleReadFailed = false;
        _radioChips.Clear();
        CloseStylePanel();
    }

    private void EnsureStyleHistory(RadioOwnerContext owner)
    {
        if (_styleOwner == owner) return;
        ResetStyleHistory();
        _styleOwner = owner;
        if (PlayerControl.CanReadRadioStyles(owner)) _ = LoadStyleHistoryAsync(owner, initial: true);
    }

    private void OnStyleHistoryChanged(RadioOwnerContext owner) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed && _styleOwner == owner && PlayerControl.CanReadRadioStyles(owner))
            _ = LoadStyleHistoryAsync(owner, initial: false);
    });

    private async Task LoadStyleHistoryAsync(RadioOwnerContext owner, bool initial)
    {
        int revision = ++_styleRead;
        RadioStyleUsage[] entries;
        try { entries = await LibService.RadioStyles.ReadAsync(owner); }
        catch (Exception ex)
        {
            Log.Warn($"[Queue] Failed to load style statistics: {ex.Message}");
            if (!_disposed && revision == _styleRead)
            {
                _styleReadFailed = true;
                RefreshStylePanel();
            }
            return;
        }
        if (_disposed || revision != _styleRead || !PlayerControl.CanReadRadioStyles(owner)) return;
        _styleReadFailed = false;
        _usage = entries;
        _usageByCode = entries.Where(x => !x.Codes.Contains(',')).ToDictionary(x => x.Codes, StringComparer.Ordinal);
        _styleReorderDue = true;
        if (initial && entries.Length != 0 && !StyleStripTouched && _panel == null) _radioChips.Clear();
        SyncRadioChips(PlayerControl.CaptureRadioIntent().CommittedStation, owner, force: true);
    }

    private static bool Recent(RadioStyleUsage usage) =>
        usage.LastUsed >= DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();

    private void PrioritizeStyles(List<YtmRadioChip> chips, RadioOwnerContext owner)
    {
        StyleStripTouched = false;
        _styleReorderDue = false;
        if (_usageByCode.Count == 0) return;
        var available = chips.ToDictionary(c => c.Key, StringComparer.Ordinal);
        foreach (var key in _usageByCode.Keys)
            if (!available.ContainsKey(key) && YtmRadioFilterCatalog.TryGetKnown(key, out var token)
                && token.Axis != YtmFilterAxis.Hidden && (!token.RequiresAuth || owner.IsAuthenticated))
                available.Add(key, new(key, token, null, null, false, false));

        List<YtmRadioChip> ordered = [];
        void Take(string? code)
        {
            if (code != null && available.Remove(code, out var chip)) ordered.Add(chip);
        }
        Take(chips.FirstOrDefault(c => c.IsFromServer)?.Key);
        Take(_usage.FirstOrDefault(e => e.Stations >= 3 && available.ContainsKey(e.Codes))?.Codes);
        Take(_usage.Where(e => e.Stations < 3 && available.ContainsKey(e.Codes) && Recent(e)).MaxBy(e => e.LastUsed)?.Codes);
        foreach (var chip in chips) if (chip.IsFromServer) Take(chip.Key);
        foreach (var entry in _usage) Take(entry.Codes);
        foreach (var chip in chips) Take(chip.Key);
        chips.Clear();
        chips.AddRange(ordered);
    }

    private void SetStyleHint(RadioChipDisplay item, YtmFilterToken token, bool server)
    {
        _usageByCode.TryGetValue(item.Key, out var usage);
        item.FromServer = server;
        item.Frequent = !server && usage is { Stations: >= 3 };
        bool recent = usage != null && Recent(usage);
        var previousOrigin = item.Origin;
        item.Origin = server ? L["Radio_StyleFromServer"] : item.Frequent ? L["Radio_StyleFrequent"] :
            recent ? L["Radio_StyleRecent"] : string.Empty;
        var title = StyleAction(token, item.IsActive);
        var detail = ReplacementHint(token);
        if (item.HintTitle == title && item.HintDetail == detail && item.Tooltip != null && previousOrigin == item.Origin) return;
        item.HintTitle = title;
        item.HintDetail = detail;
        item.Tooltip = title + (item.HasHintDetail ? "\n" + detail : "") + (item.HasOrigin ? "\n" + item.Origin : "");
    }

    private string StyleAction(YtmFilterToken token, bool selected) =>
        selected ? L["Radio_StyleRemove"] : L["Radio_Axis_" + token.Axis];

    private string ReplacementHint(YtmFilterToken token)
    {
        int index = YtmRadioFilterCatalog.PreviewReplacement(_styleSelection, token);
        if (index < 0) return string.Empty;
        var old = _styleSelection[index];
        bool conflict = YtmRadioFilterCatalog.GetConflictGroup(old.Axis) == YtmRadioFilterCatalog.GetConflictGroup(token.Axis);
        return string.Format(L[conflict ? "Radio_StyleReplace" : "Radio_StyleEvict"], StyleLabel(old));
    }

    private static YtmFilterToken FindStyle(IReadOnlyList<YtmFilterToken> styles, string code)
    {
        for (int i = 0; i < styles.Count; i++)
            if (styles[i].Code == code) return styles[i];
        return default;
    }

    internal void OpenStylePanel(StylePanelMode mode)
    {
        StyleSearch = string.Empty;
        _panel = mode;
        StyleStripTouched = true;
        RefreshStylePanel();
    }

    internal void CloseStylePanel()
    {
        _panel = null;
        StyleRows = [];
        _selectedRows.Clear();
        _styleCatalog = null;
        _catalogQuery = null;
        StyleSearch = string.Empty;
    }

    internal Task ApplyStyleRowAsync(RadioStyleRow row)
    {
        if (!row.Available || row.IsLeaving || !StyleRows.Contains(row)) return Task.CompletedTask;
        return row.Filters.Length == 1
            ? ChangeStylesAsync(row.Filters[0], null, row.StationId, row.Owner)
            : ChangeStylesAsync(null, row.Filters, row.StationId, row.Owner);
    }

    internal Task ResetStylesAsync() => _radioChips.FirstOrDefault() is { } first
        ? ChangeStylesAsync(null, null, first.StationId, first.Owner) : Task.CompletedTask;

    private Dictionary<string, YtmFilterToken> AvailableStyles(RadioOwnerContext owner)
    {
        var tokens = new Dictionary<string, YtmFilterToken>(StringComparer.Ordinal);
        foreach (var chip in _radioChips) tokens.Add(chip.Key, chip.Chip.Token!.Value);
        foreach (var t in YtmRadioFilterCatalog.Catalog)
            if (t.Axis != YtmFilterAxis.Hidden && (!t.RequiresAuth || owner.IsAuthenticated)) tokens.TryAdd(t.Code, t);
        return tokens;
    }

    private void RefreshCatalog(RadioChipDisplay first)
    {
        // Keep the sorted, localized catalog only while the popup is open. Selection
        // changes update existing rows in place so the repeater keeps focus and offset.
        string query = StyleSearch.Trim();
        if (_styleCatalog == null)
        {
            _styleCatalog = [];
            var available = AvailableStyles(first.Owner);
            string suggested = L["Radio_StyleSuggestions"];
            foreach (var chip in _radioChips)
                if (chip.FromServer && available.Remove(chip.Key, out var serverToken))
                    _styleCatalog.Add(new(chip.Label, suggested, "", 0, true, [serverToken], first.StationId, first.Owner));

            int start = _styleCatalog.Count;
            foreach (var token in available.Values)
                _styleCatalog.Add(new(StyleLabel(token), L["Radio_Group_" + token.Axis], "", 0, true,
                    [token], first.StationId, first.Owner));
            var comparer = StringComparer.CurrentCultureIgnoreCase;
            _styleCatalog.Sort(start, _styleCatalog.Count - start, Comparer<RadioStyleRow>.Create((a, b) =>
            {
                int axis = a.Filters[0].Axis.CompareTo(b.Filters[0].Axis);
                return axis != 0 ? axis : comparer.Compare(a.Label, b.Label);
            }));
        }
        else if (_catalogQuery == query) return;

        _catalogQuery = query;
        var visible = new List<RadioStyleRow>(_styleCatalog.Count);
        string? previous = null;
        string suggestions = L["Radio_StyleSuggestions"];
        foreach (var row in _styleCatalog)
        {
            if (query.Length != 0 && !row.Category.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !row.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                (row.Category != suggestions || !L["Radio_Group_" + row.Filters[0].Axis].Contains(query, StringComparison.CurrentCultureIgnoreCase))) continue;
            row.HasGroup = row.Category != previous;
            previous = row.Category;
            visible.Add(row);
        }
        StyleRows = visible;
    }

    private List<RadioStyleRow> BuildStyleStats(RadioChipDisplay first)
    {
        var tokens = AvailableStyles(first.Owner);
        List<RadioStyleRow> rows = [];
        foreach (bool sets in new[] { false, true })
        {
            int shown = 0;
            foreach (var usage in _usage)
            {
                if (usage.Codes.Contains(',') != sets) continue;
                List<YtmFilterToken> group = [];
                bool available = true;
                string[] keys = usage.Codes.Split(',');
                foreach (string key in keys)
                {
                    if (tokens.TryGetValue(key, out var token)) group.Add(token);
                    else if (_usageByCode.TryGetValue(key, out var entry) && entry.Label != null &&
                        YtmRadioFilterCatalog.TryResolveToken(key, out token) && !token.RequiresAuth)
                    {
                        group.Add(token with { FallbackLabel = entry.Label });
                        available = false;
                    }
                    else break;
                }
                if (group.Count != keys.Length) continue;
                string label = string.Join(" · ", group.Select(t => StyleLabel(t)));
                rows.Add(new(label, L[sets ? "Radio_StyleSets" : "Radio_StyleTop"], usage.Stations.ToString(),
                    56.0 * usage.Stations / _usage[0].Stations, available, [.. group], first.StationId, first.Owner)
                    { HasGroup = shown == 0 });
                if (++shown == (sets ? 5 : 10)) break;
            }
        }
        return rows;
    }

    private void RefreshSelectedRows(RadioChipDisplay first)
    {
        // Keep surviving item containers (and keyboard focus). Selection commits immediately;
        // the departing visual alone stays for the short collapse animation.
        foreach (var row in _selectedRows)
        {
            if (FindStyle(_styleSelection, row.Filters[0].Code).Code != null)
            {
                row.IsLeaving = false;
                continue;
            }
            if (row.IsLeaving) continue;
            row.IsLeaving = true;
            int version = ++row.ExitVersion;
            DispatcherTimer.RunOnce(() =>
            {
                if (!row.IsLeaving || row.ExitVersion != version || !_selectedRows.Remove(row)) return;
                if (_selectedRows.Count == 0) OnPropertyChanged(nameof(StyleRows));
            }, TimeSpan.FromMilliseconds(150));
        }
        foreach (var token in _styleSelection)
            if (!_selectedRows.Any(row => row.Filters[0].Code == token.Code))
                _selectedRows.Add(new(StyleLabel(token), "", "", 0, true, [token], first.StationId, first.Owner));
        StyleRows = _selectedRows;
    }

    private void RefreshStylePanel()
    {
        if (_panel == null || _radioChips.Count == 0) return;
        var first = _radioChips[0];
        ShowStyleStats = _panel == StylePanelMode.Statistics;
        ShowStyleSearch = _panel == StylePanelMode.Catalog;
        PanelTitle = L[ShowStyleStats ? "Radio_StyleStats" : "Radio_StyleFilters"];
        if (ShowStyleSearch) RefreshCatalog(first);
        else if (ShowStyleStats) StyleRows = BuildStyleStats(first);
        else RefreshSelectedRows(first);

        foreach (var row in StyleRows)
        {
            var tokens = row.Filters;
            bool selected = tokens.Length == 1 || tokens.Length == _styleSelection.Count;
            foreach (var token in tokens)
                if (FindStyle(_styleSelection, token.Code).Code == null) { selected = false; break; }
            row.Selected = selected;
            var hint = tokens.Length > 1 ? L["Radio_StyleSetApply"] : ReplacementHint(tokens[0]);
            row.Detail = hint.Length > 0 ? hint : StyleAction(tokens[0], selected);
        }
        PanelMessage = StyleRows.Count == 0 ? _panel switch
        {
            StylePanelMode.Catalog => L["Radio_StyleNoResults"],
            StylePanelMode.Statistics => L[_styleReadFailed ? "Radio_StyleStatsError" : "Radio_StyleNoStats"],
            _ => string.Empty
        } : string.Empty;
    }
}
