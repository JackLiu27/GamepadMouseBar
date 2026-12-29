using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Seat rules. Same vectors as Tests/macos/main.swift (SeatManager).</summary>
public class SeatTests
{
    static SeatPad P(string id, string? key = null, int rank = 0, bool used = true) => new(id, key ?? id, rank, used);

    [Fact]
    public void LaunchWithTwoControllers_PrefersEdgeOverConnectionOrder()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("ds", rank: 1), P("edge", rank: 2) }, 0);
        Assert.True(m.IsEnabled("edge"));
        Assert.False(m.IsEnabled("ds"));
        Assert.True(m.IsPrimary("edge"));
        Assert.Equal(1, m.SeatNumber("edge"));
        Assert.Equal(2, m.SeatNumber("ds"));
    }

    [Fact]
    public void Enabling2P_IsAdditiveAndNeverSteals1P()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("edge", rank: 2) }, 0);
        m.Sync(new[] { P("edge", rank: 2), P("xinput:1") }, 5);
        Assert.True(m.Toggle("xinput:1"));
        Assert.True(m.IsEnabled("edge"));
        Assert.True(m.IsEnabled("xinput:1"));
        Assert.True(m.IsPrimary("edge"));
    }

    [Fact]
    public void Primary_ReconnectsWithin_Grace_While2PStays_RegainsMouseMode()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("a1", "edge", 2), P("kid", "kid", 1) }, 0);
        m.Sync(new[] { P("kid", "kid", 1) }, 10);
        Assert.False(m.IsEnabled("kid"));   // fallback waits for the settle window
        m.Sync(new[] { P("kid", "kid", 1), P("a2", "edge", 2) }, 11);
        Assert.True(m.IsEnabled("a2"));
        Assert.True(m.IsPrimary("a2"));
        Assert.False(m.IsEnabled("kid"));
    }

    [Fact]
    public void Primary_ReconnectsAfterGrace_While2PStays_StillRegainsMouseMode()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("a1", "edge", 2), P("kid", "kid", 1) }, 0);
        m.Sync(new[] { P("kid", "kid", 1) }, 10);
        m.Sync(new[] { P("kid", "kid", 1) }, 13);
        Assert.True(m.IsEnabled("kid"));     // sole pad, nobody on: fallback
        m.Sync(new[] { P("kid", "kid", 1), P("a2", "edge", 2) }, 200);
        Assert.True(m.IsEnabled("a2"));
        Assert.True(m.IsPrimary("a2"));
        Assert.True(m.IsEnabled("kid"));     // additive
    }

    [Fact]
    public void Fallback_NeverReEnablesAPadTheUserSwitchedOff()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("edge") }, 0);
        Assert.False(m.Toggle("edge"));
        m.Sync(new[] { P("edge") }, 100);
        Assert.False(m.IsEnabled("edge"));
    }

    [Fact]
    public void Streaming_TwoPadsArriveInRandomOrder_Previous1PWins()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("path-edge", rank: 1), P("path-kid", rank: 1) }, 0);
        m.Sync(Array.Empty<SeatPad>(), 10);
        m.Sync(new[] { P("path-kid", rank: 1) }, 50);
        m.Sync(new[] { P("path-kid", rank: 1), P("path-edge", rank: 1) }, 50.4);
        Assert.True(m.IsEnabled("path-edge"));
        Assert.True(m.IsPrimary("path-edge"));
        Assert.False(m.IsEnabled("path-kid"));
    }

    [Fact]
    public void Streaming_LowerRankFirst_EdgeWithinSettleTakesOver()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("ds", rank: 1) }, 0);
        m.Sync(new[] { P("ds", rank: 1), P("edge", rank: 2) }, 1);
        Assert.True(m.IsPrimary("edge"));
        Assert.True(m.IsEnabled("edge"));
        Assert.False(m.IsEnabled("ds"));
    }

    [Fact]
    public void UnusedPads_AreNotElected()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("phantom", rank: 1, used: false) }, 0);
        Assert.False(m.IsEnabled("phantom"));
        m.Sync(new[] { P("phantom", rank: 1, used: false), P("real", rank: 1) }, 1);
        Assert.True(m.IsPrimary("real"));
        Assert.True(m.IsEnabled("real"));
    }

    [Fact]
    public void PausedOverride_SurvivesABriefDropout()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("p1"), P("p2") }, 0);
        Assert.True(m.Toggle("p2", paused: true));
        m.Sync(new[] { P("p1") }, 5);
        m.Sync(new[] { P("p1"), P("p2") }, 6);
        Assert.True(m.IsActive("p2", paused: true));
        Assert.False(m.IsActive("p1", paused: true));
    }

    [Fact]
    public void Resume_EnablesThePrimaryWhenEveryoneIsOff()
    {
        var m = new ControllerMouseModes();
        m.Sync(new[] { P("kid", rank: 0), P("edge", rank: 2) }, 0);
        m.Toggle("edge");
        m.Resume(stillPaused: false);
        Assert.True(m.IsEnabled("edge"));
        Assert.False(m.IsEnabled("kid"));
    }

    [Fact]
    public void StalePadRule_AndSeatRank()
    {
        var hid = new PadSnapshot { Id = "hid", IsDualSense = true, LastReportAt = 10 };
        Assert.False(PadSource.IsStale(hid, 10 + PadSource.HidStaleSeconds - 1));
        Assert.True(PadSource.IsStale(hid, 10 + PadSource.HidStaleSeconds + 1));
        Assert.False(PadSource.IsStale(new PadSnapshot { Id = "xinput:0" }, 1e6));
        Assert.Equal(1, PadSource.SeatRank(hid));
        Assert.Equal(2, PadSource.SeatRank(new PadSnapshot { IsDualSense = true, IsDualSenseEdge = true }));
        Assert.Equal(0, PadSource.SeatRank(new PadSnapshot { Id = "xinput:0" }));
    }
}

