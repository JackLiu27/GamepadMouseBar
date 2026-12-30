using System.Xml.Linq;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

// Live finding: launching a game raised an elevated Yes/No dialog and JackPC logged
// "SendInput failed flags=0xE001 dx=162 dy=15 err=5" (UIPI: non-elevated -> elevated window).

public class SendInputFailureThrottleTests
{
    [Fact]
    public void AccessDenied_NotElevated_ShowsNoticeOnce_ThenThrottled()
    {
        var t = new SendInputFailureThrottle();
        Assert.True(t.OnFailure(5, processElevated: false, now: 100).ShowElevationNotice);
        // The cursor thread fails ~1000x/s while the dialog is up: no spam.
        for (int i = 1; i < 1000; i++)
            Assert.False(t.OnFailure(5, false, 100 + i * 0.001).ShowElevationNotice);
        Assert.False(t.OnFailure(5, false, 100 + SendInputFailureThrottle.NoticeIntervalSeconds - 0.01).ShowElevationNotice);
        Assert.True(t.OnFailure(5, false, 100 + SendInputFailureThrottle.NoticeIntervalSeconds).ShowElevationNotice);
    }

    [Fact]
    public void AlreadyElevated_NeverShowsNotice()
    {
        var t = new SendInputFailureThrottle();
        for (int i = 0; i < 10; i++)
            Assert.False(t.OnFailure(5, processElevated: true, now: i * 100).ShowElevationNotice);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(87)]   // ERROR_INVALID_PARAMETER
    [InlineData(1400)]
    public void OtherErrors_NeverShowNotice(int err)
    {
        var t = new SendInputFailureThrottle();
        Assert.False(t.OnFailure(err, false, 1).ShowElevationNotice);
        Assert.True(t.OnFailure(err, false, 10).Log); // still logged, at the 2 s rate
    }

    [Fact]
    public void AccessDenied_LogsAtMostEvery30s_AndCountsSwallowed()
    {
        var t = new SendInputFailureThrottle();
        Assert.True(t.OnFailure(5, false, 0).Log);
        int logs = 0;
        for (int i = 1; i <= 29_000; i++)
            if (t.OnFailure(5, false, i * 0.001).Log) logs++;
        Assert.Equal(0, logs);
        var a = t.OnFailure(5, false, SendInputFailureThrottle.AccessDeniedLogIntervalSeconds);
        Assert.True(a.Log);
        Assert.Equal(29_000, a.Suppressed);
        Assert.Equal(0, t.OnFailure(5, false, 31).Suppressed); // not logged -> 0
    }

    [Fact]
    public void OtherErrors_KeepTheOld2sLogRate()
    {
        var t = new SendInputFailureThrottle();
        Assert.True(t.OnFailure(87, false, 0).Log);
        Assert.False(t.OnFailure(87, false, 1.9).Log);
        Assert.True(t.OnFailure(87, false, 2.0).Log);
    }
}

public class PrivilegeTextTests
{
    [Fact]
    public void StateText()
    {
        Assert.Equal("标准权限", PrivilegeText.State(false, zh: true));
        Assert.Equal("管理员权限", PrivilegeText.State(true, zh: true));
        Assert.Equal("Standard", PrivilegeText.State(false, zh: false));
        Assert.Equal("Administrator", PrivilegeText.State(true, zh: false));
    }

    [Fact]
    public void NoticeIsTheAgreedChineseText()
    {
        Assert.Equal("当前窗口为管理员权限，请在控制台开启「以管理员权限运行」", PrivilegeText.ElevationNoticeZh);
        Assert.Equal(PrivilegeText.ElevationNoticeZh, PrivilegeText.Notice(zh: true));
        Assert.Equal(1223, PrivilegeText.ErrorCancelled);
        Assert.Contains("取消", PrivilegeText.UacCancelled(true));
    }
}

public class StartupPlanTests
{
    [Theory]
    [InlineData(StartupMode.Off, false, false)]
    [InlineData(StartupMode.Normal, true, false)]
    [InlineData(StartupMode.Elevated, false, true)]
    public void EachModeInstallsAtMostOneMechanism(StartupMode mode, bool runKey, bool task)
    {
        var t = StartupPlan.For(mode);
        Assert.Equal(runKey, t.RunKey);
        Assert.Equal(task, t.ElevatedTask);
        Assert.False(t.RunKey && t.ElevatedTask);
    }

    [Fact]
    public void EnablingElevated_ReplacesRunKey_AndViceVersa()
    {
        Assert.Equal(StartupMode.Elevated, StartupPlan.ToggleElevated(StartupMode.Normal));
        Assert.False(StartupPlan.For(StartupPlan.ToggleElevated(StartupMode.Normal)).RunKey);
        Assert.Equal(StartupMode.Normal, StartupPlan.ToggleNormal(StartupMode.Elevated));
        Assert.False(StartupPlan.For(StartupPlan.ToggleNormal(StartupMode.Elevated)).ElevatedTask);
    }

    [Fact]
    public void Toggles()
    {
        Assert.Equal(StartupMode.Normal, StartupPlan.ToggleNormal(StartupMode.Off));
        Assert.Equal(StartupMode.Off, StartupPlan.ToggleNormal(StartupMode.Normal));
        Assert.Equal(StartupMode.Elevated, StartupPlan.ToggleElevated(StartupMode.Off));
        Assert.Equal(StartupMode.Normal, StartupPlan.ToggleElevated(StartupMode.Elevated)); // falls back to normal startup
    }

