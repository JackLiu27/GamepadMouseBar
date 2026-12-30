using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Windows Voice Typing (Win + H) stop / dismiss policy and hybrid PTT.</summary>
public class VoiceTypingDismissPolicyTests
{
    const VoicePanelState V = VoicePanelState.Visible, H = VoicePanelState.Hidden, U = VoicePanelState.Unknown;

    [Fact]
    public void EscOnlyWhenPanelStaysOpenAndEverythingElseIsSafe() =>
        Assert.Equal(VoiceDismissDecision.SendEscape, VoiceTypingDismissPolicy.Decide(V, V, true, false, false));

    [Theory]
    [InlineData(VoicePanelState.Hidden, VoicePanelState.Hidden)]
    [InlineData(VoicePanelState.Visible, VoicePanelState.Hidden)]
    [InlineData(VoicePanelState.Hidden, VoicePanelState.Visible)]
    public void AlreadyClosedNeverSendsEsc(VoicePanelState a, VoicePanelState b) =>
        Assert.Equal(VoiceDismissDecision.AlreadyClosed, VoiceTypingDismissPolicy.Decide(a, b, true, false, false));

    [Theory]
    [InlineData(VoicePanelState.Unknown, VoicePanelState.Visible)]
    [InlineData(VoicePanelState.Visible, VoicePanelState.Unknown)]
    [InlineData(VoicePanelState.Unknown, VoicePanelState.Unknown)]
    public void DetectionFailureFailsSafe(VoicePanelState a, VoicePanelState b) =>
        Assert.Equal(VoiceDismissDecision.DetectionFailed, VoiceTypingDismissPolicy.Decide(a, b, true, false, false));

    [Fact]
    public void ForegroundChangeSuppressesEsc() =>
        Assert.Equal(VoiceDismissDecision.ForegroundChanged, VoiceTypingDismissPolicy.Decide(V, V, false, false, false));

    [Fact]
    public void PanelOpenBeforeStartSuppressesEsc() =>
        Assert.Equal(VoiceDismissDecision.PanelWasAlreadyOpen, VoiceTypingDismissPolicy.Decide(V, V, true, true, false));

    [Fact]
    public void NewSessionSuppressesEsc() =>
        Assert.Equal(VoiceDismissDecision.NewSession, VoiceTypingDismissPolicy.Decide(V, V, true, false, true));

    [Fact]
    public void CommitDelayGivesWindowsTimeForTheLastWords()
    {
        Assert.InRange(VoiceTypingDismissPolicy.CommitDelayMs, 120, 150);
        Assert.True(VoiceTypingDismissPolicy.ConfirmDelayMs > 0);
    }

    [Theory]
    [InlineData(true, 0, 400, 80, true)]
    [InlineData(false, 0, 400, 80, false)]  // hidden
    [InlineData(true, 2, 400, 80, false)]   // DWM_CLOAKED_SHELL: idle TextInputHost window
    [InlineData(true, 0, 1, 1, false)]      // helper sliver
    public void ShownPanelFilter(bool visible, int cloaked, int w, int h, bool expected) =>
        Assert.Equal(expected, VoiceTypingDismissPolicy.IsShownPanel(visible, cloaked, w, h));

