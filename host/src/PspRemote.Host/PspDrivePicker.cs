namespace PspRemote.Host;

/// <summary>Asks which connected PSP drive gets the plugin, and whether the PSP calls it ef0 or ms0.</summary>
internal sealed class PspDrivePicker : Form
{
    private readonly IReadOnlyList<PspDrive> _drives;
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly RadioButton _ef0 = new() { AutoSize = true, Text = L.T("PSP Go 主机内存（ef0）", "PSP Go system storage (ef0)") };
    private readonly RadioButton _ms0 = new() { AutoSize = true, Text = L.T("记忆棒（ms0）", "Memory Stick (ms0)") };

    public PspDrivePicker(IReadOnlyList<PspDrive> drives)
    {
        _drives = drives;
        Text = HostConfig.AppName;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 300);
        TopMost = true;

        var hint = new Label
        {
            Dock = DockStyle.Top,
            Height = 64,
            Padding = new Padding(8),
            Text = L.T("插件放在哪个 PSP 存储上？PSP Go 用 USB 连上时会显示「主机内存」（ef0）；其它型号的记忆棒、以及 PSP Go 里插的 M2 卡，都是记忆棒（ms0）。",
                "Which PSP storage gets the plugin? A PSP Go on USB shows its \"System Storage\" (ef0); the Memory Stick of other models, and the M2 card in a PSP Go, are a Memory Stick (ms0)."),
        };
        foreach (PspDrive d in drives) _list.Items.Add(d.Describe());
        _list.SelectedIndexChanged += (_, _) => ShowGuess();
        _list.DoubleClick += (_, _) => Accept();

        var kind = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 58, FlowDirection = FlowDirection.TopDown, Padding = new Padding(8, 4, 8, 0) };
        kind.Controls.Add(new Label { AutoSize = true, Text = L.T("这个存储是：", "This storage is:") });
        var radios = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = Padding.Empty };
        radios.Controls.AddRange([_ef0, _ms0]);
        kind.Controls.Add(radios);

        var ok = new Button { Text = L.T("确定", "OK"), DialogResult = DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = L.T("取消", "Cancel"), DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        buttons.Controls.AddRange([cancel, ok]);
        AcceptButton = ok;
        CancelButton = cancel;

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 8, 0) };
        body.Controls.Add(_list);
        Controls.Add(body);
        Controls.Add(kind);
        Controls.Add(buttons);
        Controls.Add(hint);
        _list.SelectedIndex = 0;
    }

    public PspDrive Drive => _drives[Math.Max(0, _list.SelectedIndex)];
    public PspDevice Device => _ef0.Checked ? PspDevice.Ef0 : PspDevice.Ms0;

    /// <returns>Null when cancelled.</returns>
    public static (PspDrive Drive, PspDevice Device)? Ask(IWin32Window owner, IReadOnlyList<PspDrive> drives)
    {
        using var picker = new PspDrivePicker(drives);
        return picker.ShowDialog(owner) == DialogResult.OK ? (picker.Drive, picker.Device) : null;
    }

    private void ShowGuess()
    {
        if (_list.SelectedIndex < 0) return;
        bool ef0 = _drives[_list.SelectedIndex].GuessedDevice == PspDevice.Ef0;
        _ef0.Checked = ef0;
        _ms0.Checked = !ef0;
    }

    private void Accept()
    {
        DialogResult = DialogResult.OK;
        Close();
    }
}
