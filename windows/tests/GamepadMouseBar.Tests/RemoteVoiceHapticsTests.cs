using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// Remote dictation haptics (Core/RemoteVoiceHaptics.cs): start / done / error taps on the PC while
/// the Mac relays dictation through a stream, with exactly the local dictation feel, deduplicated per
/// (sender, session, state). Packet sequences follow the Mac voice relay log (listening, partials,
/// processing, done) plus the failure modes of UDP (duplicates, reordering, loss).
/// </summary>
public class RemoteVoiceHapticsTests
{
    const string Mac = "mac-mini#1a2b";

    [Fact]
    public void NormalSession_StartThenDone_NothingOnPartialOrProcessing()
    {
        var h = new RemoteVoiceHaptics();
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 7));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "partial", 7));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "partial", 7));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "processing", 7));
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus(Mac, "done", 7));
    }

    [Fact]
    public void ErrorAndCancel_GiveTheWarning()
    {
        var h = new RemoteVoiceHaptics();
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 1));
        Assert.Equal(RemoteVoiceCue.Error, h.OnStatus(Mac, "error", 1));   // e.g. 未识别到语音
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 2));
        Assert.Equal(RemoteVoiceCue.Error, h.OnStatus(Mac, "error", 2));   // 语音输入已取消 (stream left)
    }

    [Fact]
    public void KeepaliveAndDuplicateListening_NeverBuzzAgain()
    {
        var h = new RemoteVoiceHaptics();
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 3));
        for (int i = 0; i < 120; i++)   // 10 minutes of 5 s keepalives
        {
            Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "listening", 3));
            Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "partial", 3));
        }
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus(Mac, "done", 3));
    }

    [Fact]
    public void DuplicateEnd_AndLateListeningAfterTheEnd_AreSilent()
    {
        var h = new RemoteVoiceHaptics();
        h.OnStatus(Mac, "listening", 4);
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus(Mac, "done", 4));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "done", 4));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "error", 4));
        Assert.True(h.OnStatus(Mac, "listening", 4) == RemoteVoiceCue.None, "a late keepalive of an ended session");
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "partial", 4));
    }

    [Fact]
    public void OlderSessionPackets_AreIgnored_NewerSessionStartsOver()
    {
        var h = new RemoteVoiceHaptics();
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 10));
        Assert.True(h.OnStatus(Mac, "done", 9) == RemoteVoiceCue.None, "late done of the previous session");
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "listening", 8));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "error", 9));
        Assert.Equal(10, h.Session);
        // Session 10's end was lost; session 11 begins.
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 11));
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus(Mac, "done", 11));
    }

    [Fact]
    public void LostListening_PartialMarksTheSessionStarted_EndStillConfirms()
    {
        var h = new RemoteVoiceHaptics();
        Assert.True(h.OnStatus(Mac, "partial", 5) == RemoteVoiceCue.None, "never on partial");
        Assert.True(h.OnStatus(Mac, "listening", 5) == RemoteVoiceCue.None, "a reordered listening after the caption started");
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus(Mac, "done", 5));
    }

    [Fact]
    public void NewSender_StartsOver()
    {
        var h = new RemoteVoiceHaptics();
        h.OnStatus(Mac, "listening", 50);
        h.OnStatus(Mac, "done", 50);
        // The Mac app restarted: new sender id, sessions count from 1 again.
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus("mac-mini#9f9f", "listening", 1));
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus("mac-mini#9f9f", "done", 1));
    }

    [Fact]
    public void OlderMacWithoutSession_EachListeningAfterAnEndIsANewSession()
    {
        var h = new RemoteVoiceHaptics();
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus("mac-mini", "listening", null));
        Assert.True(h.OnStatus("mac-mini", "listening", null) == RemoteVoiceCue.None, "duplicate in a row");
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus("mac-mini", "processing", null));
        Assert.Equal(RemoteVoiceCue.Done, h.OnStatus("mac-mini", "done", null));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus("mac-mini", "done", null));
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus("mac-mini", "listening", null));
        Assert.Equal(RemoteVoiceCue.Error, h.OnStatus("mac-mini", "error", null));
    }

    [Fact]
    public void UnknownStates_AreIgnored_AndChangeNothing()
    {
        var h = new RemoteVoiceHaptics();
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, "thinking", 2));
        Assert.Equal(RemoteVoiceCue.None, h.OnStatus(Mac, null, 2));
        Assert.Null(h.Session);
        Assert.Equal(RemoteVoiceCue.Start, h.OnStatus(Mac, "listening", 2));
    }

    [Fact]
    public void AgreesWithTheHudTracker_OnWhatIsLate()
    {
        // Whatever VoicePreviewTracker drops as an older session must not buzz either.
        var hud = new VoicePreviewTracker();
        var h = new RemoteVoiceHaptics();
        var packets = new (string State, int Session)[]
        {
            ("listening", 6), ("partial", 6), ("listening", 5), ("done", 5), ("processing", 6), ("done", 6), ("error", 6), ("listening", 6),
        };
        foreach (var (state, session) in packets)
        {
            var spec = hud.OnStatus(Mac, state, session, state == "partial" ? "今天" : null, null);
            var cue = h.OnStatus(Mac, state, session);
            if (spec == null) Assert.Equal(RemoteVoiceCue.None, cue);
        }
    }

    [Fact]
    public void Patterns_SameIntentsAsLocalDictation()
    {
        Assert.Equal(new[] { new VoiceHapticPulse(FeedbackIntent.VoiceOn, 0) }, VoiceHapticPatterns.For(RemoteVoiceCue.Start).ToArray());
        Assert.Equal(new[] { new VoiceHapticPulse(FeedbackIntent.VoiceOff, 0) }, VoiceHapticPatterns.For(RemoteVoiceCue.Done).ToArray());
        var error = VoiceHapticPatterns.For(RemoteVoiceCue.Error);
        Assert.Equal(2, error.Count);
        Assert.All(error, p => Assert.Equal(FeedbackIntent.VoiceOff, p.Intent));
        Assert.Equal(VoiceHapticPatterns.ErrorGapSeconds, error[1].Offset - error[0].Offset, 9);
        Assert.Empty(VoiceHapticPatterns.For(RemoteVoiceCue.None));
    }

    [Fact]
    public void Schedule_FiresFirstPulseNow_SecondOnTime_NewPatternReplacesPending()
    {
        var s = new HapticPulseSchedule();
        Assert.Equal(new[] { FeedbackIntent.VoiceOff }, s.Start(VoiceHapticPatterns.Error, 10.0).ToArray());
        Assert.Equal(1, s.PendingCount);
        Assert.Empty(s.Due(10.05));
        Assert.Equal(new[] { FeedbackIntent.VoiceOff }, s.Due(10.12).ToArray());
        Assert.Equal(0, s.PendingCount);

        // Error, then a new session starts before the second settle: no stale settle after the pop.
        Assert.Single(s.Start(VoiceHapticPatterns.Error, 20.0));
        Assert.Equal(new[] { FeedbackIntent.VoiceOn }, s.Start(VoiceHapticPatterns.Start, 20.05).ToArray());
        Assert.Empty(s.Due(20.5));
    }
}
