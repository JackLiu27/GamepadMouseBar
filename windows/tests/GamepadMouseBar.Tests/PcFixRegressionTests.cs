using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

// Regressions from Jack's live Windows test (v3):
//  1. Create short press did nothing in non-browser apps ("create short: no action").
//  2. Options -> F11 made PauseMonitor see a "borderless fullscreen" game and pause Mouse Mode.
//  3. Fullscreen exit sent Esc and the F11 fallback back to back, toggling straight back in.

public class CreateShortPressRoutingTests
{
    [Theory]
    [InlineData("chrome", "Chrome_WidgetWin_1")]
    [InlineData("chrome.exe", "Chrome_WidgetWin_1")]
    [InlineData("msedge", "Chrome_WidgetWin_1")]
    [InlineData("firefox", "MozillaWindowClass")]
    [InlineData("brave", "Chrome_WidgetWin_1")]
    [InlineData("arc", "Chrome_WidgetWin_1")]
    [InlineData("vivaldi", "Chrome_WidgetWin_1")]
    [InlineData("opera", "Chrome_WidgetWin_1")]
    [InlineData("CHROME", "Chrome_WidgetWin_1")]
    public void Browsers_CloseTabWithCtrlW(string proc, string cls) =>
        Assert.Equal(CreateShortPressAction.CloseTab, CreateShortPress.Decide(proc, cls));

    [Theory]
    [InlineData("Spotify", "Chrome_WidgetWin_1")]
    [InlineData("酷播", "KuBoMainWnd")]
    [InlineData("Grok", "Chrome_WidgetWin_1")]
    [InlineData("Grok Bot", "Chrome_WidgetWin_1")]
    [InlineData("InDesign", "indesign")]
    [InlineData("Code", "Chrome_WidgetWin_1")]
    [InlineData("Notion", "Chrome_WidgetWin_1")]
    [InlineData("Discord", "Chrome_WidgetWin_1")]
    [InlineData("WeChat", "WeChatMainWndForPC")]
    [InlineData("ApplicationFrameHost", "ApplicationFrameWindow")] // Settings, Store apps
    [InlineData("explorer", "CabinetWClass")]                       // Explorer folder window
    [InlineData("explorer.exe", "ExploreWClass")]
    [InlineData("vlc", "Qt5QWindowIcon")]
    public void DesktopApps_CloseWindowWithWmClose(string proc, string cls) =>
        Assert.Equal(CreateShortPressAction.CloseWindow, CreateShortPress.Decide(proc, cls));

    [Theory]
    [InlineData("explorer", "Progman")]
    [InlineData("explorer", "WorkerW")]
    [InlineData("explorer", "Shell_TrayWnd")]
    [InlineData("explorer", "Shell_SecondaryTrayWnd")]
    [InlineData("explorer", "NotifyIconOverflowWindow")]
    [InlineData("explorer", "TopLevelWindowForOverflowXamlIsland")]
    [InlineData("explorer", "TaskListThumbnailWnd")]
    [InlineData("explorer", "MultitaskingViewFrame")]
    [InlineData("explorer", "XamlExplorerHostIslandWindow")]
    [InlineData("explorer", "#32770")]                // any other explorer window = shell
    [InlineData("explorer", "")]
    [InlineData("StartMenuExperienceHost", "Windows.UI.Core.CoreWindow")]
    [InlineData("SearchHost", "Windows.UI.Core.CoreWindow")]
    [InlineData("ShellExperienceHost", "Windows.UI.Core.CoreWindow")]
    [InlineData("LockApp", "Windows.UI.Core.CoreWindow")]
    [InlineData("LogonUI", "LogonUI Logon Window")]
    [InlineData("consent", "$$$Secure UAP Dummy Window Class For Interim Dialog")]
    [InlineData("Spotify", "Windows.UI.Core.CoreWindow")] // shell class wins over any process
    [InlineData("chrome", "Progman")]                     // shell class wins even for browsers
    [InlineData("SomeApp", "Shell_TrayWnd")]
    [InlineData("GamepadMouseBar", "WindowsForms10.Window.8.app.0.141b42a_r6_ad1")]
    [InlineData("gamepadmousebar.exe", "HwndWrapper[GamepadMouseBar;;1]")]
    [InlineData("", "Chrome_WidgetWin_1")]
    [InlineData("Spotify", "")]
    [InlineData(null, null)]
    public void ShellDesktopTaskbarAndOwnWindows_NoOp(string? proc, string? cls) =>
        Assert.Equal(CreateShortPressAction.None, CreateShortPress.Decide(proc, cls));

