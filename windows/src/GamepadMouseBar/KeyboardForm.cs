using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal sealed class KeyboardForm : Form
{
    public const int PanelW = 920;
    public const int PanelH = 306;

    readonly List<KeyCap> _keys = new();
    readonly List<List<KeyCap>> _rows = new();
    KeyCap? _shiftKey, _ctrlKey, _langKey;
    readonly FocusRing _ring = new();
    readonly LegendBar _legend = new();
    readonly GrabBar _grab = new();

    public bool ShiftLatched { get; private set; }
    public bool CtrlLatched { get; private set; }
    public int SelRow { get; private set; } = 2;
    public int SelCol { get; private set; } = 5;
    public bool HasSelection { get; set; }
    public bool UserMoved { get; set; }
    public bool AtTop { get; set; }
    public event Action<KeyCap>? KeyActivated;

    public KeyboardForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Size = new Size(PanelW, PanelH);
        BackColor = KeyboardTheme.Panel;
        DoubleBuffered = true;
        KeyPreview = false;
        Font = new Font("Segoe UI", 11f, FontStyle.Regular);

        _grab.Bounds = new Rectangle(0, 2, PanelW, 12);
        _grab.BackColor = KeyboardTheme.Panel;
        Controls.Add(_grab);
        BuildKeys();
        _ring.Visible = false;
        Controls.Add(_ring);
        _ring.BringToFront();
        _legend.Bounds = new Rectangle(0, PanelH - 28, PanelW, 28);
        _legend.BackColor = KeyboardTheme.Panel;
        Controls.Add(_legend);

        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) BeginDrag(); };
        _grab.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) BeginDrag(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(Color.FromArgb(36, 255, 255, 255));
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    void BeginDrag()
    {
        UserMoved = true;
        Native.ReleaseCapture();
        Native.SendMessage(Handle, 0xA1, 2, 0);
    }

    void BuildKeys()
    {
        const int pad = 12, gap = 5, grabH = 12, legendH = 28;
        int top = PanelH - grabH - 2;
        int bottom = legendH + 4;
        int rowH = (top - bottom - gap * 4) / 5;

        KeyCap Ch(string s, string? sh, ushort code, bool letter = false, float w = 1) =>
            new(s, sh, KeyKind.Normal, code, letter, w);
        KeyCap Sp(string s, ushort code, float w = 1.5f) =>
            new(s, null, KeyKind.Special, code, false, w);
        KeyCap Ac(string s, float w = 1.5f) =>
            new(s, null, KeyKind.Accent, 0, false, w);

        var layout = new[]
        {
            new[] { Sp("esc", Vk.Escape, 1.3f), Ch("`", "~", Vk.Oem3), Ch("1", "!", 0x31), Ch("2", "@", 0x32), Ch("3", "#", 0x33), Ch("4", "$", 0x34),
                Ch("5", "%", 0x35), Ch("6", "^", 0x36), Ch("7", "&", 0x37), Ch("8", "*", 0x38), Ch("9", "(", 0x39), Ch("0", ")", 0x30),
                Ch("-", "_", Vk.OemMinus), Ch("=", "+", Vk.OemPlus), Sp("⌫ delete", Vk.Back, 2.0f) },
            new[] { Sp("tab ⇥", Vk.Tab, 1.5f), Ch("q", null, 0x51, true), Ch("w", null, 0x57, true), Ch("e", null, 0x45, true),
                Ch("r", null, 0x52, true), Ch("t", null, 0x54, true), Ch("y", null, 0x59, true), Ch("u", null, 0x55, true),
                Ch("i", null, 0x49, true), Ch("o", null, 0x4F, true), Ch("p", null, 0x50, true),
                Ch("[", "{", Vk.Oem4), Ch("]", "}", Vk.Oem6), Ch("\\", "|", Vk.Oem5) },
            new[] { Ac("🌐", 1.5f), Ch("a", null, 0x41, true), Ch("s", null, 0x53, true), Ch("d", null, 0x44, true),
                Ch("f", null, 0x46, true), Ch("g", null, 0x47, true), Ch("h", null, 0x48, true), Ch("j", null, 0x4A, true),
                Ch("k", null, 0x4B, true), Ch("l", null, 0x4C, true), Ch(";", ":", Vk.Oem1), Ch("'", "\"", Vk.Oem7), Sp("⏎ return", Vk.Return, 2.2f) },
            new[] { Ac("⇧ shift", 2.2f), Ch("z", null, 0x5A, true), Ch("x", null, 0x58, true), Ch("c", null, 0x43, true),
                Ch("v", null, 0x56, true), Ch("b", null, 0x42, true), Ch("n", null, 0x4E, true), Ch("m", null, 0x4D, true),
                Ch(",", "<", Vk.OemComma), Ch(".", ">", Vk.OemPeriod), Ch("/", "?", Vk.Oem2), Sp("↑", Vk.Up, 1.2f) },
            new[] { Ac("⌃ ctrl", 1.6f), new KeyCap("space", null, KeyKind.Normal, Vk.Space, false, 7.4f), Sp("←", Vk.Left, 1.2f), Sp("↓", Vk.Down, 1.2f),
                Sp("→", Vk.Right, 1.2f), new KeyCap("✕ close", null, KeyKind.Close, 0, false, 1.7f) },
        };

        for (int ri = 0; ri < layout.Length; ri++)
        {
            var row = layout[ri];
            float total = row.Sum(k => k.Weight);
            float unit = (PanelW - pad * 2 - gap * (row.Length - 1)) / total;
            float x = pad;
            int y = top - (ri + 1) * rowH - ri * gap;
            var rowList = new List<KeyCap>();
            foreach (var proto in row)
            {
                int w = (int)Math.Round(unit * proto.Weight);
                proto.Bounds = new Rectangle((int)Math.Round(x), y, w, rowH);
                proto.BackColor = KeyboardTheme.Panel;
                proto.Click += (_, _) => KeyActivated?.Invoke(proto);
                Controls.Add(proto);
                _keys.Add(proto);
                rowList.Add(proto);
                if (proto.BaseLabel == "⇧ shift") _shiftKey = proto;
                if (proto.BaseLabel == "⌃ ctrl") _ctrlKey = proto;
                if (proto.BaseLabel == "🌐") _langKey = proto;
                x += w + gap;
            }
            _rows.Add(rowList);
        }
    }

    public IReadOnlyList<List<KeyCap>> Rows => _rows;
    public KeyCap? ShiftKey => _shiftKey;
    public KeyCap? LangKey => _langKey;

    public KeyCap? CapNamed(string label) => _keys.FirstOrDefault(k => k.BaseLabel == label);

    public void ToggleShift()
    {
        ShiftLatched = !ShiftLatched;
        RefreshModifiers();
    }

    public void ToggleCtrl()
    {
        CtrlLatched = !CtrlLatched;
        RefreshModifiers();
    }

    public void ConsumeOneShot()
    {
        ShiftLatched = false;
        CtrlLatched = false;
        RefreshModifiers();
    }

    public void ResetModifiers()
    {
        ShiftLatched = false;
        CtrlLatched = false;
        RefreshModifiers();
    }

    void RefreshModifiers()
    {
        if (_shiftKey != null) _shiftKey.Latched = ShiftLatched;
        if (_ctrlKey != null) _ctrlKey.Latched = CtrlLatched;
        foreach (var k in _keys) k.Shifted = ShiftLatched;
    }

    public void SelectKey(int row, int col, bool animated)
    {
        if (_rows.Count == 0) return;
        SelRow = Math.Clamp(row, 0, _rows.Count - 1);
        SelCol = Math.Clamp(col, 0, _rows[SelRow].Count - 1);
        foreach (var k in _keys) k.Selected = false;
        var cap = _rows[SelRow][SelCol];
        cap.Selected = true;
        var target = cap.Bounds;
        target.Inflate(3, 3);
        _ring.Bounds = target;
        _ring.Visible = true;
        _ring.BringToFront();
        _ = animated;
    }

    public void MoveHorizontal(int d)
    {
        int n = _rows[SelRow].Count;
        SelectKey(SelRow, (SelCol + d + n) % n, true);
    }

    public void MoveVertical(int d)
    {
        int nr = SelRow + d;
        if (nr < 0 || nr >= _rows.Count) return;
        int cx = _rows[SelRow][SelCol].Bounds.Left + _rows[SelRow][SelCol].Bounds.Width / 2;
        int best = 0;
        int bestD = int.MaxValue;
        for (int i = 0; i < _rows[nr].Count; i++)
        {
            var b = _rows[nr][i].Bounds;
            int dist = Math.Abs(b.Left + b.Width / 2 - cx);
            if (dist < bestD) { bestD = dist; best = i; }
        }
        SelectKey(nr, best, true);
    }

    public void Pulse(KeyCap? cap)
    {
        if (cap == null) return;
        cap.Pressed = true;
        var t = new System.Windows.Forms.Timer { Interval = 90 };
        t.Tick += (_, _) => { cap.Pressed = false; t.Stop(); t.Dispose(); };
        t.Start();
    }

    public void Flash(KeyCap cap)
    {
        cap.Flash = true;
        var t = new System.Windows.Forms.Timer { Interval = 180 };
        t.Tick += (_, _) => { cap.Flash = false; t.Stop(); t.Dispose(); };
        t.Start();
    }

    public void PlaceForAnchor(Point? anchor)
    {
        var screen = Screen.FromPoint(anchor ?? Cursor.Position);
        var wa = screen.WorkingArea;
        int x = wa.Left + (wa.Width - Width) / 2;
        int bottom = wa.Bottom - Height - 10;
        int top = wa.Top + 10;
        var bottomRect = new Rectangle(x, bottom, Width, Height);
        var topRect = new Rectangle(x, top, Width, Height);
        bool placeTop = false;
        if (anchor is Point a)
        {
            var c = new Rectangle(a.X, a.Y, 1, 1);
            bool hitsBottom = Rectangle.Inflate(bottomRect, 8, 8).Contains(c) || bottomRect.IntersectsWith(Rectangle.Inflate(c, 40, 40));
            bool hitsTop = Rectangle.Inflate(topRect, 8, 8).Contains(c) || topRect.IntersectsWith(Rectangle.Inflate(c, 40, 40));
            if (hitsBottom != hitsTop) placeTop = hitsBottom;
            else placeTop = Math.Abs(a.Y - (top + Height / 2)) > Math.Abs(a.Y - (bottom + Height / 2));
        }
        AtTop = placeTop;
        Location = new Point(x, placeTop ? top : bottom);
    }

    public void Flip()
    {
        var screen = Screen.FromPoint(new Point(Left + Width / 2, Top + Height / 2));
        var wa = screen.WorkingArea;
        AtTop = Top + Height / 2 < wa.Top + wa.Height / 2;
        AtTop = !AtTop;
        int x = wa.Left + (wa.Width - Width) / 2;
        int y = AtTop ? wa.Top + 10 : wa.Bottom - Height - 10;
        Location = new Point(x, y);
    }

    public void ShowNoActivate()
    {
        if (!IsHandleCreated) CreateHandle();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, Left, Top, Width, Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, Left, Top, Width, Height, Native.SWP_NOACTIVATE);
    }
}

