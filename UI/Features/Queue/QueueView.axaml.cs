using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LMP.UI.Controls;

namespace LMP.UI.Features.Queue;

public partial class QueueView : UserControl
{
    private TrackListControl? _trackList;
    private ScrollViewer? _scrollViewer;
    private AmbientBackdrop? _ambientBackdrop;
    private QueueViewModel? _currentVm;
    private MenuFlyout? _openRadioFlyout;
    private Button? _openRadioMenuOwner;
    private Flyout? _openQueueFilter;
    private Button? _openQueueFilterOwner;
    private Flyout? _openRadioMemory;
    private Button? _openRadioMemoryOwner;
    private RadioMemoryMenu? _openRadioMemoryMenu;
    private object? _radioMemoryFocusToken;
    private int _radioMemoryFocusIndex = -1;

    private const double SourceAvatarWidth = 32;
    private const double SourceSlotWidth = 38;
    private const double SourceDragThreshold = 6;
    private const double SourceScrollMargin = 50;
    private const double SourceScrollStep = 12;

    private readonly Dictionary<Button, SourcePreview> _sourcePreviews = new();
    private Grid? _sourceReorderHost;
    private ScrollViewer? _sourceStrip;
    private ItemsRepeater? _sourceRepeater;
    private Border? _sourceDropIndicator;
    private Panel? _sourceDragGhost;
    private Image? _sourceDragGhostImage;
    private DispatcherTimer? _sourceScrollTimer;
    private SourceDragState? _sourceDrag;
    private SourceDragState? _sourcePreviewRefreshFor;

    private sealed class SourceDragState(RadioSourceReorderGesture gesture, IPointer pointer, Button origin,
        Point pressPoint, double pressContentX)
    {
        public RadioSourceReorderGesture Gesture { get; } = gesture;
        public IPointer Pointer { get; } = pointer;
        public Button Origin { get; } = origin;
        public Point PressPoint { get; } = pressPoint;
        public double PressContentX { get; } = pressContentX;
        public Point Position { get; set; } = pressPoint;
        public int Destination { get; set; } = gesture.SourceIndex;
        public bool Started { get; set; }
        public bool RestoreFocus { get; set; }
    }

    private sealed class SourcePreview(TranslateTransform transform, int zIndex)
    {
        public TranslateTransform Transform { get; } = transform;
        public int OriginalZIndex { get; } = zIndex;
        public double Target { get; set; }
    }

    public QueueView()
    {
        InitializeComponent();
        InitializeSourceReorder();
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
            if (change.GetNewValue<bool>())
                Dispatcher.UIThread.Post(ScrollToPlayingTrackInstant, DispatcherPriority.Background);
            else
            {
                AbortSourceDrag();
                CloseOpenRadioFlyout();
                CloseQueueFilter();
                CloseRadioMemory();
            }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AbortSourceDrag();
        CloseOpenRadioFlyout();
        CloseQueueFilter();
        CloseRadioMemory();
        AttachViewModel(DataContext as QueueViewModel);
    }

    private void OnAttachedToVisualTreeHandler(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _trackList = this.FindControl<TrackListControl>("QueueTrackList");

        _ambientBackdrop?.TopGlowFactorChanged -= OnBackdropTopGlowFactorChanged;

        _ambientBackdrop = this.FindControl<AmbientBackdrop>("AmbientBackdrop");
        _scrollViewer = this.FindControl<ScrollViewer>("QueueScrollViewer");

        if (_ambientBackdrop != null)
        {
            _ambientBackdrop.TopGlowFactorChanged += OnBackdropTopGlowFactorChanged;
            _ambientBackdrop.AttachScrollViewer(_scrollViewer);
        }

        AttachViewModel(DataContext as QueueViewModel);

        if (_ambientBackdrop != null && _currentVm != null)
            _currentVm.TopGlowAttenuation = _ambientBackdrop.EffectiveTopFactor;

        if (IsHitTestVisible)
        {
            Dispatcher.UIThread.Post(ScrollToPlayingTrackInstant, DispatcherPriority.Background);
        }
    }

