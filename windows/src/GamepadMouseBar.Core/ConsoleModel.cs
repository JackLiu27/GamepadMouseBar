using System.Text.Json.Nodes;

namespace GamepadMouseBar.Core;

// Control Console pure logic. Windows port of Sources/consolemodel.swift (same rules, same tests).

public enum ConsoleTab { Overview, Pointer, Voice, Launch, Feedback, Help }

public static class ConsoleTabs
{
    public static readonly ConsoleTab[] All = Enum.GetValues<ConsoleTab>();

    public static string Title(ConsoleTab t, bool chinese) => t switch
    {
        ConsoleTab.Overview => chinese ? "概览" : "Overview",
        ConsoleTab.Pointer => chinese ? "指针" : "Pointer",
        ConsoleTab.Voice => chinese ? "语音" : "Voice",
        ConsoleTab.Launch => chinese ? "快捷启动" : "Quick Launch",
        ConsoleTab.Feedback => chinese ? "反馈" : "Feedback",
        _ => chinese ? "按键与帮助" : "Keys & Help"
    };
}

public enum ConsoleScopeKind { Global, Pad, ReadOnly }

/// <summary>A focusable card / chip on the console grid.</summary>
public sealed record ConsoleItem(string Id, int Row, int Column,
    ConsoleScopeKind Scope = ConsoleScopeKind.Global, string PadId = "", bool Available = true);

public enum NavDirection { Up, Down, Left, Right }

public static class ConsolePermission
{
    /// <summary><paramref name="editorPadId"/> null = mouse / keyboard on the PC (full rights).</summary>
    public static bool CanEdit(ConsoleItem item, string? editorPadId, bool editorIsPrimary) => item.Scope switch
    {
        ConsoleScopeKind.ReadOnly => false,
        ConsoleScopeKind.Global => editorPadId == null || editorIsPrimary,
        _ => editorPadId == null || editorIsPrimary || editorPadId == item.PadId
    };

    public static string Denial(ConsoleItem item, bool chinese) => item.Scope switch
    {
        ConsoleScopeKind.Global => chinese ? "只有 1P 可以修改全局设置" : "Only 1P can change global settings",
        ConsoleScopeKind.Pad => chinese ? "只能修改自己的手柄" : "You can only change your own controller",
        _ => ""
    };
}

public sealed class ConsoleNavigator
{
    public ConsoleTab Tab { get; private set; } = ConsoleTab.Overview;
    public string? FocusId { get; private set; }

    public ConsoleItem? Focused(IReadOnlyList<ConsoleItem> items) => items.FirstOrDefault(i => i.Id == FocusId);

    public void Sync(IReadOnlyList<ConsoleItem> items)
    {
        if (FocusId != null && items.Any(i => i.Id == FocusId)) return;
        FocusId = items.OrderBy(i => i.Row).ThenBy(i => i.Column).FirstOrDefault()?.Id;
    }

    public void Focus(string id) => FocusId = id;

    public bool Move(NavDirection dir, IReadOnlyList<ConsoleItem> items)
    {
        var cur = Focused(items);
        if (cur == null) { Sync(items); return FocusId != null; }
        ConsoleItem? best = null;
        (int, int, int) bestKey = (int.MaxValue, 0, 0);
        foreach (var it in items)
        {
            if (it.Id == cur.Id) continue;
            int dr = it.Row - cur.Row, dc = it.Column - cur.Column;
            (int, int, int)? key = dir switch
            {
                NavDirection.Up when dr < 0 => (-dr, Math.Abs(dc), it.Column),
                NavDirection.Down when dr > 0 => (dr, Math.Abs(dc), it.Column),
                NavDirection.Left when dr == 0 && dc < 0 => (-dc, 0, it.Column),
                NavDirection.Right when dr == 0 && dc > 0 => (dc, 0, it.Column),
                _ => null
            };
            if (key is { } k && k.CompareTo(bestKey) < 0) { best = it; bestKey = k; }
        }
        if (best == null) return false;
        FocusId = best.Id;
        return true;
    }

