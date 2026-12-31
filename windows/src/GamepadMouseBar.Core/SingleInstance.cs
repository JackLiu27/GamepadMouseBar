namespace GamepadMouseBar.Core;

/// <summary>What creating / opening the single-instance mutex produced.</summary>
public enum InstanceLockResult
{
    /// <summary>We created the mutex and own it: we are the first instance.</summary>
    Acquired,
    /// <summary>The previous owner died without releasing it; Windows hands ownership to us.</summary>
    Abandoned,
    /// <summary>Another live instance holds it (we got a handle but no ownership).</summary>
    AlreadyExists,
    /// <summary>It exists but its DACL / integrity label refused us: another instance (an older,
    /// elevated build) holds it. Never a reason to crash.</summary>
    AccessDenied,
    /// <summary>Any other failure (name taken by another object type, out of handles, …).</summary>
    Failed,
}

/// <summary>Elevation of the instance that is already running, read from its marker objects.</summary>
public enum PeerElevation
{
    /// <summary>No running instance found (no marker object exists).</summary>
    None,
    /// <summary>A running instance exists but did not say whether it is elevated (an older build, or
    /// one that is still starting up).</summary>
    Unknown,
    Standard,
    Elevated,
}

public enum SingleInstanceAction
{
    /// <summary>Run as the (only) instance.</summary>
    Run,
    /// <summary>Tell the running instance to show "already running", then exit 0 silently.</summary>
    ActivateAndExit,
    /// <summary>We are elevated, the running one is not: ask it to yield, wait (bounded) for the mutex.</summary>
    RequestYield,
    /// <summary>The mutex is unusable and no other instance is visible: run anyway (logged). Never
    /// leaving the couch user without a running instance beats a theoretical duplicate.</summary>
    RunUnguarded,
    /// <summary>Exit 0 without any UI.</summary>
    ExitSilently,
}

/// <summary>Outcome of waiting for the mutex after asking the running instance to yield.</summary>
public enum YieldWaitResult
{
    Acquired,
    Abandoned,
    /// <summary>The old instance did not let go in time.</summary>
    TimedOut,
    /// <summary>The yield event could not be signalled (old build without one, or access denied).</summary>
    SignalFailed,
    Failed,
}

/// <summary>
/// Single-instance decision table (Program.cs is only the Win32 glue). Rules:
/// never a modal dialog; never two instances; never "both exit" — an instance only gives up its seat
/// to a newer one that is provably elevated, and an elevated newcomer that cannot take over leaves the
/// old one running.
/// </summary>
public static class SingleInstancePolicy
{
    public const string MutexName = @"Local\GamepadMouseBar.Windows";
    /// <summary>Second instance → running one: "show the already-running toast".</summary>
    public const string ActivateEventName = @"Local\GamepadMouseBar.Activate";
    /// <summary>Elevated newcomer → non-elevated running one: "exit so I can take over". Its DACL
    /// only lets an elevated administrator token signal it (see <see cref="YieldEventSddl"/>).</summary>
    public const string YieldEventName = @"Local\GamepadMouseBar.Yield";
    /// <summary>Held by an elevated newcomer for as long as it waits to take over. The running
    /// instance only yields while it exists, so a request left behind by a newcomer that gave up
    /// (auto-reset events stay signalled) can never make it exit with nobody to replace it.</summary>
    public const string YieldWaiterName = @"Local\GamepadMouseBar.YieldWaiter";
    /// <summary>Exists (held by the running instance) iff that instance is elevated.</summary>
    public const string ElevatedMarkerName = @"Local\GamepadMouseBar.Instance.Elevated";
    /// <summary>Exists (held by the running instance) iff that instance is not elevated.</summary>
    public const string StandardMarkerName = @"Local\GamepadMouseBar.Instance.Standard";

    /// <summary>How long a newcomer looks for the marker of an instance that is still starting up.</summary>
    public const int PeerProbeMs = 2000;
    public const int PeerProbeStepMs = 100;
    /// <summary>How long an elevated newcomer waits for a yielding instance to shut down cleanly
    /// (engine join 2 s, relay join 2 s, HID / audio dispose…).</summary>
    public const int YieldWaitMs = 15000;
    /// <summary>"Restart as administrator": how long the elevated instance waits for the old pid.</summary>
    public const int WaitPidMs = 20000;
    /// <summary>
    /// After giving up (waiter withdrawn), the newcomer still waits this long: the running instance
    /// may have committed to yield just before the waiter disappeared and is now shutting down.
    /// Longer than a clean shutdown, so "both exit" cannot happen through this race.
    /// </summary>
    public const int YieldGraceMs = 20000;

