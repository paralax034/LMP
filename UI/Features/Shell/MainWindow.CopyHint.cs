using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LMP.UI.Features.Shell;

public partial class MainWindow
{
    private static int CopyHintDurationMs => CopyHintService.Instance.DisplayDurationMs;
    private const int CopyHintFadeDurationMs = 150;

    private Canvas? _copyHintCanvas;
    private Border? _copyHintPlayerBar;
    private Border? _copyHintOverlay;
    private TextBlock? _copyHintText;
    private PathIcon? _copyHintIcon;
    private CancellationTokenSource? _copyHintCts;
    private CopyHintKind _hintKind;

    private void InitializeCopyHint()
    {
        _copyHintCanvas = this.FindControl<Canvas>("CopyHintCanvas");
        _copyHintPlayerBar = this.FindControl<Border>("PlayerBarHost");
        _copyHintOverlay = this.FindControl<Border>("CopyHintOverlay");
        _copyHintText = this.FindControl<TextBlock>("CopyHintText");
        _copyHintIcon = this.FindControl<PathIcon>("CopyHintIcon");

        CopyHintService.Instance.HintRequested += OnCopyHintRequested;
        CopyHintService.Instance.DismissRequested += DismissCopyHint;
    }

    private void CleanupCopyHint()
    {
        CopyHintService.Instance.HintRequested -= OnCopyHintRequested;
        CopyHintService.Instance.DismissRequested -= DismissCopyHint;
        DismissCopyHint(_hintKind);
    }

    private void DismissCopyHint(CopyHintKind kind)
    {
        if (_hintKind != kind) return;

        var cts = _copyHintCts;
        _copyHintCts = null;
        cts?.Cancel();
        cts?.Dispose();

        if (_copyHintOverlay != null)
        {
            _copyHintOverlay.IsVisible = false;
            _copyHintOverlay.Opacity = 0;
        }
    }

    private void OnCopyHintRequested(string text, CopyHintKind kind, Point? cursorPosition)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => OnCopyHintRequested(text, kind, cursorPosition));
            return;
        }

        _ = ShowCopyHintAsync(text, kind, cursorPosition);
    }

    private async Task ShowCopyHintAsync(string text, CopyHintKind kind, Point? cursorPosition)
    {
        if (_copyHintOverlay is null || _copyHintText is null || _copyHintCanvas is null)
            return;

        _hintKind = kind;
        var prevCts = _copyHintCts;
        var cts = new CancellationTokenSource();
        _copyHintCts = cts;
        var token = cts.Token;

        prevCts?.Cancel();
        prevCts?.Dispose();

        try
        {
            ApplyCopyHintStyle(kind);
            _copyHintText.Text = text;

            _copyHintOverlay.IsVisible = true;
            _copyHintOverlay.Opacity = 0;

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                static () => { }, Avalonia.Threading.DispatcherPriority.Render);

            if (token.IsCancellationRequested || _copyHintCts != cts)
                return;

            PositionCopyHint(cursorPosition);
            _copyHintOverlay.Opacity = 1;

            if (!await token.DelayNoThrowAsync(TimeSpan.FromMilliseconds(CopyHintDurationMs), continueOnCapturedContext: true)
                || _copyHintCts != cts)
                return;

            _copyHintOverlay.Opacity = 0;

            if (!await token.DelayNoThrowAsync(TimeSpan.FromMilliseconds(CopyHintFadeDurationMs), continueOnCapturedContext: true)
                || _copyHintCts != cts)
                return;

            _copyHintOverlay.IsVisible = false;
        }
        catch (Exception ex)
        {
            Log.Warn($"[CopyHint] Failed to display copy hint: {ex.Message}");
        }
    }

    private void PositionCopyHint(Point? cursorPosition)
    {
        if (_copyHintCanvas is null || _copyHintOverlay is null) return;

        double hintW = _copyHintOverlay.DesiredSize.Width;
        double hintH = _copyHintOverlay.DesiredSize.Height;
        double canvasW = _copyHintCanvas.Bounds.Width;
        double canvasH = _copyHintCanvas.Bounds.Height;

        const double margin = 8.0;

        double contentBottom = canvasH;
        if (_copyHintPlayerBar is { Bounds.Height: > 0 } bar && bar.TranslatePoint(default, _copyHintCanvas) is { } barTop)
            contentBottom = Math.Clamp(barTop.Y, 0, canvasH);

        double maxX = Math.Max(margin, canvasW - hintW - margin);
        double maxY = Math.Max(margin, contentBottom - hintH - margin);
        double x = (cursorPosition?.X ?? canvasW * 0.5) - hintW * 0.5;
        double y = maxY;
        if (cursorPosition is { } cursor)
        {
            y = cursor.Y - hintH - 12;
            if (y < margin)
                y = cursor.Y + 24;
        }

        x = Math.Clamp(x, margin, maxX);
        y = Math.Clamp(y, margin, maxY);

        Canvas.SetLeft(_copyHintOverlay, x);
        Canvas.SetTop(_copyHintOverlay, y);
    }

    private void ApplyCopyHintStyle(CopyHintKind kind)
    {
        if (_copyHintIcon is null || _copyHintOverlay is null) return;

        _copyHintIcon.IsVisible = kind != CopyHintKind.RadioStatus;
        var (iconKey, brushKey) = kind switch
        {
            CopyHintKind.RadioStatus => (null, "BgHighlightBrush"),
            CopyHintKind.Warning => ("Icon.InformationOutline", "SystemWarnOrangeBrush"),
            CopyHintKind.Error => ("Icon.Close", "SystemErrorBrush"),
            _ => ("Icon.CheckCircle", "AccentBrush")
        };

        var theme = Application.Current?.ActualThemeVariant;

        if (iconKey != null && Application.Current?.Resources.TryGetResource(iconKey, theme, out var geo) == true
            && geo is StreamGeometry geometry)
            _copyHintIcon.Data = geometry;

        if (Application.Current?.Resources.TryGetResource(brushKey, theme, out var res) == true
            && res is IBrush brush)
        {
            _copyHintIcon.Foreground = brush;
            _copyHintOverlay.BorderBrush = brush;
        }
    }
}