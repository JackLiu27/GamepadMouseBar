using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class WindowCandidateTests
{
    static WindowFacts Shown(int w = 1200, int h = 800, bool title = true) =>
        new(Visible: true, Iconic: false, Cloaked: false, Width: w, Height: h, HasOwner: false, ToolWindow: false, HasTitle: title);

    static WindowFacts Minimized() =>
        // Minimized taskbar windows: IsIconic and still IsWindowVisible; tiny rect parked at -32000.
        new(Visible: true, Iconic: true, Cloaked: false, Width: 160, Height: 28, HasOwner: false, ToolWindow: false, HasTitle: true);

    static WindowFacts Hidden() =>
        new(Visible: false, Iconic: false, Cloaked: false, Width: 1200, Height: 800, HasOwner: false, ToolWindow: false, HasTitle: true);

    [Fact]
    public void ShownTopLevelWindow_IsNormal() =>
        Assert.Equal(WindowCandidateKind.Normal, WindowCandidates.Classify(Shown()));

    [Fact]
    public void MinimizedTaskbarWindow_IsIncluded() =>
        Assert.Equal(WindowCandidateKind.Minimized, WindowCandidates.Classify(Minimized()));

    [Fact]
    public void MinimizedWithZeroSize_StillIncluded() =>
        Assert.Equal(WindowCandidateKind.Minimized, WindowCandidates.Classify(Minimized() with { Width = 0, Height = 0 }));

    [Fact]
    public void HiddenWindow_Rejected() =>
        Assert.Equal(WindowCandidateKind.Reject, WindowCandidates.Classify(Hidden()));

    [Fact]
    public void HiddenIconicWindow_Rejected() =>
        // Minimized, then hidden to the tray.
        Assert.Equal(WindowCandidateKind.Reject, WindowCandidates.Classify(Minimized() with { Visible = false }));

    [Fact]
    public void CloakedWindow_Rejected() =>
        Assert.Equal(WindowCandidateKind.Reject, WindowCandidates.Classify(Shown() with { Cloaked = true }));

    [Fact]
    public void ToolWindow_Rejected() =>
        Assert.Equal(WindowCandidateKind.Reject, WindowCandidates.Classify(Shown() with { ToolWindow = true }));

    [Fact]
    public void OwnedWindow_Rejected() =>
        Assert.Equal(WindowCandidateKind.Reject, WindowCandidates.Classify(Shown() with { HasOwner = true }));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 600)]
    [InlineData(800, 0)]
    public void ZeroSizeVisibleWindow_Rejected(int w, int h) =>
        Assert.Equal(WindowCandidateKind.Reject, WindowCandidates.Classify(Shown(w, h)));

    [Fact]
    public void PickBest_PrefersShownOverMinimized_EvenWhenMinimizedIsHigherInZOrder()
    {
        var list = new[] { Minimized(), Shown() };
        Assert.Equal(1, WindowCandidates.PickBest(list));
    }

    [Fact]
    public void PickBest_FallsBackToMinimized()
    {
        var list = new[] { Hidden(), Minimized(), Shown() with { ToolWindow = true } };
        Assert.Equal(1, WindowCandidates.PickBest(list));
    }

    [Fact]
    public void PickBest_OnlyHiddenOrHelperWindows_MeansTrayOnly()
    {
        var list = new[]
        {
            Hidden(),                                     // main window hidden to the tray
            Shown(0, 0),                                  // Electron / message helper
            Shown() with { Cloaked = true },
            Shown() with { ToolWindow = true },           // tray icon helper
            Shown() with { HasOwner = true },             // owned by a hidden owner
        };
        Assert.Equal(-1, WindowCandidates.PickBest(list));
    }

    [Fact]
    public void PickBest_Empty_IsNone() => Assert.Equal(-1, WindowCandidates.PickBest(Array.Empty<WindowFacts>()));

    [Fact]
    public void PickBest_PrefersTitledWindow_ThenZOrder()
    {
        var list = new[] { Shown(title: false), Shown(), Shown() };
        Assert.Equal(1, WindowCandidates.PickBest(list));
    }
}

public class LaunchTargetTests
{
    [Fact]
    public void MyComputerFolder_IsShellFolder_NeverActivatesExplorer()
    {
        var t = LaunchTargets.Classify("shell:MyComputerFolder");
        Assert.Equal(LaunchTargetKind.ShellFolder, t.Kind);
        Assert.False(t.CanActivateExisting);
        Assert.Null(t.ProcessName);
        Assert.Equal("shell:MyComputerFolder", t.Raw);
    }

    [Theory]
    [InlineData("SHELL:MyComputerFolder")]
    [InlineData("shell:Downloads")]
    [InlineData("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}")]
    public void OtherShellFolders_AreShellFolder(string path) =>
        Assert.Equal(LaunchTargetKind.ShellFolder, LaunchTargets.Classify(path).Kind);

