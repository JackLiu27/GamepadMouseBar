using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GamepadMouseBar.Core;

public static class PadActions
{
    public const string None = "none";
    public const string BrowserBack = "browserBack";
    public const string BrowserForward = "browserForward";
    public const string ToggleKeyboard = "toggleKeyboard";
    public const string TogglePause = "togglePause";
    public const string LeftClick = "leftClick";
    public const string RightClick = "rightClick";
    public const string ShowDesktop = "showDesktop";
    public const string PlayPause = "playPause";
    public const string Minimize = "minimize";
    public const string WindowSwitcher = "windowSwitcher";
    public const string Fullscreen = "fullscreen";
    public const string VolumeUp = "volumeUp";
    public const string VolumeDown = "volumeDown";
    public const string VoiceTyping = "voice_typing";
    public const string ToggleMode = "toggle_mode";

    public static readonly string[] All =
    {
        None, BrowserBack, BrowserForward, ToggleKeyboard, TogglePause,
        LeftClick, RightClick, ShowDesktop, PlayPause, Minimize,
        WindowSwitcher, Fullscreen, VolumeUp, VolumeDown, VoiceTyping, ToggleMode
    };

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return None;
        foreach (var a in All)
            if (string.Equals(a, value, StringComparison.OrdinalIgnoreCase)) return a;
        return None;
    }

    public static string Label(string action) => action switch
    {
        BrowserBack => "Browser Back (Alt+Left)",
        BrowserForward => "Browser Forward (Alt+Right)",
        ToggleKeyboard => "Toggle On-Screen Keyboard",
        TogglePause => "Toggle Pause / Resume",
        LeftClick => "Left Click",
        RightClick => "Right Click",
        ShowDesktop => "Show Desktop (Win+D)",
        PlayPause => "Play / Pause",
        Minimize => "Minimize Window",
        WindowSwitcher => "Alt+Tab Switcher",
        Fullscreen => "Toggle Fullscreen (F11)",
        VolumeUp => "Volume Up",
        VolumeDown => "Volume Down",
        VoiceTyping => "Voice Typing",
        ToggleMode => "Toggle Mouse / Gamepad Mode",
        _ => "None"
    };
}

public sealed class AppConfig
{
    /// <summary>
    /// Schema 3 = the unified Mac / Windows key names (see ConfigMigration). Also implies the v3
    /// FnL / FnR single-press defaults of None (Fn is the Edge's own modifier).
    /// </summary>
    public const int CurrentSchemaVersion = ConfigMigration.SchemaVersion;

    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    public string TouchpadSensitivity { get; set; } = "fine";
    public double CursorSpeedMultiplier { get; set; } = 1.0;
    public string ResponseCurve { get; set; } = StickMath.DefaultResponseCurve;
    /// <summary>
    /// "absolute" (default): the cursor is placed on exact pixels like macOS CGEvent, so Windows
    /// pointer settings never change the feel. "relative": legacy relative SendInput with the pointer
    /// temporarily pinned to 1:1 (PointerLinearity).
    /// </summary>
    public string CursorInjection { get; set; } = "absolute";
    public int OptionsLongPressMs { get; set; } = 2000;
    public int CreateLongPressMs { get; set; } = 2000;
    [JsonPropertyName("feedback.sounds")] public bool UiSounds { get; set; } = true;
    [JsonPropertyName("feedback.haptics")] public bool Haptics { get; set; } = true;
    [JsonPropertyName("hud.enabled")] public bool HudEnabled { get; set; } = true;
    [JsonPropertyName("voice.trigger")] public string VoiceTypingTrigger { get; set; } = "mic_or_create_long";
    public bool StartWithWindows { get; set; }
    /// <summary>Start at logon through an elevated Task Scheduler task instead of the HKCU Run value (Windows, opt-in).</summary>
    [JsonPropertyName("startup.elevated")] public bool ElevatedStartup { get; set; }
    public List<string> PauseProcesses { get; set; } = new();
    public List<string> IgnoreProcesses { get; set; } = new();
    [JsonPropertyName("bindings.leftPaddle")] public string EdgeLeftPaddle { get; set; } = PadActions.VoiceTyping;
    [JsonPropertyName("bindings.rightPaddle")] public string EdgeRightPaddle { get; set; } = PadActions.ToggleMode;
    /// <summary>Single press of FnL / FnR. None by default: Fn is a modifier for the Edge firmware.</summary>
    [JsonPropertyName("bindings.fnL")] public string EdgeFnL { get; set; } = PadActions.None;
    [JsonPropertyName("bindings.fnR")] public string EdgeFnR { get; set; } = PadActions.None;
    [JsonPropertyName("bindings.l3")] public string L3 { get; set; } = PadActions.None;
    [JsonPropertyName("bindings.r3")] public string R3 { get; set; } = PadActions.None;
    public Dictionary<string, string> FnShortcuts { get; set; } = new();