internal static class KeyboardTheme
{
    public static readonly Color Panel = Color.FromArgb(255, 20, 23, 31);
}

internal enum KeyKind { Normal, Special, Accent, Close }

internal sealed class KeyCap : Control
{
    public string BaseLabel { get; }
    public string? ShiftedLabel { get; }
    public KeyKind Kind { get; }
    public ushort KeyCode { get; }
    public bool IsLetter { get; }
    public float Weight { get; }
    public bool Shifted { get => _shifted; set { _shifted = value; Invalidate(); } }
    public bool Latched { get => _latched; set { _latched = value; Invalidate(); } }
    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }
    public bool Pressed { get => _pressed; set { _pressed = value; Invalidate(); } }
    public bool Flash { get => _flash; set { _flash = value; Invalidate(); } }
    bool _shifted, _latched, _selected, _pressed, _flash, _hover;

    public KeyCap(string label, string? shifted, KeyKind kind, ushort code, bool letter, float weight)
    {
        BaseLabel = label; ShiftedLabel = shifted; Kind = kind; KeyCode = code; IsLetter = letter; Weight = weight;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        BackColor = KeyboardTheme.Panel;
        Cursor = Cursors.Hand;
    }

    public string DisplayLabel
    {
        get
        {
            if (Shifted && ShiftedLabel != null) return ShiftedLabel;
            if (Shifted && IsLetter) return BaseLabel.ToUpperInvariant();
            return BaseLabel;
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Pressed = false; }
    protected override void OnMouseDown(MouseEventArgs e) { Pressed = true; }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool inside = ClientRectangle.Contains(e.Location);
        Pressed = false;
        if (inside) OnClick(EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = ClientRectangle; r.Inflate(-1, -1);
        Color fill;
        if (Latched || Flash) fill = Color.FromArgb(242, 0, 122, 255);
        else
        {
            fill = Kind switch
            {
                KeyKind.Special => Color.FromArgb(245, 38, 41, 51),
                KeyKind.Accent => Color.FromArgb(245, 41, 46, 59),
                KeyKind.Close => Color.FromArgb(245, 92, 36, 41),
                _ => Color.FromArgb(245, 48, 54, 66)
            };
            if (Pressed) fill = Color.FromArgb(250, 92, 107, 138);
            else if (_hover) fill = Color.FromArgb(247, 69, 77, 94);
        }
        if (Selected && !(Latched || Flash))
            fill = Color.FromArgb(Pressed ? 250 : 235, 41, 107, 199);

        using var path = RoundRect(r, 9);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
        using var pen = new Pen(Color.FromArgb(Selected ? 140 : (_hover ? 76 : 41), 255, 255, 255));
        g.DrawPath(pen, path);

        var label = DisplayLabel;
        float size = label.Length > 2 ? 10.5f : 13.5f;
        using var font = new Font("Segoe UI Semibold", size, FontStyle.Bold);
        TextRenderer.DrawText(g, label, font, ClientRectangle, Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    static System.Drawing.Drawing2D.GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        int d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

internal sealed class FocusRing : Control
{
    public FocusRing()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        BackColor = KeyboardTheme.Panel;
        Enabled = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(KeyboardTheme.Panel);
        var r = ClientRectangle; r.Inflate(-3, -3);
        using var fill = new SolidBrush(Color.FromArgb(255, 36, 92, 168));
        g.FillRectangle(fill, r);
        using var outer = new Pen(Color.FromArgb(255, 102, 191, 255), 2.5f);
        using var inner = new Pen(Color.White, 3f);
        g.DrawRectangle(outer, 1, 1, Width - 3, Height - 3);
        g.DrawRectangle(inner, r);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84;
        const int HTTRANSPARENT = -1;
        if (m.Msg == WM_NCHITTEST) { m.Result = (IntPtr)HTTRANSPARENT; return; }
        base.WndProc(ref m);
    }
}

internal sealed class GrabBar : Control
{
    public GrabBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        BackColor = KeyboardTheme.Panel;
        Cursor = Cursors.SizeAll;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(KeyboardTheme.Panel);
        int w = 44, h = 4;
        var r = new Rectangle((Width - w) / 2, (Height - h) / 2, w, h);
        using var b = new SolidBrush(Color.FromArgb(90, 255, 255, 255));
        e.Graphics.FillRectangle(b, r);
    }
}

internal sealed class LegendBar : Control
{
    public LegendBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        BackColor = KeyboardTheme.Panel;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(KeyboardTheme.Panel);
        using var line = new Pen(Color.FromArgb(26, 255, 255, 255));
        e.Graphics.DrawLine(line, 14, 0, Width - 14, 0);
        string text = "Stick/D-Pad Move  ·  ✕ Type  ·  □ Delete  ·  R1 Space  ·  L1 Shift  ·  L2 Win+Space  ·  R2/Options Enter  ·  R3 Flip  ·  ○/△ Close";
        using var font = new Font("Segoe UI", 8.5f);
        TextRenderer.DrawText(e.Graphics, text, font, ClientRectangle, Color.FromArgb(224, 255, 255, 255),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

