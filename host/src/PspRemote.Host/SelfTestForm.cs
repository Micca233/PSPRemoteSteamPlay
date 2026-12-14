namespace PspRemote.Host;

/// <summary>Self-test result table.</summary>
internal sealed class SelfTestForm : Form
{
    public SelfTestForm(IReadOnlyList<SelfTestRow> rows)
    {
        int failed = rows.Count(r => !r.Pass);
        Text = failed == 0 ? L.T("自检结果：全部通过", "Self-test: all passed") : L.T($"自检结果：{failed} 项未通过", $"Self-test: {failed} failed");
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont;
        MinimizeBox = false;
        ClientSize = new Size(LogicalToDeviceUnits(900), LogicalToDeviceUnits(340));

        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            ShowItemToolTips = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
        };
        list.Columns.Add(L.T("检查项", "Check"), LogicalToDeviceUnits(150));
        list.Columns.Add(L.T("结果", "Result"), LogicalToDeviceUnits(60));
        list.Columns.Add(L.T("详情", "Details"), LogicalToDeviceUnits(360));
        list.Columns.Add(L.T("处理建议", "What to do"), LogicalToDeviceUnits(310));
        foreach (SelfTestRow row in rows)
        {
            var item = new ListViewItem([row.Name, row.Pass ? L.T("通过", "Pass") : L.T("未通过", "Fail"), row.Detail, row.Pass ? "" : row.Advice])
            {
                ForeColor = row.Pass ? SystemColors.WindowText : Color.Firebrick,
                ToolTipText = row.Pass ? row.Detail : row.Detail + "\n" + row.Advice,
            };
            list.Items.Add(item);
        }

        var close = new Button { Text = L.T("关闭", "Close"), AutoSize = true, DialogResult = DialogResult.OK, Anchor = AnchorStyles.Right };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(LogicalToDeviceUnits(8)),
        };
        buttons.Controls.Add(close);
        Controls.Add(list);
        Controls.Add(buttons);
        AcceptButton = close;
        CancelButton = close;
    }
}
