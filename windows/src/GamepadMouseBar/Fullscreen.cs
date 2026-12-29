using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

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

/// <summary>Win32 side of <see cref="FullscreenToggler"/>. Used on the key worker thread only.</summary>
internal sealed class WinFullscreenHost : IFullscreenHost
{
    public long ForegroundWindow() => Native.GetForegroundWindow().ToInt64();
    public bool IsWindow(long hwnd) => hwnd != 0 && Native.IsWindow(new IntPtr(hwnd));
    public bool IsFullscreen(long hwnd) => Fullscreen.IsWindowFullscreen(new IntPtr(hwnd));
    public void TapEscape() => InputInjector.Tap(Vk.Escape);
    public void TapF11() => InputInjector.Tap(Vk.F11);
    public void Sleep(int ms) => Thread.Sleep(ms);
    public double Now() => Native.NowSeconds();
    public void Log(string message) => Logger.Write(message);
}