    [Fact]
    public void OwnProcessWindows_NoOp_WhateverTheirName()
    {
        // Console / HUD / keyboard windows are identified by pid, not only by name.
        Assert.Equal(CreateShortPressAction.None, CreateShortPress.Decide("dotnet", "WindowsForms10.Window", ownProcess: true));
        Assert.Equal(CreateShortPressAction.None, CreateShortPress.Decide("chrome", "Chrome_WidgetWin_1", ownProcess: true));
    }

    [Fact]
    public void InvisibleWindows_NoOp() =>
        Assert.Equal(CreateShortPressAction.None, CreateShortPress.Decide("Spotify", "Chrome_WidgetWin_1", visible: false));

    [Fact]
    public void NeverAnAltF4Path()
    {
        // The enum has no Alt+F4 / keystroke-to-desktop value at all.
        Assert.Equal(new[] { "None", "CloseTab", "CloseWindow" }, Enum.GetNames<CreateShortPressAction>());
    }
}

public class AutoPausePolicyTests
{
    static AutoPauseInput Fs(string proc, string cls, FullscreenNotifyState notify = FullscreenNotifyState.Busy,
        bool self = false, string title = "x", string description = "", bool covers = true, bool own = false) =>
        new(new ForegroundIdentity(proc, "", description, "", title), cls, covers, notify, SelfFullscreened: self, OwnProcess: own);

    static string? Reason(AutoPauseInput i, IEnumerable<string>? pause = null, IEnumerable<string>? ignore = null) =>
        AutoPausePolicy.Decide(i, pause, ignore).Reason;

    // Exactly the live failure: F11 on a browser / Electron app covers the monitor and sets QUNS_BUSY.
    [Theory]
    [InlineData("chrome", "Chrome_WidgetWin_1")]
    [InlineData("msedge", "Chrome_WidgetWin_1")]
    [InlineData("firefox", "MozillaWindowClass")]
    [InlineData("brave", "Chrome_WidgetWin_1")]
    [InlineData("arc", "Chrome_WidgetWin_1")]
    [InlineData("vivaldi", "Chrome_WidgetWin_1")]
    [InlineData("opera", "Chrome_WidgetWin_1")]
    public void FullscreenBrowsers_NeverPause(string proc, string cls)
    {
        foreach (var n in Enum.GetValues<FullscreenNotifyState>())
            Assert.Null(Reason(Fs(proc, cls, n)));
    }

    [Theory]
    [InlineData("Spotify", "Chrome_WidgetWin_1")]
    [InlineData("Grok", "Chrome_WidgetWin_1")]
    [InlineData("SomeUnknownElectronApp", "Chrome_WidgetWin_1")] // any Electron / Chromium window
    [InlineData("Code", "Chrome_WidgetWin_1")]
    [InlineData("Notion", "Chrome_WidgetWin_1")]
    [InlineData("Slack", "Chrome_WidgetWin_1")]
    [InlineData("Discord", "Chrome_WidgetWin_1")]
    [InlineData("Telegram", "Qt51517QWindowIcon")]
    [InlineData("WeChat", "WeChatMainWndForPC")]
    [InlineData("Weixin", "Qt51514QWindowIcon")]
    [InlineData("InDesign", "indesign")]
    [InlineData("Photoshop", "Photoshop")]
    [InlineData("explorer", "CabinetWClass")]
    [InlineData("WINWORD", "OpusApp")]
    [InlineData("POWERPNT", "screenClass")] // slide show = presentation mode
    public void FullscreenDesktopApps_NeverPause(string proc, string cls)
    {
        foreach (var n in Enum.GetValues<FullscreenNotifyState>())
            Assert.Null(Reason(Fs(proc, cls, n)));
    }