public class FnGuardTests
{
    [Fact]
    public void FnTriangle_IsHeldBackUntilReleased_EvenIfFnIsReleasedFirst()
    {
        var g = new FnGuard();
        var pad = new PadSnapshot { FnR = true };
        g.Apply(pad);
        pad = new PadSnapshot { FnR = true, Triangle = true };
        g.Apply(pad);
        Assert.False(pad.Triangle);
        Assert.True(g.ComboUsed);
        pad = new PadSnapshot { Triangle = true };      // Fn let go first, △ still down
        g.Apply(pad);
        Assert.False(pad.Triangle);
        pad = new PadSnapshot();
        g.Apply(pad);
        pad = new PadSnapshot { Triangle = true };      // a fresh press works again
        g.Apply(pad);
        Assert.True(pad.Triangle);
    }

    [Fact]
    public void FnGuard_CoversFaceOptionsCreate_ButNotTheDpad()
    {
        var g = new FnGuard();
        g.Apply(new PadSnapshot { FnL = true });
        var pad = new PadSnapshot { FnL = true, Cross = true, Circle = true, Square = true, Options = true, Create = true, DpadUp = true };
        g.Apply(pad);
        Assert.False(pad.Cross || pad.Circle || pad.Square || pad.Options || pad.Create);
        Assert.True(pad.DpadUp);
    }

    [Fact]
    public void ButtonHeldBeforeFn_IsNotTouched_AndDpadAloneIsNotACombo()
    {
        var g = new FnGuard();
        g.Apply(new PadSnapshot { Cross = true });
        var pad = new PadSnapshot { Cross = true, FnL = true };
        g.Apply(pad);
        Assert.True(pad.Cross);
        var h = new FnGuard();
        h.Apply(new PadSnapshot { FnL = true });
        h.Apply(new PadSnapshot { FnL = true, DpadDown = true });
        Assert.False(h.ComboUsed);
    }

    [Fact]
    public void ButtonMask_MatchesFields()
    {
        var pad = new PadSnapshot { Cross = true, DpadLeft = true, FnR = true, RightPaddle = true };
        pad.Touch0.Active = true;
        Assert.Equal(PadButtons.Cross | PadButtons.Left | PadButtons.FnR | PadButtons.RightPaddle | PadButtons.Touching, pad.ButtonMask);
    }
}

public class RumbleCoalescerTests
{
    [Fact]
    public void LatestRequestWins_PerPad()
    {
        var c = new RumbleCoalescer();
        var a = c.Begin(new[] { "pad1", "pad2" }, false, 0)!;
        var b = c.Begin(new[] { "pad1" }, false, 0.01)!;
        Assert.Equal(new[] { "pad2" }, c.Current(a));
        Assert.Equal(new[] { "pad1" }, c.Current(b));
        c.Cancel("pad2");
        Assert.False(c.IsCurrent(a));
    }

    [Fact]
    public void ClicksCloserThan40ms_AreDropped()
    {
        var c = new RumbleCoalescer();
        Assert.NotNull(c.Begin(new[] { "p" }, true, 1.000));
        Assert.Null(c.Begin(new[] { "p" }, true, 1.020));
        Assert.NotNull(c.Begin(new[] { "q" }, true, 1.020));
        Assert.NotNull(c.Begin(new[] { "p" }, true, 1.041));
        Assert.Null(c.Begin(Array.Empty<string>(), false, 2));
    }

