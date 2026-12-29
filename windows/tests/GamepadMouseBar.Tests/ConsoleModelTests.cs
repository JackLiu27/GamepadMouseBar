using System.Text.Json.Nodes;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Control Console logic. Same vectors as Tests/macos/main.swift (milestone 3 section).</summary>
public class ConsoleNavigationTests
{
    static List<ConsoleItem> Grid(params (string Id, int Row, int Col)[] cells) =>
        cells.Select(c => new ConsoleItem(c.Id, c.Row, c.Col)).ToList();

    [Fact]
    public void GridMoves_NearestNeighbour_StayAtEdges()
    {
        var items = Grid(("a", 0, 0), ("b", 0, 1), ("c", 1, 0), ("d", 1, 1), ("e", 2, 0));
        var n = new ConsoleNavigator();
        n.Sync(items);
        Assert.Equal("a", n.FocusId);
        Assert.True(n.Move(NavDirection.Right, items)); Assert.Equal("b", n.FocusId);
        Assert.True(n.Move(NavDirection.Down, items)); Assert.Equal("d", n.FocusId);
        Assert.True(n.Move(NavDirection.Down, items)); Assert.Equal("e", n.FocusId);
        Assert.False(n.Move(NavDirection.Down, items)); Assert.Equal("e", n.FocusId);
        Assert.False(n.Move(NavDirection.Left, items));
        Assert.True(n.Move(NavDirection.Up, items)); Assert.Equal("c", n.FocusId);
    }

    [Fact]
    public void QuickLaunchCross()
    {
        var cross = Grid(("up", 0, 1), ("left", 1, 0), ("right", 1, 2), ("down", 2, 1));
        var n = new ConsoleNavigator();
        n.Sync(cross);
        Assert.Equal("up", n.FocusId);
        n.Move(NavDirection.Down, cross); Assert.Equal("left", n.FocusId);
        n.Move(NavDirection.Right, cross); Assert.Equal("right", n.FocusId);
        n.Move(NavDirection.Down, cross); Assert.Equal("down", n.FocusId);
        n.Move(NavDirection.Up, cross); Assert.Equal("left", n.FocusId);
    }

    [Fact]
    public void Tabs_WrapAndResetFocus()
    {
        var n = new ConsoleNavigator();
        n.Focus("x");
        n.SwitchTab(-1);
        Assert.Equal(ConsoleTab.Help, n.Tab);
        Assert.Null(n.FocusId);
        n.SwitchTab(1);
        Assert.Equal(ConsoleTab.Overview, n.Tab);
        Assert.Equal(new[] { "概览", "指针", "语音", "快捷启动", "反馈", "按键与帮助" }, ConsoleTabs.All.Select(t => ConsoleTabs.Title(t, true)));
    }

    [Fact]
    public void Permissions_1PEditsAll_2POnlyItsOwnPad()
    {
        var global = new ConsoleItem("speed", 0, 0);
        var kid = new ConsoleItem("mode.kid", 0, 0, ConsoleScopeKind.Pad, "kid");
        var edge = new ConsoleItem("mode.edge", 0, 0, ConsoleScopeKind.Pad, "edge");
        Assert.True(ConsolePermission.CanEdit(global, "edge", true));
        Assert.False(ConsolePermission.CanEdit(global, "kid", false));
        Assert.True(ConsolePermission.CanEdit(kid, "kid", false));
        Assert.False(ConsolePermission.CanEdit(edge, "kid", false));
        Assert.True(ConsolePermission.CanEdit(kid, "edge", true));
        Assert.True(ConsolePermission.CanEdit(global, null, false));
        Assert.False(ConsolePermission.CanEdit(new ConsoleItem("i", 0, 0, ConsoleScopeKind.ReadOnly), null, true));
    }

    [Fact]
    public void Controller_ConfirmDenyUnavailableBack()
    {
        var c = new ConsoleController();
        var items = new List<ConsoleItem> { new("speed", 0, 0), new("hd", 1, 0, Available: false) };
        Assert.Equal(new ConsoleOutcome(ConsoleOutcomeKind.Activate, "speed"), c.Handle(ConsoleInput.Confirm, items, "edge", true, true));
        var denied = c.Handle(ConsoleInput.Confirm, items, "kid", false, true);
        Assert.Equal(ConsoleOutcomeKind.Denied, denied.Kind);
        Assert.Contains("1P", denied.Value);
        c.Handle(ConsoleInput.Down, items, null, false, false);
        Assert.Equal(ConsoleOutcomeKind.None, c.Handle(ConsoleInput.Confirm, items, null, false, false).Kind);
        c.PickerSlot = "up";
        Assert.Equal(ConsoleOutcomeKind.None, c.Handle(ConsoleInput.TabNext, items, null, false, false).Kind);
        Assert.Equal(ConsoleOutcomeKind.ClosePicker, c.Handle(ConsoleInput.Back, items, null, false, false).Kind);
        Assert.Equal(ConsoleOutcomeKind.Close, c.Handle(ConsoleInput.Back, items, null, false, false).Kind);
        Assert.Equal(ConsoleOutcomeKind.TabChanged, c.Handle(ConsoleInput.TabNext, items, null, false, false).Kind);
    }

