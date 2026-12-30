namespace GamepadMouseBar.Core;

// Windows Voice Typing (Win + H) start / stop / dismiss. Pure logic; the Win32 side is
// windows/src/GamepadMouseBar/VoiceTypingWindows.cs.
//
// Stop sequence (PTT release, Tap-to-Toggle second tap, Edge Relay voice_up):
//   1. Win + H on the key worker: Windows stops listening and commits the final phrase.
//   2. After CommitDelayMs (timer, nothing sleeps) look for the Voice Typing panel.
//      Not visible -> done (Win + H already closed it; the usual case).
//   3. Still visible -> look again after ConfirmDelayMs, on the key worker (FIFO with every other
//      injected key). Esc only if the panel is STILL visible, the foreground window is the one that
//      had focus when Win + H was sent, the panel was not already open before this session started
//      (touch keyboard / emoji panel), and no new voice session was requested meanwhile.
// Detection: a top-level window owned by TextInputHost.exe (process name, not a localized title)
// that is visible, not DWM-cloaked and larger than a sliver. Any failure reports Unknown, and
// Unknown never sends Esc.

public enum VoicePanelState { Hidden, Visible, Unknown }

public enum VoiceDismissDecision
{
    /// <summary>The panel is still open after the stop: Esc closes it.</summary>
    SendEscape,
    /// <summary>Win + H already closed the panel. Nothing to do (no Esc).</summary>
    AlreadyClosed,
    /// <summary>Detection failed or is unsupported: fail safe, no Esc.</summary>
    DetectionFailed,
    /// <summary>The foreground window changed (a game, a dialog): Esc would hit it. No Esc.</summary>
    ForegroundChanged,
    /// <summary>A TextInputHost panel was already visible before this session started (touch keyboard,
    /// emoji panel): we cannot tell it from the Voice Typing bar. No Esc.</summary>
    PanelWasAlreadyOpen,
    /// <summary>A new voice session was requested meanwhile: never close it. No Esc.</summary>
    NewSession,
}

public static class VoiceTypingDismissPolicy
{
    /// <summary>After the stopping Win + H: time for Windows to commit the final recognized words.</summary>
    public const int CommitDelayMs = 140;
    /// <summary>Second look before Esc, so a panel that is merely animating closed is not hit.</summary>
    public const int ConfirmDelayMs = 220;
    /// <summary>Windows smaller than this (either side, px) are helper slivers, not the panel.</summary>
    public const int MinPanelSidePx = 24;

    public const string HostProcessName = "TextInputHost";

    public static VoiceDismissDecision Decide(VoicePanelState afterCommit, VoicePanelState beforeEscape,
        bool foregroundUnchanged, bool panelVisibleBeforeStart, bool newSessionRequested)
    {
        if (newSessionRequested) return VoiceDismissDecision.NewSession;
        if (afterCommit == VoicePanelState.Unknown || beforeEscape == VoicePanelState.Unknown)
            return VoiceDismissDecision.DetectionFailed;
        if (afterCommit == VoicePanelState.Hidden || beforeEscape == VoicePanelState.Hidden)
            return VoiceDismissDecision.AlreadyClosed;
        if (panelVisibleBeforeStart) return VoiceDismissDecision.PanelWasAlreadyOpen;
        if (!foregroundUnchanged) return VoiceDismissDecision.ForegroundChanged;
        return VoiceDismissDecision.SendEscape;
    }

    /// <summary>One top-level window of TextInputHost.exe: is it the shown input panel?</summary>
    /// <param name="cloaked">DWMWA_CLOAKED value (0 = not cloaked). TextInputHost keeps its idle
    /// CoreWindow "visible" but cloaked, so IsWindowVisible alone is not enough.</param>
    public static bool IsShownPanel(bool isWindowVisible, int cloaked, int width, int height) =>
        isWindowVisible && cloaked == 0 && width >= MinPanelSidePx && height >= MinPanelSidePx;