    [Fact]
    public void ABurstOfClicks_LeavesOnlyOnePatternCurrent()
    {
        var c = new RumbleCoalescer();
        var tokens = new List<RumbleToken>();
        for (int i = 0; i < 50; i++)
            if (c.Begin(new[] { "p" }, true, i * 0.05) is RumbleToken t) tokens.Add(t);
        Assert.Equal(1, tokens.Count(c.IsCurrent));
        Assert.True(c.IsCurrent(tokens[^1]));
    }
}

public class CreateShortPressTests
{
    [Theory]
    [InlineData("chrome", "Chrome_WidgetWin_1")]
    [InlineData("msedge", "Chrome_WidgetWin_1")]
    [InlineData("firefox.exe", "MozillaWindowClass")]
    [InlineData("notepad", "Notepad")]
    public void BrowsersAndTabbedApps_GetCtrlW(string proc, string cls) =>
        Assert.Equal(CreateShortPressAction.CloseTab, CreateShortPress.Decide(proc, cls));

    [Theory]
    [InlineData("explorer", "Progman")]
    [InlineData("explorer", "Shell_TrayWnd")]
    [InlineData("", "WorkerW")]
    [InlineData("GamepadMouseBar", "WindowsForms10")]
    [InlineData(null, null)]
    public void DesktopShellAndSelf_GetNothing(string? proc, string? cls) =>
        Assert.Equal(CreateShortPressAction.None, CreateShortPress.Decide(proc, cls));

    // v3 returned None here ("create short: no action"); these now close gracefully via WM_CLOSE.
    [Theory]
    [InlineData("explorer", "CabinetWClass")]
    [InlineData("PotPlayerMini64", "PotPlayer64")]
    [InlineData("QQLive", "TXGuiFoundation")]
    [InlineData("steam", "SDL_app")]
    public void OtherAppsAndExplorerFolders_GetWmClose(string proc, string cls) =>
        Assert.Equal(CreateShortPressAction.CloseWindow, CreateShortPress.Decide(proc, cls));
}

public class ProcessIdentityTests
{
    [Fact]
    public void AsciiEntries_MatchExeNamesOnly()
    {
        var fg = new ForegroundIdentity("QQLive", @"C:\Program Files\Tencent\QQLive\QQLive.exe", "腾讯视频", "腾讯视频", "腾讯视频");
        Assert.True(ProcessIdentity.Matches("QQLive", fg));
        Assert.True(ProcessIdentity.Matches("qqlive.exe", fg));
        Assert.False(ProcessIdentity.Matches("Tencent", fg));
    }

    [Fact]
    public void ChineseEntries_AlsoMatchDescriptionProductOrTitle()
    {
        var kubo = new ForegroundIdentity("KuPlayer", @"C:\Apps\KuPlayer.exe", "酷播播放器", "", "");
        Assert.True(ProcessIdentity.Matches("酷播", kubo));
        var byTitle = new ForegroundIdentity("player", "", "", "", "电影 - 酷播");
        Assert.True(ProcessIdentity.Matches("酷播", byTitle));
        var bili = new ForegroundIdentity("哔哩哔哩", @"C:\Apps\bilibili\哔哩哔哩.exe");
        Assert.True(ProcessIdentity.Matches("哔哩哔哩", bili));
        Assert.False(ProcessIdentity.Matches("酷播", new ForegroundIdentity("notepad", "", "Notepad", "Microsoft Windows", "readme.txt")));
    }

    [Fact]
    public void DefaultIgnoreList_KeepsChinesePlayersAndPlausibleExeNames()
    {
        Assert.Contains("酷播", AppConfig.DefaultIgnoreProcesses);
        Assert.Contains("哔哩哔哩", AppConfig.DefaultIgnoreProcesses);
        Assert.Contains("QyClient", AppConfig.DefaultIgnoreProcesses);
        Assert.Contains("QQLive", AppConfig.DefaultIgnoreProcesses);
    }
}

public class CommandQueueTests
{
    [Fact]
    public void Drain_RunsInOrder_AndSurvivesAFailingCommand()
    {
        var q = new CommandQueue();
        var log = new List<int>();
        var errors = new List<Exception>();
        q.Post(() => log.Add(1));
        q.Post(() => throw new InvalidOperationException("boom"));
        q.Post(() => log.Add(3));
        Assert.Equal(3, q.Drain(errors.Add));
        Assert.Equal(new[] { 1, 3 }, log);
        Assert.Single(errors);
    }

