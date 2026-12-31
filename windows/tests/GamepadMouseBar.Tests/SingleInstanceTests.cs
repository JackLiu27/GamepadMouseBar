using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class SingleInstanceTests
{
    static SingleInstanceAction D(InstanceLockResult r, bool self, PeerElevation peer, bool relaunched = false) =>
        SingleInstancePolicy.Decide(r, self, peer, relaunched);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstInstance_Runs(bool elevated)
    {
        Assert.Equal(SingleInstanceAction.Run, D(InstanceLockResult.Acquired, elevated, PeerElevation.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbandonedMutex_CountsAsAcquired(bool elevated)
    {
        Assert.Equal(SingleInstanceAction.Run, D(InstanceLockResult.Abandoned, elevated, PeerElevation.None));
        Assert.Equal(SingleInstanceAction.Run, SingleInstancePolicy.AfterYield(YieldWaitResult.Abandoned));
    }

    [Fact]
    public void StandardSecond_VsRunningStandard_ActivatesAndExits()
    {
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.AlreadyExists, false, PeerElevation.Standard));
    }

    [Fact]
    public void ElevatedSecond_VsRunningStandard_RequestsYield()
    {
        Assert.Equal(SingleInstanceAction.RequestYield, D(InstanceLockResult.AlreadyExists, true, PeerElevation.Standard));
    }

    [Fact]
    public void StandardSecond_VsRunningElevated_ActivatesAndExits()
    {
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.AlreadyExists, false, PeerElevation.Elevated));
    }

    [Fact]
    public void ElevatedSecond_VsRunningElevated_ActivatesAndExits()
    {
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.AlreadyExists, true, PeerElevation.Elevated));
    }

    [Theory]
    [InlineData(false, PeerElevation.Unknown)]
    [InlineData(true, PeerElevation.Unknown)]
    [InlineData(true, PeerElevation.None)]
    public void ElevatedOrNot_VsPeerOfUnknownElevation_NeverYields(bool self, PeerElevation peer)
    {
        // An older build (no markers) or one still starting: never ask it to exit.
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.AlreadyExists, self, peer));
    }

    [Theory]
    [InlineData(false, PeerElevation.None)]
    [InlineData(false, PeerElevation.Elevated)]
    [InlineData(true, PeerElevation.Standard)]
    [InlineData(true, PeerElevation.Unknown)]
    public void MutexAccessDenied_NeverCrashesNorYields(bool self, PeerElevation peer)
    {
        // Someone holds it with a DACL we cannot pass (an elevated older build): it is running.
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.AccessDenied, self, peer));
    }

    [Fact]
    public void MutexFailed_RunsOnlyWhenNothingElseIsVisible()
    {
        Assert.Equal(SingleInstanceAction.RunUnguarded, D(InstanceLockResult.Failed, false, PeerElevation.None));
        Assert.Equal(SingleInstanceAction.RunUnguarded, D(InstanceLockResult.Failed, true, PeerElevation.None));
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.Failed, false, PeerElevation.Standard));
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.Failed, true, PeerElevation.Elevated));
        Assert.Equal(SingleInstanceAction.ActivateAndExit, D(InstanceLockResult.Failed, true, PeerElevation.Unknown));
    }

    [Fact]
    public void RelaunchedByPredecessor_AlwaysWaitsForTheSeat()
    {
        // "Restart as administrator": the old instance keeps running until asked to yield.
        Assert.Equal(SingleInstanceAction.RequestYield, D(InstanceLockResult.AlreadyExists, true, PeerElevation.Standard, relaunched: true));
        Assert.Equal(SingleInstanceAction.RequestYield, D(InstanceLockResult.AlreadyExists, true, PeerElevation.Unknown, relaunched: true));
        Assert.Equal(SingleInstanceAction.Run, D(InstanceLockResult.Acquired, true, PeerElevation.None, relaunched: true));
    }

    [Theory]
    [InlineData(YieldWaitResult.Acquired, SingleInstanceAction.Run)]
    [InlineData(YieldWaitResult.Abandoned, SingleInstanceAction.Run)]
    [InlineData(YieldWaitResult.TimedOut, SingleInstanceAction.ExitSilently)]
    [InlineData(YieldWaitResult.SignalFailed, SingleInstanceAction.ExitSilently)]
    [InlineData(YieldWaitResult.Failed, SingleInstanceAction.ExitSilently)]
    public void AfterYield_TakesOverOnlyWithTheMutex(YieldWaitResult r, SingleInstanceAction expected)
    {
        Assert.Equal(expected, SingleInstancePolicy.AfterYield(r));
    }

    [Fact]
    public void WaitAfterSignal_OnlyWhenTheOldOneWillExit()
    {
        Assert.True(SingleInstancePolicy.ShouldWaitAfterSignal(signalled: true, relaunchedByPredecessor: false));
        Assert.True(SingleInstancePolicy.ShouldWaitAfterSignal(signalled: false, relaunchedByPredecessor: true));
        Assert.False(SingleInstancePolicy.ShouldWaitAfterSignal(signalled: false, relaunchedByPredecessor: false));
    }

    [Fact]
    public void Yield_IsHonouredOnlyByAStandardInstanceThatIsNotAlreadyExiting()
    {
        Assert.True(SingleInstancePolicy.ShouldHonorYield(selfElevated: false, alreadyExiting: false));
        Assert.False(SingleInstancePolicy.ShouldHonorYield(selfElevated: true, alreadyExiting: false));
        Assert.False(SingleInstancePolicy.ShouldHonorYield(selfElevated: false, alreadyExiting: true));
    }

    [Fact]
    public void StaleYieldRequest_FromANewcomerThatGaveUp_IsIgnored()
    {
        // The newcomer timed out and withdrew its waiter; the auto-reset event is still signalled.
        Assert.False(SingleInstancePolicy.ShouldHonorYield(selfElevated: false, alreadyExiting: false, waiterPresent: false));
        Assert.True(SingleInstancePolicy.ShouldHonorYield(selfElevated: false, alreadyExiting: false, waiterPresent: true));
    }

    [Theory]
    [InlineData(YieldWaitResult.TimedOut, true)]
    [InlineData(YieldWaitResult.Acquired, false)]
    [InlineData(YieldWaitResult.Abandoned, false)]
    [InlineData(YieldWaitResult.Failed, false)]
    [InlineData(YieldWaitResult.SignalFailed, false)]
    public void GraceWait_OnlyAfterATimeout(YieldWaitResult first, bool grace)
    {
        Assert.Equal(grace, SingleInstancePolicy.ShouldGraceWait(first));
    }

    /// <summary>
    /// The race behind the grace wait: the running instance checks the waiter (present) and commits,
    /// the newcomer's first wait times out an instant later and withdraws. The newcomer must still be
    /// there to take the seat, so the grace wait must outlast a clean shutdown.
    /// </summary>
    [Theory]
    [InlineData(0)]      // committed just before the timeout
    [InlineData(5000)]   // a slow shutdown
    [InlineData(14000)]
    public void CommitJustBeforeTimeout_NewcomerStillTakesOver(int shutdownMs)
    {
        Assert.True(shutdownMs < SingleInstancePolicy.YieldGraceMs);
        var first = YieldWaitResult.TimedOut;
        Assert.True(SingleInstancePolicy.ShouldGraceWait(first));
        var second = shutdownMs < SingleInstancePolicy.YieldGraceMs ? YieldWaitResult.Acquired : YieldWaitResult.TimedOut;
        Assert.Equal(SingleInstanceAction.Run, SingleInstancePolicy.AfterYield(second));
    }

    /// <summary>The protocol end to end over every elevation pair: never two runners, never zero.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Protocol_ExactlyOneInstanceSurvives(bool runningElevated, bool newElevated)
    {
        var peer = runningElevated ? PeerElevation.Elevated : PeerElevation.Standard;
        var action = D(InstanceLockResult.AlreadyExists, newElevated, peer);
        bool oldRuns = true, newRuns = false;
        if (action == SingleInstanceAction.RequestYield)
        {
            // The yield DACL only admits elevated tokens; the old one checks it is standard itself.
            bool signalled = newElevated;
            if (SingleInstancePolicy.ShouldWaitAfterSignal(signalled, false)
                && SingleInstancePolicy.ShouldHonorYield(runningElevated, alreadyExiting: false))
            {
                oldRuns = false; // it exits and releases the mutex
                newRuns = SingleInstancePolicy.AfterYield(YieldWaitResult.Acquired) == SingleInstanceAction.Run;
            }
        }
        Assert.True(oldRuns ^ newRuns);
        // The elevated one ends up running whenever one of them is elevated.
        if (runningElevated || newElevated) Assert.True(runningElevated ? oldRuns || newRuns : newRuns);
    }

    [Fact]
    public void YieldTimeout_LeavesTheOldInstanceRunning()
    {
        var action = D(InstanceLockResult.AlreadyExists, true, PeerElevation.Standard);
        Assert.Equal(SingleInstanceAction.RequestYield, action);
        // The old one hangs on exit: the newcomer must not start a second copy, nor show a dialog.
        Assert.Equal(SingleInstanceAction.ExitSilently, SingleInstancePolicy.AfterYield(YieldWaitResult.TimedOut));
    }

    [Theory]
    [InlineData(true, false, false, PeerElevation.Elevated)]
    [InlineData(false, true, false, PeerElevation.Standard)]
    [InlineData(true, true, true, PeerElevation.Elevated)]
    [InlineData(false, false, true, PeerElevation.Unknown)]
    [InlineData(false, false, false, PeerElevation.None)]
    public void PeerFromMarkers(bool elevated, bool standard, bool lockHeld, PeerElevation expected)
    {
        Assert.Equal(expected, SingleInstancePolicy.PeerFromMarkers(elevated, standard, lockHeld));
    }

    [Fact]
    public void ProbesAgainOnlyForAnUnknownPeerWithinTheBudget()
    {
        Assert.True(SingleInstancePolicy.ShouldProbeAgain(PeerElevation.Unknown, 0));
        Assert.False(SingleInstancePolicy.ShouldProbeAgain(PeerElevation.Unknown, SingleInstancePolicy.PeerProbeMs));
        Assert.False(SingleInstancePolicy.ShouldProbeAgain(PeerElevation.Standard, 0));
        Assert.False(SingleInstancePolicy.ShouldProbeAgain(PeerElevation.None, 0));
    }

    [Fact]
    public void Sddl_SharedObjectsAreMediumLabelledAndGrantTheUser()
    {
        string sddl = SingleInstancePolicy.SharedSddl("S-1-5-21-1-2-3-1001");
        Assert.Contains("(A;;GA;;;S-1-5-21-1-2-3-1001)", sddl);
        Assert.Contains("S:(ML;;NW;;;ME)", sddl);
        Assert.StartsWith("D:", sddl);
    }

    [Fact]
    public void Sddl_YieldEventAdmitsOnlyElevatedAdministratorsAndSystem()
    {
        string sddl = SingleInstancePolicy.YieldEventSddl;
        Assert.Contains("(A;;GA;;;BA)", sddl);
        Assert.Contains("(A;;GA;;;SY)", sddl);
        Assert.DoesNotContain("S-1-5-21", sddl);
        Assert.DoesNotContain(";WD)", sddl);
        Assert.DoesNotContain(";AU)", sddl);
        Assert.DoesNotContain(";IU)", sddl);
    }

    [Fact]
    public void ObjectNames_AreSessionLocalAndDistinct()
    {
        var names = new[]
        {
            SingleInstancePolicy.MutexName, SingleInstancePolicy.ActivateEventName, SingleInstancePolicy.YieldEventName,
            SingleInstancePolicy.ElevatedMarkerName, SingleInstancePolicy.StandardMarkerName, SingleInstancePolicy.YieldWaiterName,
        };
        Assert.All(names, n => Assert.StartsWith(@"Local\", n));
        Assert.Equal(names.Length, names.Distinct().Count());
        // The mutex name is unchanged, so an older build running next to this one still collides with it.
        Assert.Equal(@"Local\GamepadMouseBar.Windows", SingleInstancePolicy.MutexName);
    }

    [Fact]
    public void Timeouts_AreBounded()
    {
        Assert.InRange(SingleInstancePolicy.YieldWaitMs, 5000, 30000);
        Assert.InRange(SingleInstancePolicy.WaitPidMs, 5000, 60000);
        Assert.InRange(SingleInstancePolicy.PeerProbeMs, 500, 5000);
        Assert.InRange(SingleInstancePolicy.YieldGraceMs, 10000, 60000);
    }

    [Fact]
    public void AlreadyRunningText_Bilingual()
    {
        Assert.Contains("已在运行", SingleInstancePolicy.AlreadyRunningText(true));
        Assert.Contains("already running", SingleInstancePolicy.AlreadyRunningText(false));
    }
}
