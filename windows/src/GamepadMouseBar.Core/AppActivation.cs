namespace GamepadMouseBar.Core;

/// <summary>Facts about one top-level window, gathered by the Windows app (AppLauncher).</summary>
public readonly record struct WindowFacts(
    bool Visible,
    bool Iconic,
    bool Cloaked,
    int Width,
    int Height,
    bool HasOwner,
    bool ToolWindow,
    bool HasTitle);

public enum WindowCandidateKind
{
    /// <summary>Hidden, cloaked, tool, owned or zero-size: never activated (tray helpers, Electron / message windows).</summary>
    Reject,
    /// <summary>Minimized to the taskbar (IsIconic and IsWindowVisible): restore, then foreground.</summary>
    Minimized,
    /// <summary>A shown, non-minimized application window.</summary>
    Normal,
}

/// <summary>
/// Which window an Fn shortcut brings to the front. Only real top-level application windows count:
/// a process whose only windows are hidden (an app minimized to the system tray) has no candidate,
/// and the launcher re-runs the app instead so a single-instance app un-hides itself.
/// </summary>
public static class WindowCandidates
{
    public static WindowCandidateKind Classify(WindowFacts w)
    {
        // A minimized taskbar window is still IsWindowVisible; a window hidden to the tray is not.
        if (!w.Visible) return WindowCandidateKind.Reject;
        if (w.Cloaked) return WindowCandidateKind.Reject;
        if (w.HasOwner || w.ToolWindow) return WindowCandidateKind.Reject;
        if (w.Iconic) return WindowCandidateKind.Minimized;
        if (w.Width <= 0 || w.Height <= 0) return WindowCandidateKind.Reject;
        return WindowCandidateKind.Normal;
    }

    /// <summary>
    /// Index of the best window in Z order (EnumWindows order, topmost first), or -1 when there is
    /// none. A shown window beats a minimized one; a titled window beats an untitled one of the
    /// same kind; otherwise the first in Z order wins.
    /// </summary>
    public static int PickBest(IReadOnlyList<WindowFacts> windows)
    {
        int best = -1, bestScore = 0;
        for (int i = 0; i < windows.Count; i++)
        {
            var kind = Classify(windows[i]);
            if (kind == WindowCandidateKind.Reject) continue;
            int score = (kind == WindowCandidateKind.Normal ? 4 : 2) + (windows[i].HasTitle ? 1 : 0);
            if (score > bestScore) { best = i; bestScore = score; }
        }
        return best;
    }
}

public enum LaunchTargetKind
{
    /// <summary>Empty / whitespace.</summary>
    None,
    /// <summary>A .exe path: match running processes by executable, activate their window.</summary>
    Executable,
    /// <summary>
    /// A shell folder such as shell:MyComputerFolder. Never matched against running processes: the
    /// only candidate would be explorer.exe, which also owns the desktop and the taskbar. Launched
    /// through explorer.exe every time (opens a File Explorer window on that folder).
    /// </summary>
    ShellFolder,
    /// <summary>shell:AppsFolder\PackageFamilyName!AppId: a packaged (MSIX / Store) app.</summary>
    PackagedApp,
    /// <summary>Anything else (URL, document, unresolved shortcut, AppsFolder entry without a package id): just launched.</summary>
    Other,
}

public readonly record struct LaunchTarget(
    LaunchTargetKind Kind,
    string Raw,
    string? ProcessName = null,         // Executable: file name without extension (process name)
    string? PackageFamilyName = null,   // PackagedApp: package family name, e.g. Claude_pzs8sxrjxfjjc
    string? AppId = null)               // PackagedApp: application id after '!', e.g. Claude
{
    public bool CanActivateExisting => Kind is LaunchTargetKind.Executable or LaunchTargetKind.PackagedApp;
}

public static class LaunchTargets
{
    const string AppsFolderPrefix = "shell:AppsFolder\\";

    /// <param name="target">The resolved target (a .lnk already resolved to its TargetPath when possible).</param>
    public static LaunchTarget Classify(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return new LaunchTarget(LaunchTargetKind.None, "");
        string t = target.Trim().Trim('"');

        if (t.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            string normalized = t.Replace('/', '\\');
            if (normalized.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string id = normalized.Substring(AppsFolderPrefix.Length).Trim();
                int bang = id.IndexOf('!');
                if (bang > 0 && bang < id.Length - 1 && id.IndexOf('\\') < 0)
                {
                    string family = id.Substring(0, bang);
                    // A package family name is Name_PublisherId (publisher id is 13 chars).
                    if (family.IndexOf('_') > 0 && !family.EndsWith("_", StringComparison.Ordinal))
                        return new LaunchTarget(LaunchTargetKind.PackagedApp, t, PackageFamilyName: family, AppId: id.Substring(bang + 1));
                }
                return new LaunchTarget(LaunchTargetKind.Other, t);
            }
            return new LaunchTarget(LaunchTargetKind.ShellFolder, t);
        }
        // ::{CLSID} folder parsing names (e.g. This PC = ::{20D04FE0-3AEA-1069-A2D8-08002B30309D}).
        if (t.StartsWith("::{", StringComparison.Ordinal))
            return new LaunchTarget(LaunchTargetKind.ShellFolder, t);

        if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && t.IndexOf("://", StringComparison.Ordinal) < 0)
        {
            string name = Path.GetFileNameWithoutExtension(t.Replace('/', '\\').Split('\\')[^1]);
            if (!string.IsNullOrWhiteSpace(name))
                return new LaunchTarget(LaunchTargetKind.Executable, t, ProcessName: name);
        }
        return new LaunchTarget(LaunchTargetKind.Other, t);
    }

    /// <summary>
    /// Packaged-process check from the facts the launcher can read without touching the process
    /// memory: the package family name (GetPackageFamilyName) and, as a fallback when that is
    /// unavailable, the executable path under \WindowsApps\Name_Version_Arch__PublisherId\.
    /// </summary>
    public static bool ProcessMatchesPackage(LaunchTarget target, string? processPackageFamily, string? processImagePath)
    {
        if (target.Kind != LaunchTargetKind.PackagedApp || target.PackageFamilyName == null) return false;
        if (!string.IsNullOrWhiteSpace(processPackageFamily))
            return string.Equals(processPackageFamily, target.PackageFamilyName, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(processImagePath)) return false;

        string family = target.PackageFamilyName;
        int us = family.LastIndexOf('_');
        if (us <= 0) return false;
        string name = family.Substring(0, us), publisher = family.Substring(us + 1);
        string path = processImagePath.Replace('/', '\\');
        const string marker = "\\WindowsApps\\";
        int at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        string rest = path.Substring(at + marker.Length);
        int slash = rest.IndexOf('\\');
        if (slash <= 0) return false;
        string folder = rest.Substring(0, slash);   // Name_Version_Arch_ResourceId_PublisherId
        return folder.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase)
            && folder.EndsWith("_" + publisher, StringComparison.OrdinalIgnoreCase);
    }
}