    [Fact]
    public void CommandsPostedWhileDraining_RunOnTheNextDrain()
    {
        var q = new CommandQueue();
        int runs = 0;
        void Again() { runs++; q.Post(Again); }
        q.Post(Again);
        Assert.Equal(1, q.Drain());
        Assert.Equal(1, runs);
        Assert.Equal(1, q.Drain());
        Assert.Equal(2, runs);
    }

    [Fact]
    public void ManyPostingThreads_AllCommandsRunOnTheDrainingThread()
    {
        var q = new CommandQueue();
        int owner = Environment.CurrentManagedThreadId;
        int count = 0, foreign = 0;
        Parallel.For(0, 1000, _ => q.Post(() =>
        {
            count++;
            if (Environment.CurrentManagedThreadId != owner) foreign++;
        }));
        while (q.Drain() > 0) { }
        Assert.Equal(1000, count);
        Assert.Equal(0, foreign);
    }
}

public class XInputMirrorTests
{
    static PadSnapshot Pad(string id, double lx, double ly, bool cross = false) =>
        new() { Connected = true, Id = id, LeftX = lx, LeftY = ly, Cross = cross };

    [Fact]
    public void XInputCopyOfAHidPad_IsDroppedOnceSticksMoveTogether()
    {
        var f = new XInputMirrorFilter();
        int kept = 0;
        for (int i = 0; i < 60; i++)
        {
            double x = 0.5 + 0.004 * i;
            var hid = Pad(@"\\?\hid#vid_054c&pid_0ce6", x, 0.2);
            var xi = Pad("xinput:0", x + 0.01, 0.21);
            kept = f.Filter(new[] { hid }, new[] { xi }).Count;
        }
        Assert.Equal(0, kept);
        Assert.True(f.IsMirror("xinput:0"));
    }

    [Fact]
    public void Independent2PXboxPad_IsKept()
    {
        var f = new XInputMirrorFilter();
        int kept = 0;
        for (int i = 0; i < 200; i++)
        {
            var hid = Pad("hid", 0.8, 0.0, cross: i % 20 < 10);
            var xi = Pad("xinput:1", -0.6, 0.5);
            kept = f.Filter(new[] { hid }, new[] { xi }).Count;
        }
        Assert.Equal(1, kept);
        Assert.False(f.IsMirror("xinput:1"));
    }

    [Fact]
    public void WithoutHidPads_XInputIsAlwaysKept_EvenIfAFrozenHidPadWasDropped()
    {
        var f = new XInputMirrorFilter();
        Assert.Single(f.Filter(Array.Empty<PadSnapshot>(), new[] { Pad("xinput:0", 0.9, 0) }));
    }

    [Fact]
    public void MirrorClears_WhenThePadsDiverge()
    {
        var f = new XInputMirrorFilter();
        for (int i = 0; i < 60; i++) f.Filter(new[] { Pad("hid", 0.6, 0) }, new[] { Pad("x", 0.6, 0) });
        Assert.True(f.IsMirror("x"));
        for (int i = 0; i < 200; i++) f.Filter(new[] { Pad("hid", 0.6, 0) }, new[] { Pad("x", -0.6, 0) });
        Assert.False(f.IsMirror("x"));
    }
}

