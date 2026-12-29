namespace GamepadMouseBar.Core;

/// <summary>
/// Dual-zone cursor feel: circular dead zone, precision mag^2.1, and outer-rim cruise boost.
/// Right stick keeps the quadratic scroll curve.
/// </summary>
public static class StickMath
{
    public const double LeftDeadzone = 0.09;
    public const double RightDeadzone = 0.12;
    public const double MaxCursorSpeed = 1350.0;
    public const double MaxScrollSpeed = 1100.0;
    public const double TickHz = 144.0;
    public const double CursorTickHz = 240.0;
    public const double MinDt = 0.001;
    public const double MaxDt = 0.05;
    public const double StickSmoothTau = 0.012;
    public const double PrecisionExponent = 2.1;
    public const double CruiseEngage = 0.85;
    public const double CruiseRelease = 0.78;
    public const double CruiseHoldSeconds = 0.120;
    public const double CruiseRampSeconds = 0.350;
    public const double CruiseMaxBoost = 2.4;
    public const double CruiseDecaySeconds = 0.080;
    public const double CruiseReverseDot = 0.5;

    public static double ClampDt(double dt) => Math.Clamp(dt, MinDt, MaxDt);

    public static double LeftCurve(double t) => Math.Pow(Math.Clamp(t, 0, 1), PrecisionExponent);

    /// <summary>Exponential low-pass for 8-bit stick jitter. tau is the time constant in seconds.</summary>
    public static double SmoothStick(double previous, double raw, double dt, double tau = StickSmoothTau)
    {
        if (tau <= 0 || dt <= 0) return raw;
        double alpha = 1.0 - Math.Exp(-dt / tau);
        return previous + (raw - previous) * alpha;
    }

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

/// <summary>
/// Outer-rim cruise boost. Holds at the rim, ramps 1.0x → 2.4x, and drops quickly when the stick eases off or reverses.
/// </summary>
public sealed class CruiseBoost
{
    public double Multiplier { get; private set; } = 1.0;
    double? _rimSince;
    double _lastUx, _lastUy;
    bool _hasDir;

    public void Reset()
    {
        Multiplier = 1.0;
        _rimSince = null;
        _hasDir = false;
    }

    public double Update(double magnitude, double ux, double uy, double dt, double now)
    {
        if (_hasDir && magnitude > StickMath.LeftDeadzone)
        {
            double dot = ux * _lastUx + uy * _lastUy;
            if (dot < StickMath.CruiseReverseDot)
            {
                Reset();
            }
        }

        if (magnitude >= StickMath.CruiseEngage)
        {
            _rimSince ??= now;
            double held = now - _rimSince.Value;
            if (held >= StickMath.CruiseHoldSeconds)
            {
                double t = Math.Min(1.0, (held - StickMath.CruiseHoldSeconds) / StickMath.CruiseRampSeconds);
                Multiplier = 1.0 + (StickMath.CruiseMaxBoost - 1.0) * StickMath.EaseInOut(t);
            }
        }
        else
        {
            _rimSince = null;
            if (magnitude < StickMath.CruiseRelease && Multiplier > 1.0)
            {
                double drop = (Multiplier - 1.0) * Math.Min(1.0, dt / StickMath.CruiseDecaySeconds);
                Multiplier = Math.Max(1.0, Multiplier - drop);
            }
        }

        if (magnitude > StickMath.LeftDeadzone)
        {
            _lastUx = ux;
            _lastUy = uy;
            _hasDir = true;
        }
        else
        {
            _hasDir = false;
        }
        return Multiplier;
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
