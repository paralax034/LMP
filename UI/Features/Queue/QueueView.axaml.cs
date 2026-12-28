using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LMP.UI.Controls;

namespace LMP.UI.Features.Queue;

public partial class QueueView : UserControl
{
    private static readonly IBrush LeftChipFade = CreateChipFade(true, false);
    private static readonly IBrush RightChipFade = CreateChipFade(false, true);
    private static readonly IBrush BothChipFades = CreateChipFade(true, true);

    private long? _shownRadioFailureVersion;
    private TrackListControl? _trackList;
    private ScrollViewer? _scrollViewer;
    private long _scrollIntentRevision;
    private QueueViewModel.QueueScrollRequest? _pendingFollow;
    private readonly Action _dispatchFollow;
    private bool _followScheduled, _openQueueScheduled;
    private string? _lastStationFollowedTrackId;
    private long _lastStationFollowedLifecycle;
    private QueueViewModel.QueueScrollInput _lastStationFollowedInput, _openQueueInput;
    private AmbientBackdrop? _ambientBackdrop;
    private QueueViewModel? _currentVm;
    private MenuFlyout? _openRadioFlyout;
    private Button? _openRadioMenuOwner;
    private Flyout? _stylePanel;
    private Button? _stylePanelOwner;
    private Flyout? _openQueueFilter;
    private Button? _openQueueFilterOwner;
    private Flyout? _openRadioMemory;
    private Button? _openRadioMemoryOwner;
    private RadioMemoryMenu? _openRadioMemoryMenu;
    private object? _radioMemoryFocusToken;
    private int _radioMemoryFocusIndex = -1;