public sealed class ConfigFileTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "gmb-cfg-" + Guid.NewGuid().ToString("N"));
    string ConfigPath => Path.Combine(_dir, "config.json");

    public ConfigFileTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Save_IsAtomicAndKeepsTheLastGoodFileAsBak()
    {
        var cfg = new AppConfig { CursorSpeedMultiplier = 1.1 };
        cfg.Save(ConfigPath);
        Assert.False(File.Exists(ConfigPath + ".tmp"));
        cfg.CursorSpeedMultiplier = 1.25;
        cfg.Save(ConfigPath);
        Assert.True(AppConfig.TryRead(ConfigPath, out var now, out _));
        Assert.Equal(1.25, now.CursorSpeedMultiplier);
        Assert.True(AppConfig.TryRead(ConfigPath + ".bak", out var bak, out _));
        Assert.Equal(1.1, bak.CursorSpeedMultiplier);
    }

    [Fact]
    public void CorruptConfig_IsNeverOverwrittenOnLoad_AndTheBakIsUsed()
    {
        new AppConfig { CursorSpeedMultiplier = 1.5 }.Save(ConfigPath);
        new AppConfig { CursorSpeedMultiplier = 1.5 }.Save(ConfigPath);   // creates .bak
        File.WriteAllText(ConfigPath, "{ this is not json");
        var cfg = AppConfig.Load(ConfigPath, out var warning);
        Assert.NotNull(warning);
        Assert.Equal(1.5, cfg.CursorSpeedMultiplier);
        Assert.Equal("{ this is not json", File.ReadAllText(ConfigPath));
        Assert.NotEmpty(Directory.GetFiles(_dir, "config.json.corrupt-*"));
    }

    [Fact]
    public void CorruptConfigWithoutBak_UsesDefaultsInMemoryOnly()
    {
        File.WriteAllText(ConfigPath, "garbage");
        var cfg = AppConfig.Load(ConfigPath, out var warning);
        Assert.NotNull(warning);
        Assert.Equal(1.0, cfg.CursorSpeedMultiplier);
        Assert.Equal("garbage", File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void SavingOverACorruptFile_DoesNotTurnItIntoTheBackup()
    {
        new AppConfig { CursorSpeedMultiplier = 0.75 }.Save(ConfigPath);
        new AppConfig { CursorSpeedMultiplier = 0.75 }.Save(ConfigPath);
        File.WriteAllText(ConfigPath, "garbage");
        new AppConfig { CursorSpeedMultiplier = 2.0 }.Save(ConfigPath);
        Assert.True(AppConfig.TryRead(ConfigPath, out var now, out _));
        Assert.Equal(2.0, now.CursorSpeedMultiplier);
        Assert.True(AppConfig.TryRead(ConfigPath + ".bak", out var bak, out _));
        Assert.Equal(0.75, bak.CursorSpeedMultiplier);
    }

    [Fact]
    public void MissingConfig_IsCreated()
    {
        var cfg = AppConfig.Load(ConfigPath, out var warning);
        Assert.Null(warning);
        Assert.True(File.Exists(ConfigPath));
        Assert.Equal(AppConfig.CurrentSchemaVersion, cfg.SchemaVersion);
    }

    [Fact]
    public void V2Config_WithOldFnDefaults_IsMigratedToNone_ButAnExplicitChoiceIsKept()
    {
        File.WriteAllText(ConfigPath, "{ \"edgeFnL\": \"toggleKeyboard\", \"edgeFnR\": \"togglePause\", \"cursorSpeedMultiplier\": 1.1 }");
        var cfg = AppConfig.Load(ConfigPath, out _);
        Assert.Equal(PadActions.None, cfg.EdgeFnL);
        Assert.Equal(PadActions.None, cfg.EdgeFnR);
        Assert.Equal(1.1, cfg.CursorSpeedMultiplier);

        File.WriteAllText(ConfigPath, "{ \"configVersion\": 3, \"edgeFnL\": \"toggleKeyboard\", \"edgeFnR\": \"togglePause\" }");
        var kept = AppConfig.Load(ConfigPath, out _);
        Assert.Equal(PadActions.ToggleKeyboard, kept.EdgeFnL);
        Assert.Equal(PadActions.TogglePause, kept.EdgeFnR);

        File.WriteAllText(ConfigPath, "{ \"edgeFnL\": \"browserBack\", \"edgeFnR\": \"togglePause\" }");
        var custom = AppConfig.Load(ConfigPath, out _);
        Assert.Equal(PadActions.BrowserBack, custom.EdgeFnL);
        Assert.Equal(PadActions.TogglePause, custom.EdgeFnR);
    }

    [Fact]
    public void Clone_IsADeepCopy()
    {
        var cfg = new AppConfig();
        cfg.FnShortcuts["up"] = @"C:\Apps\Chrome.lnk";
        var copy = cfg.Clone();
        cfg.FnShortcuts["up"] = @"C:\Apps\Other.exe";
        Assert.Equal(@"C:\Apps\Chrome.lnk", copy.FnShortcuts["up"]);
    }
}

public class CursorBaselineTests
{
    [Fact]
    public void MacBaseline_IsLocked_With11Step_AndHalfToDoubleRange()
    {
        Assert.Equal(1.0, new AppConfig().CursorSpeedMultiplier);
        Assert.Equal("wide", StickMath.DefaultResponseCurve);
        Assert.Equal(0.09, StickMath.LeftDeadzone);
        Assert.Equal(0.007, StickMath.StickSmoothTau);
        Assert.Equal(1850.0, StickMath.MaxCursorSpeed);
        Assert.Equal(2.8, StickMath.ResponseExponent("wide"), 9);
        Assert.Equal(Math.Pow(0.5, 2.8), StickMath.ResponseCurve(0.5, "wide"), 12);
        Assert.Equal(1.1, StickMath.NormalizeCursorSpeed(1.1));
        Assert.Equal(2.0, StickMath.NormalizeCursorSpeed(3.0));
        Assert.Equal(0.5, StickMath.NormalizeCursorSpeed(0.2));
        Assert.Contains(1.1, StickMath.CursorSpeedPresets);
    }
}
