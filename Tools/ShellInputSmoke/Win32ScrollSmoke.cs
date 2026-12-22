using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LMP.Core.Data.Repositories;
using LMP.Core.Models;
using LMP.UI.Controls;
using LMP.UI.Features.Search;
using LMP.UI.Features.Shell;

internal static partial class Win32ScrollSmoke
{
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    // Use this test window's message queue, not the global mouse or the user's focused application.
    internal static void Verify(MainWindow window, PersistentPageHost host, MainWindowViewModel shell, ITrackRepository repository)
    {
        const int rows = 36;
        repository.UpsertBatchAsync(Enumerable.Range(0, rows).Select(i => new TrackInfo
        {
            Id = $"local_scroll_{i:D3}", Title = $"Studio take {i:D3}", Author = "Synthetic fixture"
        })).GetAwaiter().GetResult();

        shell.NavigateCommand.Execute("Search");
        WaitFor(() => shell.CurrentPage is SearchViewModel && host.ActiveView is SearchView, "search screen");
        var vm = (SearchViewModel)shell.CurrentPage!;
        var view = (SearchView)host.ActiveView!;
        var scroll = view.FindControl<ScrollViewer>("ResultsScrollViewer")!;
        var list = (TrackListControl)scroll.Content!;
        vm.SetSourceCommand.Execute("Local");
        WaitFor(() => !vm.IsLoading && vm.DisplayTrackCount == rows && scroll.Extent.Height > scroll.Viewport.Height &&
            scroll.Viewport.Height > 0, "local list measured");
        if (!vm.ReachedEnd || !list.ReachedEnd)
            throw new InvalidOperationException("The first completed local page has no end marker.");

        var refresh = vm.SearchCommand.ExecuteAsync(null);
        WaitFor(() => refresh.IsCompleted && !vm.IsLoading && vm.ReachedEnd, "refreshed local results");
        refresh.GetAwaiter().GetResult();

        var end = list.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == list.EndOfListText);
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0) throw new InvalidOperationException("The test window has no native handle.");
        int frames = 0;
        void ObserveFrame(TimeSpan _)
        {
            frames++;
            if (frames < 2) window.RequestAnimationFrame(ObserveFrame);
        }
        window.RequestAnimationFrame(ObserveFrame);
        WaitFor(() => frames >= 2, "native layout presented");
        var point = scroll.PointToScreen(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2));
        var xy = (nint)(((uint)point.X & 0xFFFF) | ((uint)point.Y & 0xFFFF) << 16);
        int received = 0;
        scroll.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) => { if (e.Delta.Y < 0) received++; }, RoutingStrategies.Tunnel, true);
        if (!end.IsEffectivelyVisible || end.TranslatePoint(new Point(), scroll) is not { } before || before.Y < scroll.Viewport.Height)
            throw new InvalidOperationException("End marker should be ordinary content below the initial viewport.");

        // Drive the real Win32 dispatcher, animation and virtualization through the old layout-loop boundary.
        for (int i = 0; i < rows; i++)
        {
            if (!PostMessage(hwnd, 0x020A, unchecked((nuint)(uint)(-120 << 16)), xy))
                throw new InvalidOperationException("Could not post a wheel event to the isolated test window.");
            Pump(48);
        }
        WaitFor(() => received == rows && scroll.Offset.Y > 0 && scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1,
            "end reached by native wheel", () => $"received={received}/{rows}, offset={scroll.Offset.Y:F2}, viewport={scroll.Viewport.Height:F2}, extent={scroll.Extent.Height:F2}");
        if (!end.IsEffectivelyVisible || end.TranslatePoint(new Point(), scroll) is not { } visible ||
            visible.Y < 0 || visible.Y + end.Bounds.Height > scroll.Viewport.Height)
            throw new InvalidOperationException("The final row and its end marker must be reachable by scrolling.");
        var box = view.FindControl<TextBox>("SearchBox")!;
        box.SetCurrentValue(TextBox.TextProperty, "no native fixture matches");
        var empty = vm.SearchCommand.ExecuteAsync(null);
        WaitFor(() => empty.IsCompleted && vm.ShowEmptyState, "empty local result");
        if (vm.ReachedEnd || end.IsEffectivelyVisible)
            throw new InvalidOperationException("An empty result must not retain an end marker.");
        Console.WriteLine($"WIN32 SCROLL PASS: {rows} rows, {received} wheel events, end reached, empty result clean");
    }

    private static void WaitFor(Func<bool> ready, string condition, Func<string>? details = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && clock.ElapsedMilliseconds < 10000) Pump(16);
        if (!ready()) throw new TimeoutException(details != null ? condition + ": " + details() : condition);
    }

    private static void Pump(int milliseconds)
    {
        using var limit = new CancellationTokenSource(milliseconds);
        Dispatcher.UIThread.MainLoop(limit.Token);
    }
}
