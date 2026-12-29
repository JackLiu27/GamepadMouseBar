using System.Runtime.InteropServices;

namespace GamepadMouseBar;

/// <summary>
/// Relative SendInput is warped by Windows pointer speed and Enhance Pointer Precision.
/// While GamepadMouseBar is driving the cursor, pin the system pointer to 1:1 linear
/// motion so injected pixels match the macOS 1.0x baseline, then restore the user's
/// Mouse control-panel values on pause or exit. The change is not broadcast: that waits
/// on every top-level window and would stall the cursor thread.
/// </summary>
internal static class PointerLinearity
{
    static readonly object Gate = new();
    static bool _applied;
    static int[]? _savedMouse;
    static int _savedSpeed = 10;

    public static void Apply()
    {
        lock (Gate)
        {
            if (_applied) return;
            try
            {
                var mouse = new int[3];
                if (Native.SystemParametersInfo(Native.SPI_GETMOUSE, 0, mouse, 0))
                    _savedMouse = mouse;
                int speed = 10;
                if (Native.SystemParametersInfo(Native.SPI_GETMOUSESPEED, 0, ref speed, 0) && speed >= 1 && speed <= 20)
                    _savedSpeed = speed;

                var linear = new[] { 0, 0, 0 };
                Native.SystemParametersInfo(Native.SPI_SETMOUSE, 0, linear, 0);
                Native.SystemParametersInfo(Native.SPI_SETMOUSESPEED, 0, (IntPtr)10, 0);
                _applied = true;
                Logger.Write("pointer linearity: EPP off, speed 10 (saved speed=" + _savedSpeed + ")");
            }
            catch (Exception ex)
            {
                Logger.Write("pointer linearity apply failed: " + ex.Message);
            }
        }
    }

    public static void Restore()
    {
        lock (Gate)
        {
            if (!_applied) return;
            try
            {
                if (_savedMouse != null)
                    Native.SystemParametersInfo(Native.SPI_SETMOUSE, 0, _savedMouse, 0);
                Native.SystemParametersInfo(Native.SPI_SETMOUSESPEED, 0, (IntPtr)_savedSpeed, 0);
                Logger.Write("pointer linearity: restored speed=" + _savedSpeed);
            }
            catch (Exception ex)
            {
                Logger.Write("pointer linearity restore failed: " + ex.Message);
            }
            _applied = false;
        }
    }
}
