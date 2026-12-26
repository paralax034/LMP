using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LMP.UI.Controls;

/// <summary>
/// Pixel-aligned track placeholder list with a smooth sweeping shimmer wave.
/// Matches <c>TrackListControl</c> row metrics (62px stride, 44x44 cover at x=17, text at x=73, duration right-aligned).
/// Schedules zero animation frames when hidden or detached.
/// </summary>
public sealed class TrackSkeletonList : Control
{
    private const double RowHeight = 62.0;
    private const double CoverSize = 44.0;
    private const double CoverX = 17.0;
    private const double CoverY = 9.0;
    private const double TextX = 73.0;
    private const double TitleY = 15.0;
    private const double TitleHeight = 12.0;
    private const double ArtistY = 36.0;
    private const double ArtistHeight = 9.0;
    private const double DurationWidth = 34.0;
    private const double DurationHeight = 10.0;
    private const double DurationY = 26.0;
    private const double DurationRightMargin = 25.0;
    private const double SweepDurationMs = 1450.0;

    private static readonly (double Title, double Artist)[] RowWidths =
    [
        (190, 112),
        (248, 142),
        (152, 90),
        (216, 126),
        (178, 104),
        (264, 150),
        (164, 96),
        (228, 134),
        (198, 118),
        (144, 84)
    ];

    public static readonly StyledProperty<int> CountProperty =
        AvaloniaProperty.Register<TrackSkeletonList, int>(nameof(Count), 8);

    public static readonly StyledProperty<bool> FillAvailableHeightProperty =
        AvaloniaProperty.Register<TrackSkeletonList, bool>(nameof(FillAvailableHeight));

    public static readonly StyledProperty<bool> FadeBottomProperty =
        AvaloniaProperty.Register<TrackSkeletonList, bool>(nameof(FadeBottom), true);

    public int Count
    {
        get => GetValue(CountProperty);
        set => SetValue(CountProperty, value);
    }

    public bool FillAvailableHeight
    {
        get => GetValue(FillAvailableHeightProperty);
        set => SetValue(FillAvailableHeightProperty, value);
    }

    public bool FadeBottom
    {
        get => GetValue(FadeBottomProperty);
        set => SetValue(FadeBottomProperty, value);
    }

    private readonly PageAnimationFrames _animation;
    private long _lastTimestamp;
    private double _phase;

    private Color _cachedPrimaryColor;
    private Color _cachedSecondaryColor;
    private Color _cachedHighlightColor;
    private bool _hasCachedTheme;
    private IBrush? _primary;
    private IBrush? _secondary;
    private IBrush? _highlight;

    public TrackSkeletonList()
    {
        _animation = new(this, OnAvailabilityChanged, OnAnimationFrame);
        IsHitTestVisible = false;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => _hasCachedTheme = false;
    }

    static TrackSkeletonList()
    {
        AffectsMeasure<TrackSkeletonList>(CountProperty, FillAvailableHeightProperty);
        AffectsRender<TrackSkeletonList>(CountProperty, FillAvailableHeightProperty, FadeBottomProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _hasCachedTheme = false;
        _animation.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _animation.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (FillAvailableHeight)
            return new Size(0, 0);

        int rows = Math.Max(0, Count);
        return new Size(0, rows * RowHeight);
    }

    private void OnAvailabilityChanged(bool available)
    {
        _lastTimestamp = available ? Stopwatch.GetTimestamp() : 0;
        if (!available) return;
        InvalidateVisual();
        _animation.RequestFrame();
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        long now = Stopwatch.GetTimestamp();
        double dtMs = _lastTimestamp == 0
            ? 16.0
            : Math.Clamp((now - _lastTimestamp) * 1000.0 / Stopwatch.Frequency, 0.0, 50.0);
        _lastTimestamp = now;

        _phase += dtMs / SweepDurationMs;
        if (_phase >= 1.0)
            _phase -= Math.Floor(_phase);

        InvalidateVisual();
        _animation.RequestFrame();
    }

    public override void Render(DrawingContext context)
    {
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 16 || height <= 8)
            return;

        int rowCount = FillAvailableHeight
            ? (int)(height / RowHeight)
            : Math.Max(0, Count);
        if (rowCount <= 0)
            return;

        EnsureShimmerBrushes();
        _animation.RequestFrame();
        double maxTextWidth = Math.Max(40.0, width - TextX - 72.0);
        bool showDuration = width > 200.0;

        for (int i = 0; i < rowCount; i++)
        {
            double rowY = i * RowHeight;
            if (rowY >= height)
                break;

            double rowOpacity = EvaluateRowOpacity(i, rowCount, rowY, height);
            if (rowOpacity <= 0.01)
                continue;

            // Stagger adjacent rows, keeping the pulse on the content at every window width.
            double phase = _phase - i * (85.0 / SweepDurationMs);
            var (titleW, artistW) = RowWidths[i % RowWidths.Length];
            double drawnTitleW = Math.Min(titleW, maxTextWidth);
            double drawnArtistW = Math.Min(artistW, maxTextWidth);

            using (context.PushOpacity(rowOpacity))
            {
                DrawBar(context, _primary!, new Rect(CoverX, rowY + CoverY, CoverSize, CoverSize), 4, phase);
                DrawBar(context, _primary!, new Rect(TextX, rowY + TitleY, drawnTitleW, TitleHeight), 3, phase - 0.06);
                DrawBar(context, _secondary!, new Rect(TextX, rowY + ArtistY, drawnArtistW, ArtistHeight), 3, phase - 0.09);
                if (showDuration)
                    DrawBar(context, _secondary!, new Rect(width - DurationRightMargin - DurationWidth,
                        rowY + DurationY, DurationWidth, DurationHeight), 3, phase - 0.12);
            }
        }
    }

