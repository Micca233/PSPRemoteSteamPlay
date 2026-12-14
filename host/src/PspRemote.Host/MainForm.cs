namespace PspRemote.Host;

/// <summary>
/// The main window: a navigation column and one page of settings at a time. Closing it only hides it; the program
/// keeps running in the notification area until "Exit" (here or in the tray menu).
/// </summary>
internal sealed class MainForm : Form
{
    private readonly HostActions _actions;
    private readonly HostConfig _config;
    private readonly HostRuntime _runtime;
    private readonly Action _exit;
    private readonly Action<string> _notify;
    private readonly Action _languageChanged;
    private readonly Label _title = new() { AutoSize = true, Font = Theme.PageTitle, ForeColor = Theme.Text, Location = new Point(Theme.Px(28), Theme.Px(14)) };
    private readonly Label _subtitle = new() { AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, Location = new Point(Theme.Px(30), Theme.Px(52)) };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Window };
    private readonly FlowLayoutPanel _page = new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        BackColor = Theme.Window,
        Location = new Point(Theme.Px(PageMargin), Theme.Px(20)),
        Margin = Theme.Pad(0, 0, 0, 20),
    };
    private readonly List<NavButton> _nav = [];
    private readonly StatusLine _navStatus;
    private readonly (string Title, string Subtitle, Action Build)[] _pages;
    private StatusLine? _overviewStatus;
    private int _current;
    private WanMode? _wanView; // which way in the "Internet" page shows; starts at the configured one
    private bool _exiting, _toldAboutTray;

    private const int PageMargin = 28;

    /// <param name="exit">Quits the whole program.</param>
    /// <param name="notify">Shows a tray balloon.</param>
    /// <param name="languageChanged">The interface language was switched: the owner rebuilds this window.</param>
    public MainForm(HostActions actions, Action exit, Action<string> notify, Action languageChanged)
    {
        _actions = actions;
        _config = actions.Config;
        _runtime = actions.Runtime;
        _exit = exit;
        _notify = notify;
        _languageChanged = languageChanged;
        _pages =
        [
            (L.T("概览", "Overview"), L.T("连接状态，以及第一次使用要做的事", "Connection state, and what to do the first time"), BuildOverview),
            (L.T("画面", "Picture"), L.T("画质、虚拟显示器和采集哪块屏幕", "Quality, virtual monitor and which screen to capture"), BuildPicture),
            (L.T("声音", "Sound"), L.T("PSP 的声音从哪里来", "Where the PSP's sound comes from"), BuildSound),
            (L.T("手柄", "Controller"), L.T("PSP 的按键怎么变成电脑上的手柄", "How the PSP's buttons become a controller on the PC"), BuildPad),
            (L.T("经由互联网", "Internet"), L.T("PSP Go 在外面也能连回这台电脑", "Connect a PSP Go back to this PC from anywhere"), BuildInternet),
            (L.T("其它", "Other"), L.T("界面语言、开机自启、自检和诊断信息", "Language, start with Windows, self-test and diagnostics"), BuildOther),
        ];

        Text = HostConfig.AppName;
        Icon = TrayIcon.Create(connected: false);
        AutoScaleMode = AutoScaleMode.None; // sizes go through Theme.Px, fonts follow the DPI by themselves
        Font = Theme.Body;
        BackColor = Theme.Window;
        ClientSize = Theme.Sz(980, 680);
        MinimumSize = Theme.Sz(860, 580);
        StartPosition = FormStartPosition.CenterScreen;

        // Navigation column.
        var navColumn = new Panel { Dock = DockStyle.Left, Width = Theme.Px(210), BackColor = Theme.Nav };
        var brand = new Panel { Dock = DockStyle.Top, Height = Theme.Px(100), BackColor = Theme.Nav };
        brand.Paint += PaintBrand;
        var items = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Theme.Nav };
        for (int i = 0; i < _pages.Length; i++)
        {
            int index = i;
            var item = new NavButton(_pages[i].Title) { Dock = DockStyle.None, Width = Theme.Px(210), Margin = Padding.Empty };
            item.Click += (_, _) => ShowPage(index);
            _nav.Add(item);
            items.Controls.Add(item);
        }
        var statusBox = new Panel { Dock = DockStyle.Bottom, Height = Theme.Px(64), BackColor = Theme.Nav, Padding = Theme.Pad(20, 14, 12, 10) };
        _navStatus = new StatusLine("", Theme.Muted) { BackColor = Theme.Nav, Dock = DockStyle.Fill };
        foreach (Control c in _navStatus.Controls)
        {
            c.BackColor = Theme.Nav;
            c.ForeColor = Color.FromArgb(229, 231, 235);
        }
        statusBox.Controls.Add(_navStatus);
        navColumn.Controls.Add(items);
        navColumn.Controls.Add(statusBox);
        navColumn.Controls.Add(brand);

        // Page area: header, scrolling content, footer.
        var header = new Panel { Dock = DockStyle.Top, Height = Theme.Px(88), BackColor = Theme.Card };
        header.Paint += (_, e) => { using var pen = new Pen(Theme.Border); e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1); };
        header.Controls.Add(_title);
        header.Controls.Add(_subtitle);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = Theme.Px(58), BackColor = Theme.Card, Padding = Theme.Pad(PageMargin, 0, 16, 0) };
        footer.Paint += (_, e) => { using var pen = new Pen(Theme.Border); e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0); };
        var hint = new Label
        {
            Text = L.T("关闭窗口后，程序会继续在屏幕右下角的托盘里运行。", "After you close this window, the program keeps running in the notification area."),
            ForeColor = Theme.Muted,
            Font = Theme.Small,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = Theme.Pad(0, 20, 0, 0),
        };
        var footerButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Theme.Card,
            Padding = Theme.Pad(0, 12, 0, 0),
        };
        footerButtons.Controls.Add(new ActionButton(L.T("最小化到托盘", "Minimize to tray"), Hide, primary: true));
        footerButtons.Controls.Add(new ActionButton(L.T("退出程序", "Exit"), ConfirmExit));
        var hintBox = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Card };
        hintBox.Controls.Add(hint);
        footer.Controls.Add(hintBox);
        footer.Controls.Add(footerButtons);

        _content.Controls.Add(_page);
        _content.ClientSizeChanged += (_, _) => LayoutCards();

        var main = new Panel { Dock = DockStyle.Fill };
        main.Controls.Add(_content);
        main.Controls.Add(footer);
        main.Controls.Add(header);
        Controls.Add(main);
        Controls.Add(navColumn);

        RefreshStatus();
        ShowPage(0);
    }

    /// <summary>Called by the tray when the connection state changes.</summary>
    public void RefreshStatus()
    {
        string status = _runtime.GetStatus();
        Color dot = _runtime.Connected ? Theme.Good : Color.FromArgb(156, 163, 175);
        _navStatus.Set(status, dot);
        if (_overviewStatus is { IsDisposed: false }) _overviewStatus.Set(status, _runtime.Connected ? Theme.Good : Theme.Muted);
        Icon? old = Icon;
        Icon = TrayIcon.Create(_runtime.Connected);
        old?.Dispose();
    }

    /// <summary>Opens the page <paramref name="other"/> shows (a rebuilt window replacing it).</summary>
    public void ShowPageOf(MainForm other) => ShowPage(other._current);

    /// <summary>After this, closing the window really closes it.</summary>
    public void PrepareExit() => _exiting = true;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            ShowPage(_current); // driver and Funnel states may have changed meanwhile
        }
        else if (!_exiting && !_toldAboutTray)
        {
            _toldAboutTray = true;
            _notify(L.T("程序还在运行，PSP 仍然可以连接。点托盘图标重新打开窗口，右键托盘图标可以退出。",
                "Still running; the PSP can still connect. Click the tray icon to reopen this window, right-click it to exit."));
        }
    }

    private void ConfirmExit()
    {
        string question = _runtime.Connected
            ? L.T("PSP 正在连接中，退出会断开它。确定退出 PSPRemoteSteamPlay 吗？", "A PSP is connected; exiting disconnects it. Exit PSPRemoteSteamPlay?")
            : L.T("退出后 PSP 将无法连接这台电脑。确定退出吗？", "After exiting, the PSP cannot connect to this PC. Exit?");
        if (MessageBox.Show(this, question, HostConfig.AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK) _exit();
    }

    // ---------------------------------------------------------------- page plumbing

    private void ShowPage(int index)
    {
        _current = index;
        for (int i = 0; i < _nav.Count; i++) _nav[i].Selected = i == index;
        _title.Text = _pages[index].Title;
        _subtitle.Text = _pages[index].Subtitle;
        _content.SuspendLayout();
        _page.SuspendLayout();
        foreach (Control c in _page.Controls.Cast<Control>().ToList()) c.Dispose();
        _page.Controls.Clear();
        _overviewStatus = null;
        _pages[index].Build();
        _page.ResumeLayout();
        LayoutCards();
        _content.ResumeLayout();
        // The cards settle their heights after this; scroll back to the top once they have.
        _content.AutoScrollPosition = Point.Empty;
        if (IsHandleCreated) BeginInvoke(() => _content.AutoScrollPosition = Point.Empty);
    }

    private void LayoutCards()
    {
        int margin = Theme.Px(PageMargin);
        int width = Math.Max(Theme.Px(400), _content.ClientSize.Width - 2 * margin);
        _page.Location = new Point(margin + _content.AutoScrollPosition.X, _page.Location.Y);
        foreach (Control c in _page.Controls) c.Width = width;
    }

    private void Add(Card card) => _page.Controls.Add(card);

    /// <summary>Runs an action that shows its own dialogs, then redraws the page with the new state.</summary>
    private async void Run(ActionButton? button, Func<Task> action)
    {
        if (button is not null) button.Enabled = false;
        try
        {
            await action();
        }
        finally
        {
            if (!IsDisposed && Visible) ShowPage(_current);
        }
    }

    private void PaintBrand(object? sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        int left = Theme.Px(20), top = Theme.Px(30), logo = Theme.Px(32);
        using (Icon icon = TrayIcon.Create(connected: false))
            g.DrawIcon(icon, new Rectangle(left, top, logo, logo));
        int textX = left + logo + Theme.Px(10);
        Size line = TextRenderer.MeasureText("PSPRemote", Theme.Brand);
        int textY = top + logo / 2 - line.Height;
        TextRenderer.DrawText(g, "PSPRemote", Theme.Brand, new Point(textX, textY), Color.White);
        TextRenderer.DrawText(g, "SteamPlay", Theme.Brand, new Point(textX, textY + line.Height), Color.FromArgb(147, 197, 253));
        TextRenderer.DrawText(g, "v" + Version, Theme.Small, new Point(textX, textY + 2 * line.Height + Theme.Px(2)), Color.FromArgb(107, 114, 128));
    }

    private static string Version => typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "";

    // ---------------------------------------------------------------- pages

    private void BuildOverview()
    {
        var status = new Card(L.T("当前状态", "Status"));
        _overviewStatus = status.AddStatus(_runtime.GetStatus(), _runtime.Connected ? Theme.Good : Theme.Muted);
        status.AddNote(L.T($"PSP 上看到的主机名：{_config.Nickname}　　主机 MAC：{_config.HostMac}", $"Host name on the PSP: {_config.Nickname}    Host MAC: {_config.HostMac}"));
        Add(status);

        var steps = new Card(L.T("第一次使用：三步连上 PSP", "First time: connect a PSP in three steps"));
        AddStep(steps, "1", L.T("导出配对文件", "Export the pairing files"),
            L.T("用 USB 线把 PSP 连到电脑（PSP 上选「USB 连接」），点下面的按钮，选择 PSP 的盘符。",
                "Connect the PSP with a USB cable (choose \"USB Connection\" on the PSP), click the button below and pick the PSP's drive."));
        AddStep(steps, "2", L.T("在 PSP 上运行一次 PSP Remote Pair 并按 ✕", "Run PSP Remote Pair once on the PSP and press ✕"),
            L.T("「游戏」→「Memory Stick」（PSP Go 选「主机内存」）里找到它，运行后按 ✕ 写入配对信息，看到 VERIFY OK 即可。",
                "Find it under \"Game\" → \"Memory Stick\" (\"System Storage\" on a PSP Go), run it and press ✕ to write the pairing; VERIFY OK means done."));
        AddStep(steps, "3", L.T("远程遥控里选「经由私人网络连接」", "In Remote Play, choose \"Via Private Network\""),
            L.T("PSP 的「网络」→「远程遥控」→「经由私人网络连接」，选家里路由器的连接。电脑上保持本程序运行。",
                "On the PSP: \"Network\" → \"Remote Play\" → \"Via Private Network\", then your home Wi-Fi. Keep this program running on the PC."));
        steps.AddButtons(new ActionButton(L.T("导出 PSP 配对文件…", "Export PSP pairing files…"), () => _actions.ExportPairing(this), primary: true));
        Add(steps);

        var checks = new Card(L.T("准备情况", "Readiness"));
        checks.AddStatus(_runtime.PadAvailable ? L.T("手柄驱动 ViGEmBus：正常", "Controller driver ViGEmBus: OK")
                : L.T("手柄驱动 ViGEmBus：没有。PSP 的按键不起作用；重新启动本程序时会提示安装", "Controller driver ViGEmBus: missing. PSP buttons will not work; restart this program to be offered the install"),
            _runtime.PadAvailable ? Theme.Good : Theme.Bad);
        string probe = VirtualDisplay.Probe();
        bool display = probe == "ok";
        checks.AddStatus(display ? L.T("虚拟显示器驱动：已安装", "Virtual monitor driver: installed")
            : probe == "not installed" ? L.T("虚拟显示器驱动：未安装（连接时直接采集你的显示器）", "Virtual monitor driver: not installed (your own monitor is captured)")
            : L.T($"虚拟显示器驱动：不可用（{probe}）", $"Virtual monitor driver: unavailable ({probe})"),
            display ? Theme.Good : Theme.Warn);
        bool speaker = SessionSpeaker.FindDeviceId() is not null;
        checks.AddStatus(speaker ? L.T("虚拟扬声器：已安装", "Virtual speaker: installed")
            : L.T("虚拟扬声器：未安装（连接时电脑和 PSP 同时出声）", "Virtual speaker: not installed (sound plays on both the PC and the PSP)"), speaker ? Theme.Good : Theme.Warn);
        var buttons = new List<ActionButton>();
        if (!display && VirtualDisplayDriver.Bundled)
            buttons.Add(Button(L.T("安装虚拟显示器驱动…", "Install virtual monitor driver…"), b => Run(b, () => _actions.RunDisplayDriverCommandAsync(this, install: true))));
        if (!speaker && VirtualSpeakerDriver.Installable)
            buttons.Add(Button(L.T("安装虚拟扬声器…", "Install virtual speaker…"), b => Run(b, () => _actions.InstallVirtualSpeakerAsync(this))));
        buttons.Add(Button(L.T("运行自检", "Run self-test"), b => Run(b, () => _actions.RunSelfTestAsync(this))));
        checks.AddButtons([.. buttons]);
        Add(checks);
    }

    private static void AddStep(Card card, string number, string title, string text)
    {
        card.Add(new Label { Text = $"{number}  {title}", Font = Theme.Strong, ForeColor = Theme.Text, AutoSize = true, Margin = Theme.Pad(0, 8, 0, 0) });
        var note = card.AddNote(text);
        note.Margin = Theme.Pad(22, 2, 0, 4);
    }

    private void BuildPicture()
    {
        var quality = new Card(L.T("画质", "Quality"), L.T("码率越高画面越清楚，但需要更稳定的无线网络。", "A higher bitrate looks sharper but needs a steadier Wi-Fi link."));
        quality.AddChoice(L.T("码率上限", "Max bitrate"), HostActions.QualityChoicesKbps.Select(k => (k switch
            {
                512 => L.T("流畅 512k", "Smooth 512k"),
                768 => L.T("均衡 768k", "Balanced 768k"),
                _ => L.T($"清晰 {k}k", $"Sharp {k}k"),
            }, k)),
            _config.MaxBitrateKbps, _actions.SetQuality);
        quality.AddToggle(L.T("网络跟不上时自动降低画质（推荐）", "Lower the quality when the network cannot keep up (recommended)"), _config.AdaptiveBitrate,
            on => { _actions.SetAdaptiveBitrate(on); return true; });
        quality.AddToggle(L.T("低延迟模式：画面不等声音（推荐）", "Low latency: the picture does not wait for the sound (recommended)"), _config.LowLatency,
            on => { _actions.SetLowLatency(on); return true; }, L.T("从下次连接开始生效。", "Takes effect from the next connection."));
        Add(quality);

        DisplayConfig display = _config.Display;
        string probe = VirtualDisplay.Probe();
        bool installed = probe == "ok";
        var virtualCard = new Card(L.T("虚拟显示器", "Virtual monitor"),
            L.T("连接时给 Windows 临时加一块和 PSP 屏幕比例相同的显示器，Steam 大屏幕和游戏开在它上面；你自己的显示器、分辨率和窗口都不动。断开后自动移除。",
                "While a PSP is connected, Windows gets a temporary monitor with the PSP's aspect ratio; Steam Big Picture and games open there, and your own monitors, resolutions and windows stay untouched. It is removed on disconnect."));
        virtualCard.AddToggle(L.T("连接时添加虚拟显示器", "Add a virtual monitor while connected"), display.Virtual,
            on => { _actions.UpdateDisplay(d => d.Virtual = on, $"virtual monitor {(on ? "on" : "off")}"); return true; });
        virtualCard.AddStatus(installed ? L.T("驱动：已安装（SudoVDA）", "Driver: installed (SudoVDA)")
            : probe == "not installed" ? L.T("驱动：未安装，连接时会直接采集下面选的显示器", "Driver: not installed; the monitor chosen below is captured instead")
            : L.T($"驱动：不可用（{probe}）", $"Driver: unavailable ({probe})"), installed ? Theme.Good : Theme.Warn);
        virtualCard.AddChoice(L.T("分辨率", "Resolution"), DisplayConfig.Presets.Select(p => (p.Width == 960
                ? L.T($"{p.Width}×{p.Height}（PSP 的 2 倍，字最清楚）", $"{p.Width}×{p.Height} (2× the PSP, sharpest text)")
                : $"{p.Width}×{p.Height}", p)),
            (display.Width, display.Height), p => _actions.UpdateDisplay(d => (d.Width, d.Height) = p, $"virtual monitor size {p.Width}×{p.Height}"));
        virtualCard.AddToggle(L.T("把 Steam 启动的游戏窗口移到虚拟显示器", "Move game windows started by Steam to the virtual monitor"), display.MoveGameWindows,
            on => { _actions.UpdateDisplay(d => d.MoveGameWindows = on, $"move game windows {(on ? "on" : "off")}"); return true; });
        virtualCard.AddToggle(L.T("连接期间设为主显示器", "Make it the main display while connected"), display.MakePrimary,
            on => { _actions.UpdateDisplay(d => d.MakePrimary = on, $"make primary {(on ? "on" : "off")}"); return true; },
            L.T("独占全屏的游戏也会开在虚拟显示器上；代价是连接期间新开的窗口和开始菜单也出现在那里。",
                "Exclusive-fullscreen games then open on the virtual monitor too; the catch is that new windows and the Start menu also appear there while connected."));
        if (!VirtualDisplayDriver.Bundled)
            virtualCard.AddNote(L.T("发布包里缺少 drivers\\sudovda，无法在这里安装驱动。", "drivers\\sudovda is missing from this package, so the driver cannot be installed here."), Theme.Warn);
        else if (installed)
            virtualCard.AddButtons(Button(L.T("卸载虚拟显示器驱动…", "Uninstall virtual monitor driver…"), b => Run(b, () => _actions.RunDisplayDriverCommandAsync(this, install: false))));
        else
            virtualCard.AddButtons(Button(L.T("安装虚拟显示器驱动…", "Install virtual monitor driver…"), b => Run(b, () => _actions.RunDisplayDriverCommandAsync(this, install: true)), primary: true));
        Add(virtualCard);

        var monitor = new Card(L.T("采集哪块显示器", "Monitor to capture"), L.T("没有虚拟显示器时，PSP 上看到的是这块显示器的画面。", "Without a virtual monitor, the PSP shows this monitor."));
        var combo = monitor.Add(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Theme.Px(320), Margin = Theme.Pad(0, 4, 0, 4) });
        Screen[] screens = Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
            combo.Items.Add($"{i}: {screens[i].Bounds.Width}×{screens[i].Bounds.Height}{(screens[i].Primary ? L.T("（主显示器）", " (main display)") : "")}");
        if (_config.MonitorIndex >= screens.Length) combo.Items.Add(L.T($"{_config.MonitorIndex}：未连接", $"{_config.MonitorIndex}: not connected"));
        combo.SelectedIndex = Math.Min(_config.MonitorIndex, combo.Items.Count - 1);
        combo.SelectedIndexChanged += (_, _) => { if (combo.SelectedIndex < screens.Length) _actions.SetMonitor(combo.SelectedIndex); };
        Add(monitor);

        var steam = new Card("Steam");
        steam.AddToggle(L.T("连接时打开 Steam 大屏幕模式", "Open Steam Big Picture when a PSP connects"), _config.LaunchBigPicture, on => { _actions.SetBigPicture(on); return true; });
        Add(steam);
    }

    private void BuildSound()
    {
        bool installed = SessionSpeaker.FindDeviceId() is not null;
        var speaker = new Card(L.T("声音只送到 PSP", "Sound only on the PSP"),
            L.T("连接期间把 Windows 的默认播放设备换成虚拟扬声器，游戏和 Steam 的声音都进它再送到 PSP；电脑自己的扬声器不出声，电脑的音量和静音也不影响 PSP。断开后改回原来的设备。",
                "While connected, Windows' default playback device becomes a virtual speaker that feeds the PSP; the PC's own speakers stay silent, and the PC's volume and mute do not affect the PSP. The original device comes back on disconnect."));
        speaker.AddToggle(L.T("连接期间使用虚拟扬声器", "Use the virtual speaker while connected"), _config.VirtualSpeaker,
            on => { _actions.SetVirtualSpeaker(on); return true; }, L.T("从下次连接开始生效。", "Takes effect from the next connection."));
        speaker.AddStatus(installed ? L.T($"虚拟扬声器：已安装（{SessionSpeaker.DeviceName}）", $"Virtual speaker: installed ({SessionSpeaker.DeviceName})")
                : L.T("虚拟扬声器：未安装，连接时采集电脑自己的扬声器", "Virtual speaker: not installed; the PC's own speakers are captured"),
            installed ? Theme.Good : Theme.Warn);
        if (!installed)
        {
            if (VirtualSpeakerDriver.Installable)
                speaker.AddButtons(Button(L.T("安装虚拟扬声器…", "Install virtual speaker…"), b => Run(b, () => _actions.InstallVirtualSpeakerAsync(this)), primary: true));
            else
                speaker.AddNote(L.T("找不到 Steam 自带的虚拟扬声器驱动：需要先安装 Steam。", "Steam's virtual speaker driver was not found: install Steam first."), Theme.Warn);
        }
        Add(speaker);

        var compat = new Card(L.T("排查用", "Troubleshooting"));
        compat.AddToggle(L.T("声音按旧版方式发送（ffmpeg 编码）", "Send sound the old way (ffmpeg encoder)"), _config.Compat.AudioViaFfmpeg,
            on => { _actions.SetAudioViaFfmpeg(on); return true; },
            L.T("只在声音异常、需要对比时打开；它比默认方式延迟大。", "Only for comparing when the sound is wrong; it has more delay than the default."));
        Add(compat);
    }

    private void BuildPad()
    {
        var type = new Card(L.T("虚拟手柄", "Virtual controller"), L.T("PSP 连上时，电脑上会出现一只虚拟手柄。", "While a PSP is connected, a virtual controller appears on the PC."));
        type.AddChoice(L.T("类型", "Type"), [(L.T("DualShock 4（Steam 里显示 PlayStation 按键）", "DualShock 4 (Steam shows PlayStation buttons)"), PadType.DualShock4), ("Xbox 360", PadType.Xbox360)],
            _config.Pad.Type, _actions.SetPadType);
        type.AddNote(L.T("从下次连接开始生效。游戏不认 PS4 手柄时选 Xbox 360。", "Takes effect from the next connection. Pick Xbox 360 if a game ignores the PS4 controller."));
        Add(type);

        var buttons = new Card(L.T("按键", "Buttons"));
        buttons.AddToggle(L.T("○ 确认、✕ 取消（对调 ✕ 和 ○）", "○ confirms, ✕ cancels (swap ✕ and ○)"), _config.Pad.CircleConfirms, on => { _actions.SetCircleConfirms(on); return true; });
        buttons.AddToggle(L.T("SELECT 组合键层", "SELECT shift layer"), _config.ShiftLayer, on => { _actions.SetShiftLayer(on); return true; },
            L.T("按住 SELECT 时其它按键换成另一组映射，用来按出 PSP 上没有的键（使用说明第 5 节）。",
                "While SELECT is held, the other buttons use a second mapping, for buttons the PSP does not have (user guide section 5)."));
        buttons.AddButtons(new ActionButton(L.T("按键映射…", "Button mapping…"), () => _actions.EditPadMapping(this)));
        Add(buttons);
    }

    private void BuildInternet()
    {
        WanMode view = _wanView ?? _config.Wan.Mode;
        var choice = new Card(L.T("在外面玩：经由互联网连接", "Play away from home: Via Internet"),
            L.T("PSP Go（系统 6.60 + ARK-5）在外面连任意 Wi-Fi，直接点「经由互联网连接」就能连回这台电脑，不需要 PSN。先选一种把这台电脑接到公网的方式：",
                "A PSP Go (firmware 6.60 + ARK-5) on any Wi-Fi can connect back to this PC with \"Via Internet\", no PSN needed. First choose how this PC is reached from the internet:"));
        choice.AddChoice(null, [(L.T("Tailscale Funnel（推荐）", "Tailscale Funnel (recommended)"), WanMode.Funnel),
                (L.T("自己的服务器 / 端口转发", "Own server / port forwarding"), WanMode.SelfHosted)],
            view, chosen =>
            {
                _wanView = chosen;
                BeginInvoke(() => ShowPage(_current)); // not from inside the radio button's own event
            });
        string current = _config.Wan.Mode == WanMode.Funnel ? "Tailscale Funnel" : L.T("自己的服务器 / 端口转发", "own server / port forwarding");
        choice.AddNote(L.T("Tailscale Funnel：零配置，不需要自己的服务器和公网 IP，但要绕 Tailscale 的公共中继。\n" +
                           "自己的服务器 / 端口转发：有云服务器（frp、SSH 隧道）、内网穿透服务或家里的公网 IP 时用，选离你近的服务器延迟更低。\n" +
                           $"现在使用：{current}。换一种方式后，要用下面的按钮重新导入到 PSP 才生效。",
                           "Tailscale Funnel: no setup, no server or public IP needed, but traffic goes through Tailscale's public relay.\n" +
                           "Own server / port forwarding: for a cloud server (frp, SSH tunnel), a TCP tunnel service or a public IP at home; a server close to you means less delay.\n" +
                           $"In use now: {current}. After switching, import to the PSP again with the button below."));
        Add(choice);

        if (view == WanMode.Funnel) BuildFunnelCard();
        else BuildSelfHostedCard();

        var after = new Card(L.T("然后在 PSP 上", "Then on the PSP"));
        AddStep(after, "1", L.T("退出 USB 连接，重启一次 PSP", "Leave USB mode and restart the PSP once"), L.T("或者在 ARK 的菜单里重启 VSH，让插件生效。", "Or restart the VSH from the ARK menu, so the plugin loads."));
        AddStep(after, "2", L.T("连上外面的 Wi-Fi，选「远程遥控 → 经由互联网连接」", "Join any Wi-Fi and choose \"Remote Play → Via Internet\""),
            L.T("第一次连接要做一次较慢的加密握手；搜不到主机时等几秒再试一次。", "The first connection does a slow encryption handshake; if no host is found, wait a few seconds and try again."));
        AddStep(after, "3", L.T("在家里继续用「经由私人网络连接」", "At home, keep using \"Via Private Network\""), L.T("直连最快，不经过任何中继。", "A direct connection is fastest, with no relay."));
        string guide = Path.Combine(AppContext.BaseDirectory, "docs", "07-user-guide.md");
        if (File.Exists(guide)) after.AddButtons(new ActionButton(L.T("查看使用说明", "User guide (Chinese)"), () => HostActions.OpenUrl(guide)));
        Add(after);
    }

    private void BuildFunnelCard()
    {
        var funnel = new Card("Tailscale Funnel",
            L.T("电脑上需要安装并登录 Tailscale。家里不需要公网 IP，路由器也不用开端口；数据经 Tailscale 的公共中继，延迟取决于离你最近的 Funnel 入口，一个来回通常 0.15–0.2 秒。",
                "Tailscale must be installed and signed in on this PC. No public IP or router port is needed; traffic goes through Tailscale's public relay, so the delay depends on the nearest Funnel entry point (often 0.15–0.2 s round trip)."));
        funnel.AddStatus(_runtime.WanGatewayRunning
                ? L.T($"电脑端网关：已开启（127.0.0.1:{PspRemote.Premo.WanGateway.DefaultPort}）", $"PC gateway: running (127.0.0.1:{PspRemote.Premo.WanGateway.DefaultPort})")
                : L.T("电脑端网关：还没有设置", "PC gateway: not set up yet"),
            _runtime.WanGatewayRunning ? Theme.Good : Theme.Muted);
        StatusLine state = funnel.AddStatus(L.T("Tailscale Funnel：正在查询…", "Tailscale Funnel: checking…"), Theme.Muted);
        ShowFunnelState(state);
        bool busy = _actions.WanBusy;
        funnel.AddButtons(
            Button(L.T("一键设置并导入到 PSP", "One-click setup and import to PSP"), b => Run(b, () => _actions.SetUpWanAsync(this, enableFunnel: true)), primary: true, enabled: !busy),
            Button(L.T("只导入到 PSP", "Import to PSP only"), b => Run(b, () => _actions.SetUpWanAsync(this, enableFunnel: false)), enabled: !busy),
            Button(L.T("关闭 Funnel", "Turn off Funnel"), b => Run(b, () => _actions.DisableFunnelAsync(this)), enabled: !busy));
        funnel.AddNote(L.T("一键设置会：开启 Tailscale Funnel（公网的 443 端口只转发到本程序的网关，没有密钥的连接直接断开）→ 找到 USB 连接的 PSP Go，" +
                           "写入密钥和插件，并在 ARK 的 PLUGINS.TXT 里启用插件 → 打开电脑端网关。每一步都会先问你。",
                           "One-click setup: turns on Tailscale Funnel (public port 443 forwards only to this program's gateway; connections without the key are dropped) → finds the PSP Go on USB, " +
                           "writes the key and plugins, enables the plugin in ARK's PLUGINS.TXT → opens the PC gateway. Every step asks you first."));
        Add(funnel);
    }

    private void BuildSelfHostedCard()
    {
        var own = new Card(L.T("自己的服务器 / 端口转发", "Own server / port forwarding"),
            L.T("由你的服务器（frp、SSH 隧道、内网穿透服务）或家里路由器，把一个公网 TCP 端口原样转发到这台电脑的「本机端口」。" +
                "加密由本程序自己做：PSP 只认这台电脑自己的证书，中间的服务器看不到内容，也冒充不了这台电脑。",
                "Your server (frp, SSH tunnel, TCP tunnel service) or home router forwards a public TCP port unchanged to this PC's \"local port\". " +
                "This program does the encryption itself: the PSP trusts only this PC's own certificate, so the server in between can neither read the traffic nor pose as this PC."));
        int? listening = _runtime.SelfHostedGatewayPort;
        own.AddStatus(listening is int port
                ? L.T($"电脑端网关：在 TCP {port} 上监听，证书指纹 {_actions.CertificateFingerprint()}", $"PC gateway: listening on TCP {port}, certificate fingerprint {_actions.CertificateFingerprint()}")
                : L.T("电脑端网关：未开启（填好下面三项，点「保存并导入到 PSP」）", "PC gateway: off (fill in the three fields below and click \"Save and import to PSP\")"),
            listening is null ? Theme.Muted : Theme.Good);
        TextBox host = own.AddField(L.T("公网地址", "Public address"), _config.Wan.PublicHost, 320,
            L.T("PSP 要连的地址：服务器的域名或 IPv4，或家里宽带的公网 IP / DDNS 域名。不要带 http:// 和端口。",
                "Where the PSP connects: the server's domain name or IPv4, or your home public IP / DDNS name. No http:// and no port."));
        TextBox outside = own.AddField(L.T("公网端口", "Public port"), _config.Wan.PublicPort > 0 ? _config.Wan.PublicPort.ToString() : "", 120,
            L.T("服务器（或路由器）上对外开放、转发到这台电脑的那个端口。", "The port open on the server (or router) that forwards to this PC."));
        TextBox local = own.AddField(L.T("本机端口", "Local port"), _config.Wan.ListenPort.ToString(), 120,
            L.T($"这台电脑上网关监听的端口，也就是转发的目标（默认 {WanConfig.DefaultListenPort}，一般不用改）。",
                $"The port the gateway listens on here, i.e. the forwarding target (default {WanConfig.DefaultListenPort}; usually leave it)."));
        var buttons = new List<ActionButton>
        {
            Button(L.T("保存并导入到 PSP", "Save and import to PSP"), b => Run(b, () =>
            {
                _actions.SetUpSelfHosted(this, host.Text, outside.Text, local.Text);
                return Task.CompletedTask;
            }), primary: true, enabled: !_actions.WanBusy),
        };
        string tutorial = Path.Combine(AppContext.BaseDirectory, "docs", "10-self-hosted.md");
        if (File.Exists(tutorial)) buttons.Add(new ActionButton(L.T("配置教程（frp / SSH / 端口转发）", "Setup guide (frp / SSH / port forwarding)"), () => HostActions.OpenUrl(tutorial)));
        own.AddButtons([.. buttons]);
        own.AddNote(L.T("保存时会生成这台电脑的证书（只生成一次），把地址、端口、密钥和证书写进 PSP，并问你要不要在 Windows 防火墙里放行本机端口" +
                        "（路由器端口转发需要；frp、SSH 隧道在这台电脑上连 127.0.0.1，不需要）。",
                        "Saving creates this PC's certificate (once), writes the address, port, key and certificate to the PSP, and asks whether to allow the local port in Windows Firewall " +
                        "(needed for router port forwarding; not for frp or SSH tunnels, which connect to 127.0.0.1 on this PC)."));
        Add(own);
    }

    private async void ShowFunnelState(StatusLine line)
    {
        (string text, bool ok) = await _actions.DescribeFunnelAsync();
        if (!line.IsDisposed) line.Set(L.T("Tailscale Funnel：", "Tailscale Funnel: ") + text, ok ? Theme.Good : Theme.Warn);
    }

    private void BuildOther()
    {
        var language = new Card(L.T("界面语言", "Language"));
        language.AddChoice(null, [(L.T("跟随 Windows", "Same as Windows"), UiLanguage.Auto), ("中文", UiLanguage.Chinese), ("English", UiLanguage.English)],
            _config.Language is UiLanguage.Chinese or UiLanguage.English ? _config.Language : UiLanguage.Auto, chosen =>
            {
                _config.Language = chosen;
                _config.Save();
                L.Apply(chosen);
                BeginInvoke(_languageChanged); // not from inside the radio button's own event
            });
        Add(language);

        var start = new Card(L.T("启动", "Startup"));
        start.AddToggle(L.T("开机时自动启动", "Start with Windows"), _config.AutoStart, on => _actions.SetAutoStart(this, on),
            L.T("开机启动时只在托盘里运行，不弹出这个窗口。", "When started with Windows it stays in the tray without opening this window."));
        Add(start);

        var help = new Card(L.T("排查问题", "Troubleshooting"),
            L.T("出问题时先运行自检；需要把信息发回来时导出诊断包（里面的配置去掉了配对密钥）。",
                "When something goes wrong, run the self-test first; to report a problem, export a diagnostics package (the pairing key is removed from it)."));
        help.AddButtons(
            Button(L.T("运行自检", "Run self-test"), b => Run(b, () => _actions.RunSelfTestAsync(this)), primary: true),
            new ActionButton(L.T("打开日志目录", "Open log folder"), () => _actions.OpenLogDirectory(this)),
            new ActionButton(L.T("导出诊断包", "Export diagnostics"), () => _actions.ExportDiagnostics(this)));
        Add(help);

        var about = new Card(L.T("关于", "About"));
        about.AddNote(L.T($"PSPRemoteSteamPlay {Version}　·　GPL-2.0-or-later\n配置和日志：{_config.ConfigDirectory}",
            $"PSPRemoteSteamPlay {Version}  ·  GPL-2.0-or-later\nSettings and logs: {_config.ConfigDirectory}"));
        Add(about);
    }

    /// <summary>A button whose action gets the button itself, e.g. to disable it while it runs.</summary>
    private static ActionButton Button(string text, Action<ActionButton> onClick, bool primary = false, bool enabled = true)
    {
        ActionButton? self = null;
        self = new ActionButton(text, () => onClick(self!), primary) { Enabled = enabled };
        return self;
    }
}
