using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using LMP.UI.Controls;

namespace LMP.UI.Features.Playlist;

public partial class PlaylistView : UserControl
{
    private TrackListControl? _trackList;
    private ScrollViewer? _scrollViewer;
    private AmbientBackdrop? _ambientBackdrop;
    private PlaylistViewModel? _currentVm;

    public PlaylistView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTreeHandler;
        DetachedFromVisualTree += OnDetachedFromVisualTreeHandler;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as PlaylistViewModel);
    }

    private void OnAttachedToVisualTreeHandler(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _ambientBackdrop?.TopGlowFactorChanged -= OnBackdropTopGlowFactorChanged;

        _trackList = this.FindControl<TrackListControl>("PlaylistTrackList");
        _ambientBackdrop = this.FindControl<AmbientBackdrop>("AmbientBackdrop");
        _scrollViewer = this.FindControl<ScrollViewer>("PlaylistScrollViewer");

        if (_ambientBackdrop != null)
        {
            _ambientBackdrop.TopGlowFactorChanged += OnBackdropTopGlowFactorChanged;
            _ambientBackdrop.AttachScrollViewer(_scrollViewer);
        }

        AttachViewModel(DataContext as PlaylistViewModel);
    }

    private void AttachViewModel(PlaylistViewModel? vm)
    {
        if (!ReferenceEquals(_currentVm, vm))
        {
            _currentVm?.ScrollToTopRequested -= OnScrollToTopRequested;
            _currentVm = vm;
            _currentVm?.ScrollToTopRequested += OnScrollToTopRequested;
        }

        if (_ambientBackdrop != null)
            _currentVm?.TopGlowAttenuation = _ambientBackdrop.EffectiveTopFactor;
    }

    private void OnRadioStyleOpened(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout { Target.DataContext: PlaylistViewModel vm }) vm.PrepareRadioMenu();
    }

    private void OnRadioStyleClosed(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout { Target.DataContext: PlaylistViewModel vm } menu)
            Dispatcher.UIThread.Post(() => { if (!menu.IsOpen) vm.ReleaseRadioMenu(); }, DispatcherPriority.Background);
    }

    private void OnScrollToTopRequested()
    {
        if (_trackList != null)
            _trackList.ResetScrollPosition();
        else
            _scrollViewer?.Offset = new Vector(0, 0);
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

        _trackList = null;
        _scrollViewer = null;
        _ambientBackdrop = null;
        AttachViewModel(null);
    }
}