using System.Text.Json;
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
    public string TouchpadSensitivity { get; set; } = "fine";
    public double CursorSpeedMultiplier { get; set; } = 1.0;
    public string ResponseCurve { get; set; } = StickMath.DefaultResponseCurve;
    public int OptionsLongPressMs { get; set; } = 2000;
    public int CreateLongPressMs { get; set; } = 2000;
    public bool UiSounds { get; set; } = true;
    public bool Haptics { get; set; } = true;
    public string VoiceTypingTrigger { get; set; } = "mic_or_create_long";
    public bool StartWithWindows { get; set; }
    public List<string> PauseProcesses { get; set; } = new();
    public List<string> IgnoreProcesses { get; set; } = new();
    public string EdgeLeftPaddle { get; set; } = PadActions.VoiceTyping;
    public string EdgeRightPaddle { get; set; } = PadActions.ToggleMode;
    public string EdgeFnL { get; set; } = PadActions.ToggleKeyboard;
    public string EdgeFnR { get; set; } = PadActions.TogglePause;
    public string L3 { get; set; } = PadActions.None;
    public string R3 { get; set; } = PadActions.None;
    public Dictionary<string, string> FnShortcuts { get; set; } = new();

    public TouchpadSensitivityPreset Preset => TouchpadMath.ParsePreset(TouchpadSensitivity);

    public static readonly string[] DefaultIgnoreProcesses =
    {
        "酷播", "QQLive", "QyClient", "bilibili", "YoukuDesktop",
        "PotPlayerMini64", "PotPlayerMini", "vlc", "mpv",
        "IQIYI", "TencentVideo", "BiliBili"
    };

    public void Normalize()
    {
        TouchpadSensitivity = TouchpadMath.PresetId(Preset);
        if (CursorSpeedMultiplier <= 0 || double.IsNaN(CursorSpeedMultiplier) || double.IsInfinity(CursorSpeedMultiplier))
            CursorSpeedMultiplier = 1.0;
        CursorSpeedMultiplier = StickMath.NormalizeCursorSpeed(CursorSpeedMultiplier);
        ResponseCurve = StickMath.NormalizeResponseCurve(ResponseCurve);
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

    public static AppConfig LoadOrCreate(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
                cfg.Normalize();
                return cfg;
            }
        }
        catch
        {
            // fall through to defaults
        }
        var created = new AppConfig();
        created.Normalize();
        created.Save(path);
        return created;
    }

    public void Save(string path)
    {
        Normalize();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
