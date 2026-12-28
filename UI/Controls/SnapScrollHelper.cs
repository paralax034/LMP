using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LMP.UI.Controls;

/// <summary>
/// Frame-rate independent, slot-aligned vertical wheel interpolation for fixed-height rows.
/// Track lists can also smooth native keyboard/scrollbar changes, while library cards
/// leave non-wheel destinations immediate. Manual scrollbar dragging stays native.
/// </summary>
internal sealed class SnapScrollHelper : IDisposable
{
    #region Constants

    private const double Smoothness = 16.0;
    private const double Epsilon = 0.5;

    #endregion

    #region Fields

    private readonly ScrollViewer _sv;
    private readonly PageAnimationFrames _frames;
    private readonly double _rowHeight;
    private readonly int _rowsPerNotch;
    private readonly bool _smoothExternalScroll;
    private readonly Action _finishNativeWheel;
    private bool _nativeWheelPending;
    private ScrollBar? _verticalScrollBar;
    private long _intentRevision;
    private bool _programmaticAnimation;
    internal long IntentRevision => _intentRevision;

    private double _targetY;
    private double _currentY;
    private bool _isAnimating;
    private bool _isUpdatingOffset;
    private bool _isDraggingScrollbar;
    private bool _disposed;
    private long _lastTickTimestamp;
#if DEBUG
    private long _lastJumpToZeroLogTick;
#endif

    #endregion

    /// <summary>
    /// Initializes a new instance of the smooth scroll helper.
    /// </summary>
    /// <param name="sv">Target ScrollViewer.</param>
    /// <param name="rowHeight">Actual fixed row stride including spacing.</param>
    /// <param name="rowsPerNotch">Rows advanced by one physical notch.</param>
    /// <param name="smoothExternalScroll">Preserve track-list catch-up for native destination changes.</param>
    public SnapScrollHelper(ScrollViewer sv, double rowHeight, int rowsPerNotch, bool smoothExternalScroll)
    {
        if (!double.IsFinite(rowHeight) || rowHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(rowHeight));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rowsPerNotch);

        _sv = sv;
        _rowHeight = rowHeight;
        _rowsPerNotch = rowsPerNotch;
        _smoothExternalScroll = smoothExternalScroll;
        _finishNativeWheel = () => _nativeWheelPending = false;
        _frames = new PageAnimationFrames(sv, OnAvailabilityChanged, OnAnimationFrame);
        _currentY = sv.Offset.Y;
        _targetY = _currentY;
        _frames.Attach();