    [JsonPropertyName("edgeRelay.enabled")] public bool EdgeRelayEnabled { get; set; }
    [JsonPropertyName("edgeRelay.port")] public int EdgeRelayPort { get; set; } = EdgeRelayConfig.DefaultPort;
    [JsonPropertyName("edgeRelay.secret")] public string EdgeRelaySecret { get; set; } = "";

    [JsonIgnore]
    public EdgeRelayConfig EdgeRelay => new()
    {
        Enabled = EdgeRelayEnabled,
        Port = EdgeRelayPort,
        Secret = EdgeRelaySecret,
    };

    public TouchpadSensitivityPreset Preset => TouchpadMath.ParsePreset(TouchpadSensitivity);

    /// <summary>
    /// Players that must never be auto-paused as a "fullscreen game". Exe names are matched against
    /// Process.ProcessName; Chinese entries also match the exe's file description / product name or
    /// the window title (see <see cref="ProcessIdentity"/>), because the real exe names of some
    /// Chinese players are not certain (「酷播」 is not a plausible ProcessName on its own).
    /// </summary>
    public static readonly string[] DefaultIgnoreProcesses =
    {
        "酷播", "QQLive", "QyClient", "QyPlayer", "bilibili", "哔哩哔哩", "YoukuDesktop",
        "PotPlayerMini64", "PotPlayerMini", "PotPlayer64", "PotPlayer", "vlc", "mpv",
        "IQIYI", "TencentVideo", "BiliBili", "QQPlayer", "腾讯视频", "爱奇艺", "优酷"
    };