    public void SwitchTab(int delta)
    {
        int n = ConsoleTabs.All.Length;
        Tab = ConsoleTabs.All[(((int)Tab + delta) % n + n) % n];
        FocusId = null;
    }

    public void Select(ConsoleTab t)
    {
        if (t == Tab) return;
        Tab = t;
        FocusId = null;
    }
}

public enum ConsoleInput { Up, Down, Left, Right, Confirm, Back, TabPrev, TabNext, ScrollUp, ScrollDown, Close }

/// <summary><see cref="BrowserNavigated"/>: ○ in the file browser went up a level (or back to the app list).</summary>
public enum ConsoleOutcomeKind { None, Moved, TabChanged, Activate, Denied, ClosePicker, Close, BrowserNavigated }

public readonly record struct ConsoleOutcome(ConsoleOutcomeKind Kind, string Value = "");

public sealed class ConsoleController
{
    public ConsoleNavigator Navigator { get; } = new();
    public string? PickerSlot
    {
        get => _pickerSlot;
        set { _pickerSlot = value; if (value == null) Browser = null; }
    }
    string? _pickerSlot;

    /// <summary>The controller-operable "Browse…" list inside the picker (null: the app list).</summary>
    public FileBrowser? Browser { get; set; }

    public ConsoleOutcome Handle(ConsoleInput input, IReadOnlyList<ConsoleItem> items, string? editorPadId, bool editorIsPrimary, bool chinese)
    {
        Navigator.Sync(items);
        switch (input)
        {
            case ConsoleInput.Up or ConsoleInput.ScrollUp: return Moved(Navigator.Move(NavDirection.Up, items));
            case ConsoleInput.Down or ConsoleInput.ScrollDown: return Moved(Navigator.Move(NavDirection.Down, items));
            case ConsoleInput.Left: return Moved(Navigator.Move(NavDirection.Left, items));
            case ConsoleInput.Right: return Moved(Navigator.Move(NavDirection.Right, items));
            case ConsoleInput.TabPrev or ConsoleInput.TabNext:
                if (PickerSlot != null) return new(ConsoleOutcomeKind.None);
                Navigator.SwitchTab(input == ConsoleInput.TabNext ? 1 : -1);
                return new(ConsoleOutcomeKind.TabChanged);
            case ConsoleInput.Confirm:
                var item = Navigator.Focused(items);
                if (item == null || item.Scope == ConsoleScopeKind.ReadOnly || !item.Available) return new(ConsoleOutcomeKind.None);
                if (!ConsolePermission.CanEdit(item, editorPadId, editorIsPrimary))
                    return new(ConsoleOutcomeKind.Denied, ConsolePermission.Denial(item, chinese));
                return new(ConsoleOutcomeKind.Activate, item.Id);
            case ConsoleInput.Back:
                if (PickerSlot != null && Browser != null)
                {
                    // ○ goes up one folder; at the top level back to the app list. Never a dead end.
                    if (!Browser.Up()) Browser = null;
                    return new(ConsoleOutcomeKind.BrowserNavigated);
                }
                if (PickerSlot != null) { PickerSlot = null; return new(ConsoleOutcomeKind.ClosePicker); }
                return new(ConsoleOutcomeKind.Close);
            default:
                PickerSlot = null;
                return new(ConsoleOutcomeKind.Close);
        }
    }

    static ConsoleOutcome Moved(bool moved) => new(moved ? ConsoleOutcomeKind.Moved : ConsoleOutcomeKind.None);
}

/// <summary>Create + Options held together for 0.6 s toggles the console, once per hold, per pad.</summary>
public sealed class ConsoleGesture
{
    public const double HoldSeconds = 0.6;
    readonly Dictionary<string, double> _since = new(StringComparer.Ordinal);
    readonly HashSet<string> _fired = new(StringComparer.Ordinal);

