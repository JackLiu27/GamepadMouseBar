using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Non-activating on-screen keyboard. All chrome is custom-painted on the form
/// so no child control can throw a transparent BackColor exception.
/// Windows 11 Start / Search / notification center are drawn in shell Z-order bands above every
/// topmost window, so while the keyboard is visible it polls for those flyouts (ShellFlyoutProbe,
/// every 200 ms) and moves / scales itself out of their way (KeyboardPlacement in Core), then goes
/// back home once they close. Moving never activates anything (SWP_NOACTIVATE).
/// Every scan is also checked against the last logged one: when the keyboard is shown, and whenever
/// the set of detected / rejected shell windows changes (at most once a second), the log gets one
/// line listing each watched window (process, class, bounds, visible, cloak, foreground) and what
/// was decided (panel / frame + panel source / rejected + why), so a session log always shows why
/// the keyboard did or did not move.
/// </summary>
internal sealed class KeyboardForm : Form
{
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    const int DWMWCP_ROUND = 2;

    readonly List<KeyCap> _keys = new();
    readonly List<List<KeyCap>> _rows = new();
    KeyCap? _shiftKey, _ctrlKey, _langKey;
    KeyCap? _hover;
    KeyCap? _pressed;
    Rectangle _grabRect;
    Rectangle _legendRect;
    float _scale = 1f;
    // Occlusion avoidance. _home: where the keyboard is without flyouts (base size): the auto
    // bottom / top center spot, the R3-flipped spot or where the user dropped it.
    Size _baseSize;
    Rectangle _home;
    bool _hasHome;
    Point? _anchor;
    bool _dragging;
    readonly KeyboardOcclusionAvoider _avoider = new();
    readonly ShellFlyoutProbe _probe = new();
    readonly ShellFlyoutLogGate _flyoutLog = new();
    bool _logNextScan;
    readonly System.Windows.Forms.Timer _flyoutTimer = new() { Interval = FlyoutPollMs };
    const int FlyoutPollMs = 200;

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
        BackColor = KeyboardTheme.Panel;
        DoubleBuffered = true;
        KeyPreview = false;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Font = UiFont(16f, FontStyle.Regular);
        BuildModel();
        ApplyLayoutForPoint(Cursor.Position);
        _flyoutTimer.Tick += (_, _) => AvoidFlyouts();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            // Cheap polling only while the keyboard is on screen.
            _flyoutTimer.Stop();
            _avoider.Reset();
            _flyoutLog.Reset();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _flyoutTimer.Dispose();
            _probe.Dispose();
        }
        base.Dispose(disposing);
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int pref = DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        base.WndProc(ref m);
    }

    public IReadOnlyList<List<KeyCap>> Rows => _rows;
    public KeyCap? ShiftKey => _shiftKey;
    public KeyCap? LangKey => _langKey;
    public KeyCap? CapNamed(string label) => _keys.FirstOrDefault(k => k.BaseLabel == label);

    public void ApplyLayoutForPoint(Point physical)
    {
        var screen = Screen.FromPoint(physical);
        var wa = screen.WorkingArea;
        int width = Math.Clamp((int)Math.Round(wa.Width * 0.61), 920, Math.Max(920, wa.Width - 48));
        int height = Math.Max(306, (int)Math.Round(width * 0.34));
        _baseSize = new Size(width, height);
        _home.Size = _baseSize;
        _scale = width / 920f;
        Size = _baseSize;
        LayoutKeys();
        Invalidate();
    }

    static int EdgeMargin(Rectangle wa) => Math.Max(18, (int)Math.Round(wa.Height * 0.018));

    void BuildModel()
    {
        KeyCap Ch(string s, string? sh, ushort code, bool letter = false, float w = 1) =>
            new(s, sh, KeyKind.Normal, code, letter, w);
        KeyCap Sp(string s, ushort code, float w = 1.5f) =>
            new(s, null, KeyKind.Special, code, false, w);
        KeyCap Ac(string s, float w = 1.5f) =>
            new(s, null, KeyKind.Accent, 0, false, w);

        // Exact macOS GamepadMouseBar 5-row order.
        var layout = new[]
        {
            new[] { Sp("esc", Vk.Escape, 1.3f), Ch("`", "~", Vk.Oem3), Ch("1", "!", 0x31), Ch("2", "@", 0x32), Ch("3", "#", 0x33), Ch("4", "$", 0x34),
                Ch("5", "%", 0x35), Ch("6", "^", 0x36), Ch("7", "&", 0x37), Ch("8", "*", 0x38), Ch("9", "(", 0x39), Ch("0", ")", 0x30),
                Ch("-", "_", Vk.OemMinus), Ch("=", "+", Vk.OemPlus), Sp("delete", Vk.Back, 2.0f) },
            new[] { Sp("tab", Vk.Tab, 1.5f), Ch("q", null, 0x51, true), Ch("w", null, 0x57, true), Ch("e", null, 0x45, true),
                Ch("r", null, 0x52, true), Ch("t", null, 0x54, true), Ch("y", null, 0x59, true), Ch("u", null, 0x55, true),
                Ch("i", null, 0x49, true), Ch("o", null, 0x4F, true), Ch("p", null, 0x50, true),
                Ch("[", "{", Vk.Oem4), Ch("]", "}", Vk.Oem6), Ch("\\", "|", Vk.Oem5) },
            new[] { Ac("lang", 1.5f), Ch("a", null, 0x41, true), Ch("s", null, 0x53, true), Ch("d", null, 0x44, true),
                Ch("f", null, 0x46, true), Ch("g", null, 0x47, true), Ch("h", null, 0x48, true), Ch("j", null, 0x4A, true),
                Ch("k", null, 0x4B, true), Ch("l", null, 0x4C, true), Ch(";", ":", Vk.Oem1), Ch("'", "\"", Vk.Oem7), Sp("return", Vk.Return, 2.2f) },
            new[] { Ac("shift", 2.2f), Ch("z", null, 0x5A, true), Ch("x", null, 0x58, true), Ch("c", null, 0x43, true),
                Ch("v", null, 0x56, true), Ch("b", null, 0x42, true), Ch("n", null, 0x4E, true), Ch("m", null, 0x4D, true),
                Ch(",", "<", Vk.OemComma), Ch(".", ">", Vk.OemPeriod), Ch("/", "?", Vk.Oem2), Sp("up", Vk.Up, 1.2f) },
            new[] { Ac("ctrl", 1.6f), new KeyCap("space", null, KeyKind.Normal, Vk.Space, false, 7.4f), Sp("left", Vk.Left, 1.2f), Sp("down", Vk.Down, 1.2f),
                Sp("right", Vk.Right, 1.2f), new KeyCap("close", null, KeyKind.Close, 0, false, 1.7f) },
        };

        _keys.Clear();
        _rows.Clear();
        foreach (var row in layout)
        {
            var rowList = new List<KeyCap>();
            foreach (var cap in row)
            {
                _keys.Add(cap);
                rowList.Add(cap);
                if (cap.BaseLabel == "shift") _shiftKey = cap;
                if (cap.BaseLabel == "ctrl") _ctrlKey = cap;
                if (cap.BaseLabel == "lang") _langKey = cap;
            }
            _rows.Add(rowList);
        }
    }

    void LayoutKeys()
    {
        int pad = S(14), gap = S(6), grabH = S(16), legendH = S(34);
        _grabRect = new Rectangle(0, 0, Width, grabH + S(4));
        _legendRect = new Rectangle(0, Height - legendH, Width, legendH);
        int top = grabH + S(6);
        int bottom = Height - legendH - S(6);
        int rowH = Math.Max(28, (bottom - top - gap * 4) / 5);

        for (int ri = 0; ri < _rows.Count; ri++)
        {
            var row = _rows[ri];
            float total = row.Sum(k => k.Weight);
            float unit = (Width - pad * 2 - gap * (row.Count - 1)) / total;
            float x = pad;
            // Windows Y grows downward: row 0 (Esc) is the top row, matching macOS visually.
            int y = top + ri * (rowH + gap);
            foreach (var cap in row)
            {
                int w = Math.Max(18, (int)Math.Round(unit * cap.Weight));
                cap.Bounds = new Rectangle((int)Math.Round(x), y, w, rowH);
                x += w + gap;
            }
        }
    }

    int S(int v) => Math.Max(1, (int)Math.Round(v * _scale));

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
        Invalidate();
    }

    public void SelectKey(int row, int col, bool animated)
    {
        if (_rows.Count == 0) return;
        SelRow = Math.Clamp(row, 0, _rows.Count - 1);
        SelCol = Math.Clamp(col, 0, _rows[SelRow].Count - 1);
        foreach (var k in _keys) k.Selected = false;
        _rows[SelRow][SelCol].Selected = true;
        Invalidate();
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
        Invalidate();
        var t = new System.Windows.Forms.Timer { Interval = 90 };
        t.Tick += (_, _) => { cap.Pressed = false; Invalidate(); t.Stop(); t.Dispose(); };
        t.Start();
    }

    public void Flash(KeyCap cap)
    {
        cap.Flash = true;
        Invalidate();
        var t = new System.Windows.Forms.Timer { Interval = 180 };
        t.Tick += (_, _) => { cap.Flash = false; Invalidate(); t.Stop(); t.Dispose(); };
        t.Start();
    }

    public void PlaceForAnchor(Point? anchor)
    {
        _anchor = anchor;
        var screen = Screen.FromPoint(anchor ?? Cursor.Position);
        var wa = screen.WorkingArea;
        int margin = EdgeMargin(wa);
        int x = wa.Left + (wa.Width - Width) / 2;
        int bottom = wa.Bottom - Height - margin;
        int top = wa.Top + margin;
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
        _home = new Rectangle(Location, _baseSize);
        _hasHome = true;
    }

    /// <summary>
    /// R3: flips home between bottom and top center (decided from home, not from where a flyout
    /// pushed the keyboard) and re-decides the flyout avoidance for the new home at once.
    /// </summary>
    public void Flip()
    {
        var home = _hasHome ? _home : Bounds;
        var screen = Screen.FromRectangle(home);
        var wa = screen.WorkingArea;
        AtTop = home.Top + home.Height / 2 < wa.Top + wa.Height / 2;
        AtTop = !AtTop;
        int margin = EdgeMargin(wa);
        int x = wa.Left + (wa.Width - _baseSize.Width) / 2;
        int y = AtTop ? wa.Top + margin : wa.Bottom - _baseSize.Height - margin;
        _home = new Rectangle(x, y, _baseSize.Width, _baseSize.Height);
        _hasHome = true;
        _avoider.Reset();
        if (IsHandleCreated) AvoidFlyouts();
        else Bounds = _home;
    }

    public void ShowNoActivate()
    {
        if (!IsHandleCreated) CreateHandle();
        // Start from home at full size, then dodge a flyout that is already open (the usual flow:
        // Win opens Start, then the keyboard is toggled to type into its search box) BEFORE the
        // window appears, so it never flashes up underneath the flyout.
        _avoider.Reset();
        if (!_hasHome) { _home = new Rectangle(Location, _baseSize); _hasHome = true; }
        _home.Size = _baseSize;
        var wa = Screen.FromRectangle(_home).WorkingArea;
        var h = KeyboardPlacement.ClampInto(Px(_home), Px(wa), 0);
        _home = new Rectangle(h.X, h.Y, h.Width, h.Height);
        _logNextScan = true;   // the log shows what the scan saw when the keyboard came up
        AvoidFlyouts();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, Left, Top, Width, Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, Left, Top, Width, Height, Native.SWP_NOACTIVATE);
        _flyoutTimer.Start();
    }

    static PixelRect Px(Rectangle r) => new(r.X, r.Y, r.Width, r.Height);

    /// <summary>UI thread: one poll. Finds shown shell flyouts and moves / scales the keyboard out of their way (or back home).</summary>
    void AvoidFlyouts()
    {
        if (!IsHandleCreated || _dragging || !_hasHome || _baseSize.IsEmpty) return;
        try
        {
            double now = Native.NowSeconds();
            var screen = Screen.FromRectangle(_home);
            var wa = screen.WorkingArea;
            double dpiScale = Math.Max(1.0, DeviceDpi / 96.0);
            var scan = _probe.Query(Px(screen.Bounds), Px(wa), dpiScale, now);
            bool forced = _logNextScan;
            _logNextScan = false;
            if (_flyoutLog.ShouldLog(ShellFlyoutDiagnostics.Signature(scan.Reports), now, forced))
                Logger.Write(ShellFlyoutDiagnostics.Line(forced ? "keyboard: flyout scan at show" : "keyboard: flyout scan changed", scan.Reports));
            var obstacles = scan.Obstacles;
            (int X, int Y)? anchor = _anchor is Point a ? (a.X, a.Y) : null;
            var input = new KeyboardPlacementInput(Px(wa), _baseSize.Width, _baseSize.Height, Px(_home), obstacles, anchor,
                EdgeMargin(wa), Math.Max(8, (int)Math.Round(12 * dpiScale)));
            var step = _avoider.Update(input, now);
            var target = new Rectangle(step.Rect.X, step.Rect.Y, step.Rect.Width, step.Rect.Height);
            if (target != Bounds) ApplyBounds(target);
            switch (step.Event)
            {
                case KeyboardAvoidEvent.Moved:
                case KeyboardAvoidEvent.Reflowed:
                    Logger.Write("keyboard: " + (step.Event == KeyboardAvoidEvent.Moved ? "moved out of the way of " : "moved again for ")
                        + string.Join(", ", scan.Reports.Where(r => r.Obstacle != null).Select(r =>
                            r.Window.Process + " [" + r.Window.ClassName + "] " + r.Obstacle + " (" + ShellFlyoutDiagnostics.SourceText(r.Source) + ")"))
                        + ": home " + Px(_home) + " -> " + step.Rect + " at " + step.Scale.ToString("P0", System.Globalization.CultureInfo.InvariantCulture)
                        + (step.Kind == KeyboardPlacementKind.LeastOverlap ? " (no clear spot: least overlap)" : ""));
                    break;
                case KeyboardAvoidEvent.Restored:
                    Logger.Write("keyboard: shell flyout gone; restored to " + Px(_home) + " at 100 %");
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Write("keyboard: flyout avoidance failed: " + ex.Message);
        }
    }

    /// <summary>Moves / resizes without activating; the key layout follows the new size.</summary>
    void ApplyBounds(Rectangle r)
    {
        bool resized = r.Size != Size;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, r.X, r.Y, r.Width, r.Height, Native.SWP_NOACTIVATE);
        if (Bounds != r) Bounds = r; // WinForms normally syncs from WM_WINDOWPOSCHANGED already
        if (resized)
        {
            _scale = r.Width / 920f;
            LayoutKeys();
        }
        Invalidate();
    }

    /// <summary>
    /// The user dropped the keyboard. That spot becomes home (at full size, clamped to the screen),
    /// so once the flyouts close it returns there; while a flyout is open the drop spot is kept as is
    /// unless that flyout covers it.
    /// </summary>
    void OnUserDragged()
    {
        var r = Bounds;
        if (_avoider.Avoiding) _avoider.UserPlaced(Px(r));
        var wa = Screen.FromRectangle(r).WorkingArea;
        var h = KeyboardPlacement.ClampInto(new PixelRect(r.X, r.Y, _baseSize.Width, _baseSize.Height), Px(wa), 0);
        _home = new Rectangle(h.X, h.Y, h.Width, h.Height);
        _hasHome = true;
        AvoidFlyouts();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hit = HitKey(e.Location);
        if (!ReferenceEquals(hit, _hover))
        {
            _hover = hit;
            Cursor = hit != null ? Cursors.Hand : (_grabRect.Contains(e.Location) ? Cursors.SizeAll : Cursors.Default);
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = null;
        _pressed = null;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var hit = HitKey(e.Location);
        if (hit != null)
        {
            _pressed = hit;
            hit.Pressed = true;
            Invalidate();
            return;
        }
        if (_grabRect.Contains(e.Location) || e.Y < Height / 2)
        {
            UserMoved = true;
            // WM_NCLBUTTONDOWN / HTCAPTION runs the modal move loop and returns when the drag ends;
            // the flyout poll (which also ticks inside that loop) must not fight the drag.
            _dragging = true;
            try
            {
                Native.ReleaseCapture();
                Native.SendMessage(Handle, 0xA1, 2, 0);
            }
            finally
            {
                _dragging = false;
            }
            OnUserDragged();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_pressed != null)
        {
            var cap = _pressed;
            bool inside = cap.Bounds.Contains(e.Location);
            cap.Pressed = false;
            _pressed = null;
            Invalidate();
            if (inside)
            {
                SyncSelection(cap);
                KeyActivated?.Invoke(cap);
            }
        }
        base.OnMouseUp(e);
    }

    void SyncSelection(KeyCap cap)
    {
        for (int r = 0; r < _rows.Count; r++)
        {
            int c = _rows[r].IndexOf(cap);
            if (c >= 0) { SelectKey(r, c, true); return; }
        }
    }

    KeyCap? HitKey(Point p) => _keys.FirstOrDefault(k => k.Bounds.Contains(p));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.Clear(KeyboardTheme.Panel);

        using (var border = new Pen(Color.FromArgb(255, 52, 57, 70), Math.Max(1f, _scale)))
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        int gw = S(52), gh = S(5);
        var grab = new Rectangle((Width - gw) / 2, S(8), gw, gh);
        using (var gb = new SolidBrush(Color.FromArgb(110, 255, 255, 255)))
            FillRound(g, grab, gh / 2, gb);

        foreach (var cap in _keys)
            PaintKey(g, cap);

        using (var line = new Pen(Color.FromArgb(40, 255, 255, 255)))
            g.DrawLine(line, S(16), _legendRect.Top, Width - S(16), _legendRect.Top);
        using var legendFont = UiFont(Math.Max(11f, 12.5f * _scale), FontStyle.Regular);
        DrawLabel(g,
            "Stick/D-Pad Move   Cross Type   Square Delete   R1 Space   L1 Shift   L2 Win+Space   R2/Options Enter   R3 Flip   Circle/Triangle Close",
            legendFont, _legendRect, Color.FromArgb(230, 255, 255, 255), center: true);
    }

    void PaintKey(Graphics g, KeyCap cap)
    {
        var r = cap.Bounds;
        r.Inflate(-1, -1);
        bool selected = cap.Selected;
        Color fill;
        if (cap.Latched || cap.Flash) fill = Color.FromArgb(255, 45, 91, 255);
        else
        {
            fill = cap.Kind switch
            {
                KeyKind.Special => Color.FromArgb(255, 28, 32, 40),
                KeyKind.Accent => Color.FromArgb(255, 28, 32, 40),
                KeyKind.Close => Color.FromArgb(255, 72, 32, 38),
                _ => Color.FromArgb(255, 36, 40, 50)
            };
            if (cap.Pressed) fill = Color.FromArgb(255, 58, 68, 88);
            else if (ReferenceEquals(cap, _hover)) fill = Color.FromArgb(255, 46, 52, 64);
        }
        if (selected && !(cap.Latched || cap.Flash))
            fill = Color.FromArgb(255, 45, 91, 255);

        if (selected)
        {
            var glow = r;
            glow.Inflate(S(3), S(3));
            using var glowPen = new Pen(Color.FromArgb(220, 79, 139, 255), Math.Max(2f, 2.4f * _scale));
            DrawRound(g, glow, S(10), glowPen);
        }

        using var brush = new SolidBrush(fill);
        FillRound(g, r, S(9), brush);
        using var pen = new Pen(selected ? Color.FromArgb(255, 180, 210, 255) : Color.FromArgb(255, 52, 57, 70));
        DrawRound(g, r, S(9), pen);

        var label = cap.DisplayLabel;
        float size = (label.Length > 2 ? 13.5f : 18f) * Math.Max(1f, _scale * 0.92f);
        using var font = UiFont(size, FontStyle.Regular);
        DrawLabel(g, label, font, cap.Bounds, Color.White, center: true);
    }

    static void DrawLabel(Graphics g, string text, Font font, Rectangle rect, Color color, bool center)
    {
        using var brush = new SolidBrush(color);
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.Alignment = center ? StringAlignment.Center : StringAlignment.Near;
        sf.LineAlignment = StringAlignment.Center;
        sf.Trimming = StringTrimming.EllipsisCharacter;
        sf.FormatFlags |= StringFormatFlags.NoWrap;
        g.DrawString(text, font, brush, rect, sf);
    }

    static Font UiFont(float size, FontStyle style)
    {
        try { return new Font("Segoe UI Variable Text", size, style, GraphicsUnit.Pixel); }
        catch { return new Font("Segoe UI", size, style, GraphicsUnit.Pixel); }
    }

    static void FillRound(Graphics g, Rectangle r, int radius, Brush brush)
    {
        using var path = RoundRect(r, Math.Max(2, radius));
        g.FillPath(brush, path);
    }

    static void DrawRound(Graphics g, Rectangle r, int radius, Pen pen)
    {
        using var path = RoundRect(r, Math.Max(2, radius));
        g.DrawPath(pen, path);
    }

    static System.Drawing.Drawing2D.GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        int d = Math.Max(2, radius * 2);
        if (r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

internal static class KeyboardTheme
{
    public static readonly Color Panel = Color.FromArgb(255, 20, 22, 27); // #14161B
}

internal enum KeyKind { Normal, Special, Accent, Close }

internal sealed class KeyCap
{
    public string BaseLabel { get; }
    public string? ShiftedLabel { get; }
    public KeyKind Kind { get; }
    public ushort KeyCode { get; }
    public bool IsLetter { get; }
    public float Weight { get; }
    public Rectangle Bounds;
    public bool Shifted;
    public bool Latched;
    public bool Selected;
    public bool Pressed;
    public bool Flash;

    public KeyCap(string label, string? shifted, KeyKind kind, ushort code, bool letter, float weight)
    {
        BaseLabel = label; ShiftedLabel = shifted; Kind = kind; KeyCode = code; IsLetter = letter; Weight = weight;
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
}
