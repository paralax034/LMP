using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LMP.UI.Controls;

/// <summary>
/// A single pending animation callback, suspended whenever its owner is on an inactive
/// persistent page, effectively invisible, minimized or the application is suspended.
/// Availability events wake a paused animation without idle polling.
/// </summary>
internal sealed class PageAnimationFrames(Control owner, Action<bool> availabilityChanged, Action<TimeSpan> tick)
{
    private TopLevel? _root;
    private Action<TimeSpan>? _frameCallback;
    private bool _frameScheduled;
    private bool _wasAvailable;
    private int _attachment;
    private List<Visual>? _visibilityAncestors;
    private bool _reevaluationPosted;

    public bool CanAnimateNow => _root != null && owner.Opacity > 0.01 &&
        PersistentPageHost.CanAnimateVisual(owner, _root);

    public void Attach()
    {
        if (_root != null) return;
        _root = TopLevel.GetTopLevel(owner);
        if (_root == null) return;

        int attachment = ++_attachment;
        _frameCallback = elapsed =>
        {
            // RequestAnimationFrame cannot be withdrawn. A callback pending in an
            // old root must not clear the new attachment's pending-frame flag.
            if (attachment != _attachment) return;
            _frameScheduled = false;
            if (CanAnimateNow)
                tick(elapsed);
            else
                Reevaluate();
        };
        PersistentPageHost.ActivePageChanged += Reevaluate;
        ViewModelBase.SuspendLevelChanged += OnSuspendLevelChanged;
        // Effective visibility change is not a public event in Avalonia 12.
        // Observe actual ancestor IsVisible changes (bounded by the visual depth).
        _visibilityAncestors ??= new List<Visual>(8);
        for (Visual? visual = owner; visual != null && !ReferenceEquals(visual, _root); visual = visual.GetVisualParent())
        {
            _visibilityAncestors.Add(visual);
            visual.PropertyChanged += OnVisibilityPropertyChanged;
        }
        _root.PropertyChanged += OnRootPropertyChanged;
        Reevaluate();
    }

    public void Detach()
    {
        if (_root == null) return;
        PersistentPageHost.ActivePageChanged -= Reevaluate;
        ViewModelBase.SuspendLevelChanged -= OnSuspendLevelChanged;
        if (_visibilityAncestors != null)
        {
            foreach (var visual in _visibilityAncestors)
                visual.PropertyChanged -= OnVisibilityPropertyChanged;
            _visibilityAncestors.Clear();
        }
        _root.PropertyChanged -= OnRootPropertyChanged;
        _root = null;
        _frameCallback = null;
        _frameScheduled = false;
        _attachment++;
        Reevaluate();
    }

    public void RequestFrame()
    {
        if (_frameScheduled || !CanAnimateNow || _frameCallback == null) return;
        _frameScheduled = true;
        _root!.RequestAnimationFrame(_frameCallback);
    }

    private void Reevaluate()
    {
        bool now = CanAnimateNow;
        if (_wasAvailable == now) return;
        _wasAvailable = now;
        availabilityChanged(now);
    }

    private void OnVisibilityPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.OpacityProperty && ReferenceEquals(sender, owner))
            Reevaluate();
        else if (e.Property == Visual.IsVisibleProperty)
            ReevaluateVisibility();
    }

    private void OnRootPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == Visual.IsVisibleProperty)
            ReevaluateVisibility();
    }

    private void ReevaluateVisibility()
    {
        Reevaluate();
        // Ancestor visibility propagation can complete after the property event.
        if (_reevaluationPosted) return;
        _reevaluationPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _reevaluationPosted = false;
            Reevaluate();
        }, DispatcherPriority.Loaded);
    }

    private void OnSuspendLevelChanged(SuspendLevel _)
    {
        if (Dispatcher.UIThread.CheckAccess())
            Reevaluate();
        else
            Dispatcher.UIThread.Post(Reevaluate);
    }
}
