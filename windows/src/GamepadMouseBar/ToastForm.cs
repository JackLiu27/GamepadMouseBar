using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace GamepadMouseBar;

/// <summary>
/// Dynamic-Island style mode toast. Click-through, non-activating, custom-painted.
/// </summary>
internal sealed class ToastForm : Form
{
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    const double PeakOpacity = 0.92;
    const int FadeInMs = 160;
    const int HoldMs = 1800;
    const int FadeOutMs = 220;

    bool _mouseOn = true;
    float _scale = 1f;
    readonly System.Windows.Forms.Timer _anim = new() { Interval = 16 };
    int _phaseMs;
    enum Phase { FadeIn, Hold, FadeOut }
    Phase _phase = Phase.FadeIn;

    public ToastForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(255, 14, 17, 23); // #0E1117
        DoubleBuffered = true;
        Opacity = 0;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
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
        _mouseOn = mouseOn;
        var screen = Screen.FromPoint(Cursor.Position);
        var bounds = screen.Bounds;
        var wa = screen.WorkingArea;
        _scale = Math.Max(1f, bounds.Width / 1920f);
        int w = (int)Math.Round(420 * _scale);
        int h = (int)Math.Round(64 * _scale);
        int x = wa.Left + (wa.Width - w) / 2;
        int y = wa.Top + (int)Math.Round(bounds.Height * 0.025);
        Size = new Size(w, h);
        Location = new Point(x, y);
        ApplyPillRegion();

        if (!IsHandleCreated) CreateHandle();
        Opacity = 0;
        _phase = Phase.FadeIn;
        _phaseMs = 0;
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, w, h,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, w, h,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        Invalidate();
        _anim.Stop();
        _anim.Start();
    }

    void StepAnimation()
    {
        _phaseMs += _anim.Interval;
        switch (_phase)
        {
            case Phase.FadeIn:
                Opacity = PeakOpacity * Math.Min(1.0, _phaseMs / (double)FadeInMs);
                if (_phaseMs >= FadeInMs) { _phase = Phase.Hold; _phaseMs = 0; Opacity = PeakOpacity; }
                break;
            case Phase.Hold:
                Opacity = PeakOpacity;
                if (_phaseMs >= HoldMs) { _phase = Phase.FadeOut; _phaseMs = 0; }
                break;
            case Phase.FadeOut:
                Opacity = PeakOpacity * Math.Max(0.0, 1.0 - _phaseMs / (double)FadeOutMs);
                if (_phaseMs >= FadeOutMs)
                {
                    _anim.Stop();
                    Opacity = 0;
                    Hide();
                }
                break;
        }
    }

    void ApplyPillRegion()
    {
        using var path = Capsule(new Rectangle(0, 0, Width, Height));
        Region?.Dispose();
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.FromArgb(255, 14, 17, 23));

        var r = ClientRectangle;
        r.Inflate(-2, -2);
        Color accent = _mouseOn ? Color.FromArgb(255, 59, 130, 246) : Color.FromArgb(255, 16, 185, 129);
        using (var glow = new Pen(Color.FromArgb(90, accent), Math.Max(4f, 5f * _scale)))
        using (var path = Capsule(Rectangle.Inflate(r, 1, 1)))
            g.DrawPath(glow, path);
        using (var fill = new SolidBrush(Color.FromArgb(255, 14, 17, 23)))
        using (var path = Capsule(r))
            g.FillPath(fill, path);
        using (var border = new Pen(accent, Math.Max(2f, 2.6f * _scale)))
        using (var path = Capsule(r))
            g.DrawPath(border, path);

        int badge = Math.Max(18, (int)Math.Round(Height * 0.42));
        var badgeRect = new Rectangle(r.Left + (int)Math.Round(16 * _scale), r.Top + (r.Height - badge) / 2, badge, badge);
        using (var badgeGlow = new SolidBrush(Color.FromArgb(70, accent)))
            g.FillEllipse(badgeGlow, Rectangle.Inflate(badgeRect, (int)(4 * _scale), (int)(4 * _scale)));
        using (var badgeFill = new SolidBrush(accent))
            g.FillEllipse(badgeFill, badgeRect);

        string title = _mouseOn ? "鼠标模式 · 已开启" : "手柄模式 · 鼠标已暂停";
        string sub = _mouseOn ? "Mouse Mode ON" : "Gamepad Mode";
        var textRect = new Rectangle(badgeRect.Right + (int)Math.Round(12 * _scale), r.Top + (int)(6 * _scale),
            r.Right - badgeRect.Right - (int)Math.Round(20 * _scale), r.Height - (int)(8 * _scale));
        using var titleFont = UiFont(Math.Max(16f, 20f * _scale), FontStyle.Bold);
        using var subFont = UiFont(Math.Max(11f, 12f * _scale), FontStyle.Regular);
        var titleRect = new Rectangle(textRect.X, textRect.Y, textRect.Width, (int)(textRect.Height * 0.62));
        var subRect = new Rectangle(textRect.X, titleRect.Bottom - 2, textRect.Width, textRect.Bottom - titleRect.Bottom + 2);
        TextRenderer.DrawText(g, title, titleFont, titleRect, Color.White,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, sub, subFont, subRect, Color.FromArgb(210, 226, 232, 240),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    static Font UiFont(float size, FontStyle style)
    {
        try { return new Font("Segoe UI Variable", size, style, GraphicsUnit.Pixel); }
        catch { return new Font("Segoe UI", size, style, GraphicsUnit.Pixel); }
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
}
