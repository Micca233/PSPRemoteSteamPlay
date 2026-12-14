namespace PspRemote.Host;

/// <summary>Edits the PSP button map: what each button sends normally and while SELECT is held.</summary>
internal sealed class PadMappingForm : Form
{
    private static string SameAsNormal => L.T("（同普通）", "(same as Normal)");
    private const string NotApplicable = "—";

    private static (PspInput Input, string Name)[] Inputs =>
    [
        (PspInput.Cross, "✕"), (PspInput.Circle, "○"), (PspInput.Square, "□"), (PspInput.Triangle, "△"),
        (PspInput.L, "L"), (PspInput.R, "R"), (PspInput.Start, "START"), (PspInput.Select, "SELECT"),
        (PspInput.Up, L.T("方向键 上", "D-pad Up")), (PspInput.Down, L.T("方向键 下", "D-pad Down")), (PspInput.Left, L.T("方向键 左", "D-pad Left")), (PspInput.Right, L.T("方向键 右", "D-pad Right")),
        (PspInput.L2, L.T("L2（PSP 按键分配合成）", "L2 (PSP button assignment)")), (PspInput.R2, L.T("R2（PSP 按键分配合成）", "R2 (PSP button assignment)")),
        (PspInput.L3, L.T("L3（PSP 按键分配合成）", "L3 (PSP button assignment)")), (PspInput.R3, L.T("R3（PSP 按键分配合成）", "R3 (PSP button assignment)")),
    ];

    private static (PadTarget Target, string Name)[] Targets =>
    [
        (PadTarget.None, L.T("无", "None")),
        (PadTarget.Cross, "✕（Xbox: A）"), (PadTarget.Circle, "○（Xbox: B）"),
        (PadTarget.Square, "□（Xbox: X）"), (PadTarget.Triangle, "△（Xbox: Y）"),
        (PadTarget.L1, "L1（Xbox: LB）"), (PadTarget.R1, "R1（Xbox: RB）"),
        (PadTarget.L2, "L2（Xbox: LT）"), (PadTarget.R2, "R2（Xbox: RT）"),
        (PadTarget.L3, L.T("L3 左摇杆按下", "L3 (left stick press)")), (PadTarget.R3, L.T("R3 右摇杆按下", "R3 (right stick press)")),
        (PadTarget.Share, "SHARE（Xbox: Back）"), (PadTarget.Options, "OPTIONS（Xbox: Start）"),
        (PadTarget.PS, L.T("PS 键（Xbox: Guide）", "PS button (Xbox: Guide)")), (PadTarget.Touchpad, L.T("触摸板按下（仅 DS4）", "Touchpad press (DS4 only)")),
        (PadTarget.Up, L.T("方向键 上", "D-pad Up")), (PadTarget.Down, L.T("方向键 下", "D-pad Down")), (PadTarget.Left, L.T("方向键 左", "D-pad Left")), (PadTarget.Right, L.T("方向键 右", "D-pad Right")),
    ];

    private readonly PadConfig _working;
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.CellSelect,
        EditMode = DataGridViewEditMode.EditOnEnter,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
    };

    /// <summary>The edited map; valid after the dialog returned OK.</summary>
    public PadConfig Result => _working;

    public PadMappingForm(PadConfig current)
    {
        _working = current.Clone();
        Text = L.T("PSP 按键映射", "PSP Button Mapping");
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont;
        ClientSize = new Size(LogicalToDeviceUnits(780), LogicalToDeviceUnits(580));
        MinimumSize = new Size(LogicalToDeviceUnits(620), LogicalToDeviceUnits(420));

        var help = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            MaximumSize = new Size(ClientSize.Width, 0),
            Padding = new Padding(LogicalToDeviceUnits(8)),
            Text = L.T("左列是 PSP 上的按键，右边两列是电脑上的虚拟手柄收到的按键。改动立即生效，不用重新连接。\n" +
                   "「按住 SELECT 时」一列在开启 SELECT 组合键层后生效；单独点一下 SELECT 发送 SELECT 行「普通」列的按键。",
                   "The left column lists the PSP buttons; the other two columns show what the PC's virtual controller receives. Changes apply immediately, no reconnect needed.\n" +
                   "The \"While SELECT held\" column applies when the SELECT combo layer is on; a single tap of SELECT sends the \"Normal\" key of the SELECT row."),
        };
        Resize += (_, _) => help.MaximumSize = new Size(ClientSize.Width, 0);

        // A combo box selection only reaches the cell when the edit is committed; commit on every change.
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = L.T("PSP 按键", "PSP button"), ReadOnly = true, FillWeight = 30 });
        _grid.Columns.Add(NewTargetColumn(L.T("普通", "Normal"), includeSame: false));
        _grid.Columns.Add(NewTargetColumn(L.T("按住 SELECT 时", "While SELECT held"), includeSame: true));
        Fill();

        var reset = new Button { Text = L.T("恢复默认", "Restore defaults"), AutoSize = true };
        reset.Click += (_, _) =>
        {
            _working.Map = PadConfig.DefaultMap();
            _working.ShiftMap = PadConfig.DefaultShiftMap();
            Fill();
        };
        var ok = new Button { Text = L.T("确定", "OK"), DialogResult = DialogResult.OK, AutoSize = true };
        ok.Click += (_, _) => Collect();
        var cancel = new Button { Text = L.T("取消", "Cancel"), DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(8),
        };
        buttons.Controls.AddRange([cancel, ok, reset]);

        Controls.Add(_grid);
        Controls.Add(help);
        Controls.Add(buttons);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private static DataGridViewComboBoxColumn NewTargetColumn(string header, bool includeSame)
    {
        var column = new DataGridViewComboBoxColumn
        {
            HeaderText = header,
            FlatStyle = FlatStyle.Flat,
            DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
            FillWeight = 35,
        };
        if (includeSame) column.Items.Add(SameAsNormal);
        foreach ((_, string name) in Targets) column.Items.Add(name);
        column.Items.Add(NotApplicable);
        return column;
    }

    private void Fill()
    {
        _grid.Rows.Clear();
        foreach ((PspInput input, string name) in Inputs)
        {
            string normal = NameOf(_working.Map.GetValueOrDefault(input));
            string shifted = input == PspInput.Select
                ? NotApplicable
                : _working.ShiftMap.TryGetValue(input, out PadTarget t) ? NameOf(t) : SameAsNormal;
            int row = _grid.Rows.Add(name, normal, shifted);
            if (input == PspInput.Select) _grid.Rows[row].Cells[2].ReadOnly = true;
        }
    }

    private void Collect()
    {
        _grid.EndEdit();
        for (int i = 0; i < Inputs.Length; i++)
        {
            PspInput input = Inputs[i].Input;
            DataGridViewCellCollection cells = _grid.Rows[i].Cells;
            _working.Map[input] = TargetOf(cells[1].Value as string) ?? PadTarget.None;
            if (input == PspInput.Select) continue;
            if (TargetOf(cells[2].Value as string) is { } shifted) _working.ShiftMap[input] = shifted;
            else _working.ShiftMap.Remove(input);
        }
    }

    private static string NameOf(PadTarget target) => Targets.First(t => t.Target == target).Name;

    /// <summary>Null for "same as normal" (and the not-applicable marker).</summary>
    private static PadTarget? TargetOf(string? name)
    {
        foreach ((PadTarget target, string targetName) in Targets)
            if (targetName == name) return target;
        return null;
    }
}