    [Fact]
    public void ChinesePlayerByDescriptionOrTitle_NeverPause_AndGetsVideoDpad()
    {
        var d = AutoPausePolicy.Decide(Fs("KuBo", "KuBoWnd", description: "酷播播放器"));
        Assert.Null(d.Reason);
        Assert.True(d.FullscreenVideo);
        Assert.Null(Reason(Fs("player", "Wnd", title: "电影 - 酷播")));
    }

    [Fact]
    public void WindowWeFullscreened_NeverPause_EvenIfUnknown()
    {
        // An unknown app (not in any list) we put into full screen with Options/F11.
        Assert.Equal("fullscreen game", Reason(Fs("SomeTool", "SomeToolWnd")));
        foreach (var n in Enum.GetValues<FullscreenNotifyState>())
        {
            var d = AutoPausePolicy.Decide(Fs("SomeTool", "SomeToolWnd", n, self: true));
            Assert.Null(d.Reason);
            Assert.False(d.FullscreenVideo); // not a player: d-pad keeps its normal mapping
        }
    }

    [Fact]
    public void DesktopShellAndOwnWindows_NeverPause()
    {
        Assert.Null(Reason(Fs("explorer", "Progman", title: "")));
        Assert.Null(Reason(Fs("explorer", "WorkerW", title: "")));
        Assert.Null(Reason(Fs("", "Shell_TrayWnd")));
        Assert.Null(Reason(Fs("GamepadMouseBar", "WindowsForms10.Window")));
        Assert.Null(Reason(Fs("dotnet", "WindowsForms10.Window", own: true)));
    }

    // Real games must keep pausing.
    [Theory]
    [InlineData("eldenring", "ELDEN RING™", FullscreenNotifyState.D3DFullScreen)]
    [InlineData("Cyberpunk2077", "UnrealWindow", FullscreenNotifyState.Busy)]
    [InlineData("Hades", "SDL_app", FullscreenNotifyState.Busy)]
    [InlineData("GenshinImpact", "UnityWndClass", FullscreenNotifyState.None)]       // borderless
    [InlineData("Minecraft.Windows", "Windows.UI.Core.CoreWindow", FullscreenNotifyState.Busy)] // Store game
    [InlineData("ForzaHorizon5", "ApplicationFrameWindow", FullscreenNotifyState.D3DFullScreen)]
    [InlineData("doom", "Vulkan", FullscreenNotifyState.Busy)]
    public void RealFullscreenGames_StillPause(string proc, string cls, FullscreenNotifyState n)
    {
        string? r = Reason(Fs(proc, cls, n));
        Assert.NotNull(r);
        Assert.Equal(n == FullscreenNotifyState.None ? "borderless fullscreen" : "fullscreen game", r);
    }

    [Fact]
    public void ExclusiveFullscreenGame_PausesEvenWithoutCoveringRect() =>
        Assert.Equal("fullscreen game", Reason(Fs("game", "GameWnd", FullscreenNotifyState.D3DFullScreen, covers: false)));

    [Fact]
    public void SteamAndPauseList_StillPause_EvenOverOtherRules()
    {
        var steam = Fs("chrome", "Chrome_WidgetWin_1") with { SteamGameRunning = true };
        Assert.Equal("Steam game", Reason(steam));
        Assert.Equal("Spotify", Reason(Fs("Spotify", "Chrome_WidgetWin_1", covers: false, notify: FullscreenNotifyState.None),
            pause: new[] { "spotify.exe" }));
    }