    public static bool IsHostProcess(string? processName) =>
        string.Equals(processName, HostProcessName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(processName, HostProcessName + ".exe", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The OS side of <see cref="VoiceTypingStopper"/>. The app implements it with Win32; tests fake it.</summary>
public interface IVoiceTypingHost
{
    /// <summary>Win + H. Called on the key worker only.</summary>
    void TapWinH();
    /// <summary>Esc. Called on the key worker only.</summary>
    void TapEscape();
    VoicePanelState QueryPanel();
    long ForegroundWindow();
    /// <summary>Runs <paramref name="work"/> on the key worker (FIFO with all other injected keys).</summary>
    void OnKeyWorker(Action work);
    /// <summary>Runs <paramref name="next"/> after <paramref name="ms"/> on a timer. Never sleeps the caller.</summary>
    void After(int ms, Action next);
    void Log(string message);
}

public sealed class VoiceTypingStopper
{
    readonly IVoiceTypingHost _host;
    // Written on the key worker only (start and stop both run there, in order).
    bool _panelVisibleBeforeStart;

    public VoiceTypingStopper(IVoiceTypingHost host) => _host = host;

    /// <summary>Start listening: note whether a TextInputHost panel was already up, then Win + H.</summary>
    public void Start() => _host.OnKeyWorker(() =>
    {
        _panelVisibleBeforeStart = _host.QueryPanel() == VoicePanelState.Visible;
        _host.TapWinH();
    });

    /// <summary>Stop listening and dismiss the panel if it stays open. Returns immediately.</summary>
    /// <param name="newSessionRequested">True once a newer voice session was requested.</param>
    /// <param name="done">Called with the outcome (tests, logging).</param>
    public void Stop(Func<bool> newSessionRequested, Action<VoiceDismissDecision>? done = null) => _host.OnKeyWorker(() =>
    {
        long foreground = _host.ForegroundWindow();
        bool wasOpenBefore = _panelVisibleBeforeStart;
        _host.TapWinH();
        _host.After(VoiceTypingDismissPolicy.CommitDelayMs, () =>
        {
            var afterCommit = _host.QueryPanel();
            if (afterCommit != VoicePanelState.Visible)
            {
                Finish(VoiceTypingDismissPolicy.Decide(afterCommit, afterCommit, true, wasOpenBefore, newSessionRequested()), done);
                return;
            }
            _host.After(VoiceTypingDismissPolicy.ConfirmDelayMs, () => _host.OnKeyWorker(() =>
            {
                var beforeEscape = _host.QueryPanel();
                var decision = VoiceTypingDismissPolicy.Decide(afterCommit, beforeEscape,
                    _host.ForegroundWindow() == foreground, wasOpenBefore, newSessionRequested());
                if (decision == VoiceDismissDecision.SendEscape) _host.TapEscape();
                Finish(decision, done);
            }));
        });
    });

    void Finish(VoiceDismissDecision decision, Action<VoiceDismissDecision>? done)
    {
        _host.Log("voice typing stop: " + decision switch
        {
            VoiceDismissDecision.SendEscape => "panel still open -> Esc",
            VoiceDismissDecision.AlreadyClosed => "panel closed by Win+H",
            VoiceDismissDecision.DetectionFailed => "panel detection failed, no Esc",
            VoiceDismissDecision.ForegroundChanged => "foreground changed, no Esc",
            VoiceDismissDecision.PanelWasAlreadyOpen => "input panel was open before start, no Esc",
            _ => "new session requested, no Esc",
        });
        done?.Invoke(decision);
    }
}

public enum VoicePttAction { None, Start, Stop }

/// <summary>
/// Hybrid Push-to-Talk + Tap-to-Toggle (Left Back Paddle, mic button, Edge Relay voice_down / up).
/// Unchanged timing: rising starts (or stops a running session = second tap); a release after
/// &gt;= <see cref="PttHoldSeconds"/> stops (push-to-talk), a shorter one keeps listening (tap).
/// One fix: a STOP never depends on the engine being active. A notification, a short auto-pause or
/// a mode switch during the hold used to swallow the release and leave Voice Typing listening.
/// </summary>
public static class VoicePtt
{
    public const double PttHoldSeconds = 0.35;

    public static VoicePttAction Decide(bool rising, bool falling, bool voiceActive, bool engineActive,
        bool startedSession, double heldSeconds)
    {
        if (rising)
        {
            if (voiceActive) return VoicePttAction.Stop;
            return engineActive ? VoicePttAction.Start : VoicePttAction.None;
        }
        if (falling && startedSession && voiceActive && heldSeconds >= PttHoldSeconds) return VoicePttAction.Stop;
        return VoicePttAction.None;
    }
}
