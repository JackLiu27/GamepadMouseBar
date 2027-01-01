using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// Start / Search detection on JackPC (Windows 11 build 26300, 4K 3840 x 2160 at 200 %, work area
/// 3840 x 2064, taskbar 96 px): the open Start / Search CoreWindow may be a transparent frame over the
/// whole monitor or work area, the real panel (~1320 x 1440 px) is inside it. Nothing may be
/// detected while Start / Search are closed, and TextInputHost (visible, cloaked, fullscreen) is
/// never a flyout.
/// </summary>
public class ShellFlyoutDetectionTests
{
    static readonly PixelRect Monitor = new(0, 0, 3840, 2160);
    static readonly PixelRect WorkArea = new(0, 0, 3840, 2064);
    const double Dpi = 2.0;
    static readonly PixelRect StartPanel = new(1260, 600, 1320, 1440);

    static ShellWindowFacts W(string process, PixelRect bounds, bool visible = true, int cloaked = 0, bool fg = true,
        bool cloakOk = true, bool iconic = false, string cls = "Windows.UI.Core.CoreWindow", long hwnd = 0x1234) =>
        new(hwnd, process, cls, "", visible, iconic, cloakOk, cloaked, bounds, fg);

    static ShellFlyoutScan Resolve(PixelRect? uia, bool left, params ShellWindowFacts[] windows) =>
        ShellFlyoutResolver.Resolve(windows, Monitor, WorkArea, Dpi, _ => uia, left);

    [Fact]
    public void FullscreenStartFrame_WithUiaPanel_UsesThePanel()
    {
        var scan = Resolve(StartPanel, false, W("StartMenuExperienceHost", Monitor));
        Assert.Equal(new[] { StartPanel }, scan.Obstacles.ToArray());
        Assert.Equal(ShellObstacleSource.Automation, scan.Reports[0].Source);
        Assert.Equal(ShellWindowVerdict.Frame, scan.Reports[0].Verdict);
    }

    [Fact]
    public void WorkAreaSizedFrame_IsAFrameToo_NotAPanelCoveringEverything()
    {
        // 3840 x 2064 is 95.6 % of the monitor: PR #23's 97 % rule would have taken it as a panel.
        var c = ShellFlyoutClassifier.Classify(W("SearchHost", WorkArea), Monitor, WorkArea, Dpi);
        Assert.Equal(ShellWindowVerdict.Frame, c.Verdict);
        var scan = Resolve(null, false, W("SearchHost", WorkArea));
        Assert.Single(scan.Obstacles);
        Assert.NotEqual(WorkArea, scan.Obstacles[0]);
    }

    [Fact]
    public void FullscreenFrame_NoPanelYet_FallsBackToTheEstimate()
    {
        var scan = Resolve(null, false, W("SearchHost", Monitor));   // Start shown by SearchHost
        var r = Assert.Single(scan.Obstacles);
        Assert.Equal(ShellObstacleSource.Estimate, scan.Reports[0].Source);
        Assert.Equal(ShellPanelEstimate.StartPanel(Monitor, WorkArea, Dpi, false), r);
        // Centered, just above the taskbar, about the size of the real panel.
        Assert.InRange(r.CenterX, 1919, 1921);
        Assert.Equal(WorkArea.Bottom - 24, r.Bottom);
        Assert.True(r.Width >= StartPanel.Width && r.Height >= StartPanel.Height, "never smaller than the measured panel: " + r);
        Assert.True(r.Width <= StartPanel.Width * 1.2 && r.Height <= StartPanel.Height * 1.2, "not grossly larger: " + r);
        Assert.True(WorkArea.ContainsRect(r));
    }

    [Fact]
    public void ImplausibleUiaPanel_FallsBackToTheEstimate()
    {
        var scan = Resolve(Monitor, false, W("StartMenuExperienceHost", Monitor));
        Assert.Equal(ShellObstacleSource.Estimate, scan.Reports[0].Source);
    }