    [Theory]
    [InlineData("TextInputHost", true)]
    [InlineData("textinputhost.exe", true)]
    [InlineData("TextInputHostX", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HostProcessByNameNotTitle(string? name, bool expected) =>
        Assert.Equal(expected, VoiceTypingDismissPolicy.IsHostProcess(name));
}

public class VoiceTypingStopperTests
{
    sealed class FakeHost : IVoiceTypingHost
    {
        public readonly List<string> Events = new();
        public Queue<VoicePanelState> Panel = new();
        public VoicePanelState PanelDefault = VoicePanelState.Hidden;
        public long Foreground = 1;
        public long ForegroundAfterFirstLook = 1;
        int _looks;
        public readonly List<(int Ms, Action Next)> Timers = new();

        public void TapWinH() => Events.Add("Win+H");
        public void TapEscape() => Events.Add("Esc");
        public VoicePanelState QueryPanel()
        {
            _looks++;
            return Panel.Count > 0 ? Panel.Dequeue() : PanelDefault;
        }
        public long ForegroundWindow() => _looks >= 2 ? ForegroundAfterFirstLook : Foreground;
        public void OnKeyWorker(Action work) => work();
        public void After(int ms, Action next) { Events.Add("wait " + ms); Timers.Add((ms, next)); }
        public void Log(string message) { }

        /// <summary>Runs pending timers in order (simulated time passing).</summary>
        public void Drain()
        {
            while (Timers.Count > 0)
            {
                var t = Timers[0];
                Timers.RemoveAt(0);
                t.Next();
            }
        }
    }

    static VoiceDismissDecision? Run(FakeHost host, Func<bool>? newSession = null, bool start = true)
    {
        var s = new VoiceTypingStopper(host);
        if (start) s.Start();
        VoiceDismissDecision? result = null;
        s.Stop(newSession ?? (() => false), d => result = d);
        Assert.Null(result);            // Stop returns immediately: nothing waits inline.
        host.Drain();
        return result;
    }

    [Fact]
    public void StopSendsWinHThenWaitsForCommitBeforeLooking()
    {
        var host = new FakeHost();
        host.Panel = new(new[] { VoicePanelState.Hidden /* before start */, VoicePanelState.Hidden });
        Assert.Equal(VoiceDismissDecision.AlreadyClosed, Run(host));
        Assert.Equal(new[] { "Win+H", "Win+H", "wait " + VoiceTypingDismissPolicy.CommitDelayMs }, host.Events);
    }

    [Fact]
    public void PanelStillOpenAfterTwoLooksGetsEsc()
    {
        var host = new FakeHost();
        host.Panel = new(new[] { VoicePanelState.Hidden, VoicePanelState.Visible, VoicePanelState.Visible });
        Assert.Equal(VoiceDismissDecision.SendEscape, Run(host));
        Assert.Equal(new[] { "Win+H", "Win+H", "wait " + VoiceTypingDismissPolicy.CommitDelayMs,
            "wait " + VoiceTypingDismissPolicy.ConfirmDelayMs, "Esc" }, host.Events);
    }

    [Fact]
    public void PanelClosingDuringConfirmGetsNoEsc()
    {
        var host = new FakeHost();
        host.Panel = new(new[] { VoicePanelState.Hidden, VoicePanelState.Visible, VoicePanelState.Hidden });
        Assert.Equal(VoiceDismissDecision.AlreadyClosed, Run(host));
        Assert.DoesNotContain("Esc", host.Events);
    }

    [Fact]
    public void DetectionFailureGetsNoEsc()
    {
        var host = new FakeHost { PanelDefault = VoicePanelState.Unknown };
        Assert.Equal(VoiceDismissDecision.DetectionFailed, Run(host));
        Assert.DoesNotContain("Esc", host.Events);
    }

    [Fact]
    public void ForegroundChangeGetsNoEsc()
    {
        var host = new FakeHost { ForegroundAfterFirstLook = 99 };
        host.Panel = new(new[] { VoicePanelState.Hidden, VoicePanelState.Visible, VoicePanelState.Visible });
        Assert.Equal(VoiceDismissDecision.ForegroundChanged, Run(host));
        Assert.DoesNotContain("Esc", host.Events);
    }

    [Fact]
    public void PanelAlreadyOpenBeforeStartGetsNoEsc()
    {
        var host = new FakeHost { PanelDefault = VoicePanelState.Visible };
        Assert.Equal(VoiceDismissDecision.PanelWasAlreadyOpen, Run(host));
        Assert.DoesNotContain("Esc", host.Events);
    }

    [Fact]
    public void NewSessionRequestedMeanwhileGetsNoEsc()
    {
        var host = new FakeHost();
        host.Panel = new(new[] { VoicePanelState.Hidden, VoicePanelState.Visible, VoicePanelState.Visible });
        Assert.Equal(VoiceDismissDecision.NewSession, Run(host, () => true));
        Assert.DoesNotContain("Esc", host.Events);
    }
}

public class VoicePttTests
{
    [Fact]
    public void RisingStartsWhenIdleAndActive() =>
        Assert.Equal(VoicePttAction.Start, VoicePtt.Decide(true, false, false, true, false, 0));

    [Fact]
    public void RisingWhileListeningStops_TapToToggleSecondTap() =>
        Assert.Equal(VoicePttAction.Stop, VoicePtt.Decide(true, false, true, true, false, 0));

    [Fact]
    public void ShortReleaseKeepsListening_TapToToggle() =>
        Assert.Equal(VoicePttAction.None, VoicePtt.Decide(false, true, true, true, true, 0.2));

    [Fact]
    public void LongReleaseStops_PushToTalk() =>
        Assert.Equal(VoicePttAction.Stop, VoicePtt.Decide(false, true, true, true, true, VoicePtt.PttHoldSeconds));

    [Fact]
    public void ReleaseStopsEvenIfEngineWentInactiveDuringTheHold() =>
        // A notification / brief auto-pause while the paddle (or relay voice_down) was held.
        Assert.Equal(VoicePttAction.Stop, VoicePtt.Decide(false, true, true, false, true, 1.2));

    [Fact]
    public void NoStartWhileInactive() =>
        Assert.Equal(VoicePttAction.None, VoicePtt.Decide(true, false, false, false, false, 0));

    [Fact]
    public void ReleaseOfAPressThatDidNotStartDoesNothing() =>
        Assert.Equal(VoicePttAction.None, VoicePtt.Decide(false, true, true, true, false, 2));
}
