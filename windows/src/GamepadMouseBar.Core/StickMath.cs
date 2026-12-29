namespace GamepadMouseBar.Core;

/// <summary>
/// Instantaneous nonlinear stick response. No time-based charge-up.
/// Right stick keeps the quadratic scroll curve.
/// </summary>
public static class StickMath
{
    public const double LeftDeadzone = 0.09;
    public const double RightDeadzone = 0.12;
    /// <summary>
    /// Logical px/s at full tilt and 1.0× cursor speed. This is the macOS baseline
    /// (~1850 points/s) and the Windows 1.0× target after display scaling.
    /// </summary>
    public const double MaxCursorSpeed = 1850.0;
    /// <summary>
    /// 1.0× is Jack's confirmed macOS feel and stays the locked default; 1.1× is an optional
    /// "slightly faster" step. Speed only scales the output, the curve math never changes.
    /// </summary>
    public static readonly double[] CursorSpeedPresets = { 0.5, 0.75, 1.0, 1.1, 1.25, 1.5, 2.0 };
    public const double MinCursorSpeed = 0.5;
    public const double MaxCursorSpeedMultiplier = 2.0;
    public const double MaxScrollSpeed = 1100.0;
    public const double TickHz = 144.0;
    /// <summary>
    /// Same rate as a gaming mouse. The display samples the cursor on its own clock, so a tick
    /// rate near the refresh rate makes the step per frame alternate (240 Hz on 144 Hz is 1 or 2
    /// ticks per frame). At 1000 Hz it is 6 or 7.
    /// </summary>
    public const double CursorTickHz = 1000.0;
    public const double MinDt = 0.0001;
    public const double MaxDt = 0.05;
    public const double StickSmoothTau = 0.007;
    public const string DefaultResponseCurve = "wide";

    public static double ClampDt(double dt)
    {
        if (!IsFinite(dt)) return MinDt;
        return Math.Clamp(dt, MinDt, MaxDt);
    }

    /// <summary>Split a subpixel accumulator into a toward-zero integer step and remainder, matching macOS.</summary>
    public static (int Step, double Remainder) ConsumeTowardZero(double value)
    {
        if (!IsFinite(value)) return (0, 0);
        int step = (int)Math.Truncate(value);
        return (step, value - step);
    }

    public static double NormalizeCursorSpeed(double value)
    {
        if (!IsFinite(value) || value <= 0) return 1.0;
        foreach (double preset in CursorSpeedPresets)
            if (Math.Abs(preset - value) < 0.001) return preset;
        return Math.Clamp(value, MinCursorSpeed, MaxCursorSpeedMultiplier);
    }

    public static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    public static string NormalizeResponseCurve(string? value)
    {
        if (string.Equals(value, "balanced", StringComparison.OrdinalIgnoreCase)) return "balanced";
        if (string.Equals(value, "extraWide", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "extra-wide", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "extrawide", StringComparison.OrdinalIgnoreCase)) return "extraWide";
        if (string.Equals(value, "linear", StringComparison.OrdinalIgnoreCase)) return "linear";
        return DefaultResponseCurve;
    }

    public static double ResponseExponent(string? curve) => NormalizeResponseCurve(curve) switch
    {
        "balanced" => 2.0,
        "extraWide" => 3.4,
        "linear" => 1.0,
        _ => 2.8
    };

    public static string ResponseCurveLabel(string? curve) => NormalizeResponseCurve(curve) switch
    {
        "balanced" => "Balanced",
        "extraWide" => "Extra Wide",
        "linear" => "Linear",
        _ => "Wide (Default)"
    };

    public static readonly string[] ResponseCurves = { "balanced", "wide", "extraWide", "linear" };

    /// <summary>True while the post-keyboard guard should keep swallowing mouse motion.</summary>
    public static bool MouseGuardActive(bool guard, bool anyButton, double now, double until)
    {
        if (!guard) return false;
        if (!IsFinite(now) || !IsFinite(until)) return false;
        if (!anyButton && now >= until) return false;
        return true;
    }

    public static double LeftCurve(double t) => ResponseCurve(t, DefaultResponseCurve);

    public static double ResponseCurve(double t, string? curve)
    {
        t = Math.Clamp(t, 0, 1);
        return Math.Pow(t, ResponseExponent(curve));
    }

    /// <summary>Exponential low-pass for 8-bit stick jitter. tau is the time constant in seconds.</summary>
    /// <summary>Report interval up to which the Mac 7 ms smoothing is used unchanged.</summary>
    public const double LocalReportInterval = 0.008;
    public const double MaxAdaptiveTau = 0.016;

    /// <summary>
    /// Stick smoothing time constant for a pad that reports every <paramref name="reportInterval"/>
    /// seconds. Local pads (&lt;= 8 ms) keep the Mac 7 ms exactly, so local play gets no added latency.
    /// Sparse / jittery streamed reports get a gently longer constant (half the extra gap, capped at
    /// 16 ms) so the cursor glides across LAN report gaps instead of stepping.
    /// </summary>
    public static double AdaptiveTau(double reportInterval)
    {
        if (!IsFinite(reportInterval) || reportInterval <= LocalReportInterval) return StickSmoothTau;
        return Math.Min(MaxAdaptiveTau, StickSmoothTau + 0.5 * (reportInterval - LocalReportInterval));
    }

    public static double SmoothStick(double previous, double raw, double dt, double tau = StickSmoothTau)
    {
        if (!IsFinite(previous)) previous = 0;
        if (!IsFinite(raw)) raw = 0;
        if (tau <= 0 || dt <= 0 || !IsFinite(dt)) return raw;
        double alpha = 1.0 - Math.Exp(-dt / tau);
        if (!IsFinite(alpha)) return raw;
        double next = previous + (raw - previous) * alpha;
        return IsFinite(next) ? next : raw;
    }

    public static double RightCurve(double t) => t * t;

    /// <summary>
    /// Circular dead zone. Returns unit direction × speed factor (0...1).
    /// </summary>
    public static (double Ux, double Uy, double Factor) Radial(
        double x, double y, double deadzone, Func<double, double> curve)
    {
        if (!IsFinite(x) || !IsFinite(y) || !IsFinite(deadzone)) return (0, 0, 0);
        double r = Math.Sqrt(x * x + y * y);
        if (!IsFinite(r) || r <= deadzone || r == 0) return (0, 0, 0);
        double span = 1.0 - deadzone;
        if (span <= 0) return (0, 0, 0);
        double t = Math.Min(1.0, (r - deadzone) / span);
        double f = curve(t);
        if (!IsFinite(f)) f = 0;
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

    public static double EaseInOut(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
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
