using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RepeaterFocusTests
{
    [TestMethod(TestCategory.Unit, "Repeater focus: nearest next or preceding focusable realized row", Group = TestGroups.Playlists)]
    public static async Task TestFocusCandidatesAsync()
    {
        if (Application.Current is null)
            TestAssert.Skip("Avalonia platform is not initialized; focus candidates need the UI dispatcher");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var owner = new ItemsRepeater();
            var manager = new ViewManager(owner);
            Button Add(int index, bool enabled = true, bool pinned = false)
            {
                var button = new Button { IsEnabled = enabled };
                var row = new Border { Child = button };
                owner.Children.Add(row);
                var info = ItemsRepeater.GetVirtualizationInfo(row);
                info.MoveOwnershipToLayoutFromElementFactory(index, string.Empty);
                if (pinned) info.MoveOwnershipToPinnedPool();
                return button;
            }

            var farNext = Add(9);
            var previous = Add(3);
            Add(5, enabled: false);
            Add(6, pinned: true);
            var next = Add(7);
            var farPrevious = Add(1);

            var candidates = manager.FindFocusCandidates(5);
            TestAssert.True(ReferenceEquals(next, candidates.Next), "Choose a focusable descendant in the nearest next layout row, not the disabled or pinned row");
            TestAssert.True(ReferenceEquals(previous, candidates.Previous));
            candidates = manager.FindFocusCandidates(10);
            TestAssert.True(candidates.Next == null && ReferenceEquals(farNext, candidates.Previous), "Deleting the last row falls back to the closest preceding row");
            candidates = manager.FindFocusCandidates(0);
            TestAssert.True(ReferenceEquals(farPrevious, candidates.Next) && candidates.Previous == null);
            candidates = manager.FindFocusCandidates(-1);
            TestAssert.True(candidates.Next == null && candidates.Previous == null, "Do not transfer from an invalid old index");
        });
    }

    [TestMethod(TestCategory.Unit, "Repeater focus: removing a focused container transfers once and releases its pin", Group = TestGroups.Playlists)]
    public static async Task TestFocusRemovalAsync()
    {
        if (Application.Current is null || !AppEntry.IsTestUiMode)
            TestAssert.Skip("Requires an isolated --test-ui or offline headless fixture, not the running player");
        await RunFocusRemovalScenariosAsync();
    }

    // Also called by an isolated headless fixture after initializing its Avalonia platform.
    internal static async Task RunFocusRemovalScenariosAsync()
    {
        var source = new ObservableCollection<string> { "zero", "one", "two", "three", "four" };
        Window? window = null;
        ItemsRepeater? repeater = null;
        Button? outside = null;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                repeater = new ItemsRepeater
                {
                    ItemsSource = source,
                    Layout = new StackLayout { Orientation = Orientation.Vertical },
                    ItemTemplate = new FuncDataTemplate<string>((name, _) => new Border
                    {
                        Height = 32,
                        Child = new Button { Content = name }
                    })
                };
                outside = new Button { Content = "outside" };
                window = new Window
                {
                    Width = 320, Height = 300, ShowInTaskbar = false,
                    Content = new StackPanel { Children = { repeater, outside } }
                };
                window.Show();
                window.UpdateLayout();
            });

            Button ButtonAt(int index) => (Button)((Border)repeater!.TryGetElement(index)!).Child!;
            Control RowAt(int index) => repeater!.TryGetElement(index)!;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TestAssert.True(ButtonAt(2).Focus(), "Fixture requires a focused middle row");
                source.RemoveAt(2);
                window!.UpdateLayout();
            }, DispatcherPriority.Loaded);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TestAssert.True(ButtonAt(2).IsFocused, "Removing a focused middle row must focus its nearest surviving successor");
                var nextRow = RowAt(2);
                TestAssert.True(ItemsRepeater.GetVirtualizationInfo(nextRow).IsPinned);
                TestAssert.True(outside!.Focus());
                TestAssert.False(ItemsRepeater.GetVirtualizationInfo(nextRow).IsPinned, "Focus loss must release exactly one pin after transfer");
                TestAssert.True(ButtonAt(source.Count - 1).Focus());
                source.RemoveAt(source.Count - 1);
                window!.UpdateLayout();
            }, DispatcherPriority.Loaded);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TestAssert.True(ButtonAt(source.Count - 1).IsFocused, "Removing the last focused row must use the previous row's focusable descendant");
                var clearing = ButtonAt(1);
                TestAssert.True(clearing.Focus());
                void FocusElsewhere(object? sender, ItemsRepeaterElementClearingEventArgs args)
                {
                    if (args.Element is Border { Child: Button button } && ReferenceEquals(button, clearing))
                        outside!.Focus();
                }
                repeater!.ElementClearing += FocusElsewhere;
                try { source.RemoveAt(1); }
                finally { repeater.ElementClearing -= FocusElsewhere; }
                window!.UpdateLayout();
            }, DispatcherPriority.Loaded);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TestAssert.True(outside!.IsFocused, "A focus move during a clearing callback must not be overwritten");
                TestAssert.True(ButtonAt(0).Focus());
                repeater!.IsHitTestVisible = false;
                source.RemoveAt(0);
                window!.UpdateLayout();
            }, DispatcherPriority.Loaded);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TestAssert.False(ButtonAt(0).IsFocused, "Background recycling must not restore focus into an inactive repeater");
            }, DispatcherPriority.Loaded);
        }
        finally
        {
            if (window != null)
                await Dispatcher.UIThread.InvokeAsync(window.Close);
        }
    }
}
