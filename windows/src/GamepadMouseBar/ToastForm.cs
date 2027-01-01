using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Per-pixel alpha Dynamic Island toast rendered with UpdateLayeredWindow.
/// Mac speech relay: while the user speaks, the pill expands into a two-line live caption
/// (voice_status partial). Updates morph the island in place (no re-fade), the text is wrapped from
/// its start (CaptionLayout) so earlier lines never re-flow, and when a third line begins the
/// caption slides up one line; hidden earlier lines are marked with a hanging "…".
/// </summary>
internal sealed class ToastForm : Form
{
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    const int FadeInMs = 220;
    const int HoldMs = 1500;
    const int NoticeHoldMs = 5000;
    const int FadeOutMs = 260;
    const int MorphMs = 180;
    const int ScrollMs = 160;
    const int CaptionLines = 2;

    bool _mouseOn = true;
    bool _voice;
    string? _appTitle;
    bool _notice;
    // Mac speech relay pill (ShowVoiceStatus): its own title / colour and hold time.
    VoiceHudSpec? _voiceStatus;
    int _holdMs = HoldMs;
    float _scale = 1f;
    int _pillW, _pillH, _pad;
    int _baseX, _baseY;
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 16 };
    int _phaseMs;
    enum Phase { FadeIn, Hold, FadeOut }
    Phase _phase = Phase.FadeIn;
    // Island shape morph (in-place voice updates): _pillW / _pillH are the drawn size.
    int _fromW, _fromH, _toW, _toH;
    int _morphMs = MorphMs;
    // Live caption: every wrapped line, how many are scrolled out, the slide-up offset (px).
    List<string> _capAll = new();
    int _capHidden;
    float _capScroll, _capScroll0;
    int _scrollMs = ScrollMs;
    int _capLineH, _capPadV;
    Font? _capFont;
    readonly Dictionary<string, float> _measure = new();
    Bitmap? _measureBmp;
    Graphics? _measureG;
    bool Animating => _morphMs < MorphMs || _scrollMs < ScrollMs;

    public ToastForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(255, 13, 15, 20);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        _anim.Tick += (_, _) => StepAnimation();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW
                | Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED;
            return cp;
        }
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

    public void ShowMode(bool mouseOn)
    {
        _notice = false;
        _voice = false;
        _appTitle = null;
        _mouseOn = mouseOn;
        _voiceStatus = null;
        _holdMs = HoldMs;
        ShowPrepared();
    }

    public void ShowVoice()
    {
        _notice = false;
        _voice = true;
        _appTitle = null;
        _mouseOn = true;
        _voiceStatus = null;
        _holdMs = HoldMs;
        ShowPrepared();
    }

    /// <summary>A longer-held warning pill (amber), e.g. the elevated-window notice.</summary>
    public void ShowNotice(string text)
    {
        _notice = true;
        _voice = false;
        _mouseOn = true;
        _appTitle = string.IsNullOrWhiteSpace(text) ? "!" : text.Trim();
        _voiceStatus = null;
        _holdMs = NoticeHoldMs;
        ShowPrepared();
    }

    public void ShowApp(string name)
    {
        _notice = false;
        _voice = false;
        _mouseOn = true;
        _appTitle = string.IsNullOrWhiteSpace(name) ? "App" : name.Trim();
        _voiceStatus = null;
        _holdMs = HoldMs;
        ShowPrepared();
    }

    /// <summary>
    /// Mac speech relay (voice_status): listening stays up until the next status (or the 35 s safety
    /// hold); processing / done / error are brief. A newer status replaces the pill in place.
    /// Never activates: same no-activate layered window as every other toast.
    /// </summary>
    public void ShowVoiceStatus(VoiceHudSpec spec)
    {
        // A voice pill is already up (listening -> live caption -> processing -> done): morph it in
        // place instead of fading a new one in, so a caption updating ~7 times a second never blinks.
        bool inPlace = IsHandleCreated && Visible && _voice && _voiceStatus != null && _phase != Phase.FadeOut;
        var previous = _voiceStatus;
        _notice = false;
        _voice = true;
        _appTitle = null;
        _mouseOn = true;
        _voiceStatus = spec;
        _holdMs = spec.HoldMs;
        if (!inPlace)
        {
            ShowPrepared();
            return;
        }
        var screen = Screen.FromRectangle(new Rectangle(_baseX, _baseY, Width, Height));
        TargetPill(screen, out int w, out int h);
        var canvas = Canvas(screen, w, h);
        if (canvas.Width != Width || canvas.Height != Height)
        {
            ShowPrepared();
            return;
        }
        SetCaption(spec.Caption, previous?.Caption != null);
        if (w != _toW || h != _toH)
        {
            _fromW = _pillW; _fromH = _pillH; _toW = w; _toH = h;
            _morphMs = 0;
        }
        if (_phase == Phase.Hold)
        {
            _phaseMs = 0;
            Present(1f, 0);
        }
        if (!_anim.Enabled) _anim.Start();
    }

    /// <summary>Pill size for the current content (caption or title).</summary>
    void TargetPill(Screen screen, out int w, out int h)
    {
        var bounds = screen.Bounds;
        var wa = screen.WorkingArea;
        _scale = Math.Max(1f, bounds.Width / 1920f);
        _pad = (int)Math.Round(28 * _scale);
        if (_voiceStatus?.Caption != null)
        {
            EnsureCaptionFont();
            w = CaptionWidth(wa);
            h = CaptionLines * _capLineH + 2 * _capPadV;
            return;
        }
        // Notices are mostly CJK text: budget a full em per character.
        int perChar = _notice || _voiceStatus != null ? 19 : 11;
        string? sized = _voiceStatus?.Title ?? _appTitle;
        w = (int)Math.Round((sized == null ? 286 : Math.Max(286, 120 + sized.Length * perChar)) * _scale);
        w = Math.Min(w, (int)(wa.Width * 0.9));
        h = (int)Math.Round(50 * _scale);
    }

    int CaptionWidth(Rectangle wa) => Math.Min((int)Math.Round(760 * _scale), (int)(wa.Width * 0.9));

    /// <summary>
    /// Window (canvas) size. Voice pills always get room for the full caption island, so every
    /// listening / caption / processing / done morph happens inside one window that never resizes
    /// (the window is click-through and transparent outside the pill).
    /// </summary>
    Size Canvas(Screen screen, int pillW, int pillH)
    {
        if (!_voice || _voiceStatus == null) return new Size(pillW + _pad * 2, pillH + _pad * 2);
        EnsureCaptionFont();
        int w = Math.Max(pillW, CaptionWidth(screen.WorkingArea));
        int h = Math.Max(pillH, CaptionLines * _capLineH + 2 * _capPadV);
        return new Size(w + _pad * 2, h + _pad * 2);
    }

    void EnsureCaptionFont()
    {
        float size = Math.Max(16f, 19f * _scale);
        if (_capFont == null || Math.Abs(_capFont.Size - size) > 0.01f)
        {
            _capFont?.Dispose();
            _capFont = UiFont(size, FontStyle.Regular);
            _measure.Clear();
        }
        _capLineH = (int)Math.Round(size * 1.36f);
        _capPadV = (int)Math.Round(13 * _scale);
    }

    /// <summary>Text column of the caption inside a pill of the given width.</summary>
    (int X, int Width) CaptionColumn(int pillX, int pillW)
    {
        int badge = Math.Max(22, (int)Math.Round((int)Math.Round(50 * _scale) * 0.62));
        int gutter = (int)Math.Ceiling(MeasureElement("…"));
        int x = pillX + (int)Math.Round(10 * _scale) + badge + (int)Math.Round(12 * _scale) + gutter;
        int right = pillX + pillW - (int)Math.Round(30 * _scale);
        return (x, Math.Max(40, right - x));
    }

    float MeasureElement(string element)
    {
        if (_measure.TryGetValue(element, out float w)) return w;
        EnsureCaptionFont();
        _measureBmp ??= new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        if (_measureG == null)
        {
            _measureG = Graphics.FromImage(_measureBmp);
            _measureG.TextRenderingHint = TextRenderingHint.AntiAlias;
        }
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        w = _measureG.MeasureString(element, _capFont!, PointF.Empty, sf).Width;
        if (_measure.Count > 4096) _measure.Clear();
        _measure[element] = w;
        return w;
    }

    /// <summary>Re-wraps the caption; a new hidden line slides the text up (only within one session).</summary>
    void SetCaption(string? caption, bool continuing)
    {
        if (caption == null)
        {
            _capAll = new List<string>();
            _capHidden = 0;
            _capScroll = 0;
            _scrollMs = ScrollMs;
            return;
        }
        EnsureCaptionFont();
        var screen = Screen.FromPoint(new Point(_baseX + Width / 2, _baseY + Height / 2));
        int pillW = CaptionWidth(screen.WorkingArea);
        var col = CaptionColumn(0, pillW);
        // 2 % slack: per-element widths ignore kerning, never let a line touch the right edge.
        var all = CaptionLayout.Wrap(caption, col.Width * 0.98, e => MeasureElement(e));
        var (_, hidden) = CaptionLayout.Tail(all, CaptionLines);
        int previousHidden = _capHidden;
        int moved = continuing ? hidden - previousHidden : 0;
        _capAll = all;
        _capHidden = hidden;
        if (moved > 0)
        {
            _capScroll0 = Math.Min(_capScroll + moved * _capLineH, CaptionLines * _capLineH);
            _capScroll = _capScroll0;
            _scrollMs = 0;
        }
        else if (!continuing || hidden < previousHidden)
        {
            // New caption, or the recognizer revised the text shorter: no slide, just show it.
            _capScroll = 0;
            _scrollMs = ScrollMs;
        }
    }

    void ShowPrepared()
    {
        var screen = Screen.FromPoint(Cursor.Position);
        var bounds = screen.Bounds;
        var wa = screen.WorkingArea;
        // Canvas first (it needs the scale), then the caption (it needs the canvas position).
        TargetPill(screen, out int pw, out int ph);
        _pillW = _fromW = _toW = pw;
        _pillH = _fromH = _toH = ph;
        _morphMs = MorphMs;
        var canvas = Canvas(screen, pw, ph);
        int w = canvas.Width;
        int h = canvas.Height;
        _baseX = wa.Left + (wa.Width - w) / 2;
        _baseY = wa.Top + (int)Math.Round(bounds.Height * 0.025) - _pad;
        Size = new Size(w, h);
        SetCaption(_voiceStatus?.Caption, continuing: false);

        if (!IsHandleCreated) CreateHandle();
        _phase = Phase.FadeIn;
        _phaseMs = 0;
        Present(0f, SlideInOffset(0f));
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, _baseX, _baseY, w, h,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, _baseX, _baseY + SlideInOffset(0f), w, h,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        _anim.Stop();
        _anim.Start();
    }

    void StepAnimation()
    {
        _phaseMs += _anim.Interval;
        bool animating = Animating;
        if (_morphMs < MorphMs)
        {
            _morphMs = Math.Min(MorphMs, _morphMs + _anim.Interval);
            float t = EaseOut(_morphMs / (float)MorphMs);
            _pillW = (int)Math.Round(_fromW + (_toW - _fromW) * t);
            _pillH = (int)Math.Round(_fromH + (_toH - _fromH) * t);
        }
        if (_scrollMs < ScrollMs)
        {
            _scrollMs = Math.Min(ScrollMs, _scrollMs + _anim.Interval);
            _capScroll = _capScroll0 * (1f - EaseOut(_scrollMs / (float)ScrollMs));
        }
        switch (_phase)
        {
            case Phase.FadeIn:
            {
                float t = EaseOut(Math.Min(1f, _phaseMs / (float)FadeInMs));
                Present(t, SlideInOffset(t));
                if (_phaseMs >= FadeInMs) { _phase = Phase.Hold; _phaseMs = 0; Present(1f, 0); }
                break;
            }
            case Phase.Hold:
                // Static while nothing moves: only re-render during a morph / caption slide.
                if (animating) Present(1f, 0);
                if (_phaseMs >= _holdMs) { _phase = Phase.FadeOut; _phaseMs = 0; }
                break;
            case Phase.FadeOut:
            {
                float t = EaseIn(Math.Min(1f, _phaseMs / (float)FadeOutMs));
                Present(1f - t, -(int)Math.Round(8 * _scale * t));
                if (_phaseMs >= FadeOutMs)
                {
                    _anim.Stop();
                    Hide();
                }
                break;
            }
        }
    }

    int SlideInOffset(float eased) => -(int)Math.Round(12 * _scale * (1f - eased));

    static float EaseOut(float t) => 1f - (1f - t) * (1f - t) * (1f - t);
    static float EaseIn(float t) => t * t * t;

    void Present(float alpha, int yOffset)
    {
        int w = Width, h = Height;
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            DrawToast(g, alpha);
        }
        PushLayered(bmp, _baseX, _baseY + yOffset);
    }

    void DrawToast(Graphics g, float alpha)
    {
        int a = (int)Math.Clamp(alpha * 255f, 0, 255);
        if (a <= 0) return;
        var pill = new Rectangle((Width - _pillW) / 2, _pad, _pillW, _pillH);
        int radius = Math.Min(_pillH / 2, (int)Math.Round(26 * _scale));

        int shadowY = (int)Math.Round(6 * _scale);
        for (int i = 8; i >= 1; i--)
        {
            int grow = (int)Math.Round(i * 2.2 * _scale);
            int sa = (int)(a * (0.045 + 0.02 * (8 - i)));
            var sr = Rectangle.Inflate(pill, grow, grow);
            sr.Offset(0, shadowY);
            using var sb = new SolidBrush(Color.FromArgb(Math.Clamp(sa, 0, 90), 0, 0, 0));
            using var sp = Island(sr, radius + grow);
            g.FillPath(sb, sp);
        }

        using (var path = Island(pill, radius))
        using (var fill = new LinearGradientBrush(pill,
            Color.FromArgb((int)(a * 0.88), 22, 24, 30),
            Color.FromArgb((int)(a * 0.92), 13, 15, 20),
            LinearGradientMode.Vertical))
            g.FillPath(fill, path);

        var vs = _voiceStatus?.Style;
        bool warn = _notice || vs == VoiceHudStyle.Error;
        bool ok = vs == VoiceHudStyle.Done;
        Color accent = warn ? Color.FromArgb(a, 251, 191, 36)
            : ok ? Color.FromArgb(a, 52, 211, 153)
            : _voice || _mouseOn ? Color.FromArgb(a, 96, 165, 250) : Color.FromArgb(a, 52, 211, 153);
        Color badge = warn ? Color.FromArgb((int)(a * 0.20), 245, 158, 11)
            : ok ? Color.FromArgb((int)(a * 0.20), 16, 185, 129)
            : _voice || _mouseOn ? Color.FromArgb((int)(a * 0.20), 59, 130, 246) : Color.FromArgb((int)(a * 0.20), 16, 185, 129);
        // Sized from the classic pill height, so the expanded caption island keeps the same badge.
        int badgeSize = Math.Max(22, (int)Math.Round(Math.Min(_pillH, (int)Math.Round(50 * _scale)) * 0.62));
        var badgeRect = new Rectangle(pill.X + (int)Math.Round(10 * _scale), pill.Y + (_pillH - badgeSize) / 2, badgeSize, badgeSize);
        using (var bb = new SolidBrush(badge))
            g.FillEllipse(bb, badgeRect);
        if (warn) DrawShieldIcon(g, badgeRect, accent);
        else if (_appTitle != null) DrawAppIcon(g, badgeRect, accent);
        else if (_voice) DrawMicIcon(g, badgeRect, accent);
        else if (_mouseOn) DrawMouseIcon(g, badgeRect, accent);
        else DrawPadIcon(g, badgeRect, accent);

        if (_voiceStatus?.Caption != null && _capAll.Count > 0)
            DrawCaption(g, pill, a, vs == VoiceHudStyle.Processing);
        else
        {
            string title = _voiceStatus?.Title ?? _appTitle ?? (_voice ? "Voice Typing" : (_mouseOn ? "Mouse Mode" : "Gamepad Mode"));
            using var font = UiFont(Math.Max(15f, 17f * _scale), FontStyle.Regular);
            var textRect = new Rectangle(badgeRect.Right + (int)Math.Round(12 * _scale), pill.Y,
                pill.Right - badgeRect.Right - (int)Math.Round(36 * _scale), _pillH);
            var state = g.Save();
            g.SetClip(pill);
            DrawText(g, title, font, textRect, Color.FromArgb(a, 248, 250, 252));
            g.Restore(state);
        }

        if (_appTitle == null && !_voice && _mouseOn)
        {
            using var tagFont = UiFont(Math.Max(10f, 11f * _scale), FontStyle.Regular);
            var tag = new Rectangle(pill.Right - (int)Math.Round(46 * _scale), pill.Y + (_pillH - (int)Math.Round(18 * _scale)) / 2,
                (int)Math.Round(28 * _scale), (int)Math.Round(18 * _scale));
            using var tagFill = new SolidBrush(Color.FromArgb((int)(a * 0.22), 59, 130, 246));
            using var tagPath = Capsule(tag);
            g.FillPath(tagFill, tagPath);
            DrawText(g, "ON", tagFont, tag, Color.FromArgb(a, 248, 250, 252), center: true);
        }

        if (_appTitle != null || _voice || !_mouseOn)
        {
            int dot = Math.Max(6, (int)Math.Round(7 * _scale));
            var dotRect = new Rectangle(pill.Right - (int)Math.Round(16 * _scale) - dot, pill.Y + (_pillH - dot) / 2, dot, dot);
            using var dotBrush = new SolidBrush(accent);
            g.FillEllipse(dotBrush, dotRect);
        }
    }

    /// <summary>
    /// The last <see cref="CaptionLines"/> wrapped lines, top-aligned, sliding up by _capScroll px
    /// while a new line comes in; lines above the island are clipped. Earlier hidden lines: a
    /// hanging "…" in the gutter (the text column never shifts). Processing: dimmed (finalizing).
    /// </summary>
    void DrawCaption(Graphics g, Rectangle pill, int a, bool finalizing)
    {
        if (_capFont == null) return;
        var col = CaptionColumn(pill.X, pill.Width);
        int top = pill.Y + _capPadV;
        var clipRect = new Rectangle(col.X - (int)Math.Ceiling(MeasureElement("…")) - 2, pill.Y + _capPadV / 3,
            pill.Right - col.X + (int)Math.Ceiling(MeasureElement("…")) + 2, pill.Height - 2 * (_capPadV / 3));
        var saved = g.Save();
        g.SetClip(Rectangle.Intersect(clipRect, pill));
        int alpha = finalizing ? (int)(a * 0.72f) : a;
        using var brush = new SolidBrush(Color.FromArgb(alpha, 248, 250, 252));
        using var dim = new SolidBrush(Color.FromArgb((int)(alpha * 0.6f), 248, 250, 252));
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        sf.LineAlignment = StringAlignment.Center;
        int extra = _capLineH > 0 ? (int)Math.Ceiling(_capScroll / _capLineH) : 0;
        int first = Math.Max(0, _capHidden - extra);
        for (int j = first; j < _capAll.Count; j++)
        {
            float y = top + (j - _capHidden) * _capLineH + _capScroll;
            var lineRect = new RectangleF(col.X, y, col.Width + _capLineH, _capLineH);
            g.DrawString(_capAll[j], _capFont, brush, lineRect, sf);
            if (j == _capHidden && _capHidden > 0)
            {
                float ew = MeasureElement("…");
                g.DrawString("…", _capFont, dim, new RectangleF(col.X - ew - 1, y, ew + 2, _capLineH), sf);
            }
        }
        g.Restore(saved);
    }

    static void DrawText(Graphics g, string text, Font font, Rectangle rect, Color color, bool center = false)
    {
        using var brush = new SolidBrush(color);
        using var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.Alignment = center ? StringAlignment.Center : StringAlignment.Near;
        sf.LineAlignment = StringAlignment.Center;
        sf.Trimming = StringTrimming.EllipsisCharacter;
        sf.FormatFlags |= StringFormatFlags.NoWrap;
        g.DrawString(text, font, brush, rect, sf);
    }

    static void DrawMicIcon(Graphics g, Rectangle r, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.4f, r.Width / 16f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var mic = new Rectangle(r.X + r.Width * 38 / 100, r.Y + r.Height * 22 / 100, r.Width * 24 / 100, r.Height * 38 / 100);
        g.DrawArc(pen, mic, 180, 180);
        g.DrawLine(pen, mic.Left, mic.Top + mic.Height / 2, mic.Left, mic.Bottom);
        g.DrawLine(pen, mic.Right, mic.Top + mic.Height / 2, mic.Right, mic.Bottom);
        g.DrawArc(pen, mic.X, mic.Bottom - mic.Height / 3, mic.Width, mic.Height * 2 / 3, 0, 180);
        g.DrawLine(pen, r.X + r.Width / 2, mic.Bottom + 2, r.X + r.Width / 2, r.Bottom - r.Height * 22 / 100);
    }

    static void DrawShieldIcon(Graphics g, Rectangle r, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.4f, r.Width / 16f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float cx = r.X + r.Width / 2f, top = r.Y + r.Height * 0.22f, bottom = r.Bottom - r.Height * 0.2f;
        float half = r.Width * 0.22f;
        var pts = new[]
        {
            new PointF(cx, top), new PointF(cx + half, top + r.Height * 0.1f), new PointF(cx + half, top + r.Height * 0.3f),
            new PointF(cx, bottom), new PointF(cx - half, top + r.Height * 0.3f), new PointF(cx - half, top + r.Height * 0.1f)
        };
        g.DrawPolygon(pen, pts);
        g.DrawLine(pen, cx, top + r.Height * 0.14f, cx, top + r.Height * 0.3f);
    }

    static void DrawAppIcon(Graphics g, Rectangle r, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.4f, r.Width / 16f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var box = Rectangle.Inflate(r, -(int)(r.Width * 0.28), -(int)(r.Height * 0.28));
        g.DrawRectangle(pen, box);
        g.DrawLine(pen, box.X, box.Y + box.Height / 3, box.Right, box.Y + box.Height / 3);
    }

    static void DrawMouseIcon(Graphics g, Rectangle r, Color color)
    {
        var body = Rectangle.Inflate(r, -(int)(r.Width * 0.28), -(int)(r.Height * 0.18));
        using var pen = new Pen(color, Math.Max(1.4f, r.Width / 16f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawEllipse(pen, body);
        g.DrawLine(pen, body.X + body.Width / 2, body.Y + 2, body.X + body.Width / 2, body.Y + body.Height / 2);
    }

    static void DrawPadIcon(Graphics g, Rectangle r, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.4f, r.Width / 16f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var body = new Rectangle(r.X + r.Width / 6, r.Y + r.Height / 3, r.Width * 2 / 3, r.Height / 3);
        g.DrawArc(pen, body.X, body.Y, body.Width, body.Height + 4, 200, 140);
        g.DrawEllipse(pen, r.X + r.Width * 0.22f, r.Y + r.Height * 0.38f, r.Width * 0.16f, r.Height * 0.16f);
        g.DrawEllipse(pen, r.X + r.Width * 0.62f, r.Y + r.Height * 0.38f, r.Width * 0.16f, r.Height * 0.16f);
    }

    static Font UiFont(float size, FontStyle style)
    {
        try { return new Font("Segoe UI Variable Display", size, style, GraphicsUnit.Pixel); }
        catch { return new Font("Segoe UI", size, style, GraphicsUnit.Pixel); }
    }

    /// <summary>Rounded rectangle; radius = height / 2 gives the classic capsule pill.</summary>
    static GraphicsPath Island(Rectangle r, int radius)
    {
        int rad = Math.Max(1, Math.Min(radius, Math.Min(r.Width, r.Height) / 2));
        if (rad * 2 >= r.Height - 1 && r.Width >= r.Height) return Capsule(r);
        var p = new GraphicsPath();
        int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _anim.Dispose();
            _capFont?.Dispose();
            _measureG?.Dispose();
            _measureBmp?.Dispose();
        }
        base.Dispose(disposing);
    }

    static GraphicsPath Capsule(Rectangle r)
    {
        var p = new GraphicsPath();
        int d = Math.Max(2, r.Height);
        if (r.Width < d) { p.AddEllipse(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 90, 180);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
        p.CloseFigure();
        return p;
    }

    void PushLayered(Bitmap bmp, int x, int y)
    {
        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        IntPtr memDc = Native.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr old = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            old = Native.SelectObject(memDc, hBitmap);
            var size = new Native.SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new Native.POINT { X = 0, Y = 0 };
            var dst = new Native.POINT { X = x, Y = y };
            var blend = new Native.BLENDFUNCTION
            {
                BlendOp = Native.AC_SRC_OVER,
                SourceConstantAlpha = 255,
                AlphaFormat = Native.AC_SRC_ALPHA
            };
            Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
        }
        finally
        {
            if (old != IntPtr.Zero) Native.SelectObject(memDc, old);
            if (hBitmap != IntPtr.Zero) Native.DeleteObject(hBitmap);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
