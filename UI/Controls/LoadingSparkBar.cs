using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LMP.UI.Controls;

/// <summary>
/// Unified full-width indeterminate loading spark with delayed smooth fade-and-shrink exit.
/// Renders zero frames when idle and preserves its layout slot to prevent jitter.
/// </summary>
public sealed class LoadingSparkBar : Control
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<LoadingSparkBar, bool>(nameof(IsActive));

    public static readonly StyledProperty<double> SparkWidthProperty =
        AvaloniaProperty.Register<LoadingSparkBar, double>(nameof(SparkWidth), 160.0);

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<LoadingSparkBar, double>(nameof(CornerRadius), 0.0);

    public static readonly StyledProperty<double> HoldBeforeFadeMsProperty =
        AvaloniaProperty.Register<LoadingSparkBar, double>(nameof(HoldBeforeFadeMs), 100.0);

    public static readonly StyledProperty<double> FadeOutDurationMsProperty =
        AvaloniaProperty.Register<LoadingSparkBar, double>(nameof(FadeOutDurationMs), 240.0);

    public static readonly StyledProperty<double> SweepDurationMsProperty =
        AvaloniaProperty.Register<LoadingSparkBar, double>(nameof(SweepDurationMs), 900.0);

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<LoadingSparkBar, IBrush?>(nameof(AccentBrush));

    private readonly PageAnimationFrames _animation;
    private long _lastTimestamp;
    private double _sweepPhase;
    private double _holdElapsedMs;
    private double _fadeProgress; // 1 = fully visible, 0 = fully hidden

    private Color _cachedColor;
    private bool _hasCachedColor;
    private SolidColorBrush? _cachedBrush;

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public double SparkWidth
    {
        get => GetValue(SparkWidthProperty);
        set => SetValue(SparkWidthProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double HoldBeforeFadeMs
    {
        get => GetValue(HoldBeforeFadeMsProperty);
        set => SetValue(HoldBeforeFadeMsProperty, value);
    }

    public double FadeOutDurationMs
    {
        get => GetValue(FadeOutDurationMsProperty);
        set => SetValue(FadeOutDurationMsProperty, value);
    }

    public double SweepDurationMs
    {
        get => GetValue(SweepDurationMsProperty);
        set => SetValue(SweepDurationMsProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public LoadingSparkBar()
    {
        _animation = new(this, OnAvailabilityChanged, OnAnimationFrame);
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    static LoadingSparkBar()
    {
        IsActiveProperty.Changed.AddClassHandler<LoadingSparkBar>(static (bar, e) =>
            bar.OnIsActiveChanged(e.NewValue is true));
        AccentBrushProperty.Changed.AddClassHandler<LoadingSparkBar>(static (bar, _) =>
        {
            bar._hasCachedColor = false;
            bar.InvalidateVisual();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _hasCachedColor = false;
        if (IsActive)
        {
            _fadeProgress = 1.0;
            _holdElapsedMs = 0.0;
        }
        _animation.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _animation.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnAvailabilityChanged(bool available)
    {
        _lastTimestamp = available ? Stopwatch.GetTimestamp() : 0;
        if (!available)
        {
            // A completed load on a hidden page must not replay a stale fade on return.
            if (!IsActive) _fadeProgress = 0;
            return;
        }
        if (IsActive || _fadeProgress > 0.002)
        {
            InvalidateVisual();
            _animation.RequestFrame();
        }
    }

    private void OnIsActiveChanged(bool active)
    {
        if (active)
        {
            if (_fadeProgress <= 0.01)
                _sweepPhase = 0.0;

            _holdElapsedMs = 0.0;
            _lastTimestamp = Stopwatch.GetTimestamp();
            _animation.RequestFrame();
        }
        else if (_fadeProgress > 0.0)
        {
            if (!_animation.CanAnimateNow)
            {
                _fadeProgress = 0;
                _holdElapsedMs = 0;
            }
            else
            {
                // Keep sweeping briefly during hold + smooth shrink/fade exit.
                _holdElapsedMs = 0.0;
                _lastTimestamp = Stopwatch.GetTimestamp();
                _animation.RequestFrame();
            }
        }

        InvalidateVisual();
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        long now = Stopwatch.GetTimestamp();
        double dtMs = _lastTimestamp == 0
            ? 16.0
            : Math.Clamp((now - _lastTimestamp) * 1000.0 / Stopwatch.Frequency, 0.0, 50.0);
        _lastTimestamp = now;

        double sweepMs = Math.Max(400.0, SweepDurationMs);
        _sweepPhase += dtMs / sweepMs;
        if (_sweepPhase >= 1.0)
            _sweepPhase -= Math.Floor(_sweepPhase);

        if (IsActive)
        {
            // Fast, smooth fade-in when becoming active.
            _fadeProgress = Math.Min(1.0, _fadeProgress + dtMs / 140.0);
            _holdElapsedMs = 0.0;
        }
        else
        {
            double holdMs = Math.Max(0.0, HoldBeforeFadeMs);
            if (_holdElapsedMs < holdMs)
            {
                _holdElapsedMs += dtMs;
            }
            else
            {
                double fadeMs = Math.Max(60.0, FadeOutDurationMs);
                _fadeProgress = Math.Max(0.0, _fadeProgress - dtMs / fadeMs);
            }
        }

        InvalidateVisual();

        if (IsActive || _fadeProgress > 0.002)
            _animation.RequestFrame();
        else
            _fadeProgress = 0.0;
    }

    public override void Render(DrawingContext context)
    {
        if (_fadeProgress <= 0.002)
            return;

        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 1.0 || height <= 0.2)
            return;

        var brush = ResolveSparkBrush();
        if (brush == null)
            return;

        // Smooth CubicEaseOut envelope for both opacity and vertical shrink on exit.
        double t = _fadeProgress;
        double easedVisibility = 1.0 - Math.Pow(1.0 - t, 3.0);

        double sparkWidth = Math.Min(SparkWidth, Math.Max(48.0, width * 0.36));
        double travel = width + sparkWidth;
        double x = -sparkWidth + EvaluateSweepProgress(_sweepPhase) * travel;

        double drawHeight = Math.Max(0.6, height * easedVisibility);
        double y = (height - drawHeight) * 0.5;
        double radius = Math.Min(CornerRadius, drawHeight * 0.5);

        using (context.PushOpacity(easedVisibility))
        {
            context.DrawRectangle(brush, pen: null, new Rect(x, y, sparkWidth, drawHeight), radius, radius);
        }
    }

    /// <summary>
    /// Brisk, continuous smoothstep sweep across the bar with no mid-flight stall.
    /// </summary>
    private static double EvaluateSweepProgress(double phase)
    {
        double t = Math.Clamp(phase, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private SolidColorBrush? ResolveSparkBrush()
    {
        Color color;
        if (AccentBrush is ISolidColorBrush solid)
        {
            color = solid.Color;
        }
        else if (this.TryFindResource("Accent", ActualThemeVariant, out var res) && res is Color themeColor)
        {
            color = themeColor;
        }
        else
        {
            color = Color.FromRgb(0xFF, 0x40, 0x81);
        }

        if (_hasCachedColor && _cachedBrush != null && _cachedColor == color)
            return _cachedBrush;

        _cachedColor = color;
        _hasCachedColor = true;
        _cachedBrush = new SolidColorBrush(color);
        return _cachedBrush;
    }
}
