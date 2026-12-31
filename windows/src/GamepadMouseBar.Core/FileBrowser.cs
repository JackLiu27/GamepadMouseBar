namespace GamepadMouseBar.Core;

public enum FileBrowserEntryKind { Up, Place, Folder, File }

public sealed record FileBrowserEntry(FileBrowserEntryKind Kind, string Name, string Path);

/// <summary>File system access for <see cref="FileBrowser"/> (the app reads the disk; tests fake it).
/// Every method may throw (access denied, drive not ready): the browser turns that into a message.</summary>
public interface IFileBrowserSource
{
    /// <summary>The top level: well-known folders and drives, as (label, path).</summary>
    IReadOnlyList<(string Name, string Path)> Places();
    /// <summary>Full paths of the subfolders of <paramref name="dir"/>.</summary>
    IEnumerable<string> Folders(string dir);
    /// <summary>Full paths of the files of <paramref name="dir"/> (the browser filters them).</summary>
    IEnumerable<string> Files(string dir);
}

/// <summary>
/// Controller-operable "Browse…" for the console's Fn shortcut picker (audit P0-12). The modal
/// OpenFileDialog it replaces could not be driven with a controller: while it was open the pad's
/// input went to the console, so from the couch it was a dead end. This is a plain list the console
/// renders as cards: D-pad to move, ✕ to open a folder / pick an app, ○ to go up (and, at the top
/// level, back to the app list). Nothing modal, nothing that can trap controller routing.
/// </summary>
public sealed class FileBrowser
{
    public const int MaxEntries = 300;
    static readonly string[] Picks = { ".exe", ".lnk" };

    readonly IFileBrowserSource _source;
    List<FileBrowserEntry> _entries = new();

    public FileBrowser(IFileBrowserSource source)
    {
        _source = source;
        ShowPlaces();
    }

    /// <summary>The folder being listed, or null at the top level (places / drives).</summary>
    public string? Directory { get; private set; }
    public IReadOnlyList<FileBrowserEntry> Entries => _entries;
    /// <summary>Set when the folder could not be listed (or was cut at <see cref="MaxEntries"/>).</summary>
    public string? Problem { get; private set; }
    /// <summary>Entry to focus after the last navigation (0, or the folder we came up from).</summary>
    public int FocusIndex { get; private set; }

    public static bool IsPickable(string path) =>
        Picks.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Activates entry <paramref name="index"/>. Returns the picked file, or null when the
    /// browser navigated (or the index was stale).</summary>
    public string? Activate(int index)
    {
        if (index < 0 || index >= _entries.Count) return null;
        var e = _entries[index];
        switch (e.Kind)
        {
            case FileBrowserEntryKind.Up: Up(); return null;
            case FileBrowserEntryKind.File: return e.Path;
            default: Navigate(e.Path, focusChild: null); return null;
        }
    }

    /// <summary>One level up. False when already at the top level (the caller closes the browser).</summary>
    public bool Up()
    {
        if (Directory == null) return false;
        string from = Directory;
        string? parent = Parent(from);
        if (parent == null || IsPlaceRoot(from)) { ShowPlaces(from); return true; }
        Navigate(parent, focusChild: from);
        return true;
    }

    void ShowPlaces(string? focusPath = null)
    {
        Directory = null;
        Problem = null;
        _entries = new();
        try
        {
            foreach (var (name, path) in _source.Places())
                _entries.Add(new(FileBrowserEntryKind.Place, name, path));
        }
        catch (Exception ex) { Problem = ex.Message; }
        FocusIndex = Math.Max(0, focusPath == null ? 0 : _entries.FindIndex(x => SamePath(x.Path, focusPath)));
    }

    void Navigate(string dir, string? focusChild)
    {
        var list = new List<FileBrowserEntry> { new(FileBrowserEntryKind.Up, "..", Parent(dir) ?? "") };
        string? problem = null;
        try
        {
            foreach (var f in _source.Folders(dir).OrderBy(Name, StringComparer.CurrentCultureIgnoreCase))
                list.Add(new(FileBrowserEntryKind.Folder, Name(f), f));
            foreach (var f in _source.Files(dir).Where(IsPickable).OrderBy(Name, StringComparer.CurrentCultureIgnoreCase))
                list.Add(new(FileBrowserEntryKind.File, Name(f), f));
        }
        catch (Exception ex)
        {
            // Keep the user where they can act: show the folder with just "..", plus the reason.
            problem = ex.Message;
            list.RemoveRange(1, list.Count - 1);
        }
        if (list.Count > MaxEntries + 1)
        {
            list.RemoveRange(MaxEntries + 1, list.Count - MaxEntries - 1);
            problem ??= "first " + MaxEntries + " entries shown";
        }
        Directory = dir;
        Problem = problem;
        _entries = list;
        FocusIndex = focusChild == null ? 0 : Math.Max(0, _entries.FindIndex(x => x.Kind == FileBrowserEntryKind.Folder && SamePath(x.Path, focusChild)));
    }

    bool IsPlaceRoot(string dir)
    {
        try { return _source.Places().Any(p => SamePath(p.Path, dir)); }
        catch { return false; }
    }

    /// <summary>Windows path parent ("C:\a\b" → "C:\a", "C:\a" → "C:\", "C:\" → null). Works off Windows too.</summary>
    public static string? Parent(string path)
    {
        string p = path.Replace('/', '\\').TrimEnd('\\');
        if (p.Length == 0 || (p.Length == 2 && p[1] == ':')) return null;
        int slash = p.LastIndexOf('\\');
        if (slash < 0) return null;
        if (slash == 2 && p[1] == ':') return p[..3];
        if (slash <= 1) return null; // "\\server" style
        return p[..slash];
    }

    public static string Name(string path)
    {
        string p = path.Replace('/', '\\').TrimEnd('\\');
        int slash = p.LastIndexOf('\\');
        return slash >= 0 ? p[(slash + 1)..] : p;
    }

    static bool SamePath(string a, string b) =>
        string.Equals(a.Replace('/', '\\').TrimEnd('\\'), b.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