    [Fact]
    public void FrameNotInTheForeground_NeverMovesTheKeyboard()
    {
        var scan = Resolve(null, false, W("StartMenuExperienceHost", Monitor, fg: false));
        Assert.Empty(scan.Obstacles);
        Assert.Equal(ShellRejectReason.FrameNotForeground, scan.Reports[0].Reason);
        // Even with a UI Automation answer: an idle transparent host is not an open flyout.
        Assert.Empty(Resolve(StartPanel, false, W("SearchHost", Monitor, fg: false)).Obstacles);
    }

    [Fact]
    public void OtherHostFrame_WithoutPanel_IsRejected_NotEstimated()
    {
        var scan = Resolve(null, false, W("ShellExperienceHost", Monitor));
        Assert.Empty(scan.Obstacles);
        Assert.Equal(ShellRejectReason.FrameNoPanel, scan.Reports[0].Reason);
        var withPanel = Resolve(new PixelRect(3000, 900, 760, 1100), false, W("ShellExperienceHost", Monitor));
        Assert.Single(withPanel.Obstacles);
    }

    [Fact]
    public void ClosedStartAndSearch_NothingDetected()
    {
        // Closed: no windows at all (created lazily), or alive but cloaked / hidden.
        Assert.Empty(Resolve(null, false).Obstacles);
        var scan = Resolve(null, false,
            W("StartMenuExperienceHost", Monitor, cloaked: 2, fg: false),
            W("SearchHost", StartPanel, visible: false, fg: false),
            W("ShellHost", new PixelRect(0, 0, 1, 1), visible: false, fg: false, cls: "Windows.UI.Core.CoreWindow"));
        Assert.Empty(scan.Obstacles);
        Assert.Equal(new[] { ShellRejectReason.Cloaked, ShellRejectReason.NotVisible, ShellRejectReason.NotVisible },
            scan.Reports.Select(r => r.Reason).ToArray());
    }

    [Fact]
    public void TextInputHost_IsNeverAFlyout()
    {
        // The real JackPC window: 'Windows Input Experience', visible, DWMWA_CLOAKED = 2, fullscreen.
        var tih = W("TextInputHost", Monitor, cloaked: 2, fg: false);
        Assert.Equal(ShellRejectReason.InputHost, ShellFlyoutClassifier.Classify(tih, Monitor, WorkArea, Dpi).Reason);
        // Even shown, uncloaked, panel-sized and in the foreground (emoji panel / IME candidates).
        var shown = W("TextInputHost.exe", new PixelRect(1400, 1200, 800, 600), fg: true);
        Assert.Empty(Resolve(StartPanel, false, shown).Obstacles);
        Assert.Equal(ShellRejectReason.InputHost, Resolve(null, false, shown).Reports[0].Reason);
        Assert.True(ShellFlyoutClassifier.IsWatched("TextInputHost"), "watched, so the log proves it was excluded");
    }

    [Fact]
    public void PanelSizedWindow_IsUsedAsItIs_EvenWithoutForeground()
    {
        var scan = Resolve(null, false, W("StartMenuExperienceHost", StartPanel, fg: false));
        Assert.Equal(new[] { StartPanel }, scan.Obstacles.ToArray());
        Assert.Equal(ShellObstacleSource.Window, scan.Reports[0].Source);
    }

    [Theory]
    [InlineData(false, true, 0, false, ShellRejectReason.NotVisible)]
    [InlineData(true, false, 0, false, ShellRejectReason.CloakUnknown)]
    [InlineData(true, true, 1, false, ShellRejectReason.Cloaked)]
    [InlineData(true, true, 0, true, ShellRejectReason.Minimized)]
    public void RejectionReasons(bool visible, bool cloakOk, int cloaked, bool iconic, ShellRejectReason reason)
    {
        var c = ShellFlyoutClassifier.Classify(W("SearchHost", StartPanel, visible, cloaked, cloakOk: cloakOk, iconic: iconic), Monitor, WorkArea, Dpi);
        Assert.Equal(ShellWindowVerdict.Rejected, c.Verdict);
        Assert.Equal(reason, c.Reason);
    }

