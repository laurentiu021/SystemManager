// SysManager · MainWindow
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Serilog;
using SysManager.Helpers;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager;

public partial class MainWindow : Window
{
    private const int WM_NCACTIVATE = 0x0086;
    private const int WM_DESTROY = 0x0002;
    private const int WM_WTSSESSION_CHANGE = 0x02B1;

    // Whether the session is locked or disconnected, from the session notifications the window registers for.
    private readonly SessionPresence _session = new();

    private readonly ClosePreferenceService _closePreference = new();
    // Per-session: the "it's still running" hint is useful the first time the window
    // disappears, noise on every subsequent close within the same session.
    private bool _trayHintShown;

    public MainWindow()
    {
        InitializeComponent();

        // From here on, a UI fault is survivable: there is a window to go back to. Until this fires,
        // App.OnUi ends the process with a crash marker instead of handling the exception and leaving a
        // SysManager with no window, no tray icon, and the single-instance mutex still held (#2863).
        Loaded += (_, _) => App.MainWindowLoaded = true;

        // Ensure ViewModel disposal even if OnClosed is not called (e.g. app shutdown)
        if (Application.Current != null)
            Application.Current.Exit += OnApplicationExit;

        ToastService.Instance.ToastRequested += OnToastRequested;
        ToastService.Instance.DismissRequested += OnToastDismiss;

        // Closing to the tray calls Hide(), which does NOT deselect the open tab — so its poll loop
        // kept sampling once a second for as long as the PC stayed on. IsVisibleChanged is the right
        // hook rather than OnClosing: it also fires on Show(), and the tray's "Volume mixer" item
        // shows the window BEFORE it navigates, so the flag must already be true by then or that tab
        // would open paused.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is bool visible)
                ShowOnScreen(visible);
        };

