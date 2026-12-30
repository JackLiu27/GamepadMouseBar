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
    const string JackExe = @"C:\Users\Qijia\AppData\Local\Programs\GamepadMouseBar\GamepadMouseBar.exe";
    static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void Name_Folder_AndComFlags()
    {
        Assert.Equal("GamepadMouseBar Elevated Startup", ElevatedStartupTask.TaskName);
        Assert.Equal(@"\", ElevatedStartupTask.FolderPath);
        Assert.Equal(6, ElevatedStartupTask.TaskCreateOrUpdate);       // TASK_CREATE_OR_UPDATE
        Assert.Equal(3, ElevatedStartupTask.TaskLogonInteractiveToken); // TASK_LOGON_INTERACTIVE_TOKEN
    }

    [Fact]
    public void Xml_IsValid_HighestPrivileges_LogonTrigger_NoTimeLimit_RunsOnBattery()
    {
        var doc = XDocument.Parse(ElevatedStartupTask.Xml(SpacedExe, @"JACKPC\Jack"));
        Assert.Equal("HighestAvailable", doc.Descendants(Ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", doc.Descendants(Ns + "LogonType").Single().Value);
        Assert.Equal(@"JACKPC\Jack", doc.Descendants(Ns + "LogonTrigger").Single().Element(Ns + "UserId")!.Value);
        Assert.Equal("PT0S", doc.Descendants(Ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("false", doc.Descendants(Ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(Ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal("IgnoreNew", doc.Descendants(Ns + "MultipleInstancesPolicy").Single().Value);
        // Like the canonical export: the path is not wrapped in quotes, even with spaces.
        Assert.Equal(SpacedExe, doc.Descendants(Ns + "Command").Single().Value);
        Assert.Equal(@"C:\Program Files\Gamepad Mouse Bar", doc.Descendants(Ns + "WorkingDirectory").Single().Value);
        Assert.Empty(doc.Descendants(Ns + "Arguments"));
    }

    [Fact]
    public void Xml_MatchesJackPcCanonicalExport()
    {
        // What Windows exported for the task registered by hand on JackPC.
        var doc = XDocument.Parse(ElevatedStartupTask.Xml(JackExe, @"JACKPC\Qijia"));
        Assert.Equal(@"JACKPC\Qijia", doc.Descendants(Ns + "LogonTrigger").Single().Element(Ns + "UserId")!.Value);
        Assert.Equal(@"JACKPC\Qijia", doc.Descendants(Ns + "Principal").Single().Element(Ns + "UserId")!.Value);
        Assert.Equal("Author", doc.Descendants(Ns + "Principal").Single().Attribute("id")!.Value);
        Assert.Equal("Author", doc.Descendants(Ns + "Actions").Single().Attribute("Context")!.Value);
        Assert.Equal(JackExe, doc.Descendants(Ns + "Exec").Single().Element(Ns + "Command")!.Value);
        Assert.Equal(@"C:\Users\Qijia\AppData\Local\Programs\GamepadMouseBar",
            doc.Descendants(Ns + "Exec").Single().Element(Ns + "WorkingDirectory")!.Value);
        Assert.Single(doc.Descendants(Ns + "LogonTrigger"));
        Assert.Single(doc.Descendants(Ns + "Exec"));
    }

    [Fact]
    public void Xml_EscapesMarkupInPathsAndUser()
    {
        string exe = @"C:\Games & Tools\<GMB>\GamepadMouseBar.exe";
        var doc = XDocument.Parse(ElevatedStartupTask.Xml(exe, "DOM\\O'Brien & Co"));
        Assert.Equal(exe, doc.Descendants(Ns + "Command").Single().Value);
        Assert.Equal("DOM\\O'Brien & Co", doc.Descendants(Ns + "Principal").Single().Element(Ns + "UserId")!.Value);
    }
}

public class StartupTaskArgsTests
{
    [Fact]
    public void BuildAndParse()
    {
        Assert.Equal(new StartupTaskRequest(StartupTaskOp.Create, @"JACKPC\Qijia"),
            StartupTaskArgs.Parse(StartupTaskArgs.Build(StartupTaskOp.Create, @"JACKPC\Qijia")));
        Assert.Equal(new StartupTaskRequest(StartupTaskOp.Delete, null),
            StartupTaskArgs.Parse(StartupTaskArgs.Build(StartupTaskOp.Delete)));
        Assert.Null(StartupTaskArgs.Parse(Array.Empty<string>()));
        Assert.Null(StartupTaskArgs.Parse(RelaunchArgs.Build(42)));
        Assert.Null(StartupTaskArgs.Parse(new[] { StartupTaskArgs.Flag, "query" }));
        Assert.Null(StartupTaskArgs.Parse(new[] { StartupTaskArgs.Flag }));
    }

    [Fact]
    public void RunasCommandLine_RoundTripsUserWithSpaces()
    {
        // ShellExecute "runas" takes one string: it must split back into the exact arguments.
        var args = StartupTaskArgs.Build(StartupTaskOp.Create, @"JACK PC\Jack Liu");
        string line = WinArgs.Join(args);
        Assert.Contains("\"JACK PC\\Jack Liu\"", line);
        Assert.Equal(args, WinArgs.Split(line));
        Assert.Equal(new StartupTaskRequest(StartupTaskOp.Create, @"JACK PC\Jack Liu"), StartupTaskArgs.Parse(WinArgs.Split(line)));
    }
}

public class TaskSchedulerErrorsTests
{
    [Fact]
    public void NotFound()
    {
        Assert.True(TaskSchedulerErrors.IsNotFound(unchecked((int)0x80070002)));
        Assert.True(TaskSchedulerErrors.IsNotFound(unchecked((int)0x80070003)));
        Assert.False(TaskSchedulerErrors.IsNotFound(TaskSchedulerErrors.AccessDenied));
        Assert.False(TaskSchedulerErrors.IsNotFound(0));
    }

    [Fact]
    public void Describe_HasOperationHresultAndTrimmedText()
    {
        Assert.Equal("create failed: hr=0x80070005 Access is denied.",
            TaskSchedulerErrors.Describe("create", TaskSchedulerErrors.AccessDenied, "  Access is denied.\r\n "));
        Assert.Equal("query failed: hr=0x80041316 (4,7):NotARealSetting:",
            TaskSchedulerErrors.Describe("query", unchecked((int)0x80041316), "(4,7):NotARealSetting:\r\n"));
        Assert.Equal("delete failed: hr=0xFFFFFFFF", TaskSchedulerErrors.Describe("delete", -1, null));
        string longText = TaskSchedulerErrors.Trim(new string('x', 1000));
        Assert.Equal(TaskSchedulerErrors.MaxMessageLength + 1, longText.Length);
    }

    [Fact]
    public void HelperExitCodes()
    {
        Assert.True(TaskSchedulerErrors.HelperSucceeded(0));
        // schtasks blocked by HIPS exited -1 with no output: never success.
        Assert.False(TaskSchedulerErrors.HelperSucceeded(-1));
        Assert.False(TaskSchedulerErrors.HelperSucceeded(TaskSchedulerErrors.AccessDenied));
        Assert.Equal(TaskSchedulerErrors.AccessDenied, TaskSchedulerErrors.HelperExitCode(TaskSchedulerErrors.AccessDenied));
        Assert.NotEqual(0, TaskSchedulerErrors.HelperExitCode(0));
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
