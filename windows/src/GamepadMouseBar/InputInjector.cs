using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal static class InputInjector
{
    public static void MouseMoveRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        // Relative MOVE is the same path as a physical mouse and as Sunshine/Nightjar.
        // MOVE_NOCOALESCE keeps the updates from being merged into a lower-Hz step.
        SendMouse(dx, dy, 0, Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_MOVE_NOCOALESCE);
    }

    /// <summary>
    /// Puts the cursor exactly on physical pixel (x, y) of the virtual desktop. Absolute moves skip
    /// Windows pointer ballistics (sensitivity, Enhance Pointer Precision) entirely, like macOS
    /// CGEvent positioning, so nothing in the Mouse control panel changes the feel.
    /// </summary>
    public static bool MouseMoveAbsolute(int x, int y)
    {
        int vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        int vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
        int nx = GamepadMouseBar.Core.AbsoluteMapping.ToNormalized(x, vx, vw);
        int ny = GamepadMouseBar.Core.AbsoluteMapping.ToNormalized(y, vy, vh);
        return SendMouse(nx, ny, 0, Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK | Native.MOUSEEVENTF_MOVE_NOCOALESCE);
    }

    public static void LeftDown() => SendMouse(0, 0, 0, Native.MOUSEEVENTF_LEFTDOWN);
    public static void LeftUp() => SendMouse(0, 0, 0, Native.MOUSEEVENTF_LEFTUP);
    public static void RightDown() => SendMouse(0, 0, 0, Native.MOUSEEVENTF_RIGHTDOWN);
    public static void RightUp() => SendMouse(0, 0, 0, Native.MOUSEEVENTF_RIGHTUP);
    public static void MiddleDown() => SendMouse(0, 0, 0, Native.MOUSEEVENTF_MIDDLEDOWN);
    public static void MiddleUp() => SendMouse(0, 0, 0, Native.MOUSEEVENTF_MIDDLEUP);

    public static void Wheel(int deltaY, int deltaX = 0)
    {
        if (deltaY != 0) SendMouse(0, 0, (uint)deltaY, Native.MOUSEEVENTF_WHEEL);
        if (deltaX != 0) SendMouse(0, 0, (uint)deltaX, Native.MOUSEEVENTF_HWHEEL);
    }

    public static void KeyDown(ushort vk) => SendKey(vk, false);
    public static void KeyUp(ushort vk) => SendKey(vk, true);

    public static void Tap(ushort vk)
    {
        SendKey(vk, false);
        Thread.Sleep(8);
        SendKey(vk, true);
    }

    public static void Chord(params ushort[] keys)
    {
        foreach (var k in keys) SendKey(k, false);
        Thread.Sleep(8);
        for (int i = keys.Length - 1; i >= 0; i--) SendKey(keys[i], true);
    }

    public static void ReleaseModifiers()
    {
        ushort[] mods = { 0x10, 0x11, 0x12, 0x5B, 0x5C, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 };
        foreach (var m in mods) SendKey(m, true);
    }

    static readonly object FailGate = new();
    static readonly GamepadMouseBar.Core.SendInputFailureThrottle FailThrottle = new();

    /// <summary>
    /// Raised (throttled, at most every 45 s) when SendInput is blocked by UIPI: the window in front
    /// is elevated and we are not. Invoked on the injecting thread; handlers must only post.
    /// </summary>
    public static event Action? ElevatedWindowBlocked;

    static void ReportFailure(string what, int err)
    {
        GamepadMouseBar.Core.SendInputFailureAction action;
        lock (FailGate) action = FailThrottle.OnFailure(err, ElevationHelper.IsElevated, Native.NowSeconds());
        if (action.Log)
            Logger.Write("SendInput failed " + what + " err=" + err +
                (err == GamepadMouseBar.Core.SendInputFailureThrottle.ErrorAccessDenied
                    ? (ElevationHelper.IsElevated ? " (access denied)" : " (access denied: elevated window in front, we are not elevated)")
                    : "") +
                (action.Suppressed > 0 ? " (+" + action.Suppressed + " not logged)" : ""));
        if (action.ShowElevationNotice) ElevatedWindowBlocked?.Invoke();
    }

    static bool SendMouse(int dx, int dy, uint data, uint flags) =>
        Send(InputRecord.Mouse(dx, dy, data, flags), "flags=0x", flags, dx, dy);

    static void SendKey(ushort vk, bool up)
    {
        uint flags = up ? Native.KEYEVENTF_KEYUP : 0;
        if (vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C)
            flags |= Native.KEYEVENTF_EXTENDEDKEY;
        Send(InputRecord.Key(vk, 0, flags), up ? "key up vk=0x" : "key down vk=0x", vk, 0, 0);
    }

    // ---- Routing: local SendInput (fast path) or the optional SYSTEM input service ----

    static readonly object RouteGate = new();
    static readonly InputRouter Router = new();
    static readonly InputRecord[] OneRecord = new InputRecord[1];
    static InputServiceClient? _client;
    static InputRoute _loggedRoute = InputRoute.Local;
    static string _loggedServiceError = "";
    static Native.POINT _serviceCursor;
    static double _serviceCursorAt = double.NegativeInfinity;
    /// <summary>Set by BadVersion (route or health probe), cleared by any compatible reply: never latched.</summary>
    static readonly ServiceIncompatibilityLatch Incompatible = new();
    static bool _serviceEverConnected;
    [ThreadStatic] static Native.INPUT[]? _localInput;

    /// <summary>Cursor read from the worker: reused this long, then one ping at most this often.</summary>
    const double ServiceCursorFreshSeconds = 0.05;
    /// <summary>A worker cursor older than this is not trusted.</summary>
    const double ServiceCursorMaxAgeSeconds = 1.0;

    /// <summary>The service answered with another protocol version: reinstall it to update.</summary>
    public static bool ServiceIncompatible => Incompatible.Active;

    /// <summary>
    /// Health monitor thread (InputServiceMonitor), after each Ping on its own connection. Only the
    /// incompatibility flag is updated here: no RouteGate, no Router, so the input route and its
    /// back-off (including IncompatibleHoldSeconds) are untouched and the cursor thread never waits.
    /// </summary>
    public static void OnHealthProbe(ServiceProbe probe)
    {
        switch (Incompatible.OnProbe(probe.Outcome))
        {
            case 1: Logger.Write("input service speaks another protocol version (health probe): reinstall it from the tray to update"); break;
            case -1: Logger.Write("input service answers compatibly again (" + probe + "); incompatibility cleared"); break;
        }
    }

    /// <summary>PauseMonitor (every 200 ms): the UAC secure desktop / lock screen is the input desktop.</summary>
    public static void SetSecureDesktop(bool on)
    {
        lock (RouteGate)
            if (Router.SetSecureDesktop(on))
                Logger.Write(on ? "secure desktop is the input desktop (UAC / lock screen)" : "secure desktop closed");
    }

    /// <summary>
    /// The single choke point for every injected mouse / keyboard event (cursor, clicks, wheel, keyboard
    /// panel, shortcuts). Normally one local SendInput, exactly as before. The service is used only on
    /// the secure desktop or right after local SendInput failed (UIPI), and only while it is not in its
    /// retry back-off; when it is not installed this is the old path plus one uncontended lock.
    /// </summary>
    static bool Send(InputRecord rec, string what, uint code, int dx, int dy)
    {
        double now = Native.NowSeconds();
        bool triedService = false;
        lock (RouteGate)
        {
            if (Router.Decide(now) == InputRoute.Service)
            {
                triedService = true;
                // A request that may already have been injected is never sent a second time locally.
                if (SendViaServiceLocked(rec, now, out bool maybe) || maybe) return true;
            }
            else if (_loggedRoute == InputRoute.Service)
            {
                _loggedRoute = InputRoute.Local;
                Logger.Write("input route -> local SendInput");
            }
        }

        var buf = _localInput ??= new Native.INPUT[1];
        buf[0] = ToInput(rec);
        if (Native.SendInput(1, buf, Marshal.SizeOf<Native.INPUT>()) != 0) return true;
        int err = Marshal.GetLastWin32Error();

        if (!triedService)
        {
            lock (RouteGate)
            {
                if (Router.ServiceUsable(now) && (SendViaServiceLocked(rec, now, out bool maybe) || maybe))
                {
                    // Blocked locally (an elevated window in front): stay on the service for a moment.
                    Router.OnLocalBlocked(now);
                    return true;
                }
            }
        }
        ReportFailure(what + code.ToString("X") + (rec.Kind == InputKind.Mouse ? " dx=" + dx + " dy=" + dy : ""), err);
        return false;
    }

    /// <summary>
    /// Types <paramref name="text"/> at the focused window's caret (Mac speech relay type_text):
    /// KEYEVENTF_UNICODE key-down / key-up per UTF-16 code unit, no clipboard. Control characters are
    /// handled by <see cref="UnicodeTextInput.Sanitize"/> (no Enter / Tab is ever typed). Locally the
    /// whole string is ONE SendInput call, so other injected input can't interleave; through the
    /// SYSTEM input service it goes as consecutive SendInput requests of at most 64 records (the
    /// existing op, so an older installed service needs no reinstall). Same routing as
    /// <see cref="Send"/>: local first, the service on the secure desktop or after local failure, and
    /// a request that may already have been delivered is never injected a second time.
    /// Call it on a worker thread (the key worker), never the cursor or UI thread.
    /// </summary>
    public static bool TypeUnicodeText(string text)
    {
        string clean = UnicodeTextInput.Sanitize(text);
        if (clean.Length == 0) return true;
        var records = UnicodeTextInput.BuildRecords(clean);
        string what = "unicode text (" + clean.Length + " code units)";
        double now = Native.NowSeconds();
        bool triedService = false;
        int done = 0;
        lock (RouteGate)
        {
            if (Router.Decide(now) == InputRoute.Service)
            {
                triedService = true;
                var r = SendRecordsViaServiceLocked(records, 0, now);
                if (r.Complete) return true;
                if (r.MaybeDelivered)
                {
                    Logger.Write("input service: " + what + " may be partly delivered; not retried locally");
                    return false;
                }
                done = r.Delivered;
            }
            else if (_loggedRoute == InputRoute.Service)
            {
                _loggedRoute = InputRoute.Local;
                Logger.Write("input route -> local SendInput");
            }
        }

        int remaining = records.Length - done;
        var inputs = new Native.INPUT[remaining];
        for (int i = 0; i < remaining; i++) inputs[i] = ToInput(records[done + i]);
        uint sent = Native.SendInput((uint)remaining, inputs, Marshal.SizeOf<Native.INPUT>());
        if (sent == (uint)remaining) return true;
        int err = Marshal.GetLastWin32Error();
        done += (int)sent;

        if (!triedService)
        {
            lock (RouteGate)
            {
                if (Router.ServiceUsable(now))
                {
                    var r = SendRecordsViaServiceLocked(records, done, now);
                    if (r.Delivered > done || r.Complete) Router.OnLocalBlocked(now);
                    if (r.Complete) return true;
                }
            }
        }
        ReportFailure(what + " sent " + done + "/" + records.Length + " records", err);
        return false;
    }

    readonly record struct ServiceBatchResult(int Delivered, bool Complete, bool MaybeDelivered);

    /// <summary>
    /// Under RouteGate. Sends records[start..] through the service in batches of at most 64.
    /// Delivered = index up to which the records are known to be inserted. Stops at the first batch
    /// that is not fully inserted; MaybeDelivered means that batch's fate is unknown (never re-send).
    /// </summary>
    static ServiceBatchResult SendRecordsViaServiceLocked(InputRecord[] records, int start, double now)
    {
        var tail = start == 0 ? records : records[start..];
        int delivered = start;
        foreach (var batch in UnicodeTextInput.Batches(tail))
        {
            var arr = batch.ToArray();
            if (!RoundTripLocked(InputOp.SendInput, arr, now, out var r, out bool maybe))
                return new ServiceBatchResult(delivered, false, maybe);
            delivered += Math.Clamp(r.Sent, 0, arr.Length);
            if (r.Sent < arr.Length) return new ServiceBatchResult(delivered, false, false);
            if (_loggedRoute != InputRoute.Service)
            {
                _loggedRoute = InputRoute.Service;
                Logger.Write("input route -> SYSTEM input service (" + (Router.SecureDesktop ? "secure desktop" : "local SendInput blocked") + ")");
            }
        }
        return new ServiceBatchResult(delivered, true, false);
    }

    static Native.INPUT ToInput(in InputRecord r) => r.Kind == InputKind.Keyboard
        ? new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = r.Vk, wScan = r.Scan, dwFlags = r.Flags } }
        }
        : new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dx = r.Dx, dy = r.Dy, mouseData = r.MouseData, dwFlags = r.Flags } }
        };

    /// <summary>Under RouteGate. True when the worker inserted the event.</summary>
    static bool SendViaServiceLocked(InputRecord rec, double now, out bool mayHaveBeenDelivered)
    {
        OneRecord[0] = rec;
        if (!RoundTripLocked(InputOp.SendInput, OneRecord, now, out var r, out mayHaveBeenDelivered)) return false;
        if (r.Sent > 0)
        {
            if (_loggedRoute != InputRoute.Service)
            {
                _loggedRoute = InputRoute.Service;
                Logger.Write("input route -> SYSTEM input service (" + (Router.SecureDesktop ? "secure desktop" : "local SendInput blocked") + ")");
            }
            return true;
        }
        return false;
    }

    /// <summary>Under RouteGate. One request; a stale connection (worker restarted) is retried once.</summary>
    static bool RoundTripLocked(InputOp op, InputRecord[] records, double now, out InputResponse response, out bool mayHaveBeenDelivered)
    {
        var client = _client ??= new InputServiceClient();
        bool wasConnected = client.Connected;
        var payload = op == InputOp.Ping ? ReadOnlySpan<InputRecord>.Empty : records;
        bool ok = client.TrySend(op, payload, out response, out string error, out mayHaveBeenDelivered);
        // A stale connection (worker restarted) fails before anything is delivered: retry that once on a
        // fresh one. Never replay a request that may already have been injected (double click / key).
        if (!ok && wasConnected && !mayHaveBeenDelivered)
            ok = client.TrySend(op, payload, out response, out error, out mayHaveBeenDelivered);
        if (!ok)
        {
            double delay = Router.OnServiceFailed(now);
            // "Not running" is the normal state without the service: silent unless it worked before.
            bool quiet = !_serviceEverConnected && error == InputServiceClient.NotRunningMessage;
            if (!quiet && error != _loggedServiceError)
            {
                _loggedServiceError = error;
                Logger.Write("input service unavailable: " + error + " (next try in " + delay.ToString("0.#") + " s; local SendInput keeps working)");
            }
            return false;
        }
        switch (response.Status)
        {
            case InputStatus.BadVersion:
                Router.OnServiceIncompatible(now);
                if (Incompatible.Set()) Logger.Write("input service speaks another protocol version: reinstall it from the tray to update");
                return false;
            case InputStatus.BadFrame:
            case InputStatus.Forbidden:
                Router.OnServiceFailed(now);
                Logger.Write("input service rejected the request: " + response.Status);
                return false;
        }
        Router.OnServiceOk();
        _serviceEverConnected = true;
        if (Incompatible.Clear()) Logger.Write("input service answers compatibly again; incompatibility cleared");
        if (_loggedServiceError.Length > 0)
        {
            _loggedServiceError = "";
            Logger.Write("input service connected");
        }
        if (response.CursorValid)
        {
            _serviceCursor = new Native.POINT { X = response.CursorX, Y = response.CursorY };
            _serviceCursorAt = now;
        }
        if (response.Status == InputStatus.SendFailed && response.Sent == 0 && _loggedRoute == InputRoute.Service)
            Logger.Write("input service: SendInput failed on the input desktop err=" + response.Win32Error);
        return true;
    }

    /// <summary>
    /// GetCursorPos for the cursor thread. While injection goes through the service the position comes
    /// from the worker (it is on the input desktop; ours may not be). False when no position is known
    /// (the caller then keeps its virtual cursor instead of jumping to 0,0).
    /// </summary>
    public static bool TryGetCursorPos(out Native.POINT p)
    {
        double now = Native.NowSeconds();
        lock (RouteGate)
        {
            if (Router.Decide(now) == InputRoute.Service)
            {
                if (now - _serviceCursorAt < ServiceCursorFreshSeconds) { p = _serviceCursor; return true; }
                if (RoundTripLocked(InputOp.Ping, Array.Empty<InputRecord>(), now, out var r, out _) && r.CursorValid) { p = _serviceCursor; return true; }
                if (now - _serviceCursorAt < ServiceCursorMaxAgeSeconds) { p = _serviceCursor; return true; }
            }
        }
        return Native.GetCursorPos(out p);
    }
}

