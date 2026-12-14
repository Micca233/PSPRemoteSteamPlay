using System.Drawing.Drawing2D;

namespace PspRemote.Host;

/// <summary>Colours, fonts and the few custom controls the main window is made of.</summary>
internal static class Theme
{
    public static readonly Color Window = Color.FromArgb(243, 244, 246);
    public static readonly Color Card = Color.White;
    public static readonly Color Border = Color.FromArgb(226, 229, 234);
    public static readonly Color Text = Color.FromArgb(31, 41, 55);
    public static readonly Color Muted = Color.FromArgb(107, 114, 128);
    public static readonly Color Accent = Color.FromArgb(37, 99, 235);
    public static readonly Color AccentHover = Color.FromArgb(29, 78, 216);
    public static readonly Color Good = Color.FromArgb(22, 163, 74);
    public static readonly Color Warn = Color.FromArgb(217, 119, 6);
    public static readonly Color Bad = Color.FromArgb(220, 38, 38);
    public static readonly Color Nav = Color.FromArgb(17, 24, 39);
    public static readonly Color NavHover = Color.FromArgb(31, 41, 55);
    public static readonly Color NavSelected = Color.FromArgb(37, 47, 66);

    private const string Family = "Microsoft YaHei UI";
    public static readonly Font Body = new(Family, 9.5f);
    public static readonly Font Small = new(Family, 8.5f);
    public static readonly Font Strong = new(Family, 9.5f, FontStyle.Bold);
    public static readonly Font CardTitle = new(Family, 11f, FontStyle.Bold);
    public static readonly Font PageTitle = new(Family, 15f, FontStyle.Bold);
    public static readonly Font Brand = new(Family, 12f, FontStyle.Bold);

    /// <summary>
    /// System DPI over 96. The program is system-DPI aware: fonts (in points) already follow the DPI,
    /// so every fixed pixel size in the window goes through <see cref="Px"/>.
    /// </summary>
    public static readonly float Scale = SystemScale();

    public static int Px(int logical) => (int)Math.Round(logical * Scale);
    public static Padding Pad(int left, int top, int right, int bottom) => new(Px(left), Px(top), Px(right), Px(bottom));
    public static Size Sz(int width, int height) => new(Px(width), Px(height));

    private static float SystemScale()
    {
        using Graphics screen = Graphics.FromHwnd(IntPtr.Zero);
        return screen.DpiX / 96f;
    }

    public static GraphicsPath Rounded(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// A white rounded panel holding one group of settings, laid out top to bottom. The page sets its width;
/// its height follows the rows.
/// </summary>
internal sealed class Card : Panel
{
    private readonly FlowLayoutPanel _rows;

    public Card(string title, string? description = null)
    {
        BackColor = Theme.Window; // the corners outside the rounded body
        Padding = Theme.Pad(20, 16, 20, 18);
        Margin = Theme.Pad(0, 0, 0, 14);
        DoubleBuffered = true;
        // Not docked: a docked auto-size panel does not shrink again after its text re-wraps wider.
        _rows = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Card,
            Location = new Point(Padding.Left, Padding.Top),
            Margin = Padding.Empty,
        };
        _rows.SizeChanged += (_, _) => Height = _rows.Height + Padding.Vertical;
        Controls.Add(_rows);
        Add(new Label { Text = title, Font = Theme.CardTitle, ForeColor = Theme.Text, AutoSize = true, Margin = Theme.Pad(0, 0, 0, 4) });
        if (description is not null) AddNote(description);
    }

    public int ContentWidth => Math.Max(200, Width - Padding.Horizontal);

    public T Add<T>(T control) where T : Control
    {
        _rows.Controls.Add(control);
        if (control is WrapLabel w) w.MaximumSize = new Size(ContentWidth - w.Margin.Horizontal, 0);
        return control;
    }

    /// <summary>Grey explanatory text that wraps to the card width.</summary>
    public Label AddNote(string text, Color? color = null) => Add(new WrapLabel
    {
        Text = text,
        ForeColor = color ?? Theme.Muted,
        Font = Theme.Small,
        Margin = Theme.Pad(0, 2, 0, 8),
    });

    /// <param name="changed">Applies the new state; returns false when it could not, and the switch flips back.</param>
    public ToggleSwitch AddToggle(string text, bool on, Func<bool, bool> changed, string? hint = null)
    {
        var toggle = Add(new ToggleSwitch { Text = text, Checked = on, Margin = Theme.Pad(0, 6, 0, hint is null ? 6 : 0) });
        bool reverting = false;
        toggle.CheckedChanged += (_, _) =>
        {
            if (reverting || changed(toggle.Checked)) return;
            reverting = true;
            toggle.Checked = !toggle.Checked;
            reverting = false;
        };
        if (hint is not null)
        {
            var note = new WrapLabel { Text = hint, ForeColor = Theme.Muted, Font = Theme.Small, Margin = new Padding(toggle.SwitchWidthWithGap, 0, 0, Theme.Px(8)) };
            Add(note);
        }
        return toggle;
    }

    public void AddChoice<T>(string? caption, IEnumerable<(string Text, T Value)> options, T current, Action<T> chosen)
    {
        if (caption is not null)
            Add(new Label { Text = caption, Font = Theme.Strong, ForeColor = Theme.Text, AutoSize = true, Margin = Theme.Pad(0, 8, 0, 2) });
        var row = Add(new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = Theme.Pad(0, 0, 0, 6), BackColor = Theme.Card });
        foreach ((string text, T value) in options)
        {
            var radio = new RadioButton
            {
                Text = text,
                AutoSize = true,
                Checked = EqualityComparer<T>.Default.Equals(value, current),
                ForeColor = Theme.Text,
                Margin = Theme.Pad(0, 4, 22, 4),
            };
            radio.CheckedChanged += (_, _) => { if (radio.Checked) chosen(value); };
            row.Controls.Add(radio);
        }
    }

