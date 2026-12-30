using System.Runtime.InteropServices;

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

    static void ReportFailure(string what)
    {
        int err = Marshal.GetLastWin32Error();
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

    static bool SendMouse(int dx, int dy, uint data, uint flags)
    {
        var input = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion
            {
                mi = new Native.MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = data,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
        uint sent = Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
        if (sent == 0) ReportFailure("flags=0x" + flags.ToString("X") + " dx=" + dx + " dy=" + dy);
        return sent != 0;
    }

    static void SendKey(ushort vk, bool up)
    {
        uint flags = up ? Native.KEYEVENTF_KEYUP : 0;
        if (vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C)
            flags |= Native.KEYEVENTF_EXTENDEDKEY;
        var input = new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion
            {
                ki = new Native.KEYBDINPUT { wVk = vk, dwFlags = flags }
            }
        };
        if (Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>()) == 0)
            ReportFailure("key vk=0x" + vk.ToString("X") + (up ? " up" : " down"));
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