    private void OnRadioFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout { Target: Button owner } flyout) return;
        CloseQueueFilter();
        CloseRadioMemory();
        if (!ReferenceEquals(_openRadioFlyout, flyout)) CloseOpenRadioFlyout();
        _openRadioFlyout = flyout;
        _openRadioMenuOwner = owner;
        if (owner.DataContext is RadioSourceDisplay display)
        {
            // Freeze the exact target until the next opening, even if the repeater recycles its owner.
            foreach (var item in flyout.Items)
                if (item is MenuItem { Name: "SourceRemoveMenuItem" } removeItem)
                    removeItem.CommandParameter = display;
        }
        else if (owner.Name == "RadioOptionsButton" && _currentVm is { } vm)
        {
            foreach (var item in flyout.Items)
            {
                if (item is MenuItem { Name: "RadioTuneMenuItem" } tuneItem)
                    tuneItem.CommandParameter = vm.CaptureRadioTuneTarget();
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

    private void CloseOpenRadioFlyout()
    {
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
                if (item is MenuItem { Name: "SourceRemoveMenuItem" or "RadioTuneMenuItem" or "RadioEndMenuItem" } menuItem)
                    menuItem.CommandParameter = null;
        }, DispatcherPriority.Background);
    }

    private void OnRadioSourceElementClearing(object? sender, ItemsRepeaterElementClearingEventArgs e)
    {
        ResetSourcePreview(e.Element);
        CloseRadioSourceFlyout(e.Element);
        ScheduleSourcePreviewRefresh();
    }

    private void OnRadioSourceDataContextChanged(object? sender, EventArgs e)
    {
        ResetSourcePreview(sender);
        CloseRadioSourceFlyout(sender);
    }

    private void CloseRadioSourceFlyout(object? target)
    {
        if (target is not Button button) return;
        if (ReferenceEquals(button, _openRadioMenuOwner))
            CloseOpenRadioFlyout();
        else if (button.Flyout is MenuFlyout { IsOpen: true } flyout)
            flyout.Hide();
        button.Classes.Remove("active");
    }

    private void OnRadioSourcePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Button { DataContext: RadioSourceDisplay display } button ||
            e.GetCurrentPoint(button).Properties.PointerUpdateKind != PointerUpdateKind.RightButtonPressed) return;

        e.Handled = true;
        if (!display.CanRemove || _currentVm is not { CanRemoveSource: true } vm || !vm.RemoveSourceCommand.CanExecute(display)) return;
        // A recycled or superseded avatar must never remove a different source.
        if (!vm.RadioSources.Any(source => ReferenceEquals(source, display.Source))) return;
        CloseRadioSourceFlyout(button);
        _ = vm.RemoveSourceCommand.ExecuteAsync(display);
    }

    #region Source reorder

    private void InitializeSourceReorder()
    {
        _sourceReorderHost = this.FindControl<Grid>("SourceReorderHost");
        _sourceStrip = this.FindControl<ScrollViewer>("SourceStrip");
        _sourceRepeater = this.FindControl<ItemsRepeater>("SourceRepeater");
        _sourceDropIndicator = this.FindControl<Border>("SourceDropIndicator");
        _sourceStrip?.ScrollChanged += OnSourceStripScrollChanged;
        _sourceRepeater?.ElementPrepared += OnRadioSourceElementPrepared;
        _sourceDragGhost = this.FindControl<Panel>("SourceDragGhost");
        _sourceDragGhostImage = this.FindControl<Image>("SourceDragGhostImage");
        if (_sourceReorderHost is not { } host) return;

        // Tunnel before Button handles left press/release; a normal click is never consumed.
        host.AddHandler(PointerPressedEvent, OnSourceDragPressed, RoutingStrategies.Tunnel);
        host.AddHandler(PointerMovedEvent, OnSourceDragMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.AddHandler(PointerReleasedEvent, OnSourceDragReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        host.PointerCaptureLost += OnSourceDragCaptureLost;
        host.AddHandler(KeyDownEvent, OnSourceDragKeyDown, RoutingStrategies.Tunnel);
        _sourceScrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, OnSourceScrollTick);
        _sourceScrollTimer.Stop();
    }

    private Button? FindSourceAvatar(object? source)
    {
        var visual = source as Visual;
        while (visual != null && !ReferenceEquals(visual, _sourceRepeater) && !ReferenceEquals(visual, _sourceReorderHost))
        {
            if (visual is Button { Name: "SourceAvatar", DataContext: RadioSourceDisplay } avatar) return avatar;
            visual = visual.GetVisualParent();
        }
        return null;
    }

    private void OnSourceDragPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_sourceReorderHost is not { } host || _sourceStrip is not { } strip) return;
        var point = e.GetCurrentPoint(host);
        if (point.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            if (_sourceDrag is { Started: true })
            {
                AbortSourceDrag();
                e.Handled = true;
            }
            return;
        }

        // Preserve touch scrolling and right-click remove. A left click below the drag threshold remains a Button click.
        if (e.Pointer.Type == PointerType.Touch) return;
        AbortSourceDrag();
        if (FindSourceAvatar(e.Source) is not { DataContext: RadioSourceDisplay display } avatar ||
            _currentVm?.CaptureSourceReorder(display) is not { } gesture) return;

        _sourceDrag = new(gesture, e.Pointer, avatar, point.Position, point.Position.X + strip.Offset.X);
    }

    private void OnSourceDragMoved(object? sender, PointerEventArgs e)
    {
        if (_sourceDrag is not { } state || !ReferenceEquals(e.Pointer, state.Pointer) || _sourceReorderHost is not { } host) return;
        var point = e.GetCurrentPoint(host);
        if (!point.Properties.IsLeftButtonPressed)
        {
            AbortSourceDrag();
            return;
        }

        state.Position = point.Position;
        if (!state.Started)
        {
            double dx = Math.Abs(point.Position.X - state.PressPoint.X);
            double dy = Math.Abs(point.Position.Y - state.PressPoint.Y);
            if (dx < SourceDragThreshold && dy < SourceDragThreshold) return;
            if (dy > dx || !ReferenceEquals(state.Origin.DataContext, state.Gesture.Displays[state.Gesture.SourceIndex]) ||
                _currentVm?.IsSourceReorderCurrent(state.Gesture) != true)
            {
                AbortSourceDrag();
                return;
            }

            state.Started = true;
            state.RestoreFocus = state.Origin.IsFocused;
            CloseOpenRadioFlyout();
            CloseQueueFilter();
            CloseRadioMemory();
            ToolTip.SetIsOpen(state.Origin, false);
            var display = state.Gesture.Displays[state.Gesture.SourceIndex];
            _sourceDragGhost?.DataContext = display;

            // HTTP SmartImage sources are shared cache references, not control-owned bitmaps.
            // Reuse a loaded cover without starting a second fetch; local/owned images fall back to the glyph.
            if (_sourceDragGhostImage != null &&
                (display.Cover?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true ||
                 display.Cover?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true))
                _sourceDragGhostImage.Source = state.Origin.GetVisualDescendants().OfType<Image>().FirstOrDefault()?.Source;

            // Transferring capture cancels the pressed Button's own click/flyout without disabling it.
            e.Pointer.Capture(host);
            if (!ReferenceEquals(e.Pointer.Captured, host))
            {
                AbortSourceDrag();
                return;
            }
        }

        e.Handled = true;
        UpdateSourceDragPreview(state);
        if (state.Position.Y >= 0 && state.Position.Y <= host.Bounds.Height && SourceAutoScrollDelta(state.Position.X) != 0)
            _sourceScrollTimer?.Start();
        else
            _sourceScrollTimer?.Stop();
    }

    private double SourceAutoScrollDelta(double x)
    {
        if (_sourceStrip is not { } strip) return 0;
        double width = strip.Viewport.Width;
        if (width <= 0 || strip.Extent.Width <= width) return 0;
        double margin = Math.Min(SourceScrollMargin, width / 3);
        if (x < margin && strip.Offset.X > 0) return -SourceScrollStep;
        if (x > width - margin && strip.Offset.X < strip.Extent.Width - width) return SourceScrollStep;
        return 0;
    }

    private void OnSourceScrollTick(object? sender, EventArgs e)
    {
        if (_sourceDrag is not { Started: true } state || _sourceReorderHost is not { } host ||
            _sourceStrip is not { } strip || !ReferenceEquals(state.Pointer.Captured, host))
        {
            AbortSourceDrag();
            return;
        }

        double delta = state.Position.Y >= 0 && state.Position.Y <= host.Bounds.Height ? SourceAutoScrollDelta(state.Position.X) : 0;
        if (delta == 0)
        {
            _sourceScrollTimer?.Stop();
            ScheduleSourcePreviewRefresh();
            return;
        }

        double next = Math.Clamp(strip.Offset.X + delta, 0, Math.Max(0, strip.Extent.Width - strip.Viewport.Width));
        strip.Offset = new Vector(next, strip.Offset.Y);
        ScheduleSourcePreviewRefresh();
    }

    private void OnSourceStripScrollChanged(object? sender, ScrollChangedEventArgs e) => ScheduleSourcePreviewRefresh();

    private void OnRadioSourceElementPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e) =>
        ScheduleSourcePreviewRefresh();

    private void ScheduleSourcePreviewRefresh()
    {
        if (_sourceDrag is not { Started: true } state || ReferenceEquals(state, _sourcePreviewRefreshFor)) return;
        _sourcePreviewRefreshFor = state;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(state, _sourcePreviewRefreshFor)) return;
            _sourcePreviewRefreshFor = null;
            if (ReferenceEquals(state, _sourceDrag)) UpdateSourceDragPreview(state);
        }, DispatcherPriority.Loaded);
    }

    private void UpdateSourceDragPreview(SourceDragState state)
    {
        if (_sourceStrip is not { } strip || _sourceRepeater is not { } repeater || _sourceDropIndicator is not { } indicator ||
            _sourceReorderHost is not { } host) return;

        int count = state.Gesture.Displays.Count;
        int from = state.Gesture.SourceIndex;
        double contentX = Math.Clamp(state.Position.X, 0, strip.Viewport.Width) + strip.Offset.X;
        int slot = Math.Clamp((int)Math.Floor((contentX + SourceSlotWidth - SourceAvatarWidth / 2) / SourceSlotWidth), 0, count);
        int destination = Math.Clamp(slot > from ? slot - 1 : slot, 0, count - 1);
        state.Destination = destination;

        if (indicator.RenderTransform is TranslateTransform marker)
            marker.X = Math.Clamp(slot * SourceSlotWidth - (SourceSlotWidth - SourceAvatarWidth) / 2 - strip.Offset.X,
                0, Math.Max(0, strip.Viewport.Width - indicator.Width));
        indicator.IsVisible = destination != from && state.Position.Y >= 0 && state.Position.Y <= host.Bounds.Height;

        // Items stay in their measured slots until commit. Only the dragged source and affected realized neighbors translate.
        bool draggedVisual = false;
        foreach (var child in repeater.Children)
        {
            if (child is not Button { DataContext: RadioSourceDisplay display, RenderTransform: TranslateTransform transform } button)
                continue;
            if (ItemsRepeater.TryGetVirtualizationInfo(button)?.IsHeldByLayout != true)
            {
                ResetSourcePreview(button);
                continue;
            }

            int index = repeater.GetElementIndex(button);
            if ((uint)index >= (uint)count || !ReferenceEquals(display, state.Gesture.Displays[index])) continue;

            bool dragged = index == from;
            if (dragged)
            {
                if (button.Bounds.Width <= 0 || button.Bounds.Height <= 0) continue;
                draggedVisual = true;
            }
            double offset = dragged ? contentX - state.PressContentX :
                index > from && index <= destination ? -SourceSlotWidth :
                index < from && index >= destination ? SourceSlotWidth : 0;

            if (!_sourcePreviews.TryGetValue(button, out var preview))
            {
                if (!dragged && offset == 0) continue;
                preview = new(transform, button.ZIndex);
                _sourcePreviews.Add(button, preview);
                if (dragged)
                {
                    transform.Transitions = null;
                    button.ZIndex = preview.OriginalZIndex + 1;
                    button.Classes.Add("source-dragging");
                }
                else
                {
                    transform.Transitions =
                    [
                        new DoubleTransition
                        {
                            Property = TranslateTransform.XProperty,
                            Duration = TimeSpan.FromMilliseconds(140),
                            Easing = new CubicEaseOut()
                        }
                    ];
                }
            }

            if (preview.Target != offset)
            {
                preview.Target = offset;
                transform.X = offset;
            }
        }

        if (_sourceDragGhost is { RenderTransform: TranslateTransform ghostTransform } ghost)
        {
            double grip = state.PressContentX - from * SourceSlotWidth;
            ghostTransform.X = Math.Clamp(state.Position.X, 0, strip.Viewport.Width) - grip;
            ghost.IsVisible = !draggedVisual;
        }
    }

    private void OnSourceDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_sourceDrag is not { } state || !ReferenceEquals(e.Pointer, state.Pointer) ||
            e.InitialPressMouseButton != MouseButton.Left) return;
        if (!state.Started)
        {
            bool preserveClick = _currentVm?.IsSourceReorderCurrent(state.Gesture) == true;
            if (!preserveClick) e.Handled = true;
            AbortSourceDrag(preserveClick);
            return;
        }

        e.Handled = true;
        var vm = _currentVm;
        state.Position = e.GetPosition(_sourceReorderHost);
        UpdateSourceDragPreview(state);
        bool inStrip = _sourceReorderHost is { } host && _sourceStrip is { } strip &&
            state.Position.X >= 0 && state.Position.X <= strip.Viewport.Width &&
            state.Position.Y >= 0 && state.Position.Y <= host.Bounds.Height;
        int destination = state.Destination;
        AbortSourceDrag();

        if (inStrip && vm?.TryCommitSourceReorder(state.Gesture, destination) == true && state.RestoreFocus)
            RestoreSourceFocus(vm, state.Gesture, destination);
    }

    private void OnSourceDragCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_sourceDrag is { Started: true } state && ReferenceEquals(e.Pointer, state.Pointer) &&
            ReferenceEquals(e.Source, _sourceReorderHost))
            AbortSourceDrag();
    }

    private void OnSourceDragKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _sourceDrag != null)
        {
            e.Handled = true;
            AbortSourceDrag();
            return;
        }

        if (_sourceDrag is { Started: true } || e.Key is not (Key.Left or Key.Right) || !e.KeyModifiers.HasFlag(KeyModifiers.Alt) ||
            FindSourceAvatar(e.Source) is not { DataContext: RadioSourceDisplay display } ||
            _currentVm is not { } vm || vm.CaptureSourceReorder(display) is not { } gesture) return;
        e.Handled = true;
        int destination = Math.Clamp(gesture.SourceIndex + (e.Key == Key.Left ? -1 : 1), 0, gesture.Displays.Count - 1);
        if (vm.TryCommitSourceReorder(gesture, destination))
            RestoreSourceFocus(vm, gesture, destination);
    }

    private void RestoreSourceFocus(QueueViewModel vm, RadioSourceReorderGesture gesture, int destination)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(vm, _currentVm) || !IsHitTestVisible || (uint)destination >= (uint)vm.RadioSourceDisplays.Count ||
                !ReferenceEquals(vm.RadioSourceDisplays[destination].Source, gesture.Displays[gesture.SourceIndex].Source)) return;
            if (_sourceRepeater?.TryGetElement(destination) is Button { DataContext: RadioSourceDisplay display } avatar &&
                ReferenceEquals(display.Source, gesture.Displays[gesture.SourceIndex].Source)) avatar.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void ResetSourcePreview(object? element)
    {
        if (element is not Button button) return;
        if (_sourceDrag is { Started: false } state && ReferenceEquals(state.Origin, button))
            AbortSourceDrag();
        if (_sourcePreviews.Remove(button, out var preview))
        {
            preview.Transform.Transitions = null;
            preview.Transform.X = 0;
            button.ZIndex = preview.OriginalZIndex;
        }
        button.Classes.Remove("source-dragging");
    }

    private void AbortSourceDrag(bool preserveClick = false)
    {
        var state = _sourceDrag;
        _sourceDrag = null;
        _sourcePreviewRefreshFor = null;
        _sourceScrollTimer?.Stop();
        _sourceDropIndicator?.IsVisible = false;
        if (_sourceDragGhost != null)
        {
            _sourceDragGhost.IsVisible = false;
            _sourceDragGhost.DataContext = null;
        }
        _sourceDragGhostImage?.Source = null;

        foreach (var (button, preview) in _sourcePreviews)
        {
            preview.Transform.Transitions = null;
            preview.Transform.X = 0;
            button.ZIndex = preview.OriginalZIndex;
            button.Classes.Remove("source-dragging");
        }
        _sourcePreviews.Clear();

        if (state != null && !preserveClick &&
            (state.Started ? ReferenceEquals(state.Pointer.Captured, _sourceReorderHost) :
                ReferenceEquals(FindSourceAvatar(state.Pointer.Captured), state.Origin)))
            state.Pointer.Capture(null);
    }

    #endregion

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
        if (_currentVm?.CreateRadioMemoryMenu(owner.Name == "RadioExclusionsButton") is not { } menu)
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

    private void OnRadioMemoryItemClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RadioMemoryDisplay row } ||
            _currentVm is not { } vm || _openRadioMemoryMenu is not { CanRestore: true } menu ||
            menu.StationId != row.Item.StationId ||
            (!menu.RemovedSources.Any(candidate => ReferenceEquals(candidate, row)) &&
             !menu.TrackSuggestions.Any(candidate => ReferenceEquals(candidate, row))) ||
            !vm.CanRestoreRadioMemoryItem(row.Item) ||
            !vm.RestoreRadioMemoryCommand.CanExecute(row.Item)) return;

        // Keep the popup open; controller validation is still bound to the exact immutable token.
        _ = vm.RestoreRadioMemoryCommand.ExecuteAsync(row.Item);
    }

    private void OnRadioExcludedItemClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RadioExcludedDisplay row } ||
            _currentVm is not { } vm || _openRadioMemoryMenu is not { } menu ||
            menu.StationId != row.Item.StationId ||
            !menu.ExcludedTracks.Any(candidate => ReferenceEquals(candidate, row)) ||
            !vm.CanUndoRadioExclusion(row.Item) || !vm.UndoRadioExclusionCommand.CanExecute(row.Item)) return;

        vm.UndoRadioExclusionCommand.Execute(row.Item);
    }

    private static Button[] MemoryActions(Control content) => content.GetVisualDescendants()
        .OfType<Button>().Where(button => button.Name is "MemoryEntryButton" or "ExcludedEntryButton" &&
            button.IsEffectivelyVisible && button.IsEffectivelyEnabled).ToArray();

    private static object? MemoryToken(Button button) => button.DataContext switch
    {
        RadioMemoryDisplay row => row.Item,
        RadioExcludedDisplay row => row.Item,
        _ => null
    };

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
        if (!parked && focusedIndex >= 0 && !next.CanRestore && _openRadioMemoryOwner?.Name == "RadioMemoryButton")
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
        if (_sourceDrag is { } drag &&
            e.PropertyName is nameof(QueueViewModel.RadioSourceDisplays) or nameof(QueueViewModel.CanReorderRadioSources) or nameof(QueueViewModel.RadioIdentity) &&
            _currentVm?.IsSourceReorderCurrent(drag.Gesture) != true)
            AbortSourceDrag();
        if (e.PropertyName == nameof(QueueViewModel.RadioIdentity))
        {
            CloseOpenRadioFlyout();
            CloseRadioMemory();
            CloseQueueFilter();
        }
        if (e.PropertyName == nameof(QueueViewModel.HasStation) && _currentVm?.HasStation != true)
        {
            CloseOpenRadioFlyout();
            CloseRadioMemory();
        }
        bool exclusionsOnly = _openRadioMemoryOwner?.Name == "RadioExclusionsButton";
        if (e.PropertyName == (exclusionsOnly ? nameof(QueueViewModel.RadioExclusions) : nameof(QueueViewModel.RadioMemory)) &&
            _openRadioMemory is { } flyout &&
            _openRadioMemoryMenu is { } previous && flyout.Content is Control content)
        {
            // The snapshot is already published by the VM. Never reopen or retarget an old popup.
            var next = _currentVm?.CreateRadioMemoryMenu(exclusionsOnly, refresh: false);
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
    }

    private void OnBackdropTopGlowFactorChanged(double factor)
    {
        _currentVm?.TopGlowAttenuation = factor;
    }

    private void OnDetachedFromVisualTreeHandler(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_ambientBackdrop != null)
        {
            _ambientBackdrop.TopGlowFactorChanged -= OnBackdropTopGlowFactorChanged;
            _ambientBackdrop.DetachScrollViewer();
        }

        AbortSourceDrag();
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

        if (_currentVm != null)
        {
            _currentVm.ScrollToCurrentRequested -= OnScrollToCurrentRequested;
            _currentVm.ScrollToTopRequested -= OnScrollToTopRequested;
            _currentVm.EnsureCurrentVisibleRequested -= OnEnsureCurrentVisibleRequested;
            _currentVm.PropertyChanged -= OnQueueViewModelPropertyChanged;
        }

        _currentVm = vm;

        if (_currentVm != null)
        {
            _currentVm.ScrollToCurrentRequested += OnScrollToCurrentRequested;
            _currentVm.ScrollToTopRequested += OnScrollToTopRequested;
            _currentVm.EnsureCurrentVisibleRequested += OnEnsureCurrentVisibleRequested;
            _currentVm.PropertyChanged += OnQueueViewModelPropertyChanged;
        }
    }

    private void OnScrollToCurrentRequested() => ScrollToPlayingTrack(smooth: true);

    private void OnEnsureCurrentVisibleRequested()
    {
        if (DataContext is not QueueViewModel vm) return;

        var trackList = _trackList ?? this.FindControl<TrackListControl>("QueueTrackList");
        if (trackList == null) return;

        int visualIndex = vm.GetCurrentTrackVisualIndex();
        if (visualIndex >= 0)
        {
            trackList.EnsureTrackVisible(visualIndex, preferContextFraming: true, smooth: true);
        }
    }

    private void OnScrollToTopRequested()
    {
        var trackList = _trackList ?? this.FindControl<TrackListControl>("QueueTrackList");
        trackList?.ScrollToTop(smooth: true);
    }

    private void ScrollToPlayingTrackInstant() => ScrollToPlayingTrack(smooth: false);

    private void ScrollToPlayingTrack(bool smooth)
    {
        if (DataContext is not QueueViewModel vm) return;

        var trackList = _trackList ?? this.FindControl<TrackListControl>("QueueTrackList");
        if (trackList == null) return;

        int visualIndex = vm.GetCurrentTrackVisualIndex();
        if (visualIndex >= 0)
        {
            trackList.ScrollToTrackIndex(visualIndex, smooth: smooth);
        }
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}