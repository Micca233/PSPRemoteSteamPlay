namespace PspRemote.Host;

/// <summary>
/// The notification-area icon. It keeps the program alive while the main window is closed, reopens the window and
/// quits. All settings live in <see cref="MainForm"/>.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly HostConfig _config;
    private readonly HostLog _log;
    private readonly HostRuntime _runtime;
    private readonly bool _noPad;
    private readonly bool _startHidden;
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _icon;
    private readonly Icon _idleIcon = TrayIcon.Create(connected: false);
    private readonly Icon _connectedIcon = TrayIcon.Create(connected: true);
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _status = new() { Enabled = false };
    private readonly ToolStripMenuItem _open;
    private readonly ToolStripMenuItem _quit;
    private readonly HostActions _actions;
    private MainForm _window;
    private readonly RegisteredWaitHandle _showRequests;

    /// <param name="startHidden">Started with Windows: stay in the tray until the user opens the window.</param>
    /// <param name="showRequest">Set by a second launch of the program: bring the window to the front.</param>
    public TrayApp(HostConfig config, HostLog log, HostRuntime runtime, string ffmpegPath, bool noPad, bool startHidden, EventWaitHandle showRequest)
    {
        _config = config;
        _log = log;
        _runtime = runtime;
        _noPad = noPad;
        _startHidden = startHidden && !config.IsNew;

        _open = new ToolStripMenuItem("", null, (_, _) => ShowWindow()) { Font = new Font(_menu.Font, FontStyle.Bold) };
        _quit = new ToolStripMenuItem("", null, (_, _) => Exit());
        _menu.Items.AddRange([_status, new ToolStripSeparator(), _open, new ToolStripSeparator(), _quit]);
        SetMenuTexts();
        // Creating the menu installed the WinForms synchronization context on this thread.
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _icon = new NotifyIcon { Icon = _idleIcon, ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

        _actions = new HostActions(config, log, runtime, ffmpegPath, noPad, Balloon);
        _window = CreateWindow();

        _runtime.StatusChanged += () => _ui.Post(_ => RefreshStatus(), null);
        _runtime.Notice += text => _ui.Post(_ => Balloon(text), null);
        _showRequests = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) => _ui.Post(_ => ShowWindow(), null), null, Timeout.Infinite, executeOnlyOnce: false);
        RefreshStatus();
        _ui.Post(_ => OnStarted(), null);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showRequests.Unregister(null);
            _window.PrepareExit();
            _window.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _idleIcon.Dispose();
            _connectedIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Runs once the message loop is up: firewall rule, driver warnings, then the window.</summary>
    private async void OnStarted()
    {
        if (!_startHidden) ShowWindow();
        if (_config.AutoStart)
        {
            try { AutoStart.Set(true); } catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        FirewallResult firewall = await Task.Run(() => FirewallHelper.EnsureRule(_log));
        if (firewall is FirewallResult.Declined or FirewallResult.Failed) Balloon(L.T("没有添加防火墙规则，PSP 可能搜不到主机。", "The firewall rule was not added; the PSP may not find this host."));
        if (!_runtime.PadAvailable && !_noPad) Balloon(L.T("没有 ViGEmBus 驱动，本次运行 PSP 的按键不会起作用。", "ViGEmBus driver missing: the PSP's buttons will not work this time."));
    }

    private MainForm CreateWindow() => new(_actions, Exit, Balloon, RecreateWindow);

    private void SetMenuTexts()
    {
        _open.Text = L.T("打开 PSPRemoteSteamPlay", "Open PSPRemoteSteamPlay");
        _quit.Text = L.T("退出", "Exit");
    }

    /// <summary>The interface language changed: build the window again in the new language, where the old one was.</summary>
    private void RecreateWindow()
    {
        MainForm old = _window;
        _window = CreateWindow();
        _window.StartPosition = FormStartPosition.Manual;
        _window.Bounds = old.Bounds;
        _window.WindowState = old.WindowState;
        _window.ShowPageOf(old);
        SetMenuTexts();
        RefreshStatus();
        _window.Show();
        old.PrepareExit();
        old.Close();
        old.Dispose();
    }

    private void ShowWindow()
    {
        if (!_window.Visible) _window.Show();
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
        _window.BringToFront();
    }

    private void Exit()
    {
        _window.PrepareExit();
        _window.Close();
        ExitThread();
    }

    private void Balloon(string text) => _icon.ShowBalloonTip(10000, HostConfig.AppName, text, ToolTipIcon.Info);

    private void RefreshStatus()
    {
        string status = _runtime.GetStatus();
        _status.Text = status;
        _icon.Icon = _runtime.Connected ? _connectedIcon : _idleIcon;
        string tip = $"{HostConfig.AppName} - {status}";
        _icon.Text = tip.Length <= 127 ? tip : tip[..127];
        _window.RefreshStatus();
    }
}