        sv.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnWheel,
            RoutingStrategies.Tunnel,
            handledEventsToo: false);

        sv.ScrollChanged += OnScrollChanged;

        Dispatcher.UIThread.Post(InitializeScrollBar, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Starts smooth animation to the specified Y coordinate.
    /// </summary>
    public void AnimateTo(double targetY)
    {
        double maxScroll = GetMaxScrollY();
        double clamped = Math.Clamp(targetY, 0, maxScroll);

        _intentRevision++;
        _nativeWheelPending = false;
        if (!CanAnimate())
        {
            CancelAnimation();
            return;
        }

        if (!_isAnimating)
            _currentY = _sv.Offset.Y;

        _programmaticAnimation = true;
        _targetY = clamped;
        StartAnimation();
    }

    /// <summary>
    /// Instantly stops scroll interpolation.
    /// </summary>
    public void CancelAnimation()
    {
        StopAnimation();
        double y = _sv.Offset.Y;
        _targetY = y;
        _currentY = y;
    }

    /// <summary>
    /// Performs an instant jump to the specified coordinate without triggering smoothing or position rollback.
    /// </summary>
    /// <param name="targetY">Target scroll Y coordinate.</param>
    public void JumpTo(double targetY)
    {
        _intentRevision++;
        _nativeWheelPending = false;
        StopAnimation();
        double maxScroll = GetMaxScrollY();
        double clamped = Math.Clamp(targetY, 0, maxScroll);

        _currentY = clamped;
        _targetY = clamped;

        ApplyOffset(clamped);
    }

    private void InitializeScrollBar()
    {
        if (_disposed) return;
        _frames.Attach();

        _verticalScrollBar = _sv.GetTemplateDescendants().OfType<ScrollBar>()
            .FirstOrDefault(x => x.Name == "PART_VerticalScrollBar");
        _verticalScrollBar ??= _sv.FindDescendantOfType<ScrollBar>();

        if (_verticalScrollBar != null)
        {
            _verticalScrollBar.Scroll += OnScrollBarScroll;

            _verticalScrollBar.AddHandler(
                InputElement.PointerPressedEvent,
                OnScrollBarPointerPressed,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);

            _verticalScrollBar.AddHandler(
                InputElement.PointerReleasedEvent,
                OnScrollBarPointerReleased,
                RoutingStrategies.Bubble,
                handledEventsToo: true);

            _verticalScrollBar.AddHandler(
                InputElement.PointerCaptureLostEvent,
                OnScrollBarPointerCaptureLost,
                RoutingStrategies.Bubble,
                handledEventsToo: true);
        }
    }

    private void OnScrollBarScroll(object? sender, ScrollEventArgs e)
    {
        _intentRevision++;
        _nativeWheelPending = false;
        if (e.ScrollEventType == ScrollEventType.ThumbTrack)
        {
            StopAnimation();
            _isDraggingScrollbar = true;
            _currentY = e.NewValue;
            _targetY = e.NewValue;
        }
        else
        {
            _isDraggingScrollbar = false;
            if (!_smoothExternalScroll)
                CancelAnimation();
        }
    }

    private void OnScrollBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_verticalScrollBar).Properties.IsLeftButtonPressed) return;
        _intentRevision++;
        _nativeWheelPending = false;
        CancelAnimation();
    }

    private void OnScrollBarPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _isDraggingScrollbar = false;
    }

    private void OnScrollBarPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isDraggingScrollbar = false;
    }

    internal static bool IsDiscreteVerticalWheel(Vector delta, KeyModifiers modifiers, PointerType pointerType) =>
        pointerType == PointerType.Mouse && modifiers == KeyModifiers.None &&
        delta.X == 0 && double.IsFinite(delta.Y) && delta.Y != 0 &&
        delta.Y == Math.Truncate(delta.Y);

    internal static double GetWheelTarget(double current, double target, double max, double delta,
        double rowHeight, int rowsPerNotch, bool animating)
    {
        // Accumulate repeated notches in the same direction. On reversal stop chasing the
        // old backlog and start from the actual visible offset immediately.
        double origin = animating && Math.Sign(target - current) == -Math.Sign(delta)
            ? target : current;
        // The same directional slot rounding already used by the horizontal ribbons.
        return RibbonWheel.Target(origin, max, delta * rowsPerNotch, rowHeight);
    }

    private bool OwnsWheelSource(object? source)
    {
        // A tunnel handler must not intercept a nested scroll viewer before it handles its own input.
        for (Visual? visual = source as Visual; visual != null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, _sv)) return true;
            if (visual is ScrollViewer) return false;
        }
        return false;
    }

    private void YieldToNativeWheel()
    {
        _intentRevision++;
        CancelAnimation();
        if (!_smoothExternalScroll || _nativeWheelPending) return;

        // ScrollChanged can arrive during the following layout pass. Keep the native
        // precision gesture authoritative through that pass without scheduling animation frames.
        _nativeWheelPending = true;
        Dispatcher.UIThread.Post(_finishNativeWheel, DispatcherPriority.Background);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_isDraggingScrollbar || !CanAnimate()) return;

        if (!OwnsWheelSource(e.Source) || !IsDiscreteVerticalWheel(e.Delta, e.KeyModifiers, e.Pointer.Type))
        {
            YieldToNativeWheel();
            return;
        }

        _intentRevision++;
        _nativeWheelPending = false;
        if (_programmaticAnimation)
            CancelAnimation();

        double maxScroll = GetMaxScrollY();
        if (maxScroll <= 0)
        {
            CancelAnimation();
            return;
        }

        double current = _sv.Offset.Y;
        if (!_isAnimating)
        {
            _currentY = current;
            _targetY = current;
        }

        double next = GetWheelTarget(current, _targetY, maxScroll, e.Delta.Y,
            _rowHeight, _rowsPerNotch, _isAnimating);

        // At an already reached boundary let the native route chain to an ancestor.
        if (!_isAnimating && Math.Abs(next - current) < Epsilon) return;

        e.Handled = true;
        _targetY = next;
        StartAnimation();
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isUpdatingOffset || _disposed || !ReferenceEquals(e.Source, _sv)) return;

        double nativeY = _sv.Offset.Y;

#if DEBUG
        if (nativeY == 0 && _currentY > 200)
        {
            long nowTick = Environment.TickCount64;
            if (nowTick - _lastJumpToZeroLogTick >= 500)
            {
                _lastJumpToZeroLogTick = nowTick;
                var tl = TopLevel.GetTopLevel(_sv);
                var win = tl as Window;
                string parentPage = _sv.FindAncestorOfType<UserControl>()?.GetType().Name ?? "?";
                Log.Debug($"[SnapScroll] Jump to 0 detected: page={parentPage}, prevY={_currentY:F1}, extentDelta={e.ExtentDelta.Y:F1}, viewportDelta={e.ViewportDelta.Y:F1}, extent={_sv.Extent.Height:F1}, viewport={_sv.Viewport.Height:F1}, animating={_isAnimating}, svVisible={_sv.IsVisible}, svEffVisible={_sv.IsEffectivelyVisible}, winState={win?.WindowState.ToString() ?? "?"}, winVisible={win?.IsVisible.ToString() ?? "?"}");
            }
        }
