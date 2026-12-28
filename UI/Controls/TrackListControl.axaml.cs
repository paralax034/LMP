using System.Collections;
using System.Collections.Specialized;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LMP.UI.Features.Shared;

namespace LMP.UI.Controls;

/// <summary>
/// High-performance virtualized control for a list of music tracks.
/// Coordinates user input, Drag-and-Drop, smooth scrolling, and a unified selection contract.
/// </summary>
public partial class TrackListControl : UserControl
{
    #region Constants

    private const string DragFormatTrackIndex = "application/x-lmp-track-index";

    private static readonly DataFormat<string> TrackIndexDataFormat =
        DataFormat.CreateInProcessFormat<string>(DragFormatTrackIndex);

    /// <summary>
    /// Fixed track row height including margins (60px + 2px).
    /// </summary>
    private const double ItemHeight = 62.0;

    /// <summary>
    /// Cursor displacement threshold in pixels to activate a drag operation.
    /// </summary>
    private const double DragThreshold = 6.0;

    private const int AutoScrollMargin = 50;
    private const double AutoScrollAmount = 12.0;

    #endregion

    #region Fields

    private readonly EventHandler<string> _languageChangedHandler;

    private int _selectionAnchorIndex = -1;
    private int _leadIndex = -1;
    private string? _anchorTrackId;
    private string? _leadTrackId;
    private TrackItemViewModel? _deferredSingleSelectVm;
    private int _deferredSingleSelectIndex = -1;

    private Point _dragStartPoint;
    private int _dragSourceIndex = -1;
    private bool _isDragging;
    private Border? _dropIndicatorLine;
    private TranslateTransform? _dropIndicatorTransform;
    private PointerPressedEventArgs? _dragPressedArgs;
    private static IReadOnlyList<int>? _activeInProcessDragIndices;

    private ScrollViewer? _scrollViewer;
    private ItemsRepeater? _repeater;
    private DispatcherTimer? _autoScrollTimer;
    private double _autoScrollOffset;

    private SnapScrollHelper? _snapScroll;
    private readonly Action _virtualSelectionHandler;
    private readonly Func<IReadOnlyList<TrackInfo>> _selectionProviderDelegate;
    private IEnumerable? _subscribedItems;
    private bool _isAttachedToVisualTree;
    private bool _lastIsLoaderOrFooterVisible;
    private MenuFlyout? _openTrackMenu;
    private Control? _openTrackMenuOwner;
    private TrackItemViewModel? _openTrackMenuVm;
    private MenuItem? _openRadioFeedbackMenuItem;
    private bool _radioMenuGesture;
    private bool _radioMenuGestureEnding;
    private long _radioMenuGestureGeneration;

    #endregion

    #region Styled Properties

