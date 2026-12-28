using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LMP.UI.Dialogs.Content;

/// <summary>
/// Dialog content for adding a track to playlists.
/// DataContext: AddToPlaylistDialogViewModel
/// </summary>
public partial class AddToPlaylistDialogContent : UserControl
{
    public AddToPlaylistDialogContent()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Continue Tab navigation at the virtualization boundary rather than skipping offscreen playlists.
    /// </summary>
    private void OnPlaylistItemsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift) ||
            sender is not ItemsRepeater repeater || e.Source is not CheckBox checkBox ||
            DataContext is not AddToPlaylistDialogViewModel vm)
            return;

        var row = checkBox.GetVisualAncestors()
            .OfType<Control>()
            .FirstOrDefault(element => ReferenceEquals(element.GetVisualParent(), repeater));
        if (row == null) return;

        int index = repeater.GetElementIndex(row);
        bool reverse = e.KeyModifiers == KeyModifiers.Shift;
        int nextIndex = index + (reverse ? -1 : 1);
        if (index < 0 || nextIndex < 0 || nextIndex >= vm.FilteredPlaylists.Count)
        {
            // A repeater may temporarily keep the formerly focused row after a filter.
            // Exit the logical list, not an offscreen/recycled checkbox.
            e.Handled = FocusListBoundary(reverse, e.KeyModifiers);
            return;
        }

        var next = repeater.TryGetElement(nextIndex) ?? repeater.GetOrCreateElement(nextIndex);
        e.Handled = FocusPlaylistItem(next, vm.FilteredPlaylists[nextIndex], e.KeyModifiers);
    }

    /// <summary>
    /// Enter at the logical start/end of the list even when the viewport is scrolled elsewhere.
    /// </summary>
    private void OnPlaylistEntryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || DataContext is not AddToPlaylistDialogViewModel vm)
            return;

        bool reverse;
        if (sender is TextBox && e.KeyModifiers == KeyModifiers.None)
            reverse = false;
        else if (sender is Button && e.KeyModifiers == KeyModifiers.Shift)
            reverse = true;
        else
            return;

        if (vm.FilteredPlaylists.Count == 0)
        {
            e.Handled = FocusListBoundary(reverse, e.KeyModifiers);
            return;
        }

        int index = reverse ? vm.FilteredPlaylists.Count - 1 : 0;
        var item = vm.FilteredPlaylists[index];
        var modifiers = e.KeyModifiers;
        if (PlaylistItems.TryGetElement(index) is { } realized)
        {
            e.Handled = FocusPlaylistItem(realized, item, modifiers);
            return;
        }

        // Scroll first: forcing realization of a distant item can make the layout
        // estimate and measure all intervening rows instead of keeping a bounded viewport.
        var scroll = PlaylistItems.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll == null) return;

        e.Handled = true;
        var focusManager = TopLevel.GetTopLevel(PlaylistItems)?.FocusManager;
        var previousFocus = focusManager?.GetFocusedElement();
        scroll.Offset = new Vector(scroll.Offset.X, index == 0 ? 0 :
            Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(DataContext, vm) &&
                ReferenceEquals(focusManager?.GetFocusedElement(), previousFocus) &&
                index < vm.FilteredPlaylists.Count && ReferenceEquals(vm.FilteredPlaylists[index], item) &&
                PlaylistItems.TryGetElement(index) is { } row)
                FocusPlaylistItem(row, item, modifiers);
        }, DispatcherPriority.Loaded);
    }

    private bool FocusListBoundary(bool reverse, KeyModifiers modifiers) =>
        reverse ? PlaylistSearch.Focus(NavigationMethod.Tab, modifiers) :
            PlaylistCancel.Focus(NavigationMethod.Tab, modifiers);

    private static bool FocusPlaylistItem(Control next, PlaylistCheckItem item, KeyModifiers modifiers)
    {
        var target = next.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault();
        if (target == null || !ReferenceEquals(target.DataContext, item)) return false;

        next.BringIntoView();
        if (!target.Focus(NavigationMethod.Tab, modifiers))
        {
            // A newly realized item may need one layout pass before it can receive focus.
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(target.DataContext, item) && target.IsEffectivelyVisible)
                    target.Focus(NavigationMethod.Tab, modifiers);
            }, DispatcherPriority.Loaded);
        }
        return true;
    }
}