    /// <summary>A caption with a one-line text box under it.</summary>
    public TextBox AddField(string caption, string text, int width, string? hint = null)
    {
        Add(new Label { Text = caption, Font = Theme.Strong, ForeColor = Theme.Text, AutoSize = true, Margin = Theme.Pad(0, 8, 0, 2) });
        var box = Add(new TextBox
        {
            Text = text,
            Font = Theme.Body,
            Width = Theme.Px(width),
            BorderStyle = BorderStyle.FixedSingle,
            Margin = Theme.Pad(0, 0, 0, hint is null ? 4 : 0),
        });
        if (hint is not null) AddNote(hint);
        return box;
    }

    public FlowLayoutPanel AddButtons(params ActionButton[] buttons)
    {
        var row = Add(new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = Theme.Pad(0, 10, 0, 0), BackColor = Theme.Card });
        row.Controls.AddRange(buttons);
        return row;
    }

    /// <summary>A coloured dot followed by text, e.g. "虚拟显示器驱动：已安装".</summary>
    public StatusLine AddStatus(string text, Color dot) => Add(new StatusLine(text, dot));

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_rows is null) return; // during construction
        _rows.SuspendLayout();
        foreach (Control c in _rows.Controls)
            if (c is WrapLabel w) w.MaximumSize = new Size(ContentWidth - w.Margin.Horizontal, 0);
        _rows.ResumeLayout();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using GraphicsPath body = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(10));
        using var fill = new SolidBrush(Theme.Card);
        using var pen = new Pen(Theme.Border);
        e.Graphics.FillPath(fill, body);
        e.Graphics.DrawPath(pen, body);
    }
}

/// <summary>A label that wraps at <see cref="Control.MaximumSize"/> (set by its card).</summary>
internal sealed class WrapLabel : Label
{
    public WrapLabel()
    {
        AutoSize = true;
        BackColor = Theme.Card;
    }
}

internal sealed class StatusLine : FlowLayoutPanel
{
    private readonly Label _text;
    private readonly Panel _mark;
    private Color _dot;

    public StatusLine(string text, Color dot)
    {
        AutoSize = true;
        WrapContents = false;
        BackColor = Theme.Card;
        Margin = Theme.Pad(0, 4, 0, 4);
        _dot = dot;
        _mark = new Panel { Size = Theme.Sz(10, 10), Margin = Theme.Pad(0, 7, 8, 0), BackColor = Theme.Card };
        _mark.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var b = new SolidBrush(_dot);
            e.Graphics.FillEllipse(b, 0, 0, _mark.Width - 1, _mark.Height - 1);
        };
        _text = new Label { Text = text, AutoSize = true, ForeColor = Theme.Text, Margin = Theme.Pad(0, 2, 0, 0) };
        Controls.Add(_mark);
        Controls.Add(_text);
    }

    public void Set(string text, Color dot)
    {
        _text.Text = text;
        _dot = dot;
        _mark.Invalidate();
    }
}

