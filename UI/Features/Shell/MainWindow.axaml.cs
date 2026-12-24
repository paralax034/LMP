using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using LMP.UI.Controls;
using LMP.UI.Features.Playlist;
using LMP.UI.Features.Queue;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.Features.Shell;

/// <summary>
/// Main application window.
/// </summary>
public partial class MainWindow : Window
{
    #region Constants

    /// <summary>
    /// Minimum interval between window toggles from the tray (ms).
    /// On Windows, debouncing is handled in <see cref="TrayManager.TryInvokeToggle"/>.
    /// On non-Windows — in <see cref="ToggleTrayWindow"/>.
    /// </summary>
    public const int ToggleCooldownMs = 1000;

    #endregion

    #region Fields — Window State

    /// <summary>Window is minimized to the system tray (Hard Suspend).</summary>
    private volatile bool _isInTray;

    /// <summary>Window is minimized to the taskbar (Soft Suspend).</summary>
    private volatile bool _isMinimized;

    /// <summary>Forced close (bypassing the confirmation dialog).</summary>
    private bool _forceClose;

    #endregion

    #region Fields — Services

    private PlaybackController? _playerControl;
    private MediaTransportCoordinator? _mediaTransport;
    private readonly LibraryService? _library;
    private readonly Grid? _rootGrid;

    #endregion

    #region Constructor & Initialization

    public MainWindow()
    {
        InitializeComponent(loadXaml: true);

        _rootGrid = this.FindControl<Grid>("RootGrid");
        if (_rootGrid != null)
            MousePositionHelper.Attach(_rootGrid);

        try { _library = AppEntry.Services.GetRequiredService<LibraryService>(); }
        catch (Exception ex) { Log.Warn($"[Window] LibraryService not available: {ex.Message}"); }

        InitializeChrome();
        InitializeLifecycle();
        SetupTrayIcon();
        InitializeMediaTransport();
        InitializeCopyHint();

        SingleInstanceGuard.RegisterActivationCallback(() =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(BringToFront);
        });
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control ||
            DataContext is not MainWindowViewModel vm || vm.IsNavigationLocked || vm.DialogHost.HasActiveDialog)
            return;

        var activeView = PageHost?.ActiveView;
        if (activeView is not (PlaylistView or QueueView)) return;

        var source = e.Source as Visual;
        var focused = FocusManager?.GetFocusedElement() as Visual;
        if (IsEditingOrMenu(source) || (!ReferenceEquals(source, focused) && IsEditingOrMenu(focused)))
            return;

        if (activeView is QueueView queue)
        {
            e.Handled = queue.TryOpenSearch();
            return;
        }

        // Both liked and regular playlist headers instantiate the same DataTemplate; only focus a visible filter.
        foreach (var visual in activeView.GetVisualDescendants())
        {
            if (visual is not FilterBar filter || !filter.TryFocusQuery()) continue;
            e.Handled = true;
            return;
        }
    }

    private static bool IsEditingOrMenu(Visual? visual)
    {
        for (; visual != null; visual = visual.GetVisualParent())
        {
            if (visual is TextBox or MenuItem) return true;
        }
        return false;
    }

    #endregion

    #region Window Activation & Restore

    public void BringToFront()
    {
        if (_isInTray)
        {
            RestoreFromTray();
        }
        else
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            if (!IsVisible)
                Show();

            Activate();
        }

        if (OperatingSystem.IsWindows())
        {
            var handle = TryGetPlatformHandle();
            if (handle != null && handle.Handle != IntPtr.Zero)
            {
                SetForegroundWindow(handle.Handle);
            }
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    #endregion

    #region Cleanup

    private void InitializeMediaTransport()
    {
        _mediaTransport = AppEntry.Services.GetService<MediaTransportCoordinator>();
        if (_mediaTransport == null) return;

        var handle = TryGetPlatformHandle();
        if (handle != null && handle.Handle != IntPtr.Zero)
            _mediaTransport.AttachWindow(handle.Handle);
        else
            Opened += OnWindowOpenedAttachMediaTransport;
    }

    private void OnWindowOpenedAttachMediaTransport(object? sender, EventArgs e)
    {
        Opened -= OnWindowOpenedAttachMediaTransport;
        var handle = TryGetPlatformHandle();
        if (handle != null && handle.Handle != IntPtr.Zero)
            _mediaTransport?.AttachWindow(handle.Handle);
    }

    private void DetachMediaTransport()
    {
        Opened -= OnWindowOpenedAttachMediaTransport;
        _mediaTransport?.DetachWindow();
    }

    protected override void OnClosed(EventArgs e)
    {
        SingleInstanceGuard.RegisterActivationCallback(null);

        DetachMediaTransport();
        CleanupLifecycle();
        CleanupTray();
        CleanupCopyHint();

        base.OnClosed(e);
    }

    #endregion
}