    [Fact]
    public void MoreRejectionReasons()
    {
        Assert.Equal(ShellRejectReason.TooSmall, ShellFlyoutClassifier.Classify(W("SearchHost", new PixelRect(0, 0, 80, 80)), Monitor, WorkArea, Dpi).Reason);
        Assert.Equal(ShellRejectReason.OffMonitor, ShellFlyoutClassifier.Classify(W("SearchHost", new PixelRect(-32000, -32000, 1400, 1400)), Monitor, WorkArea, Dpi).Reason);
        Assert.Equal(ShellRejectReason.NotHostProcess, ShellFlyoutClassifier.Classify(W("explorer", StartPanel), Monitor, WorkArea, Dpi).Reason);
    }

    [Fact]
    public void TwoFramesOfStartAndSearch_OneEstimatedPanel()
    {
        var scan = Resolve(null, false, W("StartMenuExperienceHost", Monitor, hwnd: 1), W("SearchHost", WorkArea, hwnd: 2));
        Assert.Single(scan.Obstacles);
        Assert.Equal(2, scan.Reports.Count(r => r.Source == ShellObstacleSource.Estimate));
    }

    [Fact]
    public void Estimate_LeftAlignedTaskbar_AndOtherGeometry()
    {
        var left = ShellPanelEstimate.StartPanel(Monitor, WorkArea, Dpi, true);
        Assert.Equal(24, left.X);
        Assert.Equal(WorkArea.Bottom - 24, left.Bottom);
        // 1080p at 100 %, taskbar 48.
        var hd = ShellPanelEstimate.StartPanel(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1032), 1.0, false);
        Assert.Equal(new PixelRect(600, 1032 - 12 - 760, 720, 760), hd);
        // Auto-hide taskbar (work area = monitor): still above where the taskbar pops up.
        var auto = ShellPanelEstimate.StartPanel(Monitor, Monitor, Dpi, false);
        Assert.True(auto.Bottom <= Monitor.Bottom - 96);
        // Top taskbar.
        var top = ShellPanelEstimate.StartPanel(Monitor, new PixelRect(0, 96, 3840, 2064), Dpi, false);
        Assert.Equal(96 + 24, top.Y);
        // A tiny work area: clamped inside.
        var small = ShellPanelEstimate.StartPanel(new PixelRect(0, 0, 800, 600), new PixelRect(0, 0, 800, 552), 1.0, false);
        Assert.True(new PixelRect(0, 0, 800, 552).ContainsRect(small), small.ToString());
    }

    [Fact]
    public void ChoosePanel_LargestNonFrameElement()
    {
        var rects = new[]
        {
            Monitor,                                   // the frame itself
            new PixelRect(0, 0, 3840, 2064),            // a transparent dismiss layer
            StartPanel,                                 // the panel
            new PixelRect(1300, 650, 1240, 120),        // its search box (thin: not a panel)
            new PixelRect(1300, 800, 200, 200),         // a tile
        };
        Assert.Equal(StartPanel, ShellPanelLocator.ChoosePanel(rects, Monitor, WorkArea, Dpi));
        Assert.Null(ShellPanelLocator.ChoosePanel(new[] { Monitor, new PixelRect(1300, 800, 200, 200) }, Monitor, WorkArea, Dpi));
        Assert.Null(ShellPanelLocator.ChoosePanel(Array.Empty<PixelRect>(), Monitor, WorkArea, Dpi));
    }

    [Fact]
    public void KeyboardAtTopHome_MovesClearOfTheEstimatedPanel_AndBackWhenClosed()
    {
        // The JackPC keyboard: home at the top, 749,37 2342 x 796; the Start panel reaches up to y ~600.
        var home = new PixelRect(749, 37, 2342, 796);
        var avoider = new KeyboardOcclusionAvoider();
        var open = Resolve(null, false, W("StartMenuExperienceHost", Monitor)).Obstacles;
        var step = avoider.Update(new KeyboardPlacementInput(WorkArea, 2342, 796, home, open, null, 37, 24), 0);
        Assert.Equal(KeyboardAvoidEvent.Moved, step.Event);
        Assert.Equal(KeyboardPlacementKind.Clear, step.Kind);
        Assert.True(KeyboardPlacement.IsClear(step.Rect, open, 24), step.Rect + " vs " + open[0]);
        Assert.True(WorkArea.ContainsRect(step.Rect));
        Assert.True(step.Scale >= KeyboardPlacement.MinScale);

        var closed = Resolve(null, false).Obstacles;
        avoider.Update(new KeyboardPlacementInput(WorkArea, 2342, 796, home, closed, null, 37, 24), 0.2);
        var back = avoider.Update(new KeyboardPlacementInput(WorkArea, 2342, 796, home, closed, null, 37, 24), 0.6);
        Assert.Equal(KeyboardAvoidEvent.Restored, back.Event);
        Assert.Equal(home, back.Rect);
    }

    [Fact]
    public void LegacyPolicy_Unchanged()
    {
        // IsShownFlyout (the panel-sized test) still rejects a full-monitor host.
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 0, Monitor, Monitor, Dpi));
        Assert.True(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 0, StartPanel, Monitor, Dpi));
    }

    [Fact]
    public void Diagnostics_DescribeFoundAndRejected()
    {
        var scan = Resolve(null, false,
            W("SearchHost", Monitor, hwnd: 0xabc),
            W("TextInputHost", Monitor, cloaked: 2, fg: false, hwnd: 0xdef) with { Title = "Windows Input Experience" });
        string line = ShellFlyoutDiagnostics.Line("keyboard: flyout scan at show", scan.Reports);
        Assert.Contains("SearchHost [Windows.UI.Core.CoreWindow]", line);
        Assert.Contains("estimated Start/Search panel", line);
        Assert.Contains("fg", line);
        Assert.Contains("\"Windows Input Experience\"", line);
        Assert.Contains("cloak=2", line);
        Assert.Contains("rejected: input host", line);
        Assert.EndsWith("no shell flyout windows", ShellFlyoutDiagnostics.Line("x", Array.Empty<ShellCandidateReport>()));
    }

    [Fact]
    public void Signature_StableForTheSameScene_ChangesWhenSomethingOpens()
    {
        var closed = Resolve(null, false, W("TextInputHost", Monitor, cloaked: 2, fg: false));
        var open = Resolve(null, false, W("TextInputHost", Monitor, cloaked: 2, fg: false), W("SearchHost", Monitor, hwnd: 9));
        var again = Resolve(null, false, W("TextInputHost", Monitor, cloaked: 2, fg: false), W("SearchHost", Monitor, hwnd: 9));
        Assert.Equal(ShellFlyoutDiagnostics.Signature(open.Reports), ShellFlyoutDiagnostics.Signature(again.Reports));
        Assert.NotEqual(ShellFlyoutDiagnostics.Signature(closed.Reports), ShellFlyoutDiagnostics.Signature(open.Reports));
    }

    [Fact]
    public void LogGate_ForcedAtShow_ChangesRateLimited_FinalStateStillLogged()
    {
        var g = new ShellFlyoutLogGate();
        Assert.True(g.ShouldLog("a", 0, forced: true));
        Assert.False(g.ShouldLog("a", 0.2, forced: false), "unchanged");
        Assert.False(g.ShouldLog("b", 0.5, forced: false), "changed, but inside the interval");
        Assert.False(g.ShouldLog("c", 0.8, forced: false));
        Assert.True(g.ShouldLog("c", 1.0, forced: false), "the latest state once the interval is over");
        Assert.False(g.ShouldLog("c", 5, forced: false));
        Assert.True(g.ShouldLog("c", 5.1, forced: true), "forced (keyboard shown again) always logs");
        g.Reset();
        Assert.True(g.ShouldLog("c", 5.2, forced: false));
    }
}
