using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LMP;
using LMP.Core.Data;
using LMP.Core.Data.Repositories;
using LMP.Core.Models;
using LMP.Core.Playback;
using LMP.UI.Controls;
using LMP.UI.Features.Library;
using LMP.UI.Features.Playlist;
using LMP.UI.Features.Queue;
using LMP.UI.Features.Shell;
using Microsoft.Extensions.DependencyInjection;

internal static class ShellInputSmoke
{
    // Test process only: skip native tray/SMTC setup while constructing the real window.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "set_Services")]
    private static extern void SetServices(AppEntry? unused, IServiceProvider services);

    [STAThread]
    public static void Main(string[] args)
    {
        bool nativeScroll = args is [_, "--win32-scroll"] && OperatingSystem.IsWindows();
        if (args.Length != 1 && !nativeScroll) throw new InvalidOperationException("Run verify.ps1 with a disposable profile.");
        string root = Path.GetFullPath(args[0]) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(G.Folder.Data).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(G.Folder.Cache).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to open a non-isolated profile.");

        if (nativeScroll)
            AppEntry.BuildAvaloniaApp().SetupWithoutStarting();
        else
            AppBuilder.Configure<App>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        SetServices(null, new ServiceCollection().BuildServiceProvider());
        var window = new MainWindow { Width = 1180, Height = 750, ShowActivated = !nativeScroll, ShowInTaskbar = !nativeScroll };
        var host = window.FindControl<PersistentPageHost>("PageHost") ?? throw new InvalidOperationException("Missing PageHost in AXAML.");
        Check(!Route(Key.A).Handled && !Route(Key.F, KeyModifiers.Control).Handled, "input before data context");

        G.Folder.Create();
        BootstrapSettings.Initialize();
        var services = new ServiceCollection();
        ServiceRegistration.ConfigureServices(services);
        var fixtureDatabase = Path.Combine(root, "shell-smoke-fixture.sqlite");
        if (!Path.GetFullPath(fixtureDatabase).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) || File.Exists(fixtureDatabase))
            throw new InvalidOperationException("The smoke database must be a fresh temporary file.");
        var database = new SearchSwitchSmoke.GatedDatabase(new LowMemorySqliteConnectionFactory(fixtureDatabase));
        services.AddSingleton<ISqliteConnectionFactory>(database);
        var real = services.BuildServiceProvider();
        SetServices(null, real);
        if (!ReferenceEquals(real.GetRequiredService<ISqliteConnectionFactory>(), database))
            throw new InvalidOperationException("Unexpected smoke database factory.");
        using (var db = database.OpenConnectionAsync().AsTask().GetAwaiter().GetResult())
        {
            if (!string.Equals(Path.GetFullPath(db.DataSource), fixtureDatabase, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected smoke database path.");
            db.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion).GetAwaiter().GetResult();
        }
        if (nativeScroll)
        {
            real.GetRequiredService<LMP.UI.Services.ThemeManagerService>().LoadAndApplyThemeOnStartup();
            LMP.Core.Localization.LocalizationService.Instance.Initialize("en");
            LMP.Core.Localization.LocalizationService.Instance.UpdateApplicationResources();
        }
        var vm = real.GetRequiredService<MainWindowViewModel>();
        window.DataContext = vm;

        // This ordinary routed key reproduced the fatal on f5d735a, before any shortcut was pressed.
        Check(!Route(Key.A).Handled, "plain key on real shell");
        Check(ReferenceEquals(host, window.PageHost), "generated field matches AXAML namescope");
        Check(!Route(Key.F, KeyModifiers.Control).Handled, "home does not intercept Ctrl+F");

        window.Show();
        if (nativeScroll)
        {
            Win32ScrollSmoke.Verify(window, host, vm, real.GetRequiredService<ITrackRepository>());
            return;
        }

        const string query = "Filter fixture";
        var track = new TrackInfo { Id = "local_shell_fixture", Title = query, Author = "Offline fixture" };
        real.GetRequiredService<ITrackRepository>().UpsertAsync(track).GetAwaiter().GetResult();
        var playlist = new Playlist
        {
            Id = "shell-fixture", Name = "Input fixture", OwnerId = "guest",
            Ownership = PlaylistOwnership.Mine, TrackIds = [track.Id]
        };
        real.GetRequiredService<IPlaylistRepository>().SaveImportedAsync(playlist, null).GetAwaiter().GetResult();

        vm.NavigateCommand.Execute("Library");
        Wait(() => vm.CurrentPage is LibraryViewModel lv && lv.Playlists.Any(c => c.Playlist.Id == playlist.Id), "card loaded");
        var card = host.ActiveView!.GetVisualDescendants().OfType<Button>().First(b =>
            b.IsEffectivelyVisible && b.DataContext is PlaylistCardViewModel c && c.Playlist.Id == playlist.Id &&
            ReferenceEquals(b.Command, c.OpenCommand));
        Wait(() => card.Bounds.Width > 0 && card.Bounds.Height > 0, "card layout");
        var point = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Wait(() => vm.CurrentPage is PlaylistViewModel && host.ActiveView is PlaylistView, "left click opens playlist");

        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.None);
        Check(!Route(Key.A).Handled && !Route(Key.F, KeyModifiers.Control | KeyModifiers.Shift).Handled,
            "plain input and non-exact shortcuts after left click");
        ((PlaylistViewModel)vm.CurrentPage!).FilterQuery = query;
        var box = SelectFilter("playlist");
        Check(!Route(Key.F, KeyModifiers.Control, box).Handled, "text input is not intercepted");

