using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LMP.UI.Controls;

internal static class RibbonWheel
{
    internal static double AccumulatedTarget(double current, double target, double max, double delta, double slot, bool animating)
    {
        if (!double.IsFinite(delta) || delta == 0) return Target(current, max, delta, slot);
        double origin = animating && Math.Sign(target - current) == -Math.Sign(delta) ? target : current;
        return Target(origin, max, delta, slot);
    }

    internal static bool OwnsWheelSource(ScrollViewer owner, object? source)
    {
        for (Visual? visual = source as Visual; visual != null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, owner)) return true;
            if (visual is ScrollViewer) return false;
        }
        return false;
    }

    internal static double Target(double offset, double max, double delta, double slot = 0)
    {
        max = Math.Max(0, max);
        if (!double.IsFinite(delta) || delta == 0) return Math.Clamp(offset, 0, max);
        if (!(slot > 0)) return Math.Clamp(offset - delta * 96, 0, max);

        // Physical notches land on card boundaries, including when leaving a clipped last page.
        // Fine-grained devices retain fractional movement instead of leaping a whole item.
        double index = offset / slot;
        if (delta == Math.Truncate(delta))
            index = delta < 0 ? Math.Floor(index + 0.00001) : Math.Ceiling(index - 0.00001);
        return Math.Clamp((index - delta) * slot, 0, max);
    }
}

/// <summary>Horizontal wheel motion with the same frame-rate independent easing as the track list.</summary>
public sealed class RibbonScrollViewer : ScrollViewer
{
    public static readonly StyledProperty<int> VisibleSlotsProperty =
        AvaloniaProperty.Register<RibbonScrollViewer, int>(nameof(VisibleSlots));

    public static readonly StyledProperty<double> CardStrideProperty =
        AvaloniaProperty.Register<RibbonScrollViewer, double>(nameof(CardStride));

    public static readonly DirectProperty<RibbonScrollViewer, double> SlotWidthProperty =
        AvaloniaProperty.RegisterDirect<RibbonScrollViewer, double>(nameof(SlotWidth), o => o.SlotWidth);

    public static readonly DirectProperty<RibbonScrollViewer, bool> CanStepLeftProperty =
        AvaloniaProperty.RegisterDirect<RibbonScrollViewer, bool>(nameof(CanStepLeft), o => o.CanStepLeft);

    public static readonly DirectProperty<RibbonScrollViewer, bool> CanStepRightProperty =
        AvaloniaProperty.RegisterDirect<RibbonScrollViewer, bool>(nameof(CanStepRight), o => o.CanStepRight);

    public static readonly DirectProperty<RibbonScrollViewer, bool> HasOverflowProperty =
        AvaloniaProperty.RegisterDirect<RibbonScrollViewer, bool>(nameof(HasOverflow), o => o.HasOverflow);

    private readonly PageAnimationFrames _frames;
    private long _intentRevision;
    private double _slotWidth = 128, _target, _elapsed;
    private long _lastTimestamp;
    private bool _canStepLeft, _canStepRight, _hasOverflow, _writing, _active;
    protected override Type StyleKeyOverride => typeof(ScrollViewer);
    public int VisibleSlots { get => GetValue(VisibleSlotsProperty); set => SetValue(VisibleSlotsProperty, value); }
    public double CardStride { get => GetValue(CardStrideProperty); set => SetValue(CardStrideProperty, value); }
    public double SlotWidth => _slotWidth;
    public bool HasOverflow => _hasOverflow;
    public bool CanStepLeft => _canStepLeft;
    public bool CanStepRight => _canStepRight;