    [Fact]
    public void FromInstalled_ElevatedWins()
    {
        Assert.Equal(StartupMode.Off, StartupPlan.FromInstalled(false, false));
        Assert.Equal(StartupMode.Normal, StartupPlan.FromInstalled(true, false));
        Assert.Equal(StartupMode.Elevated, StartupPlan.FromInstalled(false, true));
        Assert.Equal(StartupMode.Elevated, StartupPlan.FromInstalled(true, true));
    }

    [Fact]
    public void OnlyTaskChangesNeedAdmin()
    {
        Assert.False(StartupPlan.NeedsAdmin(StartupMode.Off, StartupMode.Normal));
        Assert.False(StartupPlan.NeedsAdmin(StartupMode.Normal, StartupMode.Off));
        Assert.True(StartupPlan.NeedsAdmin(StartupMode.Normal, StartupMode.Elevated));
        Assert.True(StartupPlan.NeedsAdmin(StartupMode.Elevated, StartupMode.Normal));
        Assert.True(StartupPlan.NeedsAdmin(StartupMode.Off, StartupMode.Elevated));
    }

    [Fact]
    public void DefaultConfig_IsNormalNonElevated()
    {
        var c = new AppConfig();
        Assert.False(c.ElevatedStartup);
    }
}

public class ElevatedStartupTaskTests
{
    const string SpacedExe = @"C:\Program Files\Gamepad Mouse Bar\GamepadMouseBar.exe";

    [Fact]
    public void SchtasksArgs()
    {
        Assert.Equal(new[] { "/Create", "/TN", ElevatedStartupTask.TaskName, "/XML", @"C:\Temp dir\t.xml", "/F" },
            ElevatedStartupTask.CreateArgs(@"C:\Temp dir\t.xml"));
        Assert.Equal(new[] { "/Delete", "/TN", ElevatedStartupTask.TaskName, "/F" }, ElevatedStartupTask.DeleteArgs());
        Assert.Equal(new[] { "/Query", "/TN", ElevatedStartupTask.TaskName }, ElevatedStartupTask.QueryArgs());
    }

    [Fact]
    public void RunasCommandLine_RoundTripsPathsWithSpaces()
    {
        // ShellExecute "runas" takes one string: it must split back into the exact arguments.
        var args = ElevatedStartupTask.CreateArgs(@"C:\Users\Jack Liu\AppData\Local\Temp\GamepadMouseBar-startup.xml");
        string line = WinArgs.Join(args);
        Assert.Contains("\"GamepadMouseBar Elevated Startup\"", line);
        Assert.Contains("\"C:\\Users\\Jack Liu\\AppData\\Local\\Temp\\GamepadMouseBar-startup.xml\"", line);
        Assert.Equal(args, WinArgs.Split(line));
    }

    [Fact]
    public void Xml_IsValid_HighestPrivileges_LogonTrigger_NoTimeLimit_RunsOnBattery()
    {
        var doc = XDocument.Parse(ElevatedStartupTask.Xml(SpacedExe, @"JACKPC\Jack"));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", doc.Descendants(ns + "LogonType").Single().Value);
        Assert.Equal(@"JACKPC\Jack", doc.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value);
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal("IgnoreNew", doc.Descendants(ns + "MultipleInstancesPolicy").Single().Value);
        // Path with spaces is quoted in <Command>.
        Assert.Equal("\"" + SpacedExe + "\"", doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal(@"C:\Program Files\Gamepad Mouse Bar", doc.Descendants(ns + "WorkingDirectory").Single().Value);
    }

    [Fact]
    public void Xml_EscapesMarkupInPathsAndUser()
    {
        string exe = @"C:\Games & Tools\<GMB>\GamepadMouseBar.exe";
        var doc = XDocument.Parse(ElevatedStartupTask.Xml(exe, "DOM\\O'Brien & Co"));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("\"" + exe + "\"", doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal("DOM\\O'Brien & Co", doc.Descendants(ns + "Principal").Single().Element(ns + "UserId")!.Value);
    }
}

public class WinArgsTests
{
    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("", "\"\"")]
    [InlineData("with space", "\"with space\"")]
    [InlineData(@"C:\Program Files\", "\"C:\\Program Files\\\\\"")] // trailing backslash doubled before the quote
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\no\spaces", @"C:\no\spaces")]
    public void Quote(string input, string expected) => Assert.Equal(expected, WinArgs.Quote(input));

    [Theory]
    [InlineData(@"C:\Program Files\")]
    [InlineData("a \"b\" c")]
    [InlineData(@"\\server\share dir\x.exe")]
    [InlineData("back\\\\\"slash")]
    [InlineData("")]
    public void RoundTrip(string arg)
    {
        var args = new[] { "/TR", arg, "end" };
        Assert.Equal(args, WinArgs.Split(WinArgs.Join(args)));
    }
}

public class RelaunchArgsTests
{
    [Fact]
    public void BuildAndParse()
    {
        Assert.Equal(1234, RelaunchArgs.ParseWaitPid(RelaunchArgs.Build(1234)));
        Assert.Null(RelaunchArgs.ParseWaitPid(Array.Empty<string>()));
        Assert.Null(RelaunchArgs.ParseWaitPid(new[] { "--wait-pid" }));
        Assert.Null(RelaunchArgs.ParseWaitPid(new[] { "--wait-pid", "-5" }));
        Assert.Null(RelaunchArgs.ParseWaitPid(new[] { "--wait-pid", "abc" }));
        Assert.Equal(7, RelaunchArgs.ParseWaitPid(new[] { "x", "--WAIT-PID", "7" }));
    }
}
