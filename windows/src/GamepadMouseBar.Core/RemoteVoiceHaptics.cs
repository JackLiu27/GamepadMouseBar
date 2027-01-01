namespace GamepadMouseBar.Core;

// Haptic feedback for the Mac speech relay (remote dictation while streaming through Nightjar).
//
// While a stream client is in front, the Mac releases its local DualSense haptics (the stream owns
// the controller's 4-channel audio output), so the PC, whose virtual DualSense drives the real
// controller through Vibepollo, is the only side that can tap the user's hands. The PC learns the
// dictation state from voice_status packets and answers with the SAME feel as local dictation on
// the Mac (Sources/dictation.swift: playVoiceOn at start, playVoiceOff at stop) and on Windows
// (Win + H voice typing: FeedbackIntent.VoiceOn / VoiceOff):
//   listening (the session started)  -> VoiceOn  (bright crisp springy pop)
//   done      (final text typed)     -> VoiceOff (soft downward settle: "done, it's in")
//   error     (failed / cancelled)   -> VoiceOff twice, 0.12 s apart (a double settle nothing else
//                                       uses: a warning without a new waveform, so HD haptics stay
//                                       identical on both platforms)
//   partial / processing / unknown   -> nothing (a caption update ~7 times a second must never buzz)
// The patterns are in protocol/edge-relay.json "voice_haptics"; the Mac tests and the Windows tests
// both check their tables against it, so local (Mac) and remote (PC) dictation feel identical.
//
// Deduplication (UDP may duplicate / reorder / lose packets; the Mac re-sends listening as a HUD
// keepalive every voice_keepalive_interval_seconds): at most ONE start, ONE end per (sender,
// session). Same session rules as VoicePreviewTracker: a packet of an older session is ignored, a
// newer session starts over, a new sender starts over. Nothing buzzes after the session ended
// (a late listening / duplicate done). A Mac without `session` (older build): every listening after
// an end starts a new session; duplicates in a row are still deduplicated.

/// One haptic pulse of a pattern, <paramref name="Offset"/> seconds after the pattern starts.
public readonly record struct VoiceHapticPulse(FeedbackIntent Intent, double Offset);

public enum RemoteVoiceCue { None, Start, Done, Error }

public static class VoiceHapticPatterns
{
    /// <summary>Gap between the two settles of the error / cancel buzz.</summary>
    public const double ErrorGapSeconds = 0.12;

    public static readonly VoiceHapticPulse[] Start = { new(FeedbackIntent.VoiceOn, 0) };
    public static readonly VoiceHapticPulse[] Done = { new(FeedbackIntent.VoiceOff, 0) };
    public static readonly VoiceHapticPulse[] Error = { new(FeedbackIntent.VoiceOff, 0), new(FeedbackIntent.VoiceOff, ErrorGapSeconds) };

    public static IReadOnlyList<VoiceHapticPulse> For(RemoteVoiceCue cue) => cue switch
    {
        RemoteVoiceCue.Start => Start,
        RemoteVoiceCue.Done => Done,
        RemoteVoiceCue.Error => Error,
        _ => Array.Empty<VoiceHapticPulse>(),
    };
}

/// <summary>
/// Decides the haptic cue for each voice_status (cursor thread, in arrival order). Pure: no clock,
/// no I/O. Independent of the HUD setting: haptics fire even with the HUD off (Config.Haptics is
/// applied by the engine's Feedback path).
/// </summary>
public sealed class RemoteVoiceHaptics
{
    enum Phase { Idle, Started, Ended }

    string? _sender;
    int? _session;
    Phase _phase = Phase.Idle;

    public int? Session => _session;

    public RemoteVoiceCue OnStatus(string? sender, string? state, int? session)
    {
        bool cueState = state is "listening" or "done" or "error";
        bool known = cueState || state is VoiceRelayHud.PartialState or "processing";
        if (!known) return RemoteVoiceCue.None;   // a newer Mac's state: ignore entirely

        if (!string.Equals(sender, _sender, StringComparison.Ordinal))
        {
            _sender = sender;
            _session = null;
            _phase = Phase.Idle;
        }
        if (session is int s)
        {
            if (_session is int cur && s < cur) return RemoteVoiceCue.None;   // late packet of an older session
            if (_session != s)
            {
                _session = s;
                _phase = Phase.Idle;
            }
        }

        switch (state)
        {
            case "listening":
                if (session == null && _phase == Phase.Ended) _phase = Phase.Idle;   // older Mac: next session
                if (_phase != Phase.Idle) return RemoteVoiceCue.None;               // keepalive / duplicate / late
                _phase = Phase.Started;
                return RemoteVoiceCue.Start;
            case "done":
            case "error":
                if (_phase == Phase.Ended) return RemoteVoiceCue.None;               // duplicate end
                _phase = Phase.Ended;
                return state == "done" ? RemoteVoiceCue.Done : RemoteVoiceCue.Error;
            default:
                // partial / processing: never a cue. A partial of a session whose listening was lost
                // still marks it started, so a late listening copy cannot buzz in the middle of it.
                if (_phase == Phase.Idle && state == VoiceRelayHud.PartialState) _phase = Phase.Started;
                return RemoteVoiceCue.None;
        }
    }
}

/// <summary>
/// Pending pulses of the current pattern (cursor thread). A new pattern replaces whatever of the
/// previous one has not fired yet (an error followed at once by a new start never plays stale
/// settles over the new pop).
/// </summary>
public sealed class HapticPulseSchedule
{
    readonly List<(double Due, FeedbackIntent Intent)> _pending = new();

    public int PendingCount => _pending.Count;

    /// <summary>Replaces the schedule with <paramref name="pattern"/> starting at <paramref name="now"/>;
    /// returns the pulses due right away (offset 0), in order.</summary>
    public List<FeedbackIntent> Start(IReadOnlyList<VoiceHapticPulse> pattern, double now)
    {
        _pending.Clear();
        foreach (var p in pattern) _pending.Add((now + Math.Max(0, p.Offset), p.Intent));
        return Due(now);
    }

    /// <summary>Every tick: pulses whose time has come, in order.</summary>
    public List<FeedbackIntent> Due(double now)
    {
        var due = new List<FeedbackIntent>();
        int i = 0;
        while (i < _pending.Count)
        {
            if (_pending[i].Due <= now + 1e-9)
            {
                due.Add(_pending[i].Intent);
                _pending.RemoveAt(i);
            }
            else i++;
        }
        return due;
    }

    public void Clear() => _pending.Clear();
}
