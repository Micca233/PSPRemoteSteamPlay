namespace PspRemote.Host;

/// <summary>Asks which drive is the PSP Go's internal storage when several PSP drives are connected.</summary>
internal sealed class PspDrivePicker : Form
{
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };

    public PspDrivePicker(IReadOnlyList<PspDrive> drives)
    {
        Text = HostConfig.AppName;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 220);
        TopMost = true;

        var hint = new Label
        {
            Dock = DockStyle.Top,
            Height = 48,
            Padding = new Padding(8),
            Text = L.T("找到多个 PSP 存储。插件只认 PSP Go 的「主机内存」（ef0），不是 Memory Stick Micro。选哪一个？", "Found several PSP storage drives. The plugin only works on the PSP Go's \"System Storage\" (ef0), not the Memory Stick Micro. Which one?"),
        };
        foreach (PspDrive d in drives) _list.Items.Add(d.Describe());
        _list.SelectedIndex = 0;
        _list.DoubleClick += (_, _) => Accept();

        var ok = new Button { Text = L.T("确定", "OK"), DialogResult = DialogResult.OK, Width = 90 };
        var cancel = new Button { Text = L.T("取消", "Cancel"), DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        buttons.Controls.AddRange([cancel, ok]);
        AcceptButton = ok;
        CancelButton = cancel;

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 8, 0) };
        body.Controls.Add(_list);
        Controls.Add(body);
        Controls.Add(buttons);
        Controls.Add(hint);
    }

    public int SelectedIndex => _list.SelectedIndex;

    private void Accept()
    {
        DialogResult = DialogResult.OK;
        Close();
    }
}