#endif

        if (_isDraggingScrollbar)
        {
            _currentY = nativeY;
            _targetY = nativeY;
            return;
        }

        // Library restore, keyboard BringIntoView, and native precision wheel offsets
        // must never roll back to the interpolation's stale target.
        if (!_smoothExternalScroll || _nativeWheelPending)
        {
            if (Math.Abs(nativeY - _currentY) > Epsilon ||
                Math.Abs(e.ViewportDelta.Y) > 0.01 || Math.Abs(e.ExtentDelta.Y) > 0.01)
            {
                _intentRevision++;
                CancelAnimation();
            }
            return;
        }

        // Layout geometry change (window maximize/restore/minimize/resize):
        // sync directly with Avalonia's offset instead of rolling back and launching a stale animation.
        if (Math.Abs(e.ViewportDelta.Y) > 0.01)
        {
            StopAnimation();
            _currentY = nativeY;
            _targetY = nativeY;
            return;
        }

        // Content extent change (collection update, filter, or ItemsRepeater realization):
        // keep clamped target while actively animating, otherwise sync without fighting layout.
        if (Math.Abs(e.ExtentDelta.Y) > 0.01)
        {
            if (_isAnimating)
            {
                double maxScroll = GetMaxScrollY();
                _currentY = Math.Clamp(nativeY, 0, maxScroll);
                _targetY = Math.Clamp(_targetY, 0, maxScroll);
            }
            else
            {
                _currentY = nativeY;
                _targetY = nativeY;
            }
            return;
        }

        if (Math.Abs(nativeY - _currentY) > Epsilon)
        {
            _intentRevision++;
            _programmaticAnimation = false;
            double maxScroll = GetMaxScrollY();
            double clampedTarget = Math.Clamp(nativeY, 0, maxScroll);

            if (!CanAnimate())
            {
                StopAnimation();
                _currentY = clampedTarget;
                _targetY = clampedTarget;
                return;
            }

            _currentY = Math.Min(_currentY, maxScroll);
            _targetY = clampedTarget;

            ApplyOffset(_currentY);
            StartAnimation();
        }
    }

    private void OnAnimationFrame(TimeSpan elapsed)
    {
        if (!_isAnimating || _disposed || _isDraggingScrollbar) return;

        if (!CanAnimate())
        {
            StopAnimation();
            double y = _sv.Offset.Y;
            _currentY = y;
            _targetY = y;
            return;
        }

        long currentTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        double dt = (double)(currentTimestamp - _lastTickTimestamp) / System.Diagnostics.Stopwatch.Frequency;
        _lastTickTimestamp = currentTimestamp;

        if (dt > 0.05) dt = 0.05;
        if (dt <= 0.0)
        {
            _frames.RequestFrame();
            return;
        }

        double maxScroll = GetMaxScrollY();
        _targetY = Math.Clamp(_targetY, 0, maxScroll);

        if (Math.Abs(_targetY - _currentY) < Epsilon)
        {
            _currentY = _targetY;
            ApplyOffset(_currentY);
            StopAnimation();
            return;
        }

        double factor = 1.0 - Math.Exp(-Smoothness * dt);
        _currentY += (_targetY - _currentY) * factor;

        ApplyOffset(_currentY);

        _frames.RequestFrame();
    }

    private bool CanAnimate() => !_disposed && _frames.CanAnimateNow;

    private void OnAvailabilityChanged(bool available)
    {
        if (available || _disposed) return;
        // Do not let a queued frame resume an obsolete target when the window returns.
        _intentRevision++;
        CancelAnimation();
    }

    private void StartAnimation()
    {
        if (_isAnimating || _isDraggingScrollbar) return;

        if (!CanAnimate())
        {
            CancelAnimation();
            return;
        }

        _isAnimating = true;
        _lastTickTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

        _frames.RequestFrame();
    }

    private void StopAnimation()
    {
        _isAnimating = false;
        _programmaticAnimation = false;
    }

    private double GetMaxScrollY()
    {
        return Math.Max(0, _sv.Extent.Height - _sv.Viewport.Height);
    }

    private void ApplyOffset(double y)
    {
        _isUpdatingOffset = true;
        _sv.Offset = new Vector(_sv.Offset.X, y);
        _isUpdatingOffset = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _isAnimating = false;
        _isDraggingScrollbar = false;
        _frames.Detach();

        _sv.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheel);
        _sv.ScrollChanged -= OnScrollChanged;

        if (_verticalScrollBar != null)
        {
            _verticalScrollBar.Scroll -= OnScrollBarScroll;
            _verticalScrollBar.RemoveHandler(InputElement.PointerPressedEvent, OnScrollBarPointerPressed);
            _verticalScrollBar.RemoveHandler(InputElement.PointerReleasedEvent, OnScrollBarPointerReleased);
            _verticalScrollBar.RemoveHandler(InputElement.PointerCaptureLostEvent, OnScrollBarPointerCaptureLost);
            _verticalScrollBar = null;
        }
    }
}
