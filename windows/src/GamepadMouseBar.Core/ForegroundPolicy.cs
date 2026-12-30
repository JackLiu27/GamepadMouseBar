namespace GamepadMouseBar.Core;

public enum CreateShortPressAction
{
    /// <summary>Do nothing (desktop, taskbar, Start, lock screen, our own windows, unknown).</summary>
    None,
    /// <summary>Ctrl+W: close the current tab (browsers and tabbed editors).</summary>
    CloseTab,
    /// <summary>PostMessage(root, WM_CLOSE): ask the foreground top-level window to close itself.</summary>
    CloseWindow
}

/// <summary>
/// Create short press on Windows.
/// <list type="bullet">
/// <item>Browsers (and Notepad, which has tabs) get Ctrl+W, closing the current tab.</item>
/// <item>Every other desktop app gets WM_CLOSE posted to its foreground top-level window. That is
/// the same graceful request as the title-bar X (Spotify, 酷播, Grok, InDesign, Explorer folders and
/// Settings all close, and may still ask to save). It is NOT Alt+F4: Alt+F4 delivered to the desktop
/// pops the "Shut down Windows" dialog, while WM_CLOSE is only ever sent to a window allowed here.</item>
/// <item>The Windows shell (desktop, taskbar, tray overflow, Start, Search, Task View, Alt+Tab,
/// lock screen, sign-in / UAC) and our own Console / HUD / keyboard windows are never touched.</item>
/// </list>
/// v3 returned None for every non-browser app (the Alt+F4 path had been removed with nothing put in
/// its place), which is why the log said "create short: no action" for Spotify, 酷播 and friends.
/// </summary>
public static class CreateShortPress
{
    static readonly HashSet<string> TabbedApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "chromium", "arc",
        "notepad"
    };

    /// <summary>Shell / system processes whose windows are never closed.</summary>
    static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI",
        "ShellHost", "TextInputHost", "LockApp", "LogonUI", "winlogon", "csrss", "dwm", "consent",
        "Widgets", "WidgetService", "GamepadMouseBar"
    };

    /// <summary>Shell window classes (desktop, taskbars, tray, Start, Task View, Alt+Tab ...).</summary>
    static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "Windows.UI.Core.CoreWindow", "TaskListThumbnailWnd",
        "TaskListOverlayWnd", "MultitaskingViewFrame", "XamlExplorerHostIslandWindow", "ForegroundStaging",
        "Shell_InputSwitchTopLevelWindow", "Shell_LightDismissOverlay", "DV2ControlHost", "LauncherTipWnd",
        "ImmersiveLauncher", "ImmersiveSwitchList", "ApplicationManager_ImmersiveShellWindow",
        "EdgeUiInputTopWndClass", "EdgeUiInputWndClass", "NativeHWNDHost", "LockScreenBackstopFrame",
        "Windows.Internal.Shell.TabProxyWindow", "#32768", "SysShadow", "tooltips_class32"
    };

    /// <summary>Explorer windows that are ordinary folder windows (everything else in explorer.exe is shell).</summary>
    static readonly HashSet<string> ExplorerFolderClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "CabinetWClass", "ExploreWClass"
    };

    public static bool IsBrowser(string? process) => TabbedApps.Contains(ProcessIdentity.Normalize(process));

    public static bool IsShellClass(string? windowClass) =>
        !string.IsNullOrEmpty(windowClass) && ShellClasses.Contains(windowClass);

    /// <param name="process">Process name of the foreground window (with or without ".exe").</param>
    /// <param name="windowClass">Class of the foreground top-level (GA_ROOT) window.</param>
    /// <param name="ownProcess">The window belongs to GamepadMouseBar itself (Console, HUD, keyboard).</param>
    /// <param name="visible">IsWindowVisible on the top-level window.</param>
    public static CreateShortPressAction Decide(string? process, string? windowClass, bool ownProcess = false, bool visible = true)
    {
        if (ownProcess || !visible) return CreateShortPressAction.None;
        string proc = ProcessIdentity.Normalize(process);
        string cls = windowClass?.Trim() ?? "";
        if (proc.Length == 0 || cls.Length == 0) return CreateShortPressAction.None;
        if (ShellProcesses.Contains(proc) || ShellClasses.Contains(cls)) return CreateShortPressAction.None;
        if (string.Equals(proc, "explorer", StringComparison.OrdinalIgnoreCase))
            return ExplorerFolderClasses.Contains(cls) ? CreateShortPressAction.CloseWindow : CreateShortPressAction.None;
        if (TabbedApps.Contains(proc)) return CreateShortPressAction.CloseTab;
        return CreateShortPressAction.CloseWindow;
    }
}

/// <summary>What is known about the foreground app, for player / pause lists.</summary>
public readonly record struct ForegroundIdentity(
    string ProcessName,
    string ExeFileName = "",
    string FileDescription = "",
    string ProductName = "",
    string WindowTitle = "");

/// <summary>
/// Matches configured app names robustly. Entries are normally exe names without ".exe"
/// (Process.ProcessName). Chinese players are uncertain: some ship ASCII exe names (QQLive.exe for
/// 腾讯视频, QyClient.exe for 爱奇艺, YoukuDesktop.exe for 优酷), some a Chinese exe name (the
/// bilibili client installs 哔哩哔哩.exe), and an entry like 「酷播」 may only ever appear as the
/// file description or the window title. So an entry that contains non-ASCII characters also
/// matches the exe's FileDescription / ProductName, or appears in the window title.
/// </summary>
public static class ProcessIdentity
{
    public static string Normalize(string? name)
    {
        string n = name?.Trim() ?? "";
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        return n;
    }

    public static bool IsNonAscii(string s) => s.Any(c => c > 0x7F);

    public static bool Matches(string entry, ForegroundIdentity fg)
    {
        string e = Normalize(entry);
        if (e.Length == 0) return false;
        if (string.Equals(e, Normalize(fg.ProcessName), StringComparison.OrdinalIgnoreCase)) return true;
        if (fg.ExeFileName.Length > 0 && string.Equals(e, Normalize(Path.GetFileName(fg.ExeFileName)), StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IsNonAscii(e)) return false;
        return Contains(fg.FileDescription, e) || Contains(fg.ProductName, e) || Contains(fg.WindowTitle, e);
    }

    public static bool MatchesAny(IEnumerable<string> entries, ForegroundIdentity fg) => entries.Any(e => Matches(e, fg));

    static bool Contains(string haystack, string needle) =>
        !string.IsNullOrEmpty(haystack) && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
