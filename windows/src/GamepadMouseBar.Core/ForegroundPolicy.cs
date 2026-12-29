namespace GamepadMouseBar.Core;

public enum CreateShortPressAction { None, CloseTab }

/// <summary>
/// Create short press on Windows. Only browsers and other tabbed apps get Ctrl+W (close tab).
/// The desktop, taskbar and Explorer are never closed, and every other app gets nothing: Alt+F4
/// from the couch closed whole players and popped the "Shut down Windows" dialog on the desktop.
/// </summary>
public static class CreateShortPress
{
    static readonly HashSet<string> TabbedApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "chromium", "arc",
        "notepad"
    };

    static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "ShellHost", "TextInputHost", "LockApp", "ApplicationFrameHost", "GamepadMouseBar"
    };

    static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "CabinetWClass", "ExploreWClass"
    };

    public static CreateShortPressAction Decide(string? process, string? windowClass)
    {
        string proc = process?.Trim() ?? "";
        if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) proc = proc[..^4];
        if (proc.Length == 0 || ShellProcesses.Contains(proc)) return CreateShortPressAction.None;
        if (!string.IsNullOrEmpty(windowClass) && ShellClasses.Contains(windowClass)) return CreateShortPressAction.None;
        return TabbedApps.Contains(proc) ? CreateShortPressAction.CloseTab : CreateShortPressAction.None;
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