    public QueueView()
    {
        _dispatchFollow = DispatchFollow;
        InitializeComponent();
        if (this.FindControl<Grid>("RadioRow") is { } row)
        {
            row.AddHandler(PointerWheelChangedEvent, OnStyleInteraction, RoutingStrategies.Tunnel);
            row.AddHandler(PointerPressedEvent, OnStyleInteraction, RoutingStrategies.Tunnel);
            row.AddHandler(PointerMovedEvent, OnStyleInteraction, RoutingStrategies.Tunnel);
            row.AddHandler(GotFocusEvent, OnStyleInteraction, RoutingStrategies.Tunnel);
        }
        AttachedToVisualTree += OnAttachedToVisualTreeHandler;
        DetachedFromVisualTree += OnDetachedFromVisualTreeHandler;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // In PersistentPageHost, pages are permanently mounted with IsVisible=true.
        // Page navigation is detected by the activation of IsHitTestVisible (an InputElement property).
        if (change.Property == IsHitTestVisibleProperty || change.Property == IsVisibleProperty)
        {
            if (change.Property == IsHitTestVisibleProperty && change.GetNewValue<bool>())
                ScheduleOpenQueueFollow();
            else if (!change.GetNewValue<bool>())
            {
                Interlocked.Increment(ref _scrollIntentRevision);
                CancelFollow();
                CloseOpenRadioFlyout();
                CloseQueueFilter();
                CloseRadioMemory();
            }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        CancelFollow();
        CloseOpenRadioFlyout();
        CloseQueueFilter();
        CloseRadioMemory();
        AttachViewModel(DataContext as QueueViewModel);
    }

    private void OnAttachedToVisualTreeHandler(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ViewModelBase.SuspendLevelChanged += OnScrollSuspendLevelChanged;
        _trackList = this.FindControl<TrackListControl>("QueueTrackList");

        _ambientBackdrop?.TopGlowFactorChanged -= OnBackdropTopGlowFactorChanged;

        _ambientBackdrop = this.FindControl<AmbientBackdrop>("AmbientBackdrop");
        _scrollViewer = this.FindControl<ScrollViewer>("QueueScrollViewer");
        if (_scrollViewer is { } scroll)
        {
            scroll.AddHandler(PointerWheelChangedEvent, OnManualQueueScroll, RoutingStrategies.Tunnel, handledEventsToo: true);
            scroll.AddHandler(PointerPressedEvent, OnManualQueueScroll, RoutingStrategies.Tunnel, handledEventsToo: true);
            scroll.AddHandler(KeyDownEvent, OnQueueScrollKey, RoutingStrategies.Tunnel, handledEventsToo: true);
            scroll.PropertyChanged += OnScrollReadinessChanged;
        }

        if (_ambientBackdrop != null)
        {
            _ambientBackdrop.TopGlowFactorChanged += OnBackdropTopGlowFactorChanged;
            _ambientBackdrop.AttachScrollViewer(_scrollViewer);
        }

        AttachViewModel(DataContext as QueueViewModel);

        if (_ambientBackdrop != null && _currentVm != null)
            _currentVm.TopGlowAttenuation = _ambientBackdrop.EffectiveTopFactor;

        if (IsHitTestVisible) ScheduleOpenQueueFollow();
    }

    private void OnRadioFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout { Target: Button owner } flyout) return;
        CloseQueueFilter();
        CloseRadioMemory();
        if (!ReferenceEquals(_openRadioFlyout, flyout)) CloseOpenRadioFlyout();
        _openRadioFlyout = flyout;
        _openRadioMenuOwner = owner;
        if (owner.Name == "RadioOptionsButton" && _currentVm is { } vm)
        {
            foreach (var item in flyout.Items)
            {
                if (item is MenuItem { Name: "RadioTuneMenuItem" } tuneItem)
                {
                    var target = vm.CaptureRadioTuneTarget();
                    tuneItem.CommandParameter = target;
                    ToolTip.SetTip(tuneItem, vm.GetTuneHint(target));
                }
                else if (item is MenuItem { Name: "RadioEndMenuItem" } endItem)
                    endItem.CommandParameter = vm.CaptureRadioEndTarget();
            }
        }
        owner.Classes.Add("active");
    }

    private void OnRadioFlyoutClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(_openRadioFlyout, sender)) return;
        var owner = _openRadioMenuOwner;
        _openRadioFlyout = null;
        _openRadioMenuOwner = null;
        owner?.Classes.Remove("active");
        if (sender is MenuFlyout flyout) ReleaseClosedRadioMenu(flyout);
    }

    private void OnStyleInteraction(object? sender, RoutedEventArgs e)
    {
        _currentVm?.StyleStripTouched = true;
    }

    private void OnStyleCounterClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button owner)
            ShowStylePanel(owner, _currentVm?.HasSelectedStyles == true ? StylePanelMode.Selection : StylePanelMode.Catalog);
    }

    private void OnStyleMenuClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || _currentVm is not { } vm || _openRadioMenuOwner is not { } owner) return;
        var mode = item.Name == "RadioStatsItem" ? StylePanelMode.Statistics : StylePanelMode.Catalog;
        var identity = vm.RadioIdentity;
        CloseOpenRadioFlyout();
        Dispatcher.UIThread.Post(() =>
        {
            if (_currentVm == vm && identity == vm.RadioIdentity && IsHitTestVisible && IsEffectivelyVisible)
                ShowStylePanel(owner, mode);
        }, DispatcherPriority.Loaded);
    }

    private void ShowStylePanel(Button owner, StylePanelMode mode)
    {
        bool selection = mode == StylePanelMode.Selection;
        if (_currentVm is not { CanChooseRadioStyle: true } vm ||
            Resources[selection ? "SelectedStylesFlyout" : "StylePanelFlyout"] is not Flyout { Content: Control content } panel) return;
        CloseOpenRadioFlyout();
        CloseRadioMemory();
        CloseQueueFilter();
        vm.OpenStylePanel(mode);
        content.DataContext = vm;
        _stylePanel = panel;
        _stylePanelOwner = owner;
        owner.Classes.Add("active");
        panel.Placement = owner.Name == "StyleCounter" ? PlacementMode.Bottom : PlacementMode.BottomEdgeAlignedRight;
        panel.ShowAt(owner);
        if (!panel.IsOpen) { OnStylePanelClosed(panel, EventArgs.Empty); return; }
        if (selection) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!panel.IsOpen || _stylePanel != panel) return;
            content.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Content is ItemsRepeater)?.ScrollToHome();
            if (mode == StylePanelMode.Catalog)
                content.GetVisualDescendants().OfType<TextBox>().FirstOrDefault()?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnStylePanelClosed(object? sender, EventArgs e)
    {
        if (sender is not Flyout { Content: Control content } panel || _stylePanel != panel) return;
        _stylePanel = null;
        _stylePanelOwner?.Classes.Remove("active");
        _stylePanelOwner = null;
        if (content.DataContext is QueueViewModel vm) vm.CloseStylePanel();
        content.DataContext = null;
    }

    private void OnStylePanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _stylePanel == null) return;
        var owner = _stylePanelOwner;
        e.Handled = true;
        _stylePanel.Hide();
        owner?.Focus();
    }

    private void OnStyleRowClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RadioStyleRow row } || _currentVm == null) return;
        _ = _currentVm.ApplyStyleRowAsync(row);
    }

    private void OnResetStyles(object? sender, RoutedEventArgs e)
    {
        if (_currentVm != null) _ = _currentVm.ResetStylesAsync();
        _stylePanel?.Hide();
    }

    private void CloseOpenRadioFlyout()
    {
        _stylePanel?.Hide();
        var flyout = _openRadioFlyout;
        var owner = _openRadioMenuOwner;
        _openRadioFlyout = null;
        _openRadioMenuOwner = null;
        owner?.Classes.Remove("active");
        if (flyout?.IsOpen == true) flyout.Hide();
        if (flyout != null) ReleaseClosedRadioMenu(flyout);
    }

    private void ReleaseClosedRadioMenu(MenuFlyout flyout)
    {
        // A menu may close as part of executing a command. Clear captured tokens after that input event,
        // but never erase a new token if the same menu has already reopened on a recycled avatar.
        Dispatcher.UIThread.Post(() =>
        {
            if (flyout.IsOpen || ReferenceEquals(_openRadioFlyout, flyout)) return;
            foreach (var item in flyout.Items)
                if (item is MenuItem { Name: "RadioTuneMenuItem" or "RadioEndMenuItem" } menuItem)
                    menuItem.CommandParameter = null;
        }, DispatcherPriority.Background);
    }

    private static LinearGradientBrush CreateChipFade(bool left, bool right) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(left ? Colors.Transparent : Colors.White, 0),
            new GradientStop(Colors.White, 0.08),
            new GradientStop(Colors.White, 0.92),
            new GradientStop(right ? Colors.Transparent : Colors.White, 1)
        ]
    };

    private void OnSeedShelvesSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is not QueueViewModel vm || e.NewSize.Height <= 0 || e.NewSize.Width <= 0) return;

        // Reserve the shelf header and vertical padding, then fit whole square covers.
        double size = Math.Clamp(Math.Floor(e.NewSize.Height / 3) - 34, 40, 320);
        double count = Math.Max(1, Math.Round(e.NewSize.Width / (size + 16)));
        vm.SeedStride = Math.Floor(e.NewSize.Width / count);
        vm.SeedViewportWidth = vm.SeedStride * count;
        vm.SeedSize = Math.Min(size, Math.Max(1, vm.SeedStride - 16));
        double pixels = vm.SeedSize * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        vm.SeedQuality = pixels <= 120 ? ImageQuality.Low : pixels <= 200 ? ImageQuality.Medium : ImageQuality.High;
    }

    private void OnShelfBrowse(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RibbonScrollViewer shelf } button)
            shelf.Step(button.Name == "ShelfPrevious" ? 1 : -1);
    }

    private void OnChipStripScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer strip || !ReferenceEquals(e.Source, strip)) return;
        bool left = strip.Offset.X > 4;
        bool right = strip.Offset.X + strip.Viewport.Width < strip.Extent.Width - 4;
        strip.OpacityMask = strip.Viewport.Width <= 0 ? null : (left, right) switch
        {
            (true, true) => BothChipFades,
            (true, false) => LeftChipFade,
            (false, true) => RightChipFade,
            _ => null
        };
    }

    private void OnRadioChipFocused(object? sender, FocusChangedEventArgs e)
    {
        if (sender is Button chip && e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional)
            chip.BringIntoView();
    }

    private void OnRadioChipKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not Button button || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        int direction = e.Key switch
        {
            Key.Left => -1,
            Key.Right => 1,
            Key.Tab => e.KeyModifiers == KeyModifiers.Shift ? -1 : 1,
            _ => 0
        };
        if (direction == 0 || this.FindControl<ItemsRepeater>("StyleRepeater") is not { } repeater ||
            DataContext is not QueueViewModel vm) return;
        int current = repeater.GetElementIndex(button), next = current + direction;
        if (current < 0 || (uint)next >= (uint)vm.RadioChipDisplay.Count) return;
        if (this.FindControl<RibbonScrollViewer>("ChipStrip") is not { SlotWidth: > 0 } strip || strip.Viewport.Width <= 0) return;
        // BringIntoView cannot calculate a rectangle for a not-yet-arranged virtual item.
        // Set the slot's viewport first; layout realizes just this small neighborhood.
        double left = next * strip.SlotWidth, right = left + strip.SlotWidth;
        double x = Math.Max(0, Math.Clamp(strip.Offset.X, Math.Min(right - strip.Viewport.Width, left), left));
        if (Math.Abs(x - strip.Offset.X) > 0.5)
        {
            strip.Offset = new Vector(x, strip.Offset.Y);
            strip.UpdateLayout();
        }
        if (repeater.GetOrCreateElement(next) is Button target)
            e.Handled = target.Focus(e.Key == Key.Tab ? NavigationMethod.Tab : NavigationMethod.Directional);
    }

    private void OnStyleBrowse(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
            this.FindControl<RibbonScrollViewer>("ChipStrip")?.Step(button.Name == "StylePrevious" ? 1 : -1);
    }

    internal bool TryOpenSearch()
    {
        if (!IsHitTestVisible || !IsEffectivelyVisible || _currentVm?.IsEmpty != false ||
            this.FindControl<Button>("QueueFilterButton") is not { IsEffectivelyEnabled: true, IsEffectivelyVisible: true,
                Flyout: Flyout { Content: FilterBar filter } flyout } owner)
            return false;

        if (flyout.IsOpen) return filter.TryFocusQuery();
        flyout.ShowAt(owner);
        return flyout.IsOpen;
    }

    private void OnQueueFilterOpened(object? sender, EventArgs e)
    {
        if (sender is not Flyout { Target: Button owner, Content: FilterBar filter } flyout) return;
        CloseOpenRadioFlyout();
        CloseRadioMemory();
        _openQueueFilter = flyout;
        _openQueueFilterOwner = owner;
        owner.Classes.Add("search-open");
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_openQueueFilter, flyout) && flyout.IsOpen)
                filter.TryFocusQuery();
        }, DispatcherPriority.Loaded);
    }

    private void OnQueueFilterClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(_openQueueFilter, sender)) return;
        _openQueueFilterOwner?.Classes.Remove("search-open");
        _openQueueFilterOwner = null;
        _openQueueFilter = null;
    }

    private void CloseQueueFilter()
    {
        var flyout = _openQueueFilter;
        _openQueueFilterOwner?.Classes.Remove("search-open");
        _openQueueFilterOwner = null;
        _openQueueFilter = null;
        if (flyout?.IsOpen == true) flyout.Hide();
    }

    private void OnQueueFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _openQueueFilter is null) return;
        var owner = _openQueueFilterOwner;
        e.Handled = true;
        CloseQueueFilter();
        owner?.Focus();
    }

    private void OnRadioMemoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _openRadioMemory is null) return;
        var owner = _openRadioMemoryOwner;
        e.Handled = true;
        CloseRadioMemory();
        owner?.Focus();
    }

    private void OnRadioMemoryButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button owner || FlyoutBase.GetAttachedFlyout(owner) is not Flyout flyout) return;
        bool toggle = ReferenceEquals(_openRadioMemoryOwner, owner);
        CloseRadioMemory();
        if (toggle) return;

        // Only the two sibling actions receive pointer input while this popup is open.
        // Clicking anywhere else remains a normal light-dismiss, not a click-through action.
        flyout.OverlayInputPassThroughElement = owner.Parent as Control;
        flyout.ShowAt(owner);
    }
    private void OnRadioMemoryOpened(object? sender, EventArgs e)
    {
        if (sender is not Flyout { Target: Button owner, Content: Control content } flyout) return;
        CloseOpenRadioFlyout();
        CloseQueueFilter();
        if (_currentVm?.CreateRadioMemoryMenu() is not { } menu)
        {
            flyout.Hide();
            return;
        }
        _openRadioMemoryOwner?.Classes.Remove("active");
        _openRadioMemory = flyout;
        _openRadioMemoryOwner = owner;
        _openRadioMemoryMenu = menu;
        content.DataContext = menu;
        owner.Classes.Add("active");
    }

    private void OnRadioMemoryClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(_openRadioMemory, sender)) return;
        ReleaseRadioMemory();
    }

    private void ReleaseRadioMemory()
    {
        var flyout = _openRadioMemory;
        _openRadioMemory = null;
        _openRadioMemoryMenu = null;
        _radioMemoryFocusToken = null;
        _radioMemoryFocusIndex = -1;
        _openRadioMemoryOwner?.Classes.Remove("active");
        _openRadioMemoryOwner = null;
        if (flyout?.Content is Control content) content.DataContext = null;
    }

    private void CloseRadioMemory()
    {
        var flyout = _openRadioMemory;
        ReleaseRadioMemory();
        if (flyout?.IsOpen == true) flyout.Hide();
    }

    private void OnRadioExcludedItemClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RadioExcludedDisplay row } ||
            _currentVm is not { } vm || _openRadioMemoryMenu is not { } menu || row.UndoTicket is not { } ticket ||
            !menu.ExcludedTracks.Any(candidate => ReferenceEquals(candidate, row)) ||
            !vm.CanUndoRadioNegative(row) || !vm.UndoRadioNegativeCommand.CanExecute(ticket)) return;
        _ = vm.UndoRadioNegativeCommand.ExecuteAsync(ticket);
    }

    private static Button[] MemoryActions(Control content) => content.GetVisualDescendants()
        .OfType<Button>().Where(button => button.Name == "ExcludedEntryButton" &&
            button.IsEffectivelyVisible && button.IsEffectivelyEnabled && button.DataContext is RadioExcludedDisplay { CanUndo: true }).ToArray();

    private static object? MemoryToken(Button button) => (button.DataContext as RadioExcludedDisplay)?.Token;
    private void RefreshOpenRadioMemory(Flyout flyout, Control content, RadioMemoryMenu next)
    {
        var scroller = content as ScrollViewer;
        var offset = scroller?.Offset ?? default;
        var before = MemoryActions(content);
        int focusedIndex = Array.FindIndex(before, button => button.IsFocused);
        var focusedToken = focusedIndex >= 0 ? MemoryToken(before[focusedIndex]) : null;

        // A disabled restore row must not eject keyboard focus from an open popup.
        bool parked = content.IsFocused && _radioMemoryFocusIndex >= 0;
        if (parked)
        {
            focusedIndex = _radioMemoryFocusIndex;
            focusedToken = _radioMemoryFocusToken;
        }
        else
        {
            _radioMemoryFocusIndex = -1;
            _radioMemoryFocusToken = null;
        }
        bool focusedUnavailable = next.ExcludedTracks.Any(row => ReferenceEquals(row.Token, focusedToken) && !row.CanUndo);
        if (!parked && focusedIndex >= 0 && focusedUnavailable)
        {
            parked = content.Focus();
            if (parked)
            {
                _radioMemoryFocusIndex = focusedIndex;
                _radioMemoryFocusToken = focusedToken;
            }
        }

        _openRadioMemoryMenu = next;
        content.DataContext = next;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(flyout, _openRadioMemory) || !ReferenceEquals(next, _openRadioMemoryMenu)) return;
            scroller?.Offset = new Vector(offset.X, Math.Min(offset.Y, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height)));

            if (focusedIndex < 0 || (parked && !content.IsFocused)) return;
            var after = MemoryActions(content);
            if (after.Length == 0) return;
            _radioMemoryFocusIndex = -1;
            _radioMemoryFocusToken = null;
            var focused = Array.Find(after, button => ReferenceEquals(MemoryToken(button), focusedToken));
            (focused ?? after[Math.Min(focusedIndex, after.Length - 1)]).Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnQueueViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueueViewModel.RadioStatusHint) && _shownRadioFailureVersion != null &&
            _currentVm?.RadioError != true)
        {
            _shownRadioFailureVersion = null;
            CopyHintService.Instance.Dismiss(CopyHintKind.RadioStatus);
        }
        if (e.PropertyName == nameof(QueueViewModel.RadioStatusHint) && IsHitTestVisible && IsEffectivelyVisible &&
            _currentVm is { RadioError: true } vm && _shownRadioFailureVersion != vm.RadioStatusVersion)
        {
            _shownRadioFailureVersion = vm.RadioStatusVersion;
            CopyHintService.Instance.Show(vm.RadioStatusHint, CopyHintKind.RadioStatus);
        }
        if (e.PropertyName == nameof(QueueViewModel.StyleRows) && _currentVm is { HasSelectedStyles: false, StyleRows.Count: 0 } &&
            _stylePanel != null && _stylePanel == Resources["SelectedStylesFlyout"])
            _stylePanel.Hide();
        if (e.PropertyName == nameof(QueueViewModel.CanChooseRadioStyle) && _currentVm?.CanChooseRadioStyle == false)
            _stylePanel?.Hide();
        if (e.PropertyName == nameof(QueueViewModel.StyleAnchor))
            _stylePanel?.Hide();
        if (e.PropertyName == nameof(QueueViewModel.RadioIdentity))
        {
            if (this.FindControl<ScrollViewer>("ChipStrip") is { } strip) strip.Offset = default;
            CloseOpenRadioFlyout();
            CloseRadioMemory();
            CloseQueueFilter();
        }
        if (e.PropertyName == nameof(QueueViewModel.HasStation) && _currentVm?.HasStation != true)
        {
            CloseOpenRadioFlyout();
            CloseRadioMemory();
        }
        bool retryUnavailableUndo = e.PropertyName == nameof(QueueViewModel.RadioStatus) &&
            _openRadioMemoryMenu?.ExcludedTracks.Any(row => !row.CanUndo) == true;
        if ((retryUnavailableUndo || e.PropertyName == nameof(QueueViewModel.RadioExclusions)) &&
            _openRadioMemory is { } flyout &&
            _openRadioMemoryMenu is { } previous && flyout.Content is Control content)
        {
            // The snapshot is already published by the VM. Never reopen or retarget an old popup.
            var next = _currentVm?.CreateRadioMemoryMenu(refresh: false);
            if (!ReferenceEquals(flyout, _openRadioMemory) || !ReferenceEquals(previous, _openRadioMemoryMenu)) return;
            if (next == null || next.StationId != previous.StationId || next.Owner != previous.Owner)
                CloseRadioMemory();
            else
            {
                RefreshOpenRadioMemory(flyout, content, next);
            }
        }
        if (e.PropertyName == nameof(QueueViewModel.IsEmpty) && _currentVm?.IsEmpty == true)
            CloseQueueFilter();
        if (e.PropertyName == nameof(QueueViewModel.FilterQuery) &&
            !string.IsNullOrWhiteSpace(_currentVm?.FilterQuery))
            RecordManualIntent();
        if (_pendingFollow != null && e.PropertyName is (nameof(QueueViewModel.ShowQueueTracks) or
            nameof(QueueViewModel.RadioIdentity) or nameof(QueueViewModel.RadioFeedbackRevision) or
            nameof(QueueViewModel.CurrentTrackIndex) or nameof(QueueViewModel.TotalCount)))
            ScheduleFollow();
    }

    private void OnBackdropTopGlowFactorChanged(double factor)
    {
        _currentVm?.TopGlowAttenuation = factor;
    }

    private void OnDetachedFromVisualTreeHandler(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ViewModelBase.SuspendLevelChanged -= OnScrollSuspendLevelChanged;
        CancelFollow();
        if (_scrollViewer is { } scroll)
        {
            scroll.RemoveHandler(PointerWheelChangedEvent, OnManualQueueScroll);
            scroll.RemoveHandler(PointerPressedEvent, OnManualQueueScroll);
            scroll.RemoveHandler(KeyDownEvent, OnQueueScrollKey);
            scroll.PropertyChanged -= OnScrollReadinessChanged;
        }
        if (_ambientBackdrop != null)
        {
            _ambientBackdrop.TopGlowFactorChanged -= OnBackdropTopGlowFactorChanged;
            _ambientBackdrop.DetachScrollViewer();
        }
        CloseOpenRadioFlyout();
        CloseQueueFilter();
        CloseRadioMemory();
        _scrollViewer = null;
        _ambientBackdrop = null;
        AttachViewModel(null);
        _trackList = null;
    }

    private void AttachViewModel(QueueViewModel? vm)
    {
        if (ReferenceEquals(_currentVm, vm))
            return;
        CancelFollow();
        Interlocked.Increment(ref _scrollIntentRevision);
        _lastStationFollowedTrackId = null;

        if (_currentVm != null)
        {
            _currentVm.QueueFollowRequested -= OnQueueFollowRequested;
            _currentVm.CaptureScrollIntentRevision = null;
            _currentVm.PropertyChanged -= OnQueueViewModelPropertyChanged;
        }

        _currentVm = vm;
        _shownRadioFailureVersion = null;

        if (_currentVm != null)
        {
            _currentVm.QueueFollowRequested += OnQueueFollowRequested;
            _currentVm.CaptureScrollIntentRevision = CaptureManualScrollInput;
            _currentVm.PropertyChanged += OnQueueViewModelPropertyChanged;
        }
    }

    private void OnScrollSuspendLevelChanged(SuspendLevel _)
    {
        long revision = Interlocked.Increment(ref _scrollIntentRevision);
        if (Dispatcher.UIThread.CheckAccess()) CancelFollow();
        else Dispatcher.UIThread.Post(() =>
        {
            if (revision == Volatile.Read(ref _scrollIntentRevision)) CancelFollow();
        });
    }

    private bool CanScrollQueue() => IsHitTestVisible && PersistentPageHost.CanAnimateVisual(this);

    private QueueViewModel.QueueScrollInput CaptureManualScrollInput() =>
        new(Volatile.Read(ref _scrollIntentRevision), Volatile.Read(ref _trackList)?.ManualScrollIntentRevision ?? 0);

    private void OnManualQueueScroll(object? sender, RoutedEventArgs e) => RecordManualIntent();

    private void OnQueueScrollKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            RecordManualIntent();
    }

    private void RecordManualIntent()
    {
        Interlocked.Increment(ref _scrollIntentRevision);
        CancelFollow();
    }

    // Explicit navigation to Queue keeps the historical "show current track" UX. Window
    // show/restoration neither hits this activation route nor renews an old pending intent.
    private void ScheduleOpenQueueFollow()
    {
        if (_scrollViewer == null) return;
        _openQueueInput = CaptureManualScrollInput();
        if (_openQueueScheduled) return;
        _openQueueScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _openQueueScheduled = false;
            if (_openQueueInput != CaptureManualScrollInput() || !CanScrollQueue() ||
                _pendingFollow != null || _currentVm?.CaptureOpenQueueRequest() is not { } request)
                return;
            OnQueueFollowRequested(request);
        }, DispatcherPriority.Loaded);
    }

    private void OnQueueFollowRequested(QueueViewModel.QueueScrollRequest request)
    {
        if (_currentVm is not { } vm || !CanScrollQueue() || !vm.IsScrollRequestCurrent(request)) return;
        if (request.Kind == QueueViewModel.QueueScrollKind.CurrentChanged)
        {
            if (_pendingFollow is { Kind: QueueViewModel.QueueScrollKind.NewStation } station &&
                vm.IsScrollRequestCurrent(station)) return;
            bool duplicateStationFollow = _lastStationFollowedLifecycle == request.Lifecycle &&
                _lastStationFollowedInput == request.Input && _lastStationFollowedTrackId == request.TrackId;
            _lastStationFollowedTrackId = null;
            if (duplicateStationFollow) return;
        }

        if (_pendingFollow == null) LayoutUpdated += OnFollowLayoutUpdated;
        _pendingFollow = request;
        ScheduleFollow();
    }

    private void OnScrollReadinessChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_pendingFollow != null &&
            (e.Property == IsVisibleProperty || e.Property == IsHitTestVisibleProperty ||
             e.Property == OpacityProperty || e.Property == ScrollViewer.ExtentProperty ||
             e.Property == ScrollViewer.ViewportProperty))
            ScheduleFollow();
    }

    private void OnFollowLayoutUpdated(object? sender, EventArgs e) => ScheduleFollow();

    private void ScheduleFollow()
    {
        if (_followScheduled) return;
        _followScheduled = true;
        Dispatcher.UIThread.Post(_dispatchFollow, DispatcherPriority.Loaded);
    }

    private void DispatchFollow()
    {
        _followScheduled = false;
        TryFollow();
    }

    private void CancelFollow()
    {
        if (_pendingFollow == null) return;
        _pendingFollow = null;
        LayoutUpdated -= OnFollowLayoutUpdated;
    }

    private void TryFollow()
    {
        if (_pendingFollow is not { } request) return;
        if (_currentVm is not { } vm || !CanScrollQueue() || !vm.IsScrollRequestCurrent(request))
        {
            CancelFollow();
            return;
        }
        if (request.Kind == QueueViewModel.QueueScrollKind.Shuffle && vm.IsEmpty)
        {
            CancelFollow();
            return;
        }
        if (!vm.IsFollowQueuePublished(request) || !vm.ShowQueueTracks || _trackList is not { } list ||
            _scrollViewer is not { IsEffectivelyVisible: true, IsHitTestVisible: true, Opacity: > 0.01 } scroll ||
            scroll.Viewport.Height <= 0) return;

        int index = vm.GetFollowVisualIndex(request);
        if (index < 0)
        {
            if (request.Kind == QueueViewModel.QueueScrollKind.Shuffle)
            {
                CancelFollow();
                list.ScrollToTop(smooth: true);
            }
            return;
        }
        if (!list.IsScrollTargetReady(index)) return;

        CancelFollow();
        if (request.Kind is QueueViewModel.QueueScrollKind.Explicit or QueueViewModel.QueueScrollKind.Shuffle or QueueViewModel.QueueScrollKind.OpenQueue)
            list.ScrollToTrackIndex(index, smooth: true);
        else
            list.EnsureTrackVisible(index, preferContextFraming: true, smooth: true);

        if (request.Kind == QueueViewModel.QueueScrollKind.NewStation)
        {
            _lastStationFollowedTrackId = vm.QueueItems.GetMasterTrackAt(index)?.Id;
            _lastStationFollowedLifecycle = request.Lifecycle;
            _lastStationFollowedInput = request.Input;
        }
        else
            _lastStationFollowedTrackId = null;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}