        var dialog = vm.DialogHost.ShowAsync<object>(new Border());
        Wait(() => vm.DialogHost.HasActiveDialog, "modal shown");
        Check(!Route(Key.F, KeyModifiers.Control).Handled, "modal does not steal focus");
        vm.DialogHost.CloseDialog();
        Wait(() => dialog.IsCompleted && !vm.DialogHost.HasActiveDialog && !vm.IsNavigationLocked, "modal closed");

        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.CommandParameter, "Queue"))?.Focus();
        vm.NavigateCommand.Execute("Queue");
        Wait(() => vm.CurrentPage is QueueViewModel && host.ActiveView is QueueView, "queue selected");
        Check(!Route(Key.F, KeyModifiers.Control).Handled, "empty queue does not intercept Ctrl+F");
        real.GetRequiredService<PlaybackEngine>().Enqueue(track); // Enqueue only; do not start playback.
        var queue = (QueueViewModel)vm.CurrentPage!;
        Wait(() => !queue.IsEmpty, "synthetic queue populated");
        queue.FilterQuery = query;
        SelectFilter("queue");
        Console.WriteLine("SHELL INPUT PASS");
        SearchSwitchSmoke.Verify(window, host, vm, database);

        KeyEventArgs Route(Key key, KeyModifiers modifiers = KeyModifiers.None, InputElement? source = null)
        {
            var e = new KeyEventArgs { Key = key, KeyModifiers = modifiers, RoutedEvent = InputElement.KeyDownEvent };
            (source ?? window).RaiseEvent(e);
            return e;
        }

        TextBox SelectFilter(string page)
        {
            var active = host.ActiveView!;
            Wait(() => active.GetVisualDescendants().OfType<FilterBar>().Any(b => b.IsEffectivelyVisible && b.FilterText == query),
                page + " filter materialized");
            var filter = active.GetVisualDescendants().OfType<FilterBar>().First(b => b.IsEffectivelyVisible);
            var input = filter.GetVisualDescendants().OfType<TextBox>().Single();
            Check(Route(Key.F, KeyModifiers.Control).Handled && ReferenceEquals(window.FocusManager?.GetFocusedElement(), input) &&
                Math.Abs(input.SelectionEnd - input.SelectionStart) == query.Length, page + " Ctrl+F focuses and selects the prior query");
            return input;
        }
    }

    internal static void Wait(Func<bool> ready, string condition)
    {
        for (int i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (ready()) return;
            Thread.Sleep(10);
        }
        throw new TimeoutException(condition);
    }

    private static void Check(bool value, string condition)
    {
        if (!value) throw new InvalidOperationException(condition);
        Console.WriteLine("PASS: " + condition);
    }
}