/// <summary>Flat rounded button; the primary one is filled with the accent colour.</summary>
internal sealed class ActionButton : Button
{
    private bool _hover;

    public ActionButton(string text, Action onClick, bool primary = false)
    {
        Text = text;
        Primary = primary;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = Theme.Pad(14, 5, 14, 5);
        Margin = Theme.Pad(0, 0, 10, 6);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Font = Theme.Body;
        BackColor = Theme.Card;
        Click += (_, _) => onClick();
    }

    public bool Primary { get; }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.Card);
        Color fill = !Enabled ? Color.FromArgb(229, 231, 235)
            : Primary ? (_hover ? Theme.AccentHover : Theme.Accent)
            : (_hover ? Color.FromArgb(239, 246, 255) : Color.White);
        Color text = !Enabled ? Theme.Muted : Primary ? Color.White : Theme.Accent;
        using GraphicsPath shape = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Px(6));
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, shape);
        if (!Primary)
        {
            using var pen = new Pen(Enabled ? Color.FromArgb(191, 219, 254) : Theme.Border);
            g.DrawPath(pen, shape);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -3, -3));
    }
}

/// <summary>An on/off switch drawn as a pill, with its label to the right.</summary>
internal sealed class ToggleSwitch : CheckBox
{
    public ToggleSwitch()
    {
        AutoSize = false;
        Cursor = Cursors.Hand;
        ForeColor = Theme.Text;
        BackColor = Theme.Card;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    private int SwitchWidth => (int)(Font.Height * 2.1);
    private int SwitchHeight => (int)(Font.Height * 1.15);
    private int Gap => Font.Height / 2 + 4;

    /// <summary>Where text under the switch should start to line up with the label.</summary>
    public int SwitchWidthWithGap => SwitchWidth + Gap;

    public override Size GetPreferredSize(Size proposedSize)
    {
        Size text = TextRenderer.MeasureText(Text, Font);
        return new Size(SwitchWidth + Gap + text.Width + Theme.Px(4), Math.Max(SwitchHeight, text.Height) + Theme.Px(6));
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Size = GetPreferredSize(Size.Empty);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        Size = GetPreferredSize(Size.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int top = (Height - SwitchHeight) / 2;
        var track = new Rectangle(0, top, SwitchWidth, SwitchHeight);
        using GraphicsPath pill = Theme.Rounded(track, SwitchHeight / 2);
        using var trackBrush = new SolidBrush(!Enabled ? Theme.Border : Checked ? Theme.Accent : Color.FromArgb(209, 213, 219));
        g.FillPath(trackBrush, pill);
        int inset = Math.Max(2, SwitchHeight / 8);
        int knob = SwitchHeight - 2 * inset;
        int x = Checked ? track.Right - knob - inset : track.X + inset;
        g.FillEllipse(Brushes.White, x, top + inset, knob, knob);
        var textArea = new Rectangle(SwitchWidthWithGap, 0, Width - SwitchWidthWithGap, Height);
        TextRenderer.DrawText(g, Text, Font, textArea, Enabled ? ForeColor : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, new Rectangle(textArea.X - 2, 2, textArea.Width, Height - 4));
    }
}

/// <summary>One entry of the left navigation column.</summary>
internal sealed class NavButton : Button
{
    private bool _hover, _selected;

    public NavButton(string text)
    {
        Text = text;
        Dock = DockStyle.Top;
        Height = Theme.Px(44);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Font = Theme.Body;
        ForeColor = Color.FromArgb(209, 213, 219);
        BackColor = Theme.Nav;
        TabStop = false;
    }

    public bool Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            Invalidate();
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(_selected ? Theme.NavSelected : _hover ? Theme.NavHover : Theme.Nav);
        if (_selected)
        {
            using var bar = new SolidBrush(Theme.Accent);
            g.FillRectangle(bar, 0, Theme.Px(8), Theme.Px(4), Height - Theme.Px(16));
        }
        TextRenderer.DrawText(g, Text, _selected ? Theme.Strong : Font, new Rectangle(Theme.Px(24), 0, Width - Theme.Px(24), Height),
            _selected ? Color.White : ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }
}