    [Fact]
    public void IgnoreList_NeverPauses() =>
        Assert.Null(Reason(Fs("MyEmulatorFrontend", "Wnd"), ignore: new[] { "MyEmulatorFrontend" }));

    [Fact]
    public void WindowedApps_DoNotPause() =>
        Assert.Null(Reason(Fs("SomeTool", "Wnd", FullscreenNotifyState.None, covers: false)));
}

public class SelfFullscreenRegistryTests
{
    [Fact]
    public void Mark_KeepsWindowExemptWhileFullscreen()
    {
        var r = new SelfFullscreenRegistry();
        r.Mark(42, 10);
        Assert.True(r.Observe(42, isFullscreen: false, now: 10.1)); // F11 still animating
        Assert.True(r.Observe(42, isFullscreen: true, now: 11));
        Assert.True(r.Observe(42, isFullscreen: true, now: 500));
        Assert.False(r.Observe(7, isFullscreen: true, now: 11));
    }

    [Fact]
    public void LeftFullscreenSomeOtherWay_DropsMarkAfterGrace()
    {
        var r = new SelfFullscreenRegistry();
        r.Mark(42, 10);
        Assert.False(r.Observe(42, isFullscreen: false, now: 10 + SelfFullscreenRegistry.GraceSeconds + 0.1));
        Assert.False(r.IsMarked(42));
        Assert.False(r.Observe(42, isFullscreen: true, now: 20)); // later fullscreen judged normally
    }

    [Fact]
    public void ZeroHandle_Ignored_AndSizeBounded()
    {
        var r = new SelfFullscreenRegistry();
        r.Mark(0, 1);
        Assert.Equal(0, r.Count);
        for (int i = 1; i <= 100; i++) r.Mark(i, 1);
        Assert.InRange(r.Count, 1, 32);
        Assert.True(r.IsMarked(100));
    }
}

/// <summary>Simulated window + virtual clock. Keys take effect after a latency, like a real app.</summary>
sealed class FakeFullscreenHost : IFullscreenHost
{
    public long Hwnd = 100;
    public long Foreground = 100;
    public bool Exists = true;
    public bool Fullscreen;
    public bool EscExits = true;   // e.g. Spotify / YouTube video full screen; Chrome F11 mode ignores Esc
    public bool F11Toggles = true;
    public int LatencyMs = 40;
    public bool EscSwitchesForeground;
    public double NowMs;
    public readonly List<(string Key, double AtMs)> Keys = new();
    public readonly List<string> Logs = new();
    readonly List<(double AtMs, Action Apply)> _pending = new();

    public long ForegroundWindow() => Foreground;
    public bool IsWindow(long hwnd) => hwnd == Hwnd && Exists;
    public bool IsFullscreen(long hwnd) => hwnd == Hwnd && Exists && Fullscreen;
    public void TapEscape()
    {
        Keys.Add(("Esc", NowMs));
        if (Foreground != Hwnd) return;
        if (EscSwitchesForeground) { Foreground = 999; return; }
        if (EscExits) _pending.Add((NowMs + LatencyMs, () => Fullscreen = false));
    }
    public void TapF11()
    {
        Keys.Add(("F11", NowMs));
        if (Foreground == Hwnd && F11Toggles) _pending.Add((NowMs + LatencyMs, () => Fullscreen = !Fullscreen));
    }
    public void Sleep(int ms) => Advance(ms);
    public double Now() => NowMs / 1000.0;
    public void Log(string message) => Logs.Add(message);

    public void Advance(double ms)
    {
        NowMs += ms;
        foreach (var p in _pending.Where(p => p.AtMs <= NowMs).ToList())
        {
            p.Apply();
            _pending.Remove(p);
        }
    }
}

public class FullscreenTogglerTests
{
    static (FullscreenToggler T, FakeFullscreenHost H, SelfFullscreenRegistry R) Make(Action<FakeFullscreenHost>? setup = null)
    {
        var h = new FakeFullscreenHost();
        setup?.Invoke(h);
        var r = new SelfFullscreenRegistry();
        return (new FullscreenToggler(h, r), h, r);
    }