    [Fact]
    public void Gesture_CreateOptions06s_OncePerHoldPerPad()
    {
        var g = new ConsoleGesture();
        Assert.False(g.Update("a", true, true, 0));
        Assert.False(g.Update("a", true, true, 0.59));
        Assert.True(g.Update("a", true, true, 0.6));
        Assert.False(g.Update("a", true, true, 2.0));
        Assert.False(g.Update("a", false, true, 2.1));
        Assert.False(g.Update("a", true, true, 2.2));
        Assert.True(g.Update("a", true, true, 2.81));
        Assert.False(g.Update("b", true, false, 5));
    }

    [Fact]
    public void SlimTray_HasExactlyFourEntries()
    {
        var m = SlimMenu.Entries("● 活动中", paused: false, chinese: true);
        Assert.Equal(new[] { SlimMenuKind.Status, SlimMenuKind.OpenConsole, SlimMenuKind.PauseResume, SlimMenuKind.Quit }, m.Select(e => e.Kind));
        Assert.Equal("打开控制台…", m[1].Text);
        Assert.Equal("暂停", m[2].Text);
        Assert.Equal("Resume", SlimMenu.Entries("x", true, false)[2].Text);
    }
}

public sealed class ConfigSchemaTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "gmb-schema-" + Guid.NewGuid().ToString("N"));
    string ConfigPath => Path.Combine(_dir, "config.json");
    public ConfigSchemaTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    const string V201 = """
    {
      "touchpadSensitivity": "fast", "cursorSpeedMultiplier": 1.25, "responseCurve": "wide",
      "uiSounds": false, "haptics": true, "voiceTypingTrigger": "mic",
      "edgeLeftPaddle": "browserBack", "edgeRightPaddle": "toggle_mode",
      "edgeFnL": "toggleKeyboard", "edgeFnR": "togglePause", "l3": "browserBack", "r3": "browserForward",
      "fnShortcuts": { "up": "C:\\Apps\\Nightjar.exe" }, "pauseProcesses": ["eldenring"]
    }
    """;

    [Fact]
    public void V201Config_IsUpgradedToTheUnifiedKeys_KeepingEveryValue()
    {
        File.WriteAllText(ConfigPath, V201);
        var cfg = AppConfig.Load(ConfigPath, out var warning);
        Assert.Null(warning);
        Assert.Equal("fast", cfg.TouchpadSensitivity);
        Assert.Equal(1.25, cfg.CursorSpeedMultiplier);
        Assert.False(cfg.UiSounds);
        Assert.Equal("mic", cfg.VoiceTypingTrigger);
        Assert.Equal(PadActions.BrowserBack, cfg.EdgeLeftPaddle);
        Assert.Equal(PadActions.None, cfg.EdgeFnL);            // old factory pair migrated
        Assert.Equal(PadActions.None, cfg.EdgeFnR);
        Assert.Equal(PadActions.BrowserForward, cfg.R3);
        Assert.Equal(@"C:\Apps\Nightjar.exe", cfg.FnShortcuts["up"]);
        Assert.Contains("eldenring", cfg.PauseProcesses);
        Assert.True(cfg.HudEnabled);

        cfg.Save(ConfigPath);
        var saved = JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();
        Assert.Equal(3, saved["schemaVersion"]!.GetValue<int>());
        Assert.False(saved["feedback.sounds"]!.GetValue<bool>());
        Assert.Equal("browserBack", saved["bindings.leftPaddle"]!.GetValue<string>());
        Assert.False(saved.ContainsKey("uiSounds"));
        Assert.False(saved.ContainsKey("configVersion"));
    }

    [Fact]
    public void MilestoneBuildConfig_WithConfigVersion3_KeepsItsDeliberateFnChoice()
    {
        var o = JsonNode.Parse("""{ "configVersion": 3, "edgeFnL": "toggleKeyboard", "edgeFnR": "togglePause" }""")!.AsObject();
        Assert.True(ConfigMigration.Upgrade(o));
        Assert.Equal("toggleKeyboard", o["bindings.fnL"]!.GetValue<string>());
        Assert.False(ConfigMigration.Upgrade(o));   // idempotent
    }

    [Fact]
    public void NewKeyWins_OverALeftoverOldKey()
    {
        var o = JsonNode.Parse("""{ "uiSounds": false, "feedback.sounds": true }""")!.AsObject();
        ConfigMigration.Upgrade(o);
        Assert.True(o["feedback.sounds"]!.GetValue<bool>());
        Assert.False(o.ContainsKey("uiSounds"));
    }
}