    public RibbonScrollViewer()
    {
        _frames = new PageAnimationFrames(this, available => { if (!available) CancelIntent(); }, OnFrame);
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => CancelIntent(), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => CancelIntent(), RoutingStrategies.Tunnel);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewportProperty || change.Property == VisibleSlotsProperty ||
            change.Property == CardStrideProperty)
        {
            _active = false;
            if (change.Property == CardStrideProperty && change.OldValue is double oldStride && oldStride > 0 && Offset.X > 0)
            {
                // ItemsRepeater adjusts its scroll anchor during layout. Restore the first card afterwards.
                double index = Math.Round(Offset.X / oldStride);
                double stride = CardStride;
                long revision = ++_intentRevision;
                Dispatcher.UIThread.Post(() =>
                {
                    if (revision == _intentRevision && !_active && CardStride == stride &&
                        Offset.X > 0 && _frames.CanAnimateNow)
                        Offset = new Vector(index * stride, Offset.Y);
                }, DispatcherPriority.Loaded);
            }
            if (VisibleSlots > 0 && Viewport.Width > 0)
                SetAndRaise(SlotWidthProperty, ref _slotWidth, Viewport.Width / VisibleSlots);
        }
        if (change.Property == OffsetProperty && !_writing) _active = false;
        if (change.Property == IsVisibleProperty || change.Property == IsHitTestVisibleProperty ||
            change.Property == DataContextProperty) CancelIntent();
        if (change.Property == ExtentProperty || change.Property == ViewportProperty || change.Property == OffsetProperty)
        {
            SetAndRaise(HasOverflowProperty, ref _hasOverflow, Extent.Width - Viewport.Width > 0.5);
            SetAndRaise(CanStepLeftProperty, ref _canStepLeft, Offset.X > 0.5);
            SetAndRaise(CanStepRightProperty, ref _canStepRight, Extent.Width - Viewport.Width - Offset.X > 0.5);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _frames.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelIntent();
        _frames.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void CancelIntent()
    {
        _intentRevision++;
        _active = false;
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled) return;
        if (!RibbonWheel.OwnsWheelSource(this, e.Source) || e.Pointer.Type != PointerType.Mouse ||
            e.KeyModifiers != KeyModifiers.None)
        {
            CancelIntent();
            return;
        }

        bool horizontal = Math.Abs(e.Delta.X) >= Math.Abs(e.Delta.Y);
        double delta = horizontal ? e.Delta.X : e.Delta.Y;
        if (horizontal && delta != Math.Truncate(delta))
        {
            // Preserve precision touchpad motion and platform inertia.
            CancelIntent();
            return;
        }

        // Do not let the default presenter jump ahead of a pending end-of-strip animation.
        if (Step(delta) || _active) e.Handled = true;
    }

    internal bool Step(double delta)
    {
        _intentRevision++;
        double current = Offset.X;
        double max = Math.Max(0, Extent.Width - Viewport.Width);
        double next = RibbonWheel.AccumulatedTarget(current, _target, max, delta,
            VisibleSlots > 0 ? SlotWidth : CardStride, _active);
        if (_active && Math.Abs(next - _target) < 0.001) return false;
        if (Math.Abs(next - current) < 0.001)
        {
            bool wasActive = _active;
            _active = false;
            return wasActive;
        }
        _target = next;
        if (TopLevel.GetTopLevel(this) == null)
        {
            Offset = new Vector(next, Offset.Y);
            return true;
        }

        if (!_frames.CanAnimateNow)
        {
            _active = false;
            return false;
        }

        if (!_active)
        {
            _elapsed = 0;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }
        _active = true;
        _frames.RequestFrame();
        return true;
    }

    private void OnFrame(TimeSpan _)
    {
        if (!_active) return;

        var now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((double)(now - _lastTimestamp) / Stopwatch.Frequency, 0, 0.025);
        _lastTimestamp = now;
        _target = Math.Min(_target, Math.Max(0, Extent.Width - Viewport.Width));
        double gap = _target - Offset.X;
        // Ramp up over the first 50 ms, even after an expensive first layout.
        double speed = Math.Min(1, (_elapsed + dt * 0.5) / 0.05);
        _elapsed += dt;
        double next = Math.Abs(gap) <= 0.5 ? _target : Offset.X + gap * (1 - Math.Exp(-18 * speed * dt));
        _writing = true;
        try { Offset = new Vector(next, Offset.Y); }
        finally { _writing = false; }

        if (next == _target) _active = false;
        else _frames.RequestFrame();
    }
}