    [Fact]
    public void Enter_SendsF11_MarksWindow_WaitsUntilReallyFullscreen()
    {
        var (t, h, r) = Make();
        Assert.Equal(FullscreenToggleResult.Entered, t.Toggle());
        Assert.Equal(new[] { "F11" }, h.Keys.Select(k => k.Key));
        Assert.True(h.Fullscreen);
        Assert.True(r.IsMarked(h.Hwnd));
    }

    [Fact]
    public void Exit_EscWorks_NoF11Fallback()
    {
        var (t, h, r) = Make(x => x.Fullscreen = true);
        r.Mark(h.Hwnd, 0);
        Assert.Equal(FullscreenToggleResult.ExitedByEsc, t.Toggle());
        Assert.Equal(new[] { "Esc" }, h.Keys.Select(k => k.Key));
        Assert.False(h.Fullscreen);
        Assert.False(r.IsMarked(h.Hwnd));
    }

    [Fact]
    public void Exit_EscIgnored_F11OnlyAfter150ms()
    {
        // Chrome's F11 mode ignores Esc: F11 must follow, but only after the 150 ms re-check.
        var (t, h, _) = Make(x => { x.Fullscreen = true; x.EscExits = false; });
        Assert.Equal(FullscreenToggleResult.ExitedByF11, t.Toggle());
        Assert.Equal(new[] { "Esc", "F11" }, h.Keys.Select(k => k.Key));
        Assert.True(h.Keys[1].AtMs - h.Keys[0].AtMs >= FullscreenToggler.EscCheckMs);
        Assert.InRange(h.Keys[1].AtMs - h.Keys[0].AtMs, FullscreenToggler.EscCheckMs, FullscreenToggler.EscCheckMs + FullscreenToggler.PollMs);
        Assert.False(h.Fullscreen);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    [InlineData(120)]
    [InlineData(149)]
    public void Exit_EscTakesUpTo150ms_NeverDoubleTogglesBackIn(int latency)
    {
        // The live bug: Esc and F11 in the same instant re-entered full screen.
        var (t, h, _) = Make(x => { x.Fullscreen = true; x.LatencyMs = latency; });
        Assert.Equal(FullscreenToggleResult.ExitedByEsc, t.Toggle());
        Assert.DoesNotContain(h.Keys, k => k.Key == "F11");
        h.Advance(1000);
        Assert.False(h.Fullscreen);
    }

    [Fact]
    public void Exit_NoF11_IfEscChangedTheForeground()
    {
        var (t, h, _) = Make(x => { x.Fullscreen = true; x.EscSwitchesForeground = true; });
        Assert.Equal(FullscreenToggleResult.ExitForegroundChanged, t.Toggle());
        Assert.Equal(new[] { "Esc" }, h.Keys.Select(k => k.Key));
    }

    [Fact]
    public void Exit_WindowClosedByEsc_NoF11()
    {
        // Esc closes the window outright (e.g. a fullscreen image viewer): never F11 into whatever is next.
        var h = new FakeFullscreenHost { Fullscreen = true, EscExits = false };
        var r = new SelfFullscreenRegistry();
        r.Mark(h.Hwnd, 0);
        var res = new FullscreenToggler(new ClosingHost(h), r).Toggle();
        Assert.Equal(FullscreenToggleResult.ExitedByEsc, res);
        Assert.DoesNotContain(h.Keys, k => k.Key == "F11");
        Assert.False(r.IsMarked(h.Hwnd));
    }

    sealed class ClosingHost : IFullscreenHost
    {
        readonly FakeFullscreenHost _h;
        public ClosingHost(FakeFullscreenHost h) => _h = h;
        public long ForegroundWindow() => _h.ForegroundWindow();
        public bool IsWindow(long hwnd) => _h.IsWindow(hwnd);
        public bool IsFullscreen(long hwnd) => _h.IsFullscreen(hwnd);
        public void TapEscape() { _h.TapEscape(); _h.Exists = false; }
        public void TapF11() => _h.TapF11();
        public void Sleep(int ms) => _h.Sleep(ms);
        public double Now() => _h.Now();
        public void Log(string message) => _h.Log(message);
    }

    [Fact]
    public void Exit_StuckWindow_ReportsFailure_AndKeepsMark()
    {
        var (t, h, r) = Make(x => { x.Fullscreen = true; x.EscExits = false; x.F11Toggles = false; });
        r.Mark(h.Hwnd, 0);
        Assert.Equal(FullscreenToggleResult.ExitFailed, t.Toggle());
        Assert.Equal(new[] { "Esc", "F11" }, h.Keys.Select(k => k.Key));
        Assert.True(r.IsMarked(h.Hwnd)); // still fullscreen because of us: still never a game
    }

    [Fact]
    public void Enter_SlowApp_StillReportsEnteredWithinSettle()
    {
        var (t, h, _) = Make(x => x.LatencyMs = 300);
        Assert.Equal(FullscreenToggleResult.Entered, t.Toggle());
        Assert.True(h.Fullscreen);
    }

    [Fact]
    public void NoForegroundWindow_DoesNothing()
    {
        var (t, h, _) = Make(x => x.Foreground = 0);
        Assert.Equal(FullscreenToggleResult.NoWindow, t.Toggle());
        Assert.Empty(h.Keys);
    }

    [Theory]
    [InlineData(true, 40)]   // Esc exits (video / Spotify style)
    [InlineData(false, 40)]  // Esc ignored, F11 exits (Chrome F11 style)
    [InlineData(true, 140)]  // slow app
    [InlineData(false, 250)] // slow app that ignores Esc
    public void RepeatedOptionsPresses_ToggleCleanly_StateMatchesReality(bool escExits, int latency)
    {
        var (t, h, r) = Make(x => { x.EscExits = escExits; x.LatencyMs = latency; });
        for (int press = 0; press < 10; press++)
        {
            bool wasFullscreen = h.Fullscreen;
            var res = t.Toggle();
            h.Advance(400); // Options debounce: presses at least 0.4 s apart
            Assert.Equal(!wasFullscreen, h.Fullscreen);
            if (wasFullscreen)
            {
                Assert.True(res is FullscreenToggleResult.ExitedByEsc or FullscreenToggleResult.ExitedByF11, res.ToString());
                Assert.False(r.IsMarked(h.Hwnd));
            }
            else
            {
                Assert.Equal(FullscreenToggleResult.Entered, res);
                Assert.True(r.IsMarked(h.Hwnd));
            }
        }
        Assert.False(h.Fullscreen);
    }

    [Fact]
    public void BackToBackPresses_SerializedOnWorker_StillAlternate()
    {
        // Presses queued on the FIFO key worker run one after another with no gap between them:
        // each one must still see the state the previous one really produced.
        var (t, h, _) = Make(x => { x.EscExits = false; x.LatencyMs = 100; });
        var states = new List<bool>();
        for (int i = 0; i < 6; i++) { t.Toggle(); states.Add(h.Fullscreen); }
        Assert.Equal(new[] { true, false, true, false, true, false }, states);
    }

    [Fact]
    public void WeFullscreened_ThenPauseMonitorSeesIt_NoAutoPause()
    {
        // End to end: Options -> F11 on an unknown app -> the policy must not call it a game.
        var (t, h, r) = Make();
        t.Toggle();
        bool self = r.Observe(h.Hwnd, h.IsFullscreen(h.Hwnd), h.Now());
        var input = new AutoPauseInput(new ForegroundIdentity("UnknownApp"), "UnknownWnd", true, FullscreenNotifyState.Busy,
            SelfFullscreened: self);
        Assert.Null(AutoPausePolicy.Decide(input).Reason);
    }
}
