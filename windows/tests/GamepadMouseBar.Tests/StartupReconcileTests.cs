using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class StartupReconcileTests
{
    const string Exe = @"C:\Tools\GamepadMouseBar\GamepadMouseBar.exe";
    static readonly string Current = "\"" + Exe + "\"";
    const string Stale = "\"D:\\Old\\GamepadMouseBar.exe\"";

    static StartupReconcilePlan P(TaskInstallState task, string? run, bool startWithWindows, bool elevated) =>
        StartupReconciler.Plan(new StartupObserved(task, run, Exe, startWithWindows, elevated));

    [Fact]
    public void Incident_TaskInstalled_RunValuePresent_ConfigNormal_RemovesRunAndFixesConfig()
    {
        // 2026-12-31 on JackPC: both entries existed, config said startWithWindows=true / elevated=false.
        var p = P(TaskInstallState.Installed, Current, startWithWindows: true, elevated: false);
        Assert.True(p.RemoveRunValue);
        Assert.False(p.WriteRunValue);
        Assert.True(p.ConfigChanged);
        Assert.False(p.ConfigStartWithWindows);
        Assert.True(p.ConfigElevatedStartup);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void TaskInstalled_NeverKeepsOrWritesARunValue(bool startWithWindows, bool elevated)
    {
        foreach (var run in new[] { null, Current, Stale, "" })
        {
            var p = P(TaskInstallState.Installed, run, startWithWindows, elevated);
            Assert.False(p.WriteRunValue);
            Assert.Equal(RunValuePath.IsPresent(run), p.RemoveRunValue);
            Assert.True(p.ConfigElevatedStartup);
            Assert.False(p.ConfigStartWithWindows);
        }
    }

    [Fact]
    public void TaskInstalled_ConfigAlreadyElevated_PersistsNothing()
    {
        var p = P(TaskInstallState.Installed, null, startWithWindows: false, elevated: true);
        Assert.True(p.NothingToDo);
        Assert.False(p.ConfigChanged);
    }

    [Fact]
    public void NoTask_ConfigNormal_CreatesMissingRunValue()
    {
        var p = P(TaskInstallState.NotInstalled, null, true, false);
        Assert.True(p.WriteRunValue);
        Assert.False(p.RemoveRunValue);
        Assert.False(p.ConfigChanged);
    }

    [Fact]
    public void NoTask_ConfigNormal_CurrentRunValue_NothingToDo()
    {
        Assert.True(P(TaskInstallState.NotInstalled, Current, true, false).NothingToDo);
        // Case and slashes do not matter on Windows.
        Assert.True(P(TaskInstallState.NotInstalled, Current.ToUpperInvariant().Replace('\\', '/'), true, false).NothingToDo);
    }

    [Fact]
    public void NoTask_ConfigNormal_StaleRunValue_IsRewritten()
    {
        var p = P(TaskInstallState.NotInstalled, Stale, true, false);
        Assert.True(p.WriteRunValue);
        Assert.False(p.RemoveRunValue);
        Assert.False(p.ConfigChanged);
    }

    [Fact]
    public void NoTask_ConfigOff_RemovesRunValue_AsBefore()
    {
        var p = P(TaskInstallState.NotInstalled, Current, false, false);
        Assert.True(p.RemoveRunValue);
        Assert.False(p.ConfigChanged);
        Assert.True(P(TaskInstallState.NotInstalled, null, false, false).NothingToDo);
    }

    [Fact]
    public void NoTask_ConfigElevated_KeepsRunValueOff_AndConfigUntouched()
    {
        // Pre-existing behaviour: an elevated config never wanted a Run value; config is not rewritten.
        var p = P(TaskInstallState.NotInstalled, null, false, true);
        Assert.True(p.NothingToDo);
        var withRun = P(TaskInstallState.NotInstalled, Current, false, true);
        Assert.True(withRun.RemoveRunValue);
        Assert.False(withRun.ConfigChanged);
    }

    [Fact]
    public void UnknownTask_NeverCreatesARunValue()
    {
        // COM query failed: the task may exist, so never add a second autostart.
        var p = P(TaskInstallState.Unknown, null, true, false);
        Assert.False(p.WriteRunValue);
        Assert.False(p.RemoveRunValue);
        Assert.False(p.ConfigChanged);
    }

    [Fact]
    public void UnknownTask_StillRewritesAStalePath_AndHonoursOff()
    {
        Assert.True(P(TaskInstallState.Unknown, Stale, true, false).WriteRunValue);
        Assert.True(P(TaskInstallState.Unknown, Current, false, false).RemoveRunValue);
        Assert.True(P(TaskInstallState.Unknown, Current, true, false).NothingToDo);
    }

    [Fact]
    public void Plan_NeverBothRemovesAndWrites()
    {
        foreach (TaskInstallState t in Enum.GetValues<TaskInstallState>())
            foreach (var run in new[] { null, Current, Stale })
                foreach (bool sw in new[] { false, true })
                    foreach (bool el in new[] { false, true })
                    {
                        var p = P(t, run, sw, el);
                        Assert.False(p.RemoveRunValue && p.WriteRunValue);
                        // Config is only ever changed when the task is installed.
                        if (p.ConfigChanged) Assert.Equal(TaskInstallState.Installed, t);
                        Assert.False(string.IsNullOrEmpty(p.Reason));
                    }
    }

    [Fact]
    public void Plan_AfterApplying_IsStable()
    {
        // Re-running reconciliation on its own result changes nothing more (no flip-flop each launch).
        foreach (TaskInstallState t in new[] { TaskInstallState.Installed, TaskInstallState.NotInstalled })
            foreach (var run in new[] { null, Current, Stale })
                foreach (bool sw in new[] { false, true })
                    foreach (bool el in new[] { false, true })
                    {
                        var p = P(t, run, sw, el);
                        string? after = p.RemoveRunValue ? null : p.WriteRunValue ? RunValuePath.Format(Exe) : run;
                        var again = P(t, after, p.ConfigStartWithWindows, p.ConfigElevatedStartup);
                        Assert.True(again.NothingToDo, $"{t} {run} {sw} {el}: {again.Reason}");
                    }
    }

    [Theory]
    [InlineData("\"C:\\A\\GamepadMouseBar.exe\"", @"C:\A\GamepadMouseBar.exe")]
    [InlineData("\"C:\\A B\\GamepadMouseBar.exe\" --flag", @"C:\A B\GamepadMouseBar.exe")]
    [InlineData(@"C:\A\GamepadMouseBar.exe", @"C:\A\GamepadMouseBar.exe")]
    [InlineData(@"C:\A\GamepadMouseBar.exe --x", @"C:\A\GamepadMouseBar.exe")]
    [InlineData("  \"C:\\A\\g.exe\"  ", @"C:\A\g.exe")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void RunValue_ExePath(string? value, string expected)
    {
        Assert.Equal(expected, RunValuePath.ExePath(value));
    }

    [Fact]
    public void RunValue_PointsTo()
    {
        Assert.True(RunValuePath.PointsTo(RunValuePath.Format(Exe), Exe));
        Assert.True(RunValuePath.PointsTo(@"c:\tools\gamepadmousebar\GAMEPADMOUSEBAR.EXE", Exe));
        Assert.False(RunValuePath.PointsTo(Stale, Exe));
        Assert.False(RunValuePath.PointsTo("", Exe));
        Assert.False(RunValuePath.PointsTo(null, Exe));
        Assert.False(RunValuePath.PointsTo("\"\"", Exe));
    }

    [Fact]
    public void TtlCache_LoadsOnce_ThenRefreshesAfterTtl()
    {
        double now = 0;
        int loads = 0;
        var cache = new TtlCache<int>(30, () => now);
        Assert.Equal(1, cache.Get(() => ++loads));
        now = 29;
        Assert.Equal(1, cache.Get(() => ++loads));
        now = 30;
        Assert.Equal(2, cache.Get(() => ++loads));
        cache.Invalidate();
        Assert.Equal(3, cache.Get(() => ++loads));
        cache.Set(42);
        Assert.Equal(42, cache.Get(() => ++loads));
        // A clock that jumps back (resume) refreshes instead of trusting a value "from the future".
        now = 5;
        Assert.Equal(4, cache.Get(() => ++loads));
    }

    [Fact]
    public void TtlCache_IsThreadSafe_ConcurrentCallersLoadOnce()
    {
        int loads = 0;
        var cache = new TtlCache<int>(1000, () => 0);
        Parallel.For(0, 200, _ => cache.Get(() => { Interlocked.Increment(ref loads); Thread.Sleep(1); return 7; }));
        Assert.Equal(1, loads);
    }
}
