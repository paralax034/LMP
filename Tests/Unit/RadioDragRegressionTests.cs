using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioDragRegressionTests
{
    [TestMethod(TestCategory.Unit, "Queue drag: rows keep their slots inside and across the viewport", Group = TestGroups.Playlists)]
    public static async Task TestQueueMoveSlotsAsync()
    {
        if (Application.Current is null)
            TestAssert.Skip("Avalonia platform is not initialized (headless CLI); queue drag checks require a UI dispatcher");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // Fixed realized window [3..8]; include every direction of entry, exit and crossing.
            foreach (var (from, to) in new[] { (3, 8), (8, 3), (3, 11), (8, 0), (0, 7), (11, 3), (0, 11), (11, 0), (0, 1) })
            {
                const int first = 3, count = 6;
                var rows = Enumerable.Range(0, 12).Select(_ => new Border()).ToList();
                var context = new RowContext(rows);
                var manager = new ElementManager();
                manager.SetContext(context);
                for (int i = first; i < first + count; ++i)
                {
                    manager.Add(rows[i], i);
                    manager.SetLayoutBoundsForDataIndex(i, new Rect(0, i * 62, 100, 62));
                }

                var moved = rows[from];
                rows.RemoveAt(from);
                rows.Insert(to, moved);
                manager.DataSourceChanged(rows, new NotifyCollectionChangedEventArgs(
                    NotifyCollectionChangedAction.Move, moved, to, from));

                TestAssert.Equal(count, manager.GetRealizedElementCount());
                TestAssert.Equal(first, manager.GetDataIndexFromRealizedRangeIndex(0));
                for (int i = first; i < first + count; ++i)
                {
                    TestAssert.True(ReferenceEquals(rows[i], manager.GetRealizedElement(i)));
                    TestAssert.Equal(i * 62d, manager.GetLayoutBoundsForDataIndex(i).Y);
                }
                bool intersects = Math.Min(from, to) < first + count && Math.Max(from, to) >= first;
                bool bothInside = from >= first && from < first + count && to >= first && to < first + count;
                TestAssert.Equal(intersects && !bothInside ? 1 : 0, context.Recycled);
            }
        });
    }

    [TestMethod(TestCategory.Unit, "Queue drag: pinned row is reindexed exactly once", Group = TestGroups.Playlists)]
    public static async Task TestQueueMovePinnedRowAsync()
    {
        if (Application.Current is null)
            TestAssert.Skip("Avalonia platform is not initialized (headless CLI); queue drag checks require a UI dispatcher");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var owner = new ItemsRepeater();
            var manager = new ViewManager(owner);
            var row = new Border();
            owner.Children.Add(row);
            var info = ItemsRepeater.GetVirtualizationInfo(row);
            info.MoveOwnershipToLayoutFromElementFactory(2, string.Empty);
            info.AddPin();
            manager.ClearElement(row, isClearedDueToCollectionChange: false);
            TestAssert.Equal(ElementOwner.PinnedPool, info.Owner);

            manager.OnItemsSourceChanged(null, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Move, row, 8, 2));
            TestAssert.Equal(8, info.Index);
            manager.OnItemsSourceChanged(null, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Move, new object(), 1, 9));
            TestAssert.Equal(9, info.Index);
        });
    }

    [TestMethod(TestCategory.Unit, "Queue drag: viewport and layout use the same origin after height estimates change", Group = TestGroups.Playlists)]
    public static async Task TestQueueMoveViewportOriginAsync()
    {
        if (Application.Current is null)
            TestAssert.Skip("Avalonia platform is not initialized (headless CLI); queue drag checks require a UI dispatcher");

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // No window or user library: give the repeater a scroll ancestor, then supply
            // the nonzero origin a StackLayout can estimate for differently sized rows.
            var rows = new ItemsRepeater();
            var host = new ScrollHost();
            host.Attach(rows);
            var viewport = new ViewportManager(rows) { HorizontalCacheLength = 0, VerticalCacheLength = 0.3 };
            viewport.OnOwnerMeasuring();
            try
            {
                TestAssert.True(viewport.HasScroller);
                var local = viewport.GetLayoutVisibleWindow();
                TestAssert.True(local.Width > 0 && local.Height > 0);
                foreach (var origin in new[] { new Point(9, -124), new Point(-12, 72), default })
                {
                    viewport.SetLayoutExtent(new Rect(origin, new Size(local.Width, local.Height * 4)));
                    var logical = viewport.GetLayoutVisibleWindow();
                    TestAssert.Equal(local.Translate(new Vector(origin.X, origin.Y)), logical);
                    // At scroll offset zero, the cache must begin at that origin, not Y=0.
                    TestAssert.Equal(origin.Y, viewport.GetLayoutRealizationWindow().Y);
                }
            }
            finally
            {
                viewport.ResetScrollers();
            }
        });
    }

    private sealed class ScrollHost : ScrollViewer
    {
        public void Attach(ItemsRepeater child) => VisualChildren.Add(child);
    }

    private sealed class RowContext(List<Border> rows) : VirtualizingLayoutContext
    {
        public int Recycled { get; private set; }
        protected override Point LayoutOriginCore { get; set; }
        protected override int ItemCountCore() => rows.Count;
        protected override object GetItemAtCore(int index) => rows[index];
        protected override Rect RealizationRectCore() => new(0, 3 * 62, 100, 6 * 62);
        protected override Layoutable GetOrCreateElementAtCore(int index, ElementRealizationOptions options) => rows[index];
        protected override void RecycleElementCore(Layoutable element) => Recycled++;
    }
}