    public static readonly StyledProperty<bool> EnableSnapScrollProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(EnableSnapScroll), true);

    /// <summary>
    /// Enables scroll position alignment to the track height grid to eliminate subpixel blurring.
    /// </summary>
    public bool EnableSnapScroll
    {
        get => GetValue(EnableSnapScrollProperty);
        set => SetValue(EnableSnapScrollProperty, value);
    }

    public static readonly StyledProperty<IEnumerable?> ItemsProperty =
        AvaloniaProperty.Register<TrackListControl, IEnumerable?>(nameof(Items));

    /// <summary>
    /// Item data source implementing <see cref="IVirtualTrackList"/>.
    /// </summary>
    public IEnumerable? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public static readonly StyledProperty<ICommand?> MoveItemCommandProperty =
        AvaloniaProperty.Register<TrackListControl, ICommand?>(nameof(MoveItemCommand));

    public ICommand? MoveItemCommand
    {
        get => GetValue(MoveItemCommandProperty);
        set => SetValue(MoveItemCommandProperty, value);
    }

    public static readonly StyledProperty<bool> EnableReorderingProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(EnableReordering), false);

    public bool EnableReordering
    {
        get => GetValue(EnableReorderingProperty);
        set => SetValue(EnableReorderingProperty, value);
    }

    public static readonly StyledProperty<bool> IsLoadingMoreProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(IsLoadingMore));

    public bool IsLoadingMore
    {
        get => GetValue(IsLoadingMoreProperty);
        set => SetValue(IsLoadingMoreProperty, value);
    }

    public static readonly StyledProperty<bool> ReachedEndProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(ReachedEnd));

    public bool ReachedEnd
    {
        get => GetValue(ReachedEndProperty);
        set => SetValue(ReachedEndProperty, value);
    }

    public static readonly StyledProperty<bool> IsPlaylistContextProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(IsPlaylistContext), false);

    public bool IsPlaylistContext
    {
        get => GetValue(IsPlaylistContextProperty);
        set => SetValue(IsPlaylistContextProperty, value);
    }

    public static readonly StyledProperty<string?> FilterTextProperty =
        AvaloniaProperty.Register<TrackListControl, string?>(nameof(FilterText));

    /// <summary>
    /// Search filter text. Clears active selection on trimmed value change; scroll reset is driven by <see cref="VirtualTrackList.FilterApplied"/>.
    /// </summary>
    public string? FilterText
    {
        get => GetValue(FilterTextProperty);
        set => SetValue(FilterTextProperty, value);
    }

    public static readonly StyledProperty<bool> IsQueueContextProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(IsQueueContext), false);

    public bool IsQueueContext
    {
        get => GetValue(IsQueueContextProperty);
        set => SetValue(IsQueueContextProperty, value);
    }

    public static readonly StyledProperty<bool> ShowRadioFeedbackProperty =
        AvaloniaProperty.Register<TrackListControl, bool>(nameof(ShowRadioFeedback));

    public bool ShowRadioFeedback
    {
        get => GetValue(ShowRadioFeedbackProperty);
        set => SetValue(ShowRadioFeedbackProperty, value);
    }

    public static readonly StyledProperty<RadioSession?> RadioFeedbackStationProperty =
        AvaloniaProperty.Register<TrackListControl, RadioSession?>(nameof(RadioFeedbackStation));

    public RadioSession? RadioFeedbackStation
    {
        get => GetValue(RadioFeedbackStationProperty);
        set => SetValue(RadioFeedbackStationProperty, value);
    }

    public static readonly StyledProperty<long> RadioFeedbackRevisionProperty =
        AvaloniaProperty.Register<TrackListControl, long>(nameof(RadioFeedbackRevision));

    public long RadioFeedbackRevision
    {
        get => GetValue(RadioFeedbackRevisionProperty);
        set => SetValue(RadioFeedbackRevisionProperty, value);
    }

    public static readonly DirectProperty<TrackListControl, bool> IsLoaderOrFooterVisibleProperty =
        AvaloniaProperty.RegisterDirect<TrackListControl, bool>(
            nameof(IsLoaderOrFooterVisible), static o => o.IsLoaderOrFooterVisible);

    public bool IsLoaderOrFooterVisible => IsLoadingMore || ReachedEnd;

    #endregion

    #region Direct Properties

    public static readonly DirectProperty<TrackListControl, string> EndOfListTextProperty =
        AvaloniaProperty.RegisterDirect<TrackListControl, string>(
            nameof(EndOfListText), static o => o.EndOfListText, static (o, v) => o.EndOfListText = v);

    public string EndOfListText
    {
        get;
        private set => SetAndRaise(EndOfListTextProperty, ref field, value);
    } = "End of list";

    public static readonly DirectProperty<TrackListControl, int> SelectedCountProperty =
        AvaloniaProperty.RegisterDirect<TrackListControl, int>(
            nameof(SelectedCount), static o => o.SelectedCount);

    public int SelectedCount => Items is IVirtualTrackList vtl ? vtl.SelectedCount : 0;

    #endregion

    #region Constructor

    public TrackListControl()
    {
        InitializeComponent();

        _virtualSelectionHandler = OnVirtualSelectionChanged;
        _selectionProviderDelegate = GetSelectedTrackInfos;

        _languageChangedHandler = (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                UpdateLocalizedTexts();
            else
                Dispatcher.UIThread.Post(UpdateLocalizedTexts);
        };

        UpdateLocalizedTexts();

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
    }

    #endregion

    #region Lifecycle

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttachedToVisualTree = true;

        LocalizationService.Instance.LanguageChanged += _languageChangedHandler;
        UpdateLocalizedTexts();

        if (_repeater != null)
        {
            _repeater.ElementPrepared -= OnRepeaterElementPrepared;
            _repeater.ElementClearing -= OnRepeaterElementClearing;
        }

        _repeater = this.FindControl<ItemsRepeater>("MainRepeater");
        if (_repeater != null)
        {
            _repeater.ElementPrepared += OnRepeaterElementPrepared;
            _repeater.ElementClearing += OnRepeaterElementClearing;
        }

        _dropIndicatorLine = this.FindControl<Border>("DropIndicatorLine");
        _dropIndicatorTransform = _dropIndicatorLine?.RenderTransform as TranslateTransform;

        SubscribeItems(Items);
        UpdateItemsContext();

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isAttachedToVisualTree) return;
            AttachScrollViewer(this.FindAncestorOfType<ScrollViewer>());
        }, DispatcherPriority.Loaded);

        _autoScrollTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, OnAutoScrollTick);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToVisualTree = false;
        CloseSharedTrackMenu();
        LocalizationService.Instance.LanguageChanged -= _languageChangedHandler;
        base.OnDetachedFromVisualTree(e);

        if (_repeater != null)
        {
            _repeater.ElementPrepared -= OnRepeaterElementPrepared;
            _repeater.ElementClearing -= OnRepeaterElementClearing;
        }

        UnsubscribeItems();
        DetachSelectionState();

        if (Items is IVirtualTrackList virtualList && ReferenceEquals(virtualList.SelectionProvider, _selectionProviderDelegate))
        {
            virtualList.SelectionProvider = null;
        }

        _dragPressedArgs = null;
        _dragSourceIndex = -1;
        _isDragging = false;

        _autoScrollTimer?.Stop();
        _autoScrollTimer = null;
        AttachScrollViewer(null);
        _repeater = null;
        _dropIndicatorLine = null;
        _dropIndicatorTransform = null;
    }

    #endregion

    #region Keyboard Navigation

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || (e.Key is Key.Space or Key.Enter && e.Source is Visual visual && IsInteractiveChild(visual))) return;

        bool isCtrlOrMeta = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (e.Key == Key.A && isCtrlOrMeta)
        {
            SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_isDragging)
            {
                CleanupDragStyles();
                _isDragging = false;
                _activeInProcessDragIndices = null;
            }
            else
            {
                ClearSelection();
            }

            e.Handled = true;
        }
        else if (e.Key is Key.Delete or Key.Back)
        {
            if (IsPlaylistContext || IsQueueContext)
            {
                ExecuteDeleteSelection();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Down)
        {
            HandleStepNavigation(step: 1, isShift: isShift, isCtrl: isCtrlOrMeta);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            HandleStepNavigation(step: -1, isShift: isShift, isCtrl: isCtrlOrMeta);
            e.Handled = true;
        }
        else if (e.Key == Key.PageDown)
        {
            HandleStepNavigation(step: GetPageStepSize(), isShift: isShift, isCtrl: isCtrlOrMeta);
            e.Handled = true;
        }
        else if (e.Key == Key.PageUp)
        {
            HandleStepNavigation(step: -GetPageStepSize(), isShift: isShift, isCtrl: isCtrlOrMeta);
            e.Handled = true;
        }
        else if (e.Key == Key.Home)
        {
            HandleHomeEndNavigation(isHome: true, isShift: isShift, isCtrl: isCtrlOrMeta);
            e.Handled = true;
        }
        else if (e.Key == Key.End)
        {
            HandleHomeEndNavigation(isHome: false, isShift: isShift, isCtrl: isCtrlOrMeta);
            e.Handled = true;
        }
        else if ((e.Key is Key.Space or Key.Enter) && !e.Handled)
        {
            if (Items is IVirtualTrackList virtualList && virtualList.SelectedCount > 0)
            {
                if (e.Key == Key.Space && isCtrlOrMeta)
                {
                    if ((uint)_leadIndex < (uint)virtualList.FilteredCount && virtualList.IsIndexSelected(_leadIndex))
                    {
                        int deselectedIndex = _leadIndex;
                        virtualList.ToggleIndexSelected(deselectedIndex);
                        UpdateCursorsAfterDeselect(virtualList, deselectedIndex);
                        e.Handled = true;
                    }
                }
                else
                {
                    TrackItemViewModel? targetVm = (uint)_leadIndex < (uint)virtualList.FilteredCount
                                                   && virtualList.IsIndexSelected(_leadIndex)
                        ? virtualList[_leadIndex]
                        : null;
                    if (targetVm == null)
                    {
                        int first = virtualList.EnumerateSelectedIndices().FirstOrDefault(-1);
                        if (first >= 0) targetVm = virtualList[first];
                    }

                    if (targetVm != null)
                    {
                        targetVm.PlayCommand.Execute(null);
                        e.Handled = true;
                    }
                }
            }
        }
    }

    private int GetPageStepSize()
    {
        var sv = EnsureScrollViewer();
        return sv != null && sv.Viewport.Height > ItemHeight
            ? Math.Max(1, (int)(sv.Viewport.Height / ItemHeight))
            : 10;
    }

    private void HandleStepNavigation(int step, bool isShift, bool isCtrl)
    {
        if (Items is not IVirtualTrackList virtualList || virtualList.FilteredCount == 0) return;

        int count = virtualList.FilteredCount;
        bool isDown = step > 0;
        int current = (uint)_leadIndex < (uint)count && virtualList.IsIndexSelected(_leadIndex)
            ? _leadIndex
            : (isDown ? -1 : count);
        int target = Math.Clamp(current + step, 0, count - 1);

        ApplyKeyboardSelectionTarget(virtualList, current, target, isShift, isCtrl);
    }

    private void HandleHomeEndNavigation(bool isHome, bool isShift, bool isCtrl)
    {
        if (Items is not IVirtualTrackList virtualList || virtualList.FilteredCount == 0) return;

        int count = virtualList.FilteredCount;
        int current = (uint)_leadIndex < (uint)count && virtualList.IsIndexSelected(_leadIndex)
            ? _leadIndex
            : -1;
        int target = isHome ? 0 : count - 1;

        ApplyKeyboardSelectionTarget(virtualList, current, target, isShift, isCtrl);
    }

    private void ApplyKeyboardSelectionTarget(
        IVirtualTrackList virtualList,
        int current,
        int target,
        bool isShift,
        bool isCtrl)
    {
        int count = virtualList.FilteredCount;

        if (isShift)
        {
            int anchor = (uint)_selectionAnchorIndex < (uint)count && virtualList.IsIndexSelected(_selectionAnchorIndex)
                ? _selectionAnchorIndex
                : ((uint)current < (uint)count ? current : target);
            virtualList.SelectRange(anchor, target, addToExisting: isCtrl);
            SetSelectionCursors(virtualList, anchor, target);
        }
        else
        {
            SelectSingleIndex(virtualList, target);
        }

        EnsureTrackIndexVisible(target);
    }

    private void ExecuteDeleteSelection()
    {
        if (Items is not IVirtualTrackList virtualList || virtualList.SelectedCount == 0) return;

        int first = virtualList.EnumerateSelectedIndices().FirstOrDefault(-1);
        if (first < 0) return;
        var rep = virtualList[first];

        if (IsPlaylistContext)
        {
            rep.RemoveFromPlaylistCommand.Execute(null);
        }
        else if (IsQueueContext)
        {
            rep.RemoveFromQueueCommand.Execute(null);
        }
    }

    #endregion

    #region Property Changed

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == FilterTextProperty)
        {
            string oldTrimmed = (change.GetOldValue<string?>() ?? string.Empty).Trim();
            string newText = change.GetNewValue<string?>() ?? string.Empty;
            string newTrimmed = newText.Trim();

            if (!string.Equals(oldTrimmed, newTrimmed, StringComparison.Ordinal))
            {
                ClearSelection();
            }
        }
        else if (change.Property == ItemsProperty)
        {
            CloseSharedTrackMenu();
            var newItems = change.GetNewValue<IEnumerable?>();
            if (_isAttachedToVisualTree)
                SubscribeItems(newItems);
            else
                UnsubscribeItems();

            DetachSelectionState();
            UpdateItemsContext();
        }
        else if (change.Property == IsPlaylistContextProperty ||
                 change.Property == IsQueueContextProperty)
        {
            UpdateItemsContext();
        }
        else if (change.Property == ShowRadioFeedbackProperty || change.Property == RadioFeedbackStationProperty ||
                 change.Property == RadioFeedbackRevisionProperty)
        {
            bool stationChanged = change.Property == RadioFeedbackStationProperty &&
                !SameRadioStation(change.GetOldValue<RadioSession?>(), RadioFeedbackStation);
            if (stationChanged || (change.Property == ShowRadioFeedbackProperty && !ShowRadioFeedback))
                CloseSharedTrackMenu();
            else if (!_radioMenuGesture)
                _openTrackMenuVm?.RefreshRadioMenuFeedback(RadioFeedbackStation);
            if (_repeater != null)
                foreach (var visual in _repeater.GetVisualChildren())
                    if (visual is Control control && control.DataContext is TrackItemViewModel vm)
                    {
                        if (!ShowRadioFeedback || (!control.IsPointerOver && !control.IsKeyboardFocusWithin))
                            vm.ClearRadioRowFeedback();
                        else if (IsRadioFeedbackPressed(control))
                        {
                            // Preserve the old ticket only during an unchanged station's in-flight gesture.
                            // A background response must not authorize the release against a different row.
                            if (stationChanged) vm.ClearRadioRowFeedback();
                        }
                        else
                            vm.RefreshRadioRowFeedback(RadioFeedbackStation);
                    }
        }
        else if (change.Property == EnableSnapScrollProperty)
        {
            var sv = EnsureScrollViewer();
            if (sv == null) return;
            _snapScroll?.Dispose();
            _snapScroll = change.GetNewValue<bool>()
                ? new SnapScrollHelper(sv, ItemHeight, rowsPerNotch: 2, smoothExternalScroll: true)
                : null;
        }

        if (change.Property == IsLoadingMoreProperty || change.Property == ReachedEndProperty)
        {
            bool current = IsLoaderOrFooterVisible;
            if (current != _lastIsLoaderOrFooterVisible)
            {
                _lastIsLoaderOrFooterVisible = current;
                RaisePropertyChanged(IsLoaderOrFooterVisibleProperty, !current, current);
            }
        }
    }

    private void SubscribeItems(IEnumerable? items)
    {
        UnsubscribeItems();

        _subscribedItems = items;
        if (items is INotifyCollectionChanged incc)
            incc.CollectionChanged += OnItemsCollectionChanged;

        if (items is VirtualTrackList concreteList)
            concreteList.FilterApplied += OnVirtualFilterApplied;

        if (items is IVirtualTrackList vtl)
        {
            vtl.SelectionChanged += _virtualSelectionHandler;
            RaisePropertyChanged(SelectedCountProperty, -1, vtl.SelectedCount);
        }
    }

    private void UnsubscribeItems()
    {
        var items = _subscribedItems;
        _subscribedItems = null;
        if (items == null) return;

        if (items is VirtualTrackList concreteList)
        {
            concreteList.FilterApplied -= OnVirtualFilterApplied;
            concreteList.ClearRealizedVms();
        }

        if (items is INotifyCollectionChanged incc)
            incc.CollectionChanged -= OnItemsCollectionChanged;

        if (items is IVirtualTrackList vtl)
        {
            vtl.SelectionChanged -= _virtualSelectionHandler;
            if (ReferenceEquals(vtl.SelectionProvider, _selectionProviderDelegate))
                vtl.SelectionProvider = null;
        }
    }

    private void OnRepeaterElementPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        if (e.Element.DataContext is TrackItemViewModel row)
        {
            row.ClearRadioRowFeedback();
            // A reset may realize the same visible row after the station binding has already changed.
            var control = e.Element;
            if (ShowRadioFeedback &&
                (control.IsPointerOver || control.IsKeyboardFocusWithin) && !IsRadioFeedbackPressed(control))
                row.RefreshRadioRowFeedback(RadioFeedbackStation);
        }
        if (Items is VirtualTrackList concreteList && e.Element.DataContext is TrackItemViewModel vm)
            concreteList.PinRealizedVm(vm);
    }

    private void OnRepeaterElementClearing(object? sender, ItemsRepeaterElementClearingEventArgs e)
    {
        if (e.Element.DataContext is TrackItemViewModel row)
        {
            if (ReferenceEquals(row, _openTrackMenuVm)) CloseSharedTrackMenu();
            row.ClearRadioRowFeedback();
        }
        if (Items is VirtualTrackList concreteList && e.Element.DataContext is TrackItemViewModel vm)
            concreteList.UnpinRealizedVm(vm);
    }

    private void OnVirtualSelectionChanged()
    {
        if (Items is IVirtualTrackList vtl)
        {
            RaisePropertyChanged(SelectedCountProperty, -1, vtl.SelectedCount);
        }
    }

    private void OnVirtualFilterApplied()
    {
        ResetScrollPosition();
    }

    private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Items is IVirtualTrackList virtualList)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                SyncSelectionCursorsAfterReset(virtualList);
            }

            RaisePropertyChanged(SelectedCountProperty, -1, virtualList.SelectedCount);
        }
    }

    #endregion

    #region Selection Engine

    public void ClearSelection()
    {
        if (Items is IVirtualTrackList virtualList && virtualList.SelectedCount > 0)
        {
            virtualList.ClearSelection();
        }

        DetachSelectionState();
    }

    private void DetachSelectionState()
    {
        _selectionAnchorIndex = -1;
        _leadIndex = -1;
        _anchorTrackId = null;
        _leadTrackId = null;
        _deferredSingleSelectVm = null;
        _deferredSingleSelectIndex = -1;
    }

    private static string? TryGetTrackIdAt(IVirtualTrackList virtualList, int visualIndex)
    {
        if ((uint)visualIndex >= (uint)virtualList.FilteredCount)
            return null;

        return virtualList is VirtualTrackList concreteList
            ? concreteList.GetTrackAt(visualIndex)?.Id
            : virtualList[visualIndex]?.Id;
    }

    private void SetSelectionCursors(IVirtualTrackList virtualList, int anchorIndex, int leadIndex)
    {
        _selectionAnchorIndex = anchorIndex;
        _leadIndex = leadIndex;
        _anchorTrackId = TryGetTrackIdAt(virtualList, anchorIndex);
        _leadTrackId = TryGetTrackIdAt(virtualList, leadIndex);
    }

    private void SelectSingleIndex(IVirtualTrackList virtualList, int index)
    {
        if (virtualList.SelectedCount == 1 && virtualList.IsIndexSelected(index))
        {
            SetSelectionCursors(virtualList, index, index);
            return;
        }

        virtualList.SelectRange(index, index, addToExisting: false);
        SetSelectionCursors(virtualList, index, index);
    }

    private void UpdateCursorsAfterDeselect(IVirtualTrackList virtualList, int deselectedIndex)
    {
        if (virtualList.SelectedCount == 0)
        {
            DetachSelectionState();
            return;
        }

        int nextAnchor = _selectionAnchorIndex == deselectedIndex ? -1 : _selectionAnchorIndex;
        int nextLead = _leadIndex == deselectedIndex ? -1 : _leadIndex;

        if (nextAnchor >= 0 && !virtualList.IsIndexSelected(nextAnchor))
            nextAnchor = -1;
        if (nextLead >= 0 && !virtualList.IsIndexSelected(nextLead))
            nextLead = -1;

        if (nextAnchor < 0 && nextLead >= 0)
            nextAnchor = nextLead;
        else if (nextLead < 0 && nextAnchor >= 0)
            nextLead = nextAnchor;

        SetSelectionCursors(virtualList, nextAnchor, nextLead);
    }

    private void SyncSelectionCursorsAfterReset(IVirtualTrackList virtualList)
    {
        _deferredSingleSelectVm = null;
        _deferredSingleSelectIndex = -1;

        if (virtualList.SelectedCount == 0 || virtualList.FilteredCount == 0)
        {
            DetachSelectionState();
            return;
        }

        int resolvedAnchor = !string.IsNullOrEmpty(_anchorTrackId)
            ? virtualList.IndexOfTrackId(_anchorTrackId)
            : -1;
        if (resolvedAnchor >= 0 && !virtualList.IsIndexSelected(resolvedAnchor))
            resolvedAnchor = -1;

        int resolvedLead = !string.IsNullOrEmpty(_leadTrackId)
            ? virtualList.IndexOfTrackId(_leadTrackId)
            : -1;
        if (resolvedLead >= 0 && !virtualList.IsIndexSelected(resolvedLead))
            resolvedLead = -1;

        if (resolvedAnchor < 0 && resolvedLead >= 0)
            resolvedAnchor = resolvedLead;
        else if (resolvedLead < 0 && resolvedAnchor >= 0)
            resolvedLead = resolvedAnchor;

        SetSelectionCursors(virtualList, resolvedAnchor, resolvedLead);
    }

    public void SelectAll()
    {
        if (Items is IVirtualTrackList virtualList && virtualList.FilteredCount > 0)
        {
            virtualList.SelectAll();
            int anchor = (uint)_selectionAnchorIndex < (uint)virtualList.FilteredCount
                ? _selectionAnchorIndex
                : 0;
            SetSelectionCursors(virtualList, anchor, virtualList.FilteredCount - 1);
        }
    }

    private List<TrackInfo> GetSelectedTrackInfos()
    {
        if (Items is IVirtualTrackList virtualList)
        {
            return virtualList.GetSelectedTracks();
        }

        return [];
    }

    #endregion

    #region Drag & Drop

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual)
        {
            var parent = visual;
            while (parent != null && parent != this)
            {
                if (parent is Border border && border.Classes.Contains("track-row"))
                    return;

                parent = parent.GetVisualParent();
            }
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool isCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

            if (!isShift && !isCtrl)
            {
                ClearSelection();
            }
        }
    }

    private void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual visual && IsInteractiveChild(visual))
            return;

        if (sender is Control { DataContext: TrackItemViewModel vm })
        {
            vm.PlayCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual && IsInteractiveChild(visual))
            return;

        if (sender is not Control sourceControl || sourceControl.DataContext is not TrackItemViewModel vm)
            return;

        int itemIndex = _repeater?.GetElementIndex(sourceControl) ?? (Items is IList list ? list.IndexOf(vm) : -1);
        if (itemIndex < 0) return;

        Focus();

        var point = e.GetCurrentPoint(this);

        if (point.Properties.IsLeftButtonPressed)
        {
            e.Handled = true;

            bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool isCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

            if (Items is IVirtualTrackList virtualList)
            {
                if (isShift)
                {
                    int anchor = (uint)_selectionAnchorIndex < (uint)virtualList.FilteredCount
                                 && virtualList.IsIndexSelected(_selectionAnchorIndex)
                        ? _selectionAnchorIndex
                        : itemIndex;

                    virtualList.SelectRange(anchor, itemIndex, addToExisting: isCtrl);
                    SetSelectionCursors(virtualList, anchor, itemIndex);
                    _deferredSingleSelectVm = null;
                    _deferredSingleSelectIndex = -1;
                }
                else if (isCtrl)
                {
                    virtualList.ToggleIndexSelected(itemIndex);
                    if (virtualList.IsIndexSelected(itemIndex))
                        SetSelectionCursors(virtualList, itemIndex, itemIndex);
                    else
                        UpdateCursorsAfterDeselect(virtualList, itemIndex);

                    _deferredSingleSelectVm = null;
                    _deferredSingleSelectIndex = -1;
                }
                else
                {
                    if (virtualList.IsIndexSelected(itemIndex))
                    {
                        _deferredSingleSelectVm = vm;
                        _deferredSingleSelectIndex = itemIndex;
                    }
                    else
                    {
                        SelectSingleIndex(virtualList, itemIndex);
                        _deferredSingleSelectVm = null;
                        _deferredSingleSelectIndex = -1;
                    }
                }
            }

            if (!EnableReordering) return;

            _dragStartPoint = e.GetPosition(this);
            _isDragging = false;
            _dragPressedArgs = e;
            _dragSourceIndex = itemIndex;
        }
        else if (point.Properties.IsRightButtonPressed)
        {
            if (Items is IVirtualTrackList virtualList && !virtualList.IsIndexSelected(itemIndex))
            {
                SelectSingleIndex(virtualList, itemIndex);
            }

            vm.SelectionProvider = _selectionProviderDelegate;
            ShowSharedFlyout(sourceControl, true);
            e.Handled = true;
        }
    }

    private async void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (ShowRadioFeedback && sender is Control control && control.DataContext is TrackItemViewModel row &&
            !row.RadioRowFeedbackCaptured && !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed &&
            !IsRadioFeedbackPressed(control)) row.RefreshRadioRowFeedback(RadioFeedbackStation);
        if (!EnableReordering || _isDragging || _dragSourceIndex < 0 || _dragPressedArgs is null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(this);
        double deltaX = Math.Abs(pos.X - _dragStartPoint.X);
        double deltaY = Math.Abs(pos.Y - _dragStartPoint.Y);

        if (deltaX < DragThreshold && deltaY < DragThreshold) return;

        _deferredSingleSelectVm = null;
        _deferredSingleSelectIndex = -1;

        if (sender is not Control source) return;

        _isDragging = true;

        IReadOnlyList<int> dragIndices;

        if (source.DataContext is TrackItemViewModel vm && vm.IsSelected && SelectedCount > 1 &&
            Items is IVirtualTrackList vtl)
        {
            var indices = vtl.EnumerateSelectedIndices().ToList();
            dragIndices = indices.Count > 0 ? indices : [_dragSourceIndex];
        }
        else
        {
            dragIndices = [_dragSourceIndex];
        }

        _activeInProcessDragIndices = dragIndices;

        var dragData = new DataTransfer();
        var item = new DataTransferItem();
        string payload = string.Join(',', dragIndices);
        item.Set(TrackIndexDataFormat, payload);
        item.Set(DataFormat.Text, payload);
        dragData.Add(item);

        source.Classes.Add("dragging");

        try
        {
            await DragDrop.DoDragDropAsync(_dragPressedArgs, dragData, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            Log.Error($"[TrackList] DoDragDropAsync failed: {ex.Message}");
        }
        finally
        {
            source.Classes.Remove("dragging");
            CleanupDragStyles();
            _isDragging = false;
            _dragSourceIndex = -1;
            _dragPressedArgs = null;
            _activeInProcessDragIndices = null;
        }
    }

    private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left)
        {
            e.Handled = true;

            bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            bool isCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

            var deferredVm = _deferredSingleSelectVm;
            int deferredIdx = _deferredSingleSelectIndex;

            _deferredSingleSelectVm = null;
            _deferredSingleSelectIndex = -1;

            if (!_isDragging && deferredVm != null && !isShift && !isCtrl
                && Items is IVirtualTrackList virtualList
                && (uint)deferredIdx < (uint)virtualList.FilteredCount)
            {
                SelectSingleIndex(virtualList, deferredIdx);
            }

            _isDragging = false;
            _dragSourceIndex = -1;
            _dragPressedArgs = null;
            CleanupDragStyles();
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (!EnableReordering || !HasTrackIndexData(e) || _repeater == null)
        {
            e.DragEffects = DragDropEffects.None;
            _dropIndicatorLine?.IsVisible = false;
            return;
        }

        e.DragEffects = DragDropEffects.Move;

        var (targetIndex, overItem, isBelow) = ResolveDropTarget(e);

        if (_dropIndicatorLine != null && _dropIndicatorLine.Parent is Visual indicatorParent)
        {
            double fallbackY = (targetIndex * ItemHeight) + (isBelow ? ItemHeight : 0);
            double targetY = fallbackY;

            if (overItem != null)
            {
                var pt = overItem.TranslatePoint(new Point(0, 0), indicatorParent);
                if (pt.HasValue)
                {
                    targetY = isBelow
                        ? pt.Value.Y + overItem.Bounds.Height + 1.0
                        : pt.Value.Y - 1.0;
                }
            }

            _dropIndicatorTransform?.Y = targetY;

            _dropIndicatorLine.IsVisible = true;
        }

        HandleAutoScroll(e);
    }

    private void OnDragLeave(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Visual visual &&
            Bounds.Contains(visual.TranslatePoint(new Point(0, 0), this) ?? new Point(-1, -1)))
        {
            return;
        }

        CleanupDragStyles();
        _autoScrollTimer?.Stop();
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        CleanupDragStyles();
        _autoScrollTimer?.Stop();

        if (!EnableReordering || !HasTrackIndexData(e) || _repeater == null)
            return;

        var oldIndices = GetTrackIndices(e);
        if (oldIndices.Count == 0) return;

        var (targetIndex, _, isBelow) = ResolveDropTarget(e);
        if (targetIndex < 0) return;

        int finalTargetIndex = isBelow ? targetIndex + 1 : targetIndex;

        if (oldIndices.Count == 1)
        {
            int oldIndex = oldIndices[0];
            int count = Items is ICollection c ? c.Count : 0;
            bool isNoOp = finalTargetIndex == oldIndex || finalTargetIndex == oldIndex + 1;
            int rawTarget = oldIndex < finalTargetIndex ? finalTargetIndex - 1 : finalTargetIndex;
            int clampedTarget = Math.Clamp(rawTarget, 0, Math.Max(0, count - 1));

            if (count > 1 && !isNoOp && oldIndex != clampedTarget)
            {
                if (MoveItemCommand is IAsyncRelayCommand asyncCmd)
                    await asyncCmd.ExecuteAsync((oldIndex, clampedTarget));
                else
                    MoveItemCommand?.Execute((oldIndex, clampedTarget));

                if (Items is IVirtualTrackList virtualList)
                {
                    SelectSingleIndex(virtualList, clampedTarget);
                }
            }
        }
        else
        {
            await ExecuteBatchMoveAsync(oldIndices, finalTargetIndex);
        }
    }

    private async Task ExecuteBatchMoveAsync(IReadOnlyList<int> sourceIndices, int targetIndex)
    {
        if (Items is not IVirtualTrackList virtualList || virtualList.FilteredCount == 0) return;

        int listCount = virtualList.FilteredCount;
        int clampedGap = Math.Clamp(targetIndex, 0, listCount);

        var sortedSources = sourceIndices.Distinct().OrderBy(x => x).ToList();
        var downwardVms = new List<TrackItemViewModel>(sortedSources.Count);
        var upwardVms = new List<TrackItemViewModel>(sortedSources.Count);
        var allMovingVms = new List<TrackItemViewModel>(sortedSources.Count);

        for (int i = 0; i < sortedSources.Count; i++)
        {
            int idx = sortedSources[i];
            if ((uint)idx >= (uint)listCount) continue;

            var vm = virtualList[idx];
            allMovingVms.Add(vm);
            if (idx < clampedGap)
                downwardVms.Add(vm);
            else
                upwardVms.Add(vm);
        }

        if (allMovingVms.Count == 0) return;

        int downSlot = clampedGap - 1;
        for (int i = downwardVms.Count - 1; i >= 0; i--)
        {
            int currentFrom = virtualList.IndexOf(downwardVms[i]);
            int dest = Math.Clamp(downSlot--, 0, listCount - 1);
            if (currentFrom >= 0 && currentFrom != dest)
            {
                if (MoveItemCommand is IAsyncRelayCommand asyncCmd)
                    await asyncCmd.ExecuteAsync((currentFrom, dest));
                else
                    MoveItemCommand?.Execute((currentFrom, dest));
            }
        }

        int upSlot = clampedGap;
        for (int i = 0; i < upwardVms.Count; i++)
        {
            int currentFrom = virtualList.IndexOf(upwardVms[i]);
            int dest = Math.Clamp(upSlot++, 0, listCount - 1);
            if (currentFrom >= 0 && currentFrom != dest)
            {
                if (MoveItemCommand is IAsyncRelayCommand asyncCmd)
                    await asyncCmd.ExecuteAsync((currentFrom, dest));
                else
                    MoveItemCommand?.Execute((currentFrom, dest));
            }
        }

        virtualList.ClearSelection();
        int firstNewIdx = -1;
        for (int i = 0; i < allMovingVms.Count; i++)
        {
            int newIdx = virtualList.IndexOf(allMovingVms[i]);
            if (newIdx >= 0)
            {
                if (firstNewIdx < 0) firstNewIdx = newIdx;
                virtualList.SetIndexSelected(newIdx, true);
            }
        }

        int anchorIdx = firstNewIdx >= 0 ? firstNewIdx : Math.Clamp(clampedGap, 0, listCount - 1);
        SetSelectionCursors(virtualList, anchorIdx, anchorIdx);
    }

    private (int index, Control? rowControl, bool isBelow) ResolveDropTarget(DragEventArgs e)
    {
        if (_repeater == null || Items is not ICollection col || col.Count == 0)
            return (-1, null, false);

        Visual? visual = e.Source as Visual;
        while (visual != null && visual != _repeater && visual != this)
        {
            if (visual is Border border && border.Classes.Contains("track-row") &&
                border.DataContext is TrackItemViewModel)
            {
                int idx = _repeater.GetElementIndex(border);
                if (idx >= 0)
                {
                    var pos = e.GetPosition(border);
                    bool isBelow = pos.Y >= (border.Bounds.Height / 2.0);
                    return (idx, border, isBelow);
                }
            }

            visual = visual.GetVisualParent();
        }

        var repeaterPos = e.GetPosition(_repeater);
        if (repeaterPos.Y < 0)
            return (0, _repeater.TryGetElement(0), false);

        int estimatedIndex = (int)(repeaterPos.Y / ItemHeight);
        if (estimatedIndex >= col.Count)
        {
            int lastIdx = col.Count - 1;
            return (lastIdx, _repeater.TryGetElement(lastIdx), true);
        }

        double offsetInSlot = repeaterPos.Y - (estimatedIndex * ItemHeight);
        bool below = offsetInSlot >= (ItemHeight / 2.0);
        return (estimatedIndex, _repeater.TryGetElement(estimatedIndex), below);
    }

    private static bool HasTrackIndexData(DragEventArgs e)
    {
        if (_activeInProcessDragIndices != null && _activeInProcessDragIndices.Count > 0)
            return true;

        var formats = e.DataTransfer.Formats;
        for (int i = 0; i < formats.Count; i++)
        {
            if (formats[i].Identifier == DragFormatTrackIndex || formats[i] == DataFormat.Text)
                return true;
        }

        return false;
    }

    private static IReadOnlyList<int> GetTrackIndices(DragEventArgs e)
    {
        if (_activeInProcessDragIndices != null && _activeInProcessDragIndices.Count > 0)
            return _activeInProcessDragIndices;

        var items = e.DataTransfer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string? raw = item.TryGetValue(TrackIndexDataFormat) ?? item.TryGetValue(DataFormat.Text);
            if (!string.IsNullOrEmpty(raw))
            {
                var parts = raw.Split(',');
                var list = new List<int>(parts.Length);
                for (int j = 0; j < parts.Length; j++)
                {
                    if (int.TryParse(parts[j], out int idx))
                        list.Add(idx);
                }

                if (list.Count > 0) return list;
            }
        }

        return [];
    }

    private void CleanupDragStyles()
    {
        _dropIndicatorLine?.IsVisible = false;
    }

    private static bool IsInteractiveChild(Visual visual)
    {
        var parent = visual;
        while (parent != null)
        {
            if (parent is Button) return true;
            if (parent is Border border && border.Classes.Contains("track-row")) return false;
            parent = parent.GetVisualParent();
        }

        return false;
    }

    #endregion

    #region Scroll

    private void AttachScrollViewer(ScrollViewer? sv)
    {
        if (ReferenceEquals(_scrollViewer, sv))
            return;

        _snapScroll?.Dispose();
        _scrollViewer = sv;
        _snapScroll = sv != null && EnableSnapScroll ? new SnapScrollHelper(sv, ItemHeight, rowsPerNotch: 2, smoothExternalScroll: true) : null;
    }

    private ScrollViewer? EnsureScrollViewer()
    {
        if (_scrollViewer == null && _isAttachedToVisualTree)
            AttachScrollViewer(this.FindAncestorOfType<ScrollViewer>());
        return _scrollViewer;
    }

    internal bool IsScrollTargetReady(int index)
    {
        var sv = EnsureScrollViewer();
        return sv != null && sv.IsEffectivelyVisible && sv.Opacity > 0.01 &&
            sv.Viewport.Height > 0 && index >= 0 &&
            Items is ICollection items && index < items.Count &&
            Bounds.Height + 0.5 >= (index + 1) * ItemHeight &&
            sv.Extent.Height + 0.5 >= (index + 1) * ItemHeight;
    }

    public void ScrollToTop(bool smooth = true)
    {
        var sv = EnsureScrollViewer();
        if (sv == null) return;
        ScrollVerticalTo(sv, 0, smooth);
    }

    public void ScrollToTrackIndex(int index, bool smooth = true)
    {
        var sv = EnsureScrollViewer();
        if (sv == null || index < 0) return;
        if (Items is not ICollection col || index >= col.Count) return;

        double targetY = Math.Max(0, (index * ItemHeight) - ItemHeight);

        if (sv.Viewport.Height > 0)
        {
            double maxScroll = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
            targetY = Math.Clamp(targetY, 0, maxScroll);
        }

        ScrollVerticalTo(sv, targetY, smooth);
    }

    private void EnsureTrackIndexVisible(int index) =>
        EnsureTrackVisible(index, preferContextFraming: false, smooth: false);

    /// <summary>
    /// Ensures the specified row is visible in the viewport; scrolls only when outside or clipped.
    /// </summary>
    public void EnsureTrackVisible(int index, bool preferContextFraming = true, bool smooth = true)
    {
        var sv = EnsureScrollViewer();
        if (sv == null || index < 0) return;
        if (Items is not ICollection col || index >= col.Count) return;

        double viewportHeight = sv.Viewport.Height;
        if (viewportHeight <= 0) return;

        if (_repeater?.TryGetElement(index) is Control element)
        {
            var pt = element.TranslatePoint(new Point(0, 0), sv);
            if (pt.HasValue)
            {
                double top = pt.Value.Y;
                double bottom = top + element.Bounds.Height;
                if (top >= 0 && bottom <= viewportHeight)
                    return;

                if (preferContextFraming)
                {
                    ScrollToTrackIndex(index, smooth: smooth);
                    return;
                }

                double targetY = top < 0
                    ? sv.Offset.Y + top
                    : sv.Offset.Y + (bottom - viewportHeight);

                double maxScroll = Math.Max(0, sv.Extent.Height - viewportHeight);
                ScrollVerticalTo(sv, Math.Clamp(targetY, 0, maxScroll), smooth: smooth);
                return;
            }
        }

        double itemTop = index * ItemHeight;
        double itemBottom = itemTop + ItemHeight;
        double currentTop = sv.Offset.Y;
        double currentBottom = currentTop + viewportHeight;

        if (itemTop >= currentTop && itemBottom <= currentBottom)
            return;

        if (preferContextFraming)
        {
            ScrollToTrackIndex(index, smooth: smooth);
            return;
        }

        double fallbackY = itemTop < currentTop
            ? itemTop
            : itemBottom - viewportHeight;

        double maxScrollFallback = Math.Max(0, sv.Extent.Height - viewportHeight);
        ScrollVerticalTo(sv, Math.Clamp(fallbackY, 0, maxScrollFallback), smooth: smooth);
    }

    private void ScrollVerticalTo(ScrollViewer sv, double targetY, bool smooth)
    {
        if (_snapScroll is { } snap)
        {
            if (smooth)
                snap.AnimateTo(targetY);
            else
                snap.JumpTo(targetY);
        }
        else
        {
            sv.Offset = new Vector(sv.Offset.X, targetY);
        }
    }

    /// <summary>Rebases a one-time sticky header geometry change for the same visible track.</summary>
    internal void JumpToVerticalOffset(double targetY)
    {
        var sv = EnsureScrollViewer();
        if (sv != null)
            ScrollVerticalTo(sv, Math.Clamp(targetY, 0, Math.Max(0, sv.Extent.Height - sv.Viewport.Height)), smooth: false);
    }

    public void ResetScrollPosition()
    {
        var sv = EnsureScrollViewer();
        if (sv == null) return;

        if (_snapScroll is { } snap)
            snap.JumpTo(0);
        else if (sv.Offset.Y != 0)
            sv.Offset = new Vector(sv.Offset.X, 0);
    }

    private void HandleAutoScroll(DragEventArgs e)
    {
        if (_scrollViewer == null) return;
        var pos = e.GetPosition(_scrollViewer);

        if (pos.Y < AutoScrollMargin)
        {
            _autoScrollOffset = -AutoScrollAmount;
            _autoScrollTimer?.Start();
        }
        else if (pos.Y > _scrollViewer.Bounds.Height - AutoScrollMargin)
        {
            _autoScrollOffset = AutoScrollAmount;
            _autoScrollTimer?.Start();
        }
        else
        {
            _autoScrollOffset = 0;
            _autoScrollTimer?.Stop();
        }
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        if (_scrollViewer == null || _autoScrollOffset == 0) return;
        double maxScroll = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        double targetY = Math.Clamp(_scrollViewer.Offset.Y + _autoScrollOffset, 0, maxScroll);
        ScrollVerticalTo(_scrollViewer, targetY, smooth: false);
    }

    #endregion

    #region Context Menu

    private void OnMoreButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control c || c.DataContext is not TrackItemViewModel vm) return;

        Focus();

        if (Items is IVirtualTrackList virtualList)
        {
            int itemIndex = virtualList.IndexOf(vm);
            if (itemIndex >= 0 && !virtualList.IsIndexSelected(itemIndex))
            {
                SelectSingleIndex(virtualList, itemIndex);
            }
        }

        vm.SelectionProvider = _selectionProviderDelegate;
        ShowSharedFlyout(c, false);
    }

    private void ShowSharedFlyout(Control target, bool showAtPointer)
    {
        if (target.DataContext is not TrackItemViewModel vm || vm.IsDisposed ||
            !Resources.TryGetValue("SharedTrackMenuFlyout", out var res) || res is not MenuFlyout flyout) return;
        CloseSharedTrackMenu();
        _openTrackMenu = flyout;
        _openTrackMenuOwner = target;
        _openTrackMenuVm = vm;
        target.DataContextChanged += OnTrackMenuOwnerChanged;
        vm.IsMenuOpen = true;
        _ = vm.PreparePlaylistSubmenuAsync(feedbackScope: RadioFeedbackStation);
        foreach (var item in flyout.Items)
            if (item is MenuItem { Name: "RadioExcludeMenuItem" } feedback)
            {
                _openRadioFeedbackMenuItem = feedback;
                feedback.AddHandler(PointerPressedEvent, OnRadioMenuPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
                feedback.AddHandler(PointerReleasedEvent, OnRadioMenuPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
                feedback.AddHandler(KeyDownEvent, OnRadioMenuKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
                feedback.AddHandler(KeyUpEvent, OnRadioMenuKeyUp, RoutingStrategies.Bubble, handledEventsToo: true);
                break;
            }
        // The shared presenter may detach while a delayed hover is opening a submenu.
        // Never reattach an open child popup during the next overlay measure pass.
        foreach (var item in flyout.Items)
            if (item is MenuItem { IsSubMenuOpen: true } parent) parent.Close();
        flyout.ShowAt(target, showAtPointer);
        if (!flyout.IsOpen) ReleaseSharedTrackMenu();
    }

    private static bool SameRadioStation(RadioSession? previous, RadioSession? current) =>
        ReferenceEquals(previous, current) || (previous != null && current != null &&
            previous.StationId == current.StationId && previous.Owner == current.Owner);

    private void OnTrackMenuOwnerChanged(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _openTrackMenuOwner) &&
            !ReferenceEquals(_openTrackMenuOwner?.DataContext, _openTrackMenuVm)) CloseSharedTrackMenu();
    }

    private void CloseSharedTrackMenu()
    {
        var flyout = _openTrackMenu;
        ReleaseSharedTrackMenu();
        if (flyout?.IsOpen == true) flyout.Hide();
    }

    private void ReleaseSharedTrackMenu()
    {
        var owner = _openTrackMenuOwner;
        var vm = _openTrackMenuVm;
        _openTrackMenu = null;
        _openTrackMenuOwner = null;
        _openTrackMenuVm = null;
        _radioMenuGesture = false;
        _radioMenuGestureEnding = false;
        _radioMenuGestureGeneration++;
        if (_openRadioFeedbackMenuItem is { } feedback)
        {
            feedback.RemoveHandler(PointerPressedEvent, OnRadioMenuPointerPressed);
            feedback.RemoveHandler(PointerReleasedEvent, OnRadioMenuPointerReleased);
            feedback.RemoveHandler(KeyDownEvent, OnRadioMenuKeyDown);
            feedback.RemoveHandler(KeyUpEvent, OnRadioMenuKeyUp);
            _openRadioFeedbackMenuItem = null;
        }
        owner?.DataContextChanged -= OnTrackMenuOwnerChanged;
        if (vm != null)
        {
            vm.IsMenuOpen = false;
            // Native menu commands may run at the end of the current input dispatch.
            // Release frozen targets afterwards; a reopened VM keeps its new menu state.
            Dispatcher.UIThread.Post(vm.ReleaseClosedMenuState, DispatcherPriority.Background);
        }
    }

    private void BeginRadioMenuGesture(bool fromPointer = false)
    {
        // A new physical pointer press can recover a previous canceled release; keyboard autorepeat cannot.
        if ((_radioMenuGesture && !_radioMenuGestureEnding && !fromPointer) ||
            _openTrackMenuVm == null || !ReferenceEquals(_openTrackMenuOwner?.DataContext, _openTrackMenuVm)) return;
        _openTrackMenuVm.RefreshRadioMenuFeedback(RadioFeedbackStation);
        _radioMenuGestureGeneration++;
        _radioMenuGesture = true;
        _radioMenuGestureEnding = false;
    }

    private void EndRadioMenuGesture()
    {
        if (!_radioMenuGesture || _radioMenuGestureEnding) return;
        // Refresh only after the native release/click consumes the frozen ticket. A queued completion
        // must never unfreeze a newer gesture, including reopening the same menu on the same row.
        var open = _openTrackMenuVm;
        long generation = _radioMenuGestureGeneration;
        _radioMenuGestureEnding = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _radioMenuGestureGeneration || !ReferenceEquals(open, _openTrackMenuVm)) return;
            _radioMenuGesture = false;
            _radioMenuGestureEnding = false;
            open?.RefreshRadioMenuFeedback(RadioFeedbackStation);
        }, DispatcherPriority.Background);
    }

    private void OnRadioMenuPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed) BeginRadioMenuGesture(fromPointer: true);
    }

    private void OnRadioMenuPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left) EndRadioMenuGesture();
    }

    private void OnRadioMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space) BeginRadioMenuGesture();
    }

    private void OnRadioMenuKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space) EndRadioMenuGesture();
    }

    private static bool IsRadioFeedbackPressed(Control row)
    {
        if (row is Border { Child: Panel panel } && panel.Children.Count > 0 && panel.Children[0] is Grid grid)
            foreach (var child in grid.Children)
                if (child is Button button && button.Classes.Contains("radio-feedback-btn"))
                    return button.IsPressed;
        return false;
    }

    private void OnRadioFeedbackPointerEntered(object? sender, PointerEventArgs e)
    {
        if (ShowRadioFeedback && sender is Control control && control.DataContext is TrackItemViewModel vm &&
            !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed && !IsRadioFeedbackPressed(control))
            vm.RefreshRadioRowFeedback(RadioFeedbackStation);
    }

    private void OnRadioFeedbackGotFocus(object? sender, RoutedEventArgs e)
    {
        if (ShowRadioFeedback && sender is Control control && control.DataContext is TrackItemViewModel vm &&
            !IsRadioFeedbackPressed(control))
            vm.RefreshRadioRowFeedback(RadioFeedbackStation);
    }

    private void OnQuickRadioClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button button) button.FindAncestorOfType<MenuItem>()?.Close();
        var owner = _openTrackMenuVm;
        long generation = _radioMenuGestureGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == _radioMenuGestureGeneration && ReferenceEquals(owner, _openTrackMenuVm))
                CloseSharedTrackMenu();
        }, DispatcherPriority.Background);
    }

    private void OnMenuFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout flyout && (!ReferenceEquals(flyout, _openTrackMenu) ||
            !ReferenceEquals(flyout.Target, _openTrackMenuOwner) ||
            !ReferenceEquals(_openTrackMenuOwner?.DataContext, _openTrackMenuVm)))
            flyout.Hide();
    }

    private void OnMenuFlyoutClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _openTrackMenu)) ReleaseSharedTrackMenu();
    }

    #endregion

    #region Private Methods

    private void UpdateLocalizedTexts()
    {
        var L = LocalizationService.Instance;
        EndOfListText = L["Search_EndOfList"];
    }

    private void UpdateItemsContext()
    {
        if (Items is not IVirtualTrackList virtualList) return;

        virtualList.IsPlaylistContext = IsPlaylistContext;
        virtualList.IsQueueContext = IsQueueContext;
        virtualList.SelectionProvider = _selectionProviderDelegate;
    }

    #endregion
}
