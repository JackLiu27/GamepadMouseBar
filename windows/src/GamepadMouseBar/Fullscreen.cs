using System.Runtime.InteropServices;

namespace GamepadMouseBar;

internal static class Fullscreen
{
    public const int TolerancePx = 4;

    public static bool IsForegroundFullscreen() => IsWindowFullscreen(Native.GetForegroundWindow());

    public static bool IsWindowFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
        if (!Native.GetWindowRect(hwnd, out var wr)) return false;
        IntPtr mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(mon, ref mi)) return false;
        return Math.Abs(wr.Left - mi.rcMonitor.Left) <= TolerancePx
            && Math.Abs(wr.Top - mi.rcMonitor.Top) <= TolerancePx
            && Math.Abs(wr.Right - mi.rcMonitor.Right) <= TolerancePx
            && Math.Abs(wr.Bottom - mi.rcMonitor.Bottom) <= TolerancePx;
    }
}
