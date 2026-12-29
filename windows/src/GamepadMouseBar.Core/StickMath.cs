namespace GamepadMouseBar.Core;

/// <summary>
/// 144 Hz stick feel matching macOS GamepadMouseBar v1.2.0:
/// circular dead zone, left curve 0.12*t + 0.88*t^2.35, right curve t^2.
/// </summary>
public static class StickMath
{
    public const double LeftDeadzone = 0.09;
    public const double RightDeadzone = 0.12;
    public const double MaxCursorSpeed = 1350.0;
    public const double MaxScrollSpeed = 1100.0;
    public const double TickHz = 144.0;
    public const double MinDt = 0.001;
    public const double MaxDt = 0.05;

    public static double ClampDt(double dt) => Math.Clamp(dt, MinDt, MaxDt);

    public static double LeftCurve(double t) => 0.12 * t + 0.88 * Math.Pow(t, 2.35);

    public static double RightCurve(double t) => t * t;

    /// <summary>
    /// Circular dead zone. Returns unit direction × speed factor (0...1).
    /// </summary>
    public static (double Ux, double Uy, double Factor) Radial(
        double x, double y, double deadzone, Func<double, double> curve)
    {
        double r = Math.Sqrt(x * x + y * y);
        if (r <= deadzone || r == 0) return (0, 0, 0);
        double t = Math.Min(1.0, (r - deadzone) / (1.0 - deadzone));
        double f = curve(t);
        double n = Math.Min(r, 1.0) / r;
        return (x / r * n, y / r * n, f);
    }

    public static (double Vx, double Vy) LeftStickVelocity(double x, double y)
    {
        var (ux, uy, f) = Radial(x, y, LeftDeadzone, LeftCurve);
        return (ux * f, uy * f);
    }

    public static (double Vx, double Vy) RightStickVelocity(double x, double y)
    {
        var (ux, uy, f) = Radial(x, y, RightDeadzone, RightCurve);
        return (ux * f, uy * f);
    }

    /// <summary>DualSense HID axis: 0 left/up, 128 center, 255 right/down. Y is inverted so up is positive.</summary>
    public static (double X, double Y) NormalizeHidStick(byte rawX, byte rawY)
    {
        double x = (rawX - 128) / 127.0;
        double y = (128 - rawY) / 127.0;
        return (Math.Clamp(x, -1, 1), Math.Clamp(y, -1, 1));
    }

    public static double NormalizeHidTrigger(byte raw) => raw / 255.0;

    /// <summary>XInput thumb: Y positive is up. Returns -1...1.</summary>
    public static (double X, double Y) NormalizeXInputStick(short rawX, short rawY)
    {
        double x = rawX / 32767.0;
        double y = rawY / 32767.0;
        return (Math.Clamp(x, -1, 1), Math.Clamp(y, -1, 1));
    }

    public static int Hysteresis(double v, int cur, double engage = 0.52, double release = 0.35)
    {
        if (cur == 0)
        {
            if (v > engage) return 1;
            if (v < -engage) return -1;
            return 0;
        }
        if (cur == 1) return v < release ? (v < -engage ? -1 : 0) : 1;
        return v > -release ? (v > engage ? 1 : 0) : -1;
    }
}

public struct RepeatGate
{
    public bool Active;
    public double NextFire;

    public bool Update(bool on, double now, double delay = 0.28, double interval = 0.085)
    {
        if (on && !Active) { Active = true; NextFire = now + delay; return true; }
        if (on && Active && now >= NextFire) { NextFire = now + interval; return true; }
        if (!on) Active = false;
        return false;
    }
}
