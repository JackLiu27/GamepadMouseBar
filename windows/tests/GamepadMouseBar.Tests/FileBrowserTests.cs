using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class FileBrowserTests
{
    sealed class FakeFs : IFileBrowserSource
    {
        public readonly Dictionary<string, List<string>> Dirs = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> FilesIn = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase);
        public List<(string, string)> Roots = new() { ("Desktop", @"C:\Users\jack\Desktop"), (@"C:\", @"C:\") };

        public IReadOnlyList<(string Name, string Path)> Places() => Roots;

        public IEnumerable<string> Folders(string dir)
        {
            if (Denied.Contains(dir)) throw new UnauthorizedAccessException("Access to the path is denied.");
            return Dirs.TryGetValue(dir, out var l) ? l : new List<string>();
        }

        public IEnumerable<string> Files(string dir)
        {
            if (Denied.Contains(dir)) throw new UnauthorizedAccessException("Access to the path is denied.");
            return FilesIn.TryGetValue(dir, out var l) ? l : new List<string>();
        }
    }

    static FakeFs Fs()
    {
        var fs = new FakeFs();
        fs.Dirs[@"C:\"] = new() { @"C:\Program Files", @"C:\Games" };
        fs.Dirs[@"C:\Games"] = new() { @"C:\Games\Hades" };
        fs.FilesIn[@"C:\Games\Hades"] = new() { @"C:\Games\Hades\Hades.exe", @"C:\Games\Hades\readme.txt", @"C:\Games\Hades\Hades.lnk", @"C:\Games\Hades\x.dll" };
        fs.FilesIn[@"C:\Users\jack\Desktop"] = new() { @"C:\Users\jack\Desktop\Steam.lnk" };
        return fs;
    }

    static int IndexOf(FileBrowser b, string name) => b.Entries.ToList().FindIndex(e => e.Name == name);

    [Fact]
    public void StartsAtPlaces()
    {
        var b = new FileBrowser(Fs());
        Assert.Null(b.Directory);
        Assert.Equal(new[] { "Desktop", @"C:\" }, b.Entries.Select(e => e.Name));
        Assert.All(b.Entries, e => Assert.Equal(FileBrowserEntryKind.Place, e.Kind));
    }

    [Fact]
    public void NavigateDown_PickAnExe()
    {
        var b = new FileBrowser(Fs());
        Assert.Null(b.Activate(IndexOf(b, @"C:\")));
        Assert.Equal(@"C:\", b.Directory);
        Assert.Equal(FileBrowserEntryKind.Up, b.Entries[0].Kind);
        Assert.Null(b.Activate(IndexOf(b, "Games")));
        Assert.Null(b.Activate(IndexOf(b, "Hades")));
        // Only .exe / .lnk are offered.
        Assert.Equal(new[] { "..", "Hades.exe", "Hades.lnk" }, b.Entries.Select(e => e.Name));
        Assert.Equal(@"C:\Games\Hades\Hades.exe", b.Activate(IndexOf(b, "Hades.exe")));
    }

    [Fact]
    public void FoldersFirst_SortedByName()
    {
        var fs = Fs();
        fs.Dirs[@"C:\"] = new() { @"C:\zeta", @"C:\Alpha", @"C:\beta" };
        fs.FilesIn[@"C:\"] = new() { @"C:\b.exe", @"C:\A.exe" };
        var b = new FileBrowser(fs);
        b.Activate(IndexOf(b, @"C:\"));
        Assert.Equal(new[] { "..", "Alpha", "beta", "zeta", "A.exe", "b.exe" }, b.Entries.Select(e => e.Name));
    }

    [Fact]
    public void Up_WalksBackToPlaces_AndFocusesWhereWeCameFrom()
    {
        var b = new FileBrowser(Fs());
        b.Activate(IndexOf(b, @"C:\"));
        b.Activate(IndexOf(b, "Games"));
        b.Activate(IndexOf(b, "Hades"));
        Assert.True(b.Up());
        Assert.Equal(@"C:\Games", b.Directory);
        Assert.Equal("Hades", b.Entries[b.FocusIndex].Name);
        Assert.True(b.Up());
        Assert.Equal(@"C:\", b.Directory);
        Assert.Equal("Games", b.Entries[b.FocusIndex].Name);
        Assert.True(b.Up()); // a drive root goes back to the places
        Assert.Null(b.Directory);
        Assert.Equal(@"C:\", b.Entries[b.FocusIndex].Name);
        Assert.False(b.Up()); // top level: the caller closes the browser
    }

    [Fact]
    public void UpEntry_DoesTheSameAsCircle()
    {
        var b = new FileBrowser(Fs());
        b.Activate(IndexOf(b, "Desktop"));
        Assert.Equal(@"C:\Users\jack\Desktop", b.Directory);
        Assert.Null(b.Activate(0)); // ".."
        Assert.Null(b.Directory);   // a place goes straight back to the places
    }

    [Fact]
    public void AccessDenied_ShowsAProblem_AndKeepsAWayOut()
    {
        var fs = Fs();
        fs.Denied.Add(@"C:\Games");
        var b = new FileBrowser(fs);
        b.Activate(IndexOf(b, @"C:\"));
        b.Activate(IndexOf(b, "Games"));
        Assert.Equal(@"C:\Games", b.Directory);
        Assert.NotNull(b.Problem);
        Assert.Single(b.Entries);
        Assert.Equal(FileBrowserEntryKind.Up, b.Entries[0].Kind);
        Assert.True(b.Up());
        Assert.Null(b.Problem);
    }

    [Fact]
    public void HugeFolders_AreCapped()
    {
        var fs = Fs();
        fs.FilesIn[@"C:\"] = Enumerable.Range(0, 1000).Select(i => $@"C:\app{i:0000}.exe").ToList();
        var b = new FileBrowser(fs);
        b.Activate(IndexOf(b, @"C:\"));
        Assert.Equal(FileBrowser.MaxEntries + 1, b.Entries.Count);
        Assert.NotNull(b.Problem);
    }

    [Fact]
    public void StaleIndex_IsIgnored()
    {
        var b = new FileBrowser(Fs());
        Assert.Null(b.Activate(-1));
        Assert.Null(b.Activate(99));
        Assert.Null(b.Directory);
    }

    [Fact]
    public void PlacesThatThrow_DoNotCrash()
    {
        var b = new FileBrowser(new ThrowingPlaces());
        Assert.Empty(b.Entries);
        Assert.NotNull(b.Problem);
        Assert.False(b.Up());
    }

    sealed class ThrowingPlaces : IFileBrowserSource
    {
        public IReadOnlyList<(string Name, string Path)> Places() => throw new IOException("boom");
        public IEnumerable<string> Folders(string dir) => throw new IOException("boom");
        public IEnumerable<string> Files(string dir) => throw new IOException("boom");
    }

    [Theory]
    [InlineData(@"C:\a\b", @"C:\a")]
    [InlineData(@"C:\a", @"C:\")]
    [InlineData(@"C:\a\", @"C:\")]
    [InlineData(@"C:\", null)]
    [InlineData(@"C:", null)]
    [InlineData(@"\\server", null)]
    [InlineData(@"\\server\share\dir", @"\\server\share")]
    public void Parent(string path, string? expected)
    {
        Assert.Equal(expected, FileBrowser.Parent(path));
    }

    [Theory]
    [InlineData("x.exe", true)]
    [InlineData("X.EXE", true)]
    [InlineData("Steam.lnk", true)]
    [InlineData("readme.txt", false)]
    [InlineData("setup.exe.txt", false)]
    public void IsPickable(string path, bool expected) => Assert.Equal(expected, FileBrowser.IsPickable(path));

    // ---- Console controller: ○ inside the browser never dead-ends ----

    static readonly ConsoleItem[] Items = { new("browse.0", 0, 0, ConsoleScopeKind.Global, "", true) };

    [Fact]
    public void Circle_GoesUp_ThenBackToTheAppList_ThenClosesThePicker()
    {
        var c = new ConsoleController { PickerSlot = "up" };
        c.Browser = new FileBrowser(Fs());
        c.Browser.Activate(1); // C:\
        Assert.Equal(ConsoleOutcomeKind.BrowserNavigated, c.Handle(ConsoleInput.Back, Items, null, true, false).Kind);
        Assert.NotNull(c.Browser); // at the places now
        Assert.Equal(ConsoleOutcomeKind.BrowserNavigated, c.Handle(ConsoleInput.Back, Items, null, true, false).Kind);
        Assert.Null(c.Browser);    // back at the app list
        Assert.Equal("up", c.PickerSlot);
        Assert.Equal(ConsoleOutcomeKind.ClosePicker, c.Handle(ConsoleInput.Back, Items, null, true, false).Kind);
        Assert.Null(c.PickerSlot);
        Assert.Equal(ConsoleOutcomeKind.Close, c.Handle(ConsoleInput.Back, Items, null, true, false).Kind);
    }

    [Fact]
    public void Options_ClosesEverything_FromInsideTheBrowser()
    {
        var c = new ConsoleController { PickerSlot = "up" };
        c.Browser = new FileBrowser(Fs());
        Assert.Equal(ConsoleOutcomeKind.Close, c.Handle(ConsoleInput.Close, Items, null, true, false).Kind);
        Assert.Null(c.PickerSlot);
        Assert.Null(c.Browser);
    }

    [Fact]
    public void ClearingThePicker_DropsTheBrowser()
    {
        var c = new ConsoleController { PickerSlot = "up" };
        c.Browser = new FileBrowser(Fs());
        c.PickerSlot = null;
        Assert.Null(c.Browser);
    }

    [Fact]
    public void TabsStayLocked_WhileBrowsing()
    {
        var c = new ConsoleController { PickerSlot = "up" };
        c.Browser = new FileBrowser(Fs());
        Assert.Equal(ConsoleOutcomeKind.None, c.Handle(ConsoleInput.TabNext, Items, null, true, false).Kind);
        Assert.Equal(ConsoleOutcomeKind.Activate, c.Handle(ConsoleInput.Confirm, Items, null, true, false).Kind);
    }
}