        // When the Welcome screen goes, focus goes into the page it leaves on screen: System Health or Quick Cleanup
        // after the two buttons that open them, the Dashboard after "Just look around". The button that had focus is
        // gone, so without this focus fell back to the window and a keyboard user started again from the sidebar.
        // The screen also stops being visible when the window is hidden to the notification area while it is up,
        // which the view model's flag tells apart. Posted, so the page is enabled again before focus moves into it.
        WelcomeOverlay.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false && DataContext is MainWindowViewModel { Welcome.IsVisible: false })
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(
                    () => ContentHost.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))));
        };
    }

    private void OnToastRequested(string title, string detail)
    {
        ToastTitle.Text = title;
        ToastDetail.Text = detail;
        ToastOverlay.Visibility = Visibility.Visible;
        // A toast shown again with the same words is news too, and its text did not change, so it is announced
        // here rather than left to the change.
        LiveRegion.Announce(ToastTitle);
        LiveRegion.Announce(ToastDetail);
        ToastOverlay.Opacity = 0;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200));
        ToastOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private void OnToastDismiss()
    {
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) => ToastOverlay.Visibility = Visibility.Collapsed;
        ToastOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private void DismissToast_Click(object sender, RoutedEventArgs e)
    {
        ToastService.Instance.Dismiss();
    }

    private void OnApplicationExit(object sender, ExitEventArgs e)
    {
        (DataContext as MainWindowViewModel)?.Dispose();
    }

    /// <summary>
    /// Pauses the open tab's poll loop while the window is minimized, and resumes it on restore.
    /// <para>Separate from the <c>IsVisibleChanged</c> hook in the constructor because WPF keeps
    /// <see cref="UIElement.IsVisible"/> true for a minimized window — so minimizing to the taskbar
    /// alone would not have triggered it.</para>
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        ShowOnScreen(IsVisible);
    }

    /// <summary>
    /// Tells the view model whether the window is on screen, which decides whether the open tab polls.
    /// </summary>
    /// <remarks>
    /// One condition for the three things that change it, so none can contradict another: the window shown or hidden
    /// (<paramref name="visible"/>), minimized or not, and the session locked or disconnected, where nobody can see
    /// the window however it stands (#2853).
    /// </remarks>
    private void ShowOnScreen(bool visible)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.IsWindowVisible = visible && WindowState != WindowState.Minimized && !_session.IsAway;
    }

    /// <summary>
    /// Logs the window's first frame: how long after the process started it was drawn, and at what priority (#2852).
    /// </summary>
    /// <remarks>
    /// WPF raises this once, after the first render. Both times are in UTC, since the process's start time reads as
    /// local time, which an autumn's repeated hour would put an hour out. A start time or priority Windows will not
    /// give is logged at Debug rather than left to fault the first frame.
    /// </remarks>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        try
        {
            using var self = Process.GetCurrentProcess();
            var sinceStart = DateTime.UtcNow - self.StartTime.ToUniversalTime();
            LogService.LogFirstFrame(Log.Logger, sinceStart, self.PriorityClass);
        }
        catch (Win32Exception ex) { Log.Debug("First frame not timed: {Error}", ex.Message); }
        catch (InvalidOperationException ex) { Log.Debug("First frame not timed: {Error}", ex.Message); }
    }

    /// <summary>
    /// Prevents the non-client area (title bar, borders) from visually
    /// dimming when the window loses focus.  This stops ModernWPF's
    /// chrome from graying-out buttons and other controls.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            // Before the window is first shown, so it never opens past the bottom of a short screen (#2704).
            FitToScreen(this, source.Handle);
            source.AddHook(WndProc);
            // WM_WTSSESSION_CHANGE for this session only, so a lock or a disconnect pauses the open tab (#2853).
            // A window that cannot register keeps polling as it did before, which is the cost of not knowing.
            if (!WTSRegisterSessionNotification(source.Handle, NotifyForThisSession))
                Log.Debug("Session notifications unavailable: error {Error}",
                    System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            ApplyTitleBarTheme(source.Handle, ThemeService.Instance.CurrentTheme.IsDark);
            // Re-apply on every switch: the OS title bar is not a WPF brush, so nothing else
            // repaints it. Unsubscribed in OnClosed.
            ThemeService.Instance.ThemeChanged += OnThemeChangedForTitleBar;
        }

        // Initialize tray icon after window handle is available. Pass a navigation callback so the
        // tray's "Volume mixer" shortcut can jump to that tab — the View layer legitimately knows
        // the shell view-model, keeping the tray service itself free of a ViewModels dependency.
        if (Application.Current is App app && app.TrayService != null)
            app.TrayService.Initialize(this, navId =>
            {
                if (DataContext is ViewModels.MainWindowViewModel vm) vm.NavigateTo(navId);
            });
    }

    private void OnThemeChangedForTitleBar()
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
            ApplyTitleBarTheme(source.Handle, ThemeService.Instance.CurrentTheme.IsDark);
    }

    /// <summary>
    /// Tells the OS whether to draw the title bar dark or light.
    /// <para>This used to pass a hardcoded 1 and run once at startup, so the title bar stayed dark
    /// for the life of the process — on any of the six light presets the app was a near-white window
    /// wearing a black title bar, the one piece of chrome the user could not theme. It is also the
    /// only surface left pinned to dark after every brush, chart paint and control template was
    /// migrated to invert per preset.</para>
    /// <para>The return value is intentionally discarded: the attribute is unsupported before
    /// Windows 10 1809, and failing to tint a title bar must never take the window down.</para>
    /// </summary>
    private static void ApplyTitleBarTheme(IntPtr hwnd, bool dark)
    {
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        int value = dark ? 1 : 0;   // 0 is the documented default (light)
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
    }

    [System.Runtime.InteropServices.LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>
    /// Fits <paramref name="window"/> to the work area of the screen it opens on, before it is first shown (#2704).
    /// </summary>
    /// <remarks>
    /// The window opened 1280 by 820 whatever the screen, so on a short one its bottom, with every tab's status line
    /// and its bottom row of buttons, was under the taskbar or off the screen. <see cref="WindowFit"/> decides where
    /// it goes; this reads the screen and moves the window there, in the screen's pixels. A window that fits stays
    /// where Windows put it. Nothing here throws: a screen that cannot be read leaves the window as it was.
    /// </remarks>
    internal static void FitToScreen(Window window, IntPtr hwnd)
    {
        if (WorkAreaOf(hwnd) is not { } work || BoundsOf(hwnd) is not { } bounds) return;

        var scale = System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX;
        var placement = WindowFit.Place(bounds, new Size(window.MinWidth * scale, window.MinHeight * scale), work);
        if (placement.Bounds is not { } fitted) return;

        window.MinWidth = placement.Minimum.Width / scale;
        window.MinHeight = placement.Minimum.Height / scale;
        window.Width = fitted.Width / scale;
        window.Height = fitted.Height / scale;
        SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(fitted.X), (int)Math.Round(fitted.Y), 0, 0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate);
        if (placement.Maximize) window.WindowState = WindowState.Maximized;
    }

    /// <summary>The work area of the screen <paramref name="hwnd"/> is on, in its pixels, or null if unreadable.</summary>
    internal static Rect? WorkAreaOf(IntPtr hwnd)
    {
        var screen = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref screen) ? screen.Work.ToRect() : null;
    }

    /// <summary>Where <paramref name="hwnd"/> is on the screen, in pixels, or null if unreadable.</summary>
    internal static Rect? BoundsOf(IntPtr hwnd) => GetWindowRect(hwnd, out var bounds) ? bounds.ToRect() : null;

    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    /// <summary>A rectangle in a screen's pixels, as Windows gives one.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ScreenRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    /// <summary>A screen's bounds and its work area, the part the taskbar does not cover.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public ScreenRect Bounds;
        public ScreenRect Work;
        public uint Flags;
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hwnd, out ScreenRect rect);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height,
        uint flags);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WTSSESSION_CHANGE)
        {
            if (_session.Apply((int)wParam))
                ShowOnScreen(IsVisible);
            return IntPtr.Zero;
        }

        // Windows wants the registration ended before the window is destroyed, and WM_DESTROY is still before.
        if (msg == WM_DESTROY)
        {
            WTSUnRegisterSessionNotification(hwnd);
            return IntPtr.Zero;
        }

        if (msg == WM_NCACTIVATE)
        {
            // Force the non-client area to always render as "active".
            // wParam = 1 means active, 0 means inactive.
            // By always passing TRUE we keep the chrome looking active.
            handled = true;
            return DefWindowProc(hwnd, msg, new IntPtr(1), lParam);
        }
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    // NOTIFY_FOR_THIS_SESSION: only the session SysManager runs in.
    private const int NotifyForThisSession = 0;

    [System.Runtime.InteropServices.LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(IntPtr hWnd, int flags);

    [System.Runtime.InteropServices.LibraryImport("wtsapi32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    /// <summary>Activate the flat Dashboard navigation button.</summary>
    private void SingleGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is NavItem item
            && DataContext is MainWindowViewModel vm)
            vm.SelectedNav = item;
    }

    /// <summary>Activate a tab inside an expanded navigation group.</summary>
    private void NavChild_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is NavItem item
            && DataContext is MainWindowViewModel vm)
            vm.SelectedNav = item;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closing used to hide to the tray unconditionally, because MinimizeToTray defaults
        // to true and was never surfaced anywhere. Pressing X therefore looked like it had
        // closed the app while it kept running, with no notice and no way to change it —
        // the worst outcome for a non-technical user, who then wonders why it is still there.
        //
        // Ask once, remember the answer, and honour it silently afterwards. The tray icon's
        // own Exit command still quits directly, since that intent is already unambiguous.

        // Closing the window is a way out of the Welcome screen too, so it is not shown again on the next launch. First,
        // ahead of every return below, because each of them is a close. It stays on screen: the question below can
        // still be cancelled, and then the window comes back as it was.
        (DataContext as MainWindowViewModel)?.Welcome.RememberSeen();

        // A programmatic exit has already decided. Application.Shutdown() force-closes windows with
        // ignoreCancel: true, which still calls this override — so without this early return, clicking
        // "Run as administrator" (or the tray's Exit) asked the user whether to keep running in the
        // notification area, and the modal held the single-instance mutex past the incoming elevated
        // instance's handover wait. Pressing X is now the only caller that can reach the prompt.
        if (App.ExitRequested)
        {
            base.OnClosing(e);
            return;
        }

        if (Application.Current is not App app || app.TrayService is null)
        {
            base.OnClosing(e);
            return;
        }

        var behavior = _closePreference.Load();
        CloseChoice? answer = null;
        if (behavior == CloseBehavior.Ask)
        {
            answer = DialogService.Instance.AskCloseOrMinimize(
                "SysManager can keep running in the notification area (the icons next to the "
                + "clock) so it continues watching your system, or it can close completely.\n\n"
                + "Yes — keep it running in the notification area\n"
                + "No — close SysManager\n"
                + "Cancel — go back\n\n"
                + "This choice is remembered. You can right-click the notification-area icon "
                + "to reopen the window or exit at any time.",
                "Close SysManager?");

            // Cancel saves nothing — the user has not chosen a behaviour, so they must be asked again.
            // Expressed as a nullable rather than an early return so the save rule sits next to the
            // resolve rule and both are unit-testable.
            if (CloseDecision.PreferenceToSave(answer.Value) is { } chosen)
                _closePreference.Save(chosen);
        }

        switch (CloseDecision.Resolve(behavior, answer))
        {
            case CloseAction.KeepOpen:
                e.Cancel = true;
                return;

            case CloseAction.HideToTray:
                e.Cancel = true;
                TrayIconService.HideWindow(this);
                // Say where the window went the first time it happens. Without this the window
                // simply vanishes, which reads as a crash rather than as running in the tray.
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    ToastService.Instance.Show(
                        "SysManager is still running",
                        "Find it next to the clock. Right-click the icon to reopen or exit.");
                }
                return;

            default:
                // Closing the window is NOT enough to end the process: App sets
                // ShutdownMode.OnExplicitShutdown so SysManager can live in the notification area,
                // which means WPF never exits on its own when the last window closes. Every other exit
                // path calls Shutdown (the tray's Exit item, every RelaunchAsAdmin handler) — this one
                // fell through to base.OnClosing and left the process running with no window AND no
                // tray icon, because the icon is disposed in App.OnExit, which nothing had triggered.
                // The single-instance mutex stayed held too, so the next launch handed itself over to
                // an invisible instance and quit; and because the answer above is REMEMBERED, that
                // repeated on every launch until the user found it in Task Manager.
                //
                // Exiting cancels whatever SysManager is still doing, so ask first when something is
                // (#2499). Declining keeps the window open, exactly as Cancel on the prompt above does.
                if (!Helpers.QuitGuard.ConfirmStoppingActiveWork("Close SysManager", "Close anyway?"))
                {
                    e.Cancel = true;
                    return;
                }
                App.RequestShutdown();
                base.OnClosing(e);
                return;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // ThemeService is a singleton that outlives the window, so a surviving subscription would
        // keep this instance alive and fire against a dead handle on the next theme switch.
        ThemeService.Instance.ThemeChanged -= OnThemeChangedForTitleBar;
        // The same for the toast service and the application's Exit, which the constructor subscribes to. The app
        // closes this window only on its way out, but a window that a test builds and closes (SidebarRowFitTests)
        // would otherwise stay alive for the rest of the run and take every later toast.
        ToastService.Instance.ToastRequested -= OnToastRequested;
        ToastService.Instance.DismissRequested -= OnToastDismiss;
        if (Application.Current != null)
            Application.Current.Exit -= OnApplicationExit;
        (DataContext as MainWindowViewModel)?.Dispose();
        base.OnClosed(e);
    }

    private void ThemeBtn_Click(object sender, RoutedEventArgs e) => ToggleThemePopup();

    /// <summary>
    /// The help chip opens the About tab, which is where every support route already lives.
    /// </summary>
    /// <remarks>
    /// Routed through <see cref="MainWindowViewModel.ShellAcceleratorCommand"/> with <c>Key.F1</c> rather
    /// than executing <c>OpenAboutTabCommand</c> directly, so the chip and the key cannot come to mean two
    /// different things. One of them going stale after a rename is otherwise invisible until someone tries
    /// the one nobody tested.
    /// </remarks>
    private void OpenHelp()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        vm.ShellAcceleratorCommand(Key.F1)?.Execute(null);
    }

    private void HelpBtn_Click(object sender, RoutedEventArgs e) => OpenHelp();

    private void ToggleThemePopup()
    {
        if (ThemePopupHost.Child is null)
        {
            var popup = new Views.ThemePopup();
            // Escape is handled on the CHILD, not on the Popup. With AllowsTransparency the popup lives
            // in its own PresentationSource, so key events route through the child's tree; a handler on
            // the Popup element itself never sees them.
            popup.PreviewKeyDown += ThemePopup_PreviewKeyDown;
            ThemePopupHost.Child = popup;
        }

        ThemePopupHost.IsOpen = !ThemePopupHost.IsOpen;
    }

    // Focus is moved on Opened rather than straight after setting IsOpen: at that point the child has
    // been realised, so there is something focusable to move to.
    private void ThemePopupHost_Opened(object sender, EventArgs e) =>
        ThemePopupHost.Child?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    // Covers both exits — Escape below and the outside click StaysOpen="False" already handles. Without
    // it, focus is left on a panel that no longer exists and the next Tab restarts from the top of the
    // window. Selecting a preset does NOT close the popup, so this does not fight trying several themes.
    private void ThemePopupHost_Closed(object sender, EventArgs e) => ThemeBtn.Focus();

    /// <summary>
    /// Escape stops whatever the open tab is doing; F5 makes it look again; F1 opens the help tab.
    /// </summary>
    /// <remarks>
    /// Bubbling <c>KeyDown</c>, deliberately not <c>PreviewKeyDown</c>. A ComboBox closing its dropdown
    /// and a TextBox reverting an edit both consume Escape and both come first; this only ever sees the
    /// key nothing else wanted. The theme popup is likewise unaffected — it handles Escape on its own
    /// child and marks it handled.
    /// <para>Nothing happens unless the tab returns a command, which its view model does only while it
    /// has something running. Cancelling is always the safe direction — every cancel path here is a
    /// CancellationToken the services already honour — so unlike a destructive action this is a
    /// legitimate thing for a bare keypress to do.</para>
    /// <para><c>IsContentCreated</c> is checked so this cannot construct a view model as a side effect of
    /// a keypress. In practice the selected tab is always materialised; relying on that rather than
    /// asserting it is how a lazy graph gets built by accident.</para>
    /// <para><b>F5</b> runs the tab's <see cref="ViewModelBase.RefreshOnF5"/>, which every tab with
    /// something to re-read names for itself. <c>CanExecute</c> is consulted first, so pressing it during
    /// a refresh that gates itself does nothing rather than starting a second one. Bubbling like Escape,
    /// so a control that wants F5 gets it first — and unlike Escape, F5 is not something a TextBox or
    /// ComboBox consumes, which is why it needs no busy gate to stay out of the way.</para>
    /// <para><b>F1</b> opens About, and is checked BEFORE the per-tab lookup because that lookup returns
    /// null for a tab that has not been built — which would have left the help key silent on the first
    /// frame, exactly when someone is most likely to reach for it. It is the one accelerator here that does
    /// not ask the open tab anything, which is why it goes through
    /// <see cref="MainWindowViewModel.ShellAcceleratorCommand"/> rather than
    /// <see cref="MainWindowViewModel.AcceleratorCommand"/>.</para>
    /// <para>All three keys are read-only in effect: F5 re-reads, Escape cancels, F1 navigates. Nothing
    /// that cleans, deletes, applies or kills is reachable from a bare keypress, which is what makes an
    /// accelerator with no confirmation dialog behind it acceptable at all. What a re-read can lose is a change
    /// not applied yet, and the four tabs that keep those ask before they read again (#2734).</para>
    /// </remarks>
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        // While the Welcome screen is up it answers Escape and nothing else does: F1 would open About, F5 refresh the
        // Dashboard and Ctrl+F reach for a filter box, all behind a screen that covers them. No other key is marked
        // handled, so Tab still moves between its buttons.
        if (DataContext is MainWindowViewModel { Welcome: { IsVisible: true } welcome })
        {
            if (welcome.KeyCommand(e.Key) is { } welcomeCommand)
            {
                welcomeCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key is Key.F && Keyboard.Modifiers is ModifierKeys.Control)
        {
            FocusTheFilterBox(e);
            return;
        }

        // Shell-level keys first, and F1 is checked before the per-tab lookup on purpose: that lookup
        // returns null for a tab that has not been built, which would have left the help key silent on
        // the first frame — exactly when someone is most likely to reach for it.
        if (DataContext is MainWindowViewModel shell
            && shell.ShellAcceleratorCommand(e.Key) is { } shellCommand)
        {
            shellCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.Escape or Key.F5)) return;
        if (DataContext is not MainWindowViewModel vm) return;
        if (MainWindowViewModel.AcceleratorCommand(vm.SelectedNav, e.Key) is not { } command) return;

        // CanExecute is consulted for F5 and deliberately NOT for Escape. RefreshOnF5 returns its command
        // unconditionally, so this is the only thing standing between a held-down F5 and a second
        // concurrent scan. EscapeCancel already returns null unless the tab has something running, and
        // adding a CanExecute check there would change a path this work is not about: a Cancel command
        // that reported false while busy would silently stop answering Escape.
        if (e.Key is Key.F5 && !command.CanExecute(null)) return;

        // F5 runs the tab's command with what the focused box shows, not what it held before the edit (#3272).
        if (e.Key is Key.F5) PendingEdit.Commit(Keyboard.FocusedElement);
        command.Execute(null);
        e.Handled = true;
    }

    /// <summary>
    /// Ctrl+F puts the caret in the open tab's filter box, and selects what is already there.
    /// </summary>
    /// <remarks>
    /// <c>SelectAll</c> so a second Ctrl+F replaces the previous search rather than appending to it, which
    /// is what the same key does in a browser and an editor.
    /// <para>Only marked handled when a box was actually found. On the many tabs that filter nothing the
    /// keypress is left alone, so a control that wants Ctrl+F for itself still gets it — and nothing has to
    /// maintain a list of which tabs those are.</para>
    /// <para><c>ContentHost</c> is the element the shell binds the live tab into, so the search starts at
    /// the open tab and cannot reach a filter box on a tab that is not on screen.</para>
    /// </remarks>
    private void FocusTheFilterBox(KeyEventArgs e)
    {
        if (Helpers.FilterBoxes.FindIn(ContentHost) is not { } box) return;

        box.Focus();
        box.SelectAll();
        e.Handled = true;
    }

    private void ThemePopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Escape) return;

        ThemePopupHost.IsOpen = false;
        e.Handled = true;
    }
}