internal static class Vk
{
    public const ushort Back = 0x08;
    public const ushort Tab = 0x09;
    public const ushort Return = 0x0D;
    public const ushort Shift = 0x10;
    public const ushort Control = 0x11;
    public const ushort Menu = 0x12;
    public const ushort Escape = 0x1B;
    public const ushort Space = 0x20;
    public const ushort Prior = 0x21;
    public const ushort Next = 0x22;
    public const ushort Left = 0x25;
    public const ushort Up = 0x26;
    public const ushort Right = 0x27;
    public const ushort Down = 0x28;
    public const ushort LWin = 0x5B;
    public const ushort F11 = 0x7A;
    public const ushort VolumeMute = 0xAD;
    public const ushort VolumeDown = 0xAE;
    public const ushort VolumeUp = 0xAF;
    public const ushort MediaNext = 0xB0;
    public const ushort MediaPrev = 0xB1;
    public const ushort MediaStop = 0xB2;
    public const ushort MediaPlayPause = 0xB3;
    public const ushort Oem1 = 0xBA;
    public const ushort OemPlus = 0xBB;
    public const ushort OemComma = 0xBC;
    public const ushort OemMinus = 0xBD;
    public const ushort OemPeriod = 0xBE;
    public const ushort Oem2 = 0xBF;
    public const ushort Oem3 = 0xC0;
    public const ushort Oem4 = 0xDB;
    public const ushort Oem5 = 0xDC;
    public const ushort Oem6 = 0xDD;
    public const ushort Oem7 = 0xDE;
}