    private void DrawBar(DrawingContext context, IBrush brush, Rect rect, double radius, double phase)
    {
        context.DrawRectangle(brush, null, rect, radius, radius);
        double t = Math.Abs(phase - Math.Round(phase)) * 3.0;
        if (t >= 1.0) return;
        using (context.PushOpacity(0.52 * (1.0 - t * t * (3.0 - 2.0 * t))))
            context.DrawRectangle(_highlight!, null, rect, radius, radius);
    }

    private double EvaluateRowOpacity(int index, int rowCount, double rowY, double height)
    {
        if (!FadeBottom)
            return 1.0;

        if (FillAvailableHeight)
        {
            double progress = (rowY + RowHeight * 0.5) / Math.Max(1.0, height);
            if (progress <= 0.60)
                return 1.0;
            double t = Math.Clamp((progress - 0.60) / 0.40, 0.0, 1.0);
            return 1.0 - 0.65 * t * t * (3.0 - 2.0 * t);
        }

        if (rowCount <= 1)
            return 1.0;

        // Short tail mode (Search / Radio append): crisp readable leading rows tapering gently toward bottom.
        double tailProgress = (double)index / (rowCount - 1);
        return Math.Clamp(1.0 - tailProgress * 0.52, 0.48, 1.0);
    }

    private void EnsureShimmerBrushes()
    {
        var rawPrimary = ResolveColor("BgSkeletonBrush", Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
        var rawSecondary = ResolveColor("BgSkeletonDeepBrush", Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        var textPrimary = ResolveColor("TextPrimaryBrush", Colors.White);
        var accent = ResolveColor("Accent", ResolveColor("AccentBrush", Color.FromRgb(0x9C, 0x5B, 0xFF)));

        var primary = Color.FromArgb(Math.Max(rawPrimary.A, (byte)0x30), rawPrimary.R, rawPrimary.G, rawPrimary.B);
        var secondary = Color.FromArgb(Math.Max(rawSecondary.A, (byte)0x20), rawSecondary.R, rawSecondary.G, rawSecondary.B);

        // Accent-kissed highlight ridge so the traveling wave echoes LMP's spark bar & glow.
        var highlightR = Blend(accent.R, textPrimary.R, 0.42);
        var highlightG = Blend(accent.G, textPrimary.G, 0.42);
        var highlightB = Blend(accent.B, textPrimary.B, 0.42);
        var highlight = Color.FromArgb((byte)Math.Clamp(primary.A + 108, 115, 195), highlightR, highlightG, highlightB);

        if (_hasCachedTheme &&
            _cachedPrimaryColor == primary && _cachedSecondaryColor == secondary && _cachedHighlightColor == highlight)
            return;

        _cachedPrimaryColor = primary;
        _cachedSecondaryColor = secondary;
        _cachedHighlightColor = highlight;
        _hasCachedTheme = true;

        _primary = new SolidColorBrush(primary);
        _secondary = new SolidColorBrush(secondary);
        _highlight = new SolidColorBrush(highlight);
    }

    private Color ResolveColor(string resourceKey, Color fallback)
    {
        if (this.TryFindResource(resourceKey, ActualThemeVariant, out var res))
        {
            if (res is ISolidColorBrush solid)
                return solid.Color;
            if (res is Color color)
                return color;
        }
        return fallback;
    }

    private static byte Blend(byte a, byte b, double amount) =>
        (byte)Math.Clamp(Math.Round(a + (b - a) * amount), 0, 255);
}