    [Fact]
    public void ExplorerExe_StillExecutable()
    {
        // Only an explicit explorer.exe target matches explorer.exe; shell: never does.
        var t = LaunchTargets.Classify(@"C:\Windows\explorer.exe");
        Assert.Equal(LaunchTargetKind.Executable, t.Kind);
        Assert.Equal("explorer", t.ProcessName);
    }

    [Fact]
    public void PackagedApp_ParsesFamilyAndAppId()
    {
        var t = LaunchTargets.Classify(@"shell:AppsFolder\Claude_pzs8sxrjxfjjc!Claude");
        Assert.Equal(LaunchTargetKind.PackagedApp, t.Kind);
        Assert.True(t.CanActivateExisting);
        Assert.Equal("Claude_pzs8sxrjxfjjc", t.PackageFamilyName);
        Assert.Equal("Claude", t.AppId);
    }

    [Fact]
    public void PackagedApp_AcceptsForwardSlashAndCase()
    {
        var t = LaunchTargets.Classify("Shell:appsfolder/Microsoft.WindowsCalculator_8wekyb3d8bbwe!App");
        Assert.Equal(LaunchTargetKind.PackagedApp, t.Kind);
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe", t.PackageFamilyName);
        Assert.Equal("App", t.AppId);
    }

    [Theory]
    [InlineData(@"shell:AppsFolder\Chrome")]                                         // desktop app id, no package
    [InlineData(@"shell:AppsFolder\{6D809377-6AF0-444B-8957-A3773F02200E}\app.exe")]  // known-folder path id
    [InlineData(@"shell:AppsFolder\NoFamily!App")]
    [InlineData(@"shell:AppsFolder\Name_pub!")]
    public void AppsFolderWithoutPackage_IsLaunchOnly(string path)
    {
        var t = LaunchTargets.Classify(path);
        Assert.Equal(LaunchTargetKind.Other, t.Kind);
        Assert.False(t.CanActivateExisting);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "chrome")]
    [InlineData(@"""C:\Program Files\KuGou\酷播.exe""", "酷播")]
    [InlineData("D:/Apps/Player.EXE", "Player")]
    public void Executable_ProcessName(string path, string name)
    {
        var t = LaunchTargets.Classify(path);
        Assert.Equal(LaunchTargetKind.Executable, t.Kind);
        Assert.Equal(name, t.ProcessName);
    }

    [Theory]
    [InlineData(@"C:\Users\Jack\Desktop\Claude.lnk")]   // unresolved shortcut to a shell item
    [InlineData("https://example.com/app.exe")]
    [InlineData(@"C:\Docs\notes.txt")]
    public void NonExecutables_AreLaunchOnly(string path) =>
        Assert.Equal(LaunchTargetKind.Other, LaunchTargets.Classify(path).Kind);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_IsNone(string? path) => Assert.Equal(LaunchTargetKind.None, LaunchTargets.Classify(path).Kind);

    static readonly LaunchTarget Claude = LaunchTargets.Classify(@"shell:AppsFolder\Claude_pzs8sxrjxfjjc!Claude");

    [Fact]
    public void PackageMatch_ByFamilyName_IgnoresExeName()
    {
        Assert.True(LaunchTargets.ProcessMatchesPackage(Claude, "claude_PZS8SXRJXFJJC", @"C:\x\SomethingElse.exe"));
        Assert.False(LaunchTargets.ProcessMatchesPackage(Claude, "Other_pzs8sxrjxfjjc", null));
    }

    [Fact]
    public void PackageMatch_FallsBackToWindowsAppsFolder()
    {
        Assert.True(LaunchTargets.ProcessMatchesPackage(Claude, null,
            @"C:\Program Files\WindowsApps\Claude_0.14.10.0_x64__pzs8sxrjxfjjc\app\Claude.exe"));
        Assert.False(LaunchTargets.ProcessMatchesPackage(Claude, null,
            @"C:\Program Files\WindowsApps\ClaudeHelper_1.0.0.0_x64__pzs8sxrjxfjjc\Claude.exe"));
        Assert.False(LaunchTargets.ProcessMatchesPackage(Claude, null,
            @"C:\Users\Jack\AppData\Local\AnthropicClaude\Claude.exe"));
        Assert.False(LaunchTargets.ProcessMatchesPackage(Claude, null, null));
    }

    [Fact]
    public void PackageMatch_NonPackagedTarget_NeverMatches() =>
        Assert.False(LaunchTargets.ProcessMatchesPackage(LaunchTargets.Classify("shell:MyComputerFolder"), "explorer", @"C:\Windows\explorer.exe"));
}