    /// <param name="relaunchedByPredecessor">Started by "Restart as administrator" (<see cref="RelaunchArgs"/>):
    /// the running instance asked for us and hands over its seat when we signal yield.</param>
    public static SingleInstanceAction Decide(InstanceLockResult lockResult, bool selfElevated, PeerElevation peer,
        bool relaunchedByPredecessor = false) => lockResult switch
    {
        InstanceLockResult.Acquired or InstanceLockResult.Abandoned => SingleInstanceAction.Run,
        InstanceLockResult.AlreadyExists => relaunchedByPredecessor || (selfElevated && peer == PeerElevation.Standard)
            ? SingleInstanceAction.RequestYield
            : SingleInstanceAction.ActivateAndExit,
        // Someone holds it and we cannot even open it: it is running (an elevated older build). If we
        // are elevated ourselves something odd is going on: leave the running one alone.
        InstanceLockResult.AccessDenied => SingleInstanceAction.ActivateAndExit,
        // Mutex unusable: rely on the markers. Only run when nothing else is visibly running.
        _ => peer == PeerElevation.None ? SingleInstanceAction.RunUnguarded : SingleInstanceAction.ActivateAndExit,
    };

    /// <summary>
    /// After trying to signal yield: wait for the mutex only if the running instance got the request
    /// — or if it relaunched us itself (an older build exits on its own after relaunching). Otherwise
    /// it will not exit, so leave at once and let it keep running.
    /// </summary>
    public static bool ShouldWaitAfterSignal(bool signalled, bool relaunchedByPredecessor) => signalled || relaunchedByPredecessor;

    /// <summary>The first wait timed out: withdraw the waiter, then wait <see cref="YieldGraceMs"/> more.</summary>
    public static bool ShouldGraceWait(YieldWaitResult first) => first == YieldWaitResult.TimedOut;

    /// <summary>After <see cref="SingleInstanceAction.RequestYield"/>: take over only with the mutex in hand.</summary>
    public static SingleInstanceAction AfterYield(YieldWaitResult result) => result switch
    {
        YieldWaitResult.Acquired or YieldWaitResult.Abandoned => SingleInstanceAction.Run,
        // The old instance is still running (or we cannot tell): it keeps the seat. No dialog.
        _ => SingleInstanceAction.ExitSilently,
    };

    /// <summary>Marker existence → peer elevation. Both at once cannot happen (one process creates
    /// exactly one); if it somehow does, the elevated one is the one to respect.</summary>
    public static PeerElevation PeerFromMarkers(bool elevatedMarker, bool standardMarker, bool lockHeld) =>
        elevatedMarker ? PeerElevation.Elevated
        : standardMarker ? PeerElevation.Standard
        : lockHeld ? PeerElevation.Unknown
        : PeerElevation.None;

    /// <summary>Whether to keep probing for the markers: the mutex says someone is running but it has
    /// not published its elevation yet (it creates the markers right after the mutex).</summary>
    public static bool ShouldProbeAgain(PeerElevation peer, int elapsedMs) =>
        peer == PeerElevation.Unknown && elapsedMs < PeerProbeMs;

    /// <summary>The running instance honours a yield request only when it is itself not elevated
    /// (an elevated instance never creates the yield event, this is the second fence), is not
    /// already shutting down, and the newcomer is still waiting (<see cref="YieldWaiterName"/>).</summary>
    public static bool ShouldHonorYield(bool selfElevated, bool alreadyExiting, bool waiterPresent = true) =>
        !selfElevated && !alreadyExiting && waiterPresent;

    /// <summary>
    /// DACL + integrity label for the mutex, the activate event and the markers: the same user (at
    /// any integrity level), SYSTEM and Administrators get full access, and the label is lowered to
    /// Medium with no-write-up, so a standard instance can open objects an elevated one created.
    /// </summary>
    public static string SharedSddl(string userSid) =>
        "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;" + userSid + ")S:(ML;;NW;;;ME)";

    /// <summary>
    /// The yield event: only SYSTEM and an *elevated* Administrators token may open it. A standard
    /// token has Administrators as deny-only, so a second non-elevated instance (or any other
    /// medium-integrity process of the user) cannot make the running instance exit. The creator's
    /// own handle has full access regardless of the DACL.
    /// </summary>
    public const string YieldEventSddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)";

    public static string AlreadyRunningText(bool zh) => zh ? "GamepadMouseBar 已在运行" : "GamepadMouseBar is already running";
}
