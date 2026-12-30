namespace GamepadMouseBar.Core;

/// <summary>SHQueryUserNotificationState, reduced to what matters for game detection.</summary>
public enum FullscreenNotifyState
{
    None,
    /// <summary>QUNS_BUSY: some full-screen app is in front (also an F11 browser / app!).</summary>
    Busy,
    /// <summary>QUNS_RUNNING_D3D_FULL_SCREEN: exclusive Direct3D full screen.</summary>
    D3DFullScreen,
    /// <summary>QUNS_PRESENTATION_MODE.</summary>
    Presentation
}

/// <summary>Everything PauseMonitor knows about the foreground window on one poll.</summary>
public readonly record struct AutoPauseInput(
    ForegroundIdentity Identity,
    string WindowClass,
    bool CoversMonitor,
    FullscreenNotifyState Notify,
    bool SteamGameRunning = false,
    bool SelfFullscreened = false,
    bool OwnProcess = false,
    bool SecureDesktop = false);

public readonly record struct AutoPauseDecision(string? Reason, bool FullscreenVideo);

/// <summary>
/// Decides whether the foreground app is a game that should auto-pause Mouse Mode.
///
/// A window that covers the monitor, or a QUNS_BUSY notification state, is NOT proof of a game:
/// pressing Options sends F11, and an F11 browser / Spotify / InDesign covers the monitor and sets
/// QUNS_BUSY exactly like a borderless game. v3 treated that as "borderless fullscreen" and paused
/// the very Mouse Mode that had just fullscreened the app. So, before any fullscreen heuristic:
/// browsers and players, known desktop / productivity / chat / Electron apps, and any window
/// GamepadMouseBar itself just fullscreened are never auto-paused. Real games (Steam, the user's
/// pause list, exclusive D3D full screen, borderless game windows) still pause.
/// </summary>
public static class AutoPausePolicy
{
    /// <summary>Browsers / players: never paused; d-pad gets fullscreen-video keys when they cover the screen.</summary>
    public static readonly string[] BrowserPlayers =
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "chromium", "arc",
        "vlc", "mpv", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "potplayermini64", "potplayermini",
        "potplayer64", "potplayer", "wmplayer", "video.ui", "plex", "plexmediaplayer",
        "酷播", "qqlive", "qyclient", "qyplayer", "bilibili", "哔哩哔哩", "youkudesktop", "iqiyi", "tencentvideo",
        "qqplayer", "腾讯视频", "爱奇艺", "优酷"
    };

    /// <summary>Desktop / media / productivity / chat apps that are never games.</summary>
    public static readonly string[] DesktopApps =
    {
        // Shell, system and settings
        "explorer", "SystemSettings", "Taskmgr", "mmc", "control", "WindowsTerminal",
        "cmd", "powershell", "pwsh", "conhost", "OpenConsole", "notepad", "notepad++", "Photos", "Microsoft.Photos",
        "PhotosApp", "SnippingTool", "ScreenSketch", "mspaint", "Calculator", "CalculatorApp",
        // Media / music
        "Spotify", "Music.UI", "Microsoft.Media.Player", "iTunes", "AppleMusic", "foobar2000", "AIMP",
        "cloudmusic", "NeteaseCloudMusic", "QQMusic", "KuGou", "kwmusic", "酷狗音乐", "网易云音乐", "QQ音乐",
        // Chat / AI / collaboration (mostly Electron)
        "Grok", "Grok Bot", "GrokBot", "ChatGPT", "Claude", "Notion", "Slack", "Discord", "Telegram",
        "WeChat", "Weixin", "WeChatAppEx", "QQ", "TIM", "DingTalk", "Feishu", "Lark", "WhatsApp", "Teams",
        "ms-teams", "Zoom", "Skype", "Obsidian", "Figma", "Evernote", "Todoist", "Signal", "Element",
        "微信", "钉钉", "飞书",
        // Editors / IDEs
        "Code", "Code - Insiders", "Cursor", "Windsurf", "devenv", "rider64", "idea64", "pycharm64",
        "webstorm64", "clion64", "goland64", "sublime_text", "Zed",
        // Office / Adobe / creative
        "WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "olk", "ONENOTE", "MSACCESS", "WPS", "wpp", "et",
        "InDesign", "Photoshop", "Illustrator", "Adobe Premiere Pro", "AfterFX", "Acrobat", "AcroRd32",
        "Lightroom", "Adobe Bridge", "Figma Agent", "blender", "obs64", "obs32"
    };

    /// <summary>Window class prefixes of Chromium / Electron windows (Chrome, Spotify, Code, Grok, Slack ...).</summary>
    static readonly string[] AppClassPrefixes = { "Chrome_WidgetWin_", "MozillaWindowClass" };

    static readonly HashSet<string> DesktopClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    public static bool IsBrowserOrPlayer(ForegroundIdentity fg, IEnumerable<string>? ignore = null) =>
        ProcessIdentity.MatchesAny(BrowserPlayers, fg) || (ignore != null && ProcessIdentity.MatchesAny(ignore, fg));

    public static bool IsKnownDesktopApp(ForegroundIdentity fg, string windowClass)
    {
        if (ProcessIdentity.MatchesAny(DesktopApps, fg)) return true;
        string cls = windowClass ?? "";
        return AppClassPrefixes.Any(p => cls.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsDesktopOrSelf(ForegroundIdentity fg, string windowClass, bool ownProcess)
    {
        string proc = ProcessIdentity.Normalize(fg.ProcessName);
        if (ownProcess || string.Equals(proc, "GamepadMouseBar", StringComparison.OrdinalIgnoreCase)) return true;
        // Only the desktop / taskbar here: CoreWindow and ApplicationFrameWindow also host Store games.
        if (DesktopClasses.Contains(windowClass ?? "")) return true;
        return string.Equals(proc, "explorer", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(fg.WindowTitle);
    }

    public static AutoPauseDecision Decide(AutoPauseInput input, IEnumerable<string>? pauseProcesses = null, IEnumerable<string>? ignoreProcesses = null)
    {
        // UAC secure desktop / lock screen is the input desktop: GetForegroundWindow() is NULL and the
        // notification state may read "busy". Never a game: Mouse Mode must keep working so the
        // controller can answer the prompt (with the input service). The game is judged again after.
        if (input.SecureDesktop) return new(null, false);
        var fg = input.Identity;
        string proc = ProcessIdentity.Normalize(fg.ProcessName);
        if (input.SteamGameRunning) return new("Steam game", false);
        if (proc.Length > 0 && pauseProcesses != null &&
            pauseProcesses.Any(p => string.Equals(ProcessIdentity.Normalize(p), proc, StringComparison.OrdinalIgnoreCase)))
            return new(fg.ProcessName, false);

        bool player = IsBrowserOrPlayer(fg, ignoreProcesses);
        bool fullscreenVideo = player && input.CoversMonitor;
        // Never a game: whatever we fullscreened with Options, browsers / players, the desktop and
        // shell, our own windows, and known desktop apps.
        if (input.SelfFullscreened || player || IsDesktopOrSelf(fg, input.WindowClass, input.OwnProcess) ||
            IsKnownDesktopApp(fg, input.WindowClass))
            return new(null, fullscreenVideo);

        if (input.Notify is FullscreenNotifyState.D3DFullScreen or FullscreenNotifyState.Busy or FullscreenNotifyState.Presentation)
            return new("fullscreen game", false);
        return new(input.CoversMonitor ? "borderless fullscreen" : null, false);
    }
}

/// <summary>
/// Windows GamepadMouseBar itself put into full screen with Options (F11). PauseMonitor asks it so
/// an app we fullscreened is never mistaken for a borderless game. Thread-safe: the key worker marks,
/// PauseMonitor reads.
/// </summary>
public sealed class SelfFullscreenRegistry
{
    /// <summary>A mark survives this long even if the window is not (yet) full screen: F11 takes a moment.</summary>
    public const double GraceSeconds = 2.0;
    const int MaxEntries = 32;

    readonly object _gate = new();
    readonly Dictionary<long, double> _marked = new();

    public void Mark(long hwnd, double now)
    {
        if (hwnd == 0) return;
        lock (_gate)
        {
            if (_marked.Count >= MaxEntries) _marked.Clear();
            _marked[hwnd] = now;
        }
    }

    public void Unmark(long hwnd)
    {
        lock (_gate) _marked.Remove(hwnd);
    }

    public bool IsMarked(long hwnd)
    {
        lock (_gate) return _marked.ContainsKey(hwnd);
    }

    public int Count { get { lock (_gate) return _marked.Count; } }

    /// <summary>
    /// PauseMonitor's view of the foreground window. Returns whether it was fullscreened by us; a mark
    /// whose window is no longer full screen after the grace period is dropped (the user left full
    /// screen some other way), so a later fullscreen of that window is judged normally.
    /// </summary>
    public bool Observe(long hwnd, bool isFullscreen, double now)
    {
        lock (_gate)
        {
            if (!_marked.TryGetValue(hwnd, out double at)) return false;
            if (!isFullscreen && now - at > GraceSeconds)
            {
                _marked.Remove(hwnd);
                return false;
            }
            return true;
        }
    }
}