    public bool Update(string padId, bool create, bool options, double now)
    {
        if (!(create && options))
        {
            _since.Remove(padId);
            _fired.Remove(padId);
            return false;
        }
        if (!_since.TryGetValue(padId, out double start)) _since[padId] = start = now;
        if (_fired.Contains(padId) || now - start < HoldSeconds) return false;
        _fired.Add(padId);
        return true;
    }

    public bool IsHolding(string padId) => _since.ContainsKey(padId);

    public void KeepOnly(IReadOnlyCollection<string> ids)
    {
        foreach (var id in _since.Keys.Where(k => !ids.Contains(k)).ToList()) _since.Remove(id);
        _fired.RemoveWhere(id => !ids.Contains(id));
    }
}

public enum SlimMenuKind { Status, OpenConsole, PauseResume, Quit }

public static class SlimMenu
{
    /// <summary>Exactly four entries: status, Open Control Console, Pause / Resume, Quit.</summary>
    public static (SlimMenuKind Kind, string Text)[] Entries(string status, bool paused, bool chinese) => new[]
    {
        (SlimMenuKind.Status, status),
        (SlimMenuKind.OpenConsole, chinese ? "打开控制台…" : "Open Control Console…"),
        (SlimMenuKind.PauseResume, paused ? (chinese ? "恢复" : "Resume") : (chinese ? "暂停" : "Pause")),
        (SlimMenuKind.Quit, chinese ? "退出" : "Quit"),
    };
}

/// <summary>
/// config.json schema 3: the same key names as the macOS settings (SettingsSchema in
/// Sources/consolemodel.swift). v2.0.0 / v2.0.1 configs (and milestone builds that wrote
/// "configVersion") are upgraded in place before deserializing; every user value is kept.
/// </summary>
public static class ConfigMigration
{
    public const int SchemaVersion = 3;

    static readonly (string Old, string New)[] Renames =
    {
        ("uiSounds", "feedback.sounds"),
        ("haptics", "feedback.haptics"),
        ("voiceTypingTrigger", "voice.trigger"),
        ("edgeLeftPaddle", "bindings.leftPaddle"),
        ("edgeRightPaddle", "bindings.rightPaddle"),
        ("edgeFnL", "bindings.fnL"),
        ("edgeFnR", "bindings.fnR"),
        ("l3", "bindings.l3"),
        ("r3", "bindings.r3"),
    };

    /// <summary>Returns true when the object was changed.</summary>
    public static bool Upgrade(JsonObject o)
    {
        int schema = o["schemaVersion"] is JsonValue sv && sv.TryGetValue(out int s) ? s : 0;
        if (schema >= SchemaVersion) return false;
        int legacyVersion = o["configVersion"] is JsonValue cv && cv.TryGetValue(out int c) ? c : 0;
        foreach (var (oldKey, newKey) in Renames)
        {
            var match = o.FirstOrDefault(kv => string.Equals(kv.Key, oldKey, StringComparison.OrdinalIgnoreCase));
            if (match.Key == null) continue;
            var value = match.Value?.DeepClone();
            o.Remove(match.Key);
            if (!o.ContainsKey(newKey)) o[newKey] = value;
        }
        // v2 wrote FnL = toggleKeyboard / FnR = togglePause by default; Fn is now a modifier for the
        // Edge's own Fn + △○✕□. Builds that wrote configVersion >= 3 already migrated this.
        if (legacyVersion < 3 &&
            string.Equals(o["bindings.fnL"]?.GetValue<string>(), PadActions.ToggleKeyboard, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(o["bindings.fnR"]?.GetValue<string>(), PadActions.TogglePause, StringComparison.OrdinalIgnoreCase))
        {
            o["bindings.fnL"] = PadActions.None;
            o["bindings.fnR"] = PadActions.None;
        }
        o.Remove("configVersion");
        o["schemaVersion"] = SchemaVersion;
        return true;
    }
}
