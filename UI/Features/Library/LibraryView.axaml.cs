using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using LMP.UI.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LMP.UI.Features.Library;

public partial class LibraryView : UserControl
{
    private MenuFlyout? _openPlaylistMenu;
    private Button? _openPlaylistCard;
    private PlaylistCardViewModel? _openPlaylistOwner;
    private SnapScrollHelper? _snapScroll;

    public LibraryView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (this.FindControl<ScrollViewer>("LibraryScroll") is { } scroll &&
            this.FindControl<ItemsRepeater>("PlaylistRepeater")?.Layout is UniformGridLayout layout)
        {
            double rowPitch = layout.MinItemHeight + layout.MinRowSpacing;
            if (double.IsFinite(rowPitch) && rowPitch > 0)
                _snapScroll = new SnapScrollHelper(scroll, rowPitch, rowsPerNotch: 1, smoothExternalScroll: false);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _snapScroll?.Dispose();
        _snapScroll = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property != IsHitTestVisibleProperty && change.Property != IsVisibleProperty) || change.GetNewValue<bool>()) return;
        _snapScroll?.CancelAnimation();
        if (_openPlaylistMenu is { } menu)
        {
            ReleasePlaylistMenu();
            menu.Hide();
        }

        // PersistentPageHost hides inactive pages without detaching them. The focus
        // adorner lives in an overlay and otherwise stays visible over the next page.
        if (TopLevel.GetTopLevel(this) is { } root && root.FocusManager is { } focus &&
            focus.GetFocusedElement() is Visual focused &&
            (ReferenceEquals(focused, this) || focused.GetVisualAncestors().Contains(this)))
        {
            var activeTab = root.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Classes.Contains("nav-tab") && b.Classes.Contains("active") && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
            if (activeTab?.Focus(NavigationMethod.Unspecified) != true) root.Focus(NavigationMethod.Unspecified);
        }
    }

    private void OnLibraryScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source) || e.OffsetDelta == default || _openPlaylistMenu is not { } menu) return;
        // A popup must not retain an off-screen anchor held by the focused-item pin.
        ReleasePlaylistMenu();
        menu.Hide();
    }

    private void OnPlaylistElementClearing(object? sender, ItemsRepeaterElementClearingEventArgs e)
    {
        if (_openPlaylistMenu is { } menu && ReferenceEquals(_openPlaylistCard, e.Element))
        {
            ReleasePlaylistMenu();
            menu.Hide();
        }
    }

    private void OnPlaylistKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || sender is not Button button || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift) ||
            DataContext is not LibraryViewModel vm || this.FindControl<ItemsRepeater>("PlaylistRepeater") is not { } repeater ||
            this.FindControl<ScrollViewer>("LibraryScroll") is not { Viewport.Height: > 0 } scroll ||
            repeater.Layout is not UniformGridLayout layout) return;

        double columnPitch = layout.MinItemWidth + layout.MinColumnSpacing;
        double rowPitch = layout.MinItemHeight + layout.MinRowSpacing;
        if (!(columnPitch > 0) || !(rowPitch > 0)) return;

        int columns = Math.Max(1, (int)Math.Floor((repeater.Bounds.Width + layout.MinColumnSpacing) / columnPitch));
        int delta = e.Key switch
        {
            Key.Tab => e.KeyModifiers == KeyModifiers.Shift ? -1 : 1,
            Key.Left => -1,
            Key.Right => 1,
            Key.Up => -columns,
            Key.Down => columns,
            _ => 0
        };
        int index = repeater.GetElementIndex(button), next = index + delta;
        if (delta == 0 || index < 0 || (uint)next >= (uint)vm.Playlists.Count) return;

        // A keyboard intent supersedes the pending wheel target even if the next card is already visible.
        _snapScroll?.CancelAnimation();
        double top = next / columns * rowPitch, bottom = top + layout.MinItemHeight;
        double offset = Math.Max(0, Math.Clamp(scroll.Offset.Y, Math.Min(bottom - scroll.Viewport.Height, top), top));
        if (Math.Abs(scroll.Offset.Y - offset) > 0.5)
        {
            scroll.Offset = new Vector(scroll.Offset.X, offset);
            scroll.UpdateLayout();
        }
        if (repeater.GetOrCreateElement(next) is Button target)
            e.Handled = target.Focus(e.Key == Key.Tab ? NavigationMethod.Tab : NavigationMethod.Directional);
    }

    /// <summary>
    /// Preserves the accent border of the playlist card when opening the general context menu.
    /// </summary>
    private void OnPlaylistFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout { Target: Button { DataContext: PlaylistCardViewModel vm } card } menu)
        {
            ReleasePlaylistMenu();
            _openPlaylistMenu = menu;
            _openPlaylistCard = card;
            _openPlaylistOwner = vm;
            vm.PrepareRadioMenu();
            vm.IsMenuOpen = true;
        }
    }

    private void OnQuickRadioClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PlaylistCardViewModel vm } button &&
            _openPlaylistMenu is { } menu && ReferenceEquals(vm, _openPlaylistOwner))
        {
            if (button.Parent is MenuItem root) root.Close();
            menu.Hide();
        }
    }

    /// <summary>
    /// Removes the accent border after closing the general context menu.
    /// </summary>
    private void OnPlaylistFlyoutClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(_openPlaylistMenu, sender)) ReleasePlaylistMenu();
    }

    private void ReleasePlaylistMenu()
    {
        var vm = _openPlaylistOwner;
        _openPlaylistMenu = null;
        _openPlaylistCard = null;
        _openPlaylistOwner = null;
        if (vm == null) return;
        vm.IsMenuOpen = false;
        Dispatcher.UIThread.Post(() => { if (!vm.IsMenuOpen) vm.ReleaseRadioMenu(); }, DispatcherPriority.Background);
    }
}