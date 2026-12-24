using Avalonia.Controls;

namespace LMP.UI.Features.Library;

public partial class LibraryView : UserControl
{
    public LibraryView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Preserves the accent border of the playlist card when opening the general context menu.
    /// </summary>
    private void OnPlaylistFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout { Target.DataContext: PlaylistCardViewModel vm })
        {
            vm.IsMenuOpen = true;
        }
    }

    /// <summary>
    /// Removes the accent border after closing the general context menu.
    /// </summary>
    private void OnPlaylistFlyoutClosed(object? sender, EventArgs e)
    {
        if (sender is MenuFlyout { Target.DataContext: PlaylistCardViewModel vm })
        {
            vm.IsMenuOpen = false;
        }
    }
}