    public void Normalize()
    {
        // Old key names and the v2 Fn defaults are migrated on load (ConfigMigration.Upgrade).
        SchemaVersion = CurrentSchemaVersion;
        TouchpadSensitivity = TouchpadMath.PresetId(Preset);
        if (CursorSpeedMultiplier <= 0 || double.IsNaN(CursorSpeedMultiplier) || double.IsInfinity(CursorSpeedMultiplier))
            CursorSpeedMultiplier = 1.0;
        CursorSpeedMultiplier = StickMath.NormalizeCursorSpeed(CursorSpeedMultiplier);
        ResponseCurve = StickMath.NormalizeResponseCurve(ResponseCurve);
        CursorInjection = string.Equals(CursorInjection, "relative", StringComparison.OrdinalIgnoreCase) ? "relative" : "absolute";
        if (OptionsLongPressMs <= 0) OptionsLongPressMs = 2000;
        OptionsLongPressMs = Math.Clamp(OptionsLongPressMs, 600, 10000);
        if (CreateLongPressMs <= 0) CreateLongPressMs = 2000;
        CreateLongPressMs = Math.Clamp(CreateLongPressMs, 600, 10000);
        // Previous factory paddle defaults were Back/Forward. Adopt the new symmetric defaults
        // only when both paddles are still on that old pair.
        if (string.Equals(EdgeLeftPaddle, PadActions.BrowserBack, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(EdgeRightPaddle, PadActions.BrowserForward, StringComparison.OrdinalIgnoreCase))
        {
            EdgeLeftPaddle = PadActions.VoiceTyping;
            EdgeRightPaddle = PadActions.ToggleMode;
        }
        VoiceTypingTrigger = NormalizeVoiceTrigger(VoiceTypingTrigger);
        EdgeLeftPaddle = PadActions.Normalize(EdgeLeftPaddle);
        EdgeRightPaddle = PadActions.Normalize(EdgeRightPaddle);
        EdgeFnL = PadActions.Normalize(EdgeFnL);
        EdgeFnR = PadActions.Normalize(EdgeFnR);
        L3 = PadActions.Normalize(L3);
        R3 = PadActions.Normalize(R3);
        FnShortcuts = Core.FnShortcuts.Normalize(FnShortcuts);
        if (EdgeRelayPort <= 0 || EdgeRelayPort > 65535) EdgeRelayPort = EdgeRelayConfig.DefaultPort;
        EdgeRelaySecret = EdgeRelaySecret?.Trim() ?? "";
        PauseProcesses = NormalizeProcessList(PauseProcesses);
        IgnoreProcesses = NormalizeProcessList(IgnoreProcesses);
        foreach (var name in DefaultIgnoreProcesses)
        {
            if (!IgnoreProcesses.Exists(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
                IgnoreProcesses.Add(name);
        }
    }

    public bool VoiceMicEnabled =>
        VoiceTypingTrigger is "mic" or "mic_or_create_long" or "mic_or_create_double";

    public bool VoiceCreateLongEnabled =>
        VoiceTypingTrigger is "create_long" or "mic_or_create_long";

    static string NormalizeVoiceTrigger(string? value)
    {
        if (string.Equals(value, "mic", StringComparison.OrdinalIgnoreCase)) return "mic";
        if (string.Equals(value, "create_long", StringComparison.OrdinalIgnoreCase)) return "create_long";
        return "mic_or_create_long";
    }

    static List<string> NormalizeProcessList(List<string>? list)
    {
        var result = new List<string>();
        if (list == null) return result;
        foreach (var item in list)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            string name = item.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (!result.Exists(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
                result.Add(name);
        }
        return result;
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    static readonly object SaveGate = new();

    public static AppConfig LoadOrCreate(string path) => Load(path, out _);

    /// <summary>
    /// Loads the config. A file that does not parse is never overwritten: it is copied aside
    /// (config.json.corrupt-…), then config.json.bak is tried, then defaults are used in memory.
    /// </summary>
    public static AppConfig Load(string path, out string? warning)
    {
        warning = null;
        if (File.Exists(path))
        {
            if (TryRead(path, out var cfg, out var error)) return cfg;
            string? kept = PreserveCorrupt(path);
            warning = "config unreadable (" + error + ")" + (kept != null ? ", kept a copy at " + kept : "");
            if (TryRead(path + ".bak", out var bak, out _))
            {
                warning += "; using " + path + ".bak";
                return bak;
            }
            warning += "; using defaults";
            var defaults = new AppConfig();
            defaults.Normalize();
            return defaults;
        }
        // A crash between the two renames of a save can leave only the backup.
        if (TryRead(path + ".bak", out var backup, out _))
        {
            warning = "config missing; using " + path + ".bak";
            return backup;
        }
        var created = new AppConfig();
        created.Normalize();
        try { created.Save(path); }
        catch (Exception ex) { warning = "could not create config: " + ex.Message; }
        return created;
    }

    public static bool TryRead(string path, out AppConfig config, out string? error)
    {
        config = new AppConfig();
        error = null;
        try
        {
            if (!File.Exists(path)) { error = "missing"; return false; }
            var json = File.ReadAllText(path);
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (node == null) { error = "not an object"; return false; }
            ConfigMigration.Upgrade(node);
            var cfg = node.Deserialize<AppConfig>(JsonOptions);
            if (cfg == null) { error = "empty"; return false; }
            cfg.Normalize();
            config = cfg;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    static string? PreserveCorrupt(string path)
    {
        try
        {
            string copy = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(path, copy, overwrite: true);
            return copy;
        }
        catch { return null; }
    }

    public string ToJson()
    {
        Normalize();
        return JsonSerializer.Serialize(this, JsonOptions);
    }

    /// <summary>Deep copy (for read-only snapshots handed to the UI thread).</summary>
    public AppConfig Clone()
    {
        var copy = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions) ?? new AppConfig();
        copy.Normalize();
        return copy;
    }

    public void Save(string path) => WriteAtomic(path, ToJson());

    /// <summary>
    /// Atomic write: temp file (flushed to disk) then File.Replace, keeping the previous good file
    /// as config.json.bak. A current file that does not parse is copied aside and not used as the backup.
    /// </summary>
    public static void WriteAtomic(string path, string json)
    {
        lock (SaveGate)
        {
            string full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            string tmp = full + ".tmp";
            var bytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(full) && TryRead(full, out _, out _))
            {
                File.Replace(tmp, full, full + ".bak", ignoreMetadataErrors: true);
            }
            else
            {
                if (File.Exists(full)) PreserveCorrupt(full);
                File.Move(tmp, full, overwrite: true);
            }
        }
    }
}
