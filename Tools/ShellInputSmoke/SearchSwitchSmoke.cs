using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LMP.Core.Data;
using LMP.UI.Controls;
using LMP.UI.Features.Search;
using LMP.UI.Features.Shell;
using Microsoft.Data.Sqlite;

internal static class SearchSwitchSmoke
{
    internal static void Verify(MainWindow window, PersistentPageHost host, MainWindowViewModel shell, GatedDatabase db)
    {
        shell.NavigateCommand.Execute("Search");
        ShellInputSmoke.Wait(() => shell.CurrentPage is SearchViewModel && host.ActiveView is SearchView, "search view");
        var search = (SearchViewModel)shell.CurrentPage!;
        var view = (SearchView)host.ActiveView!;
        var grid = (Grid)view.Content!;
        var body = grid.Children.OfType<Grid>().Single(c => Grid.GetRow(c) == 3);
        var skeleton = body.Children.OfType<ScrollViewer>().Single(v => v.Name != "ResultsScrollViewer");
        var results = view.FindControl<ScrollViewer>("ResultsScrollViewer")!;

        void Click(string parameter)
        {
            var button = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, parameter));
            ShellInputSmoke.Wait(() => button.IsEffectivelyVisible && button.Bounds.Width > 0, "source button");
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        void AssertIdle()
        {
            if (search.IsLoading || search.Items.Count != 0 || search.DisplayTrackCount != 0 || search.BadgeCount != search.Suggestions.Count || search.ShowEmptyState || skeleton.IsEffectivelyVisible)
                throw new InvalidOperationException("A blank online source must show only its history suggestion count, with no tracks, skeleton or no-results message.");
        }

        Click("Local");
        ShellInputSmoke.Wait(() => !search.IsLoading && search.Items.Count != 0, "local fixture visible");
        Click("YouTube");
        AssertIdle();

        db.Hold();
        Click("Local");
        ShellInputSmoke.Wait(() => db.RequestReached, "local lookup reached the held test database");
        if (skeleton.IsEffectivelyVisible || !results.IsEffectivelyVisible || search.ShowEmptyState)
            throw new InvalidOperationException("Loading local results must not replace the results surface with skeletons or an empty message.");
        Click("YouTubeMusic");
        db.Release();
        ShellInputSmoke.Wait(() => db.ReleasedState != 0, "superseded query reached release");
        if (db.ReleasedState != 2) throw new InvalidOperationException("The superseded local query was not canceled.");
        AssertIdle();

        Click("Local");
        ShellInputSmoke.Wait(() => !search.IsLoading && search.Items.Count != 0 && results.IsEffectivelyVisible, "final local results visible");
        var box = view.FindControl<TextBox>("SearchBox")!;
        box.SetCurrentValue(TextBox.TextProperty, "unmatched test query");
        ShellInputSmoke.Wait(() => search.SearchQuery == "unmatched test query", "local text binding");
        var noMatch = search.SearchCommand.ExecuteAsync(null);
        ShellInputSmoke.Wait(() => noMatch.IsCompleted && search.ShowEmptyState, "confirmed empty local result");
        box.SetCurrentValue(TextBox.TextProperty, string.Empty);
        ShellInputSmoke.Wait(() => search.SearchQuery.Length == 0, "cleared local text binding");
        Click("YouTube");
        AssertIdle();
        Console.WriteLine("SEARCH SWITCH PASS");
    }

    // Only the synthetic database can be held, to force a real stale-completion interleaving without timing sleeps.
    internal sealed class GatedDatabase(LowMemorySqliteConnectionFactory inner) : ISqliteConnectionFactory
    {
        private volatile TaskCompletionSource? _pending;
        internal bool RequestReached => Volatile.Read(ref _reached) != 0;
        internal int ReleasedState => Volatile.Read(ref _released);
        private int _reached, _released;
        internal void Hold() { Volatile.Write(ref _reached, 0); Volatile.Write(ref _released, 0); _pending = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        internal void Release() => Interlocked.Exchange(ref _pending, null)?.TrySetResult();
        public string ConnectionString => inner.ConnectionString;
        public SqliteConnection CreateConnection() => inner.CreateConnection();
        public async ValueTask<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default, int? commandTimeoutSeconds = null)
        {
            if (_pending is { } held)
            {
                Volatile.Write(ref _reached, 1);
                await held.Task.ConfigureAwait(false);
                Volatile.Write(ref _released, ct.IsCancellationRequested ? 2 : 1);
            }
            return await inner.OpenConnectionAsync(ct, commandTimeoutSeconds).ConfigureAwait(false);
        }

        public ValueTask ShrinkMemoryAsync(CancellationToken ct = default) => inner.ShrinkMemoryAsync(ct);
    }
}
