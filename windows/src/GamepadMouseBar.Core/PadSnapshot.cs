namespace GamepadMouseBar.Core;

public struct TouchContact
{
    public bool Active;
    public int TouchId;
    public double X;
    public double Y;
}

public sealed class PadSnapshot
{
    public bool Connected;
    public string Id = "";
    public string Name = "";
    public bool IsDualSense;
    public bool IsDualSenseEdge;
    public bool HidLive;
    /// <summary>The pad has sent real input at least once since it was opened.</summary>
    public bool Used;

    public double LeftX, LeftY, RightX, RightY;
    public double LeftTrigger, RightTrigger;

    public bool DpadUp, DpadDown, DpadLeft, DpadRight;
    public bool Cross, Circle, Square, Triangle;
    public bool L1, R1, L2Digital, R2Digital;
    public bool Create, Options, L3, R3;
    public bool Ps, TouchpadClick, Mute;
    public bool FnL, FnR, LeftPaddle, RightPaddle;

    public TouchContact Touch0;
    public TouchContact Touch1;

    public PadSnapshot Clone() => (PadSnapshot)MemberwiseClone();

    public bool Touching => Touch0.Active || Touch1.Active || TouchpadClick;

    /// <summary>Anything beyond an idle pad: a stick past the dead zone, a trigger, a button or a finger.</summary>
    public bool HasInput =>
        Math.Sqrt(LeftX * LeftX + LeftY * LeftY) > StickMath.LeftDeadzone
        || Math.Sqrt(RightX * RightX + RightY * RightY) > StickMath.RightDeadzone
        || L2Digital || R2Digital || DpadUp || DpadDown || DpadLeft || DpadRight
        || AnyMouseButtonHeld || Create || Options || L3 || R3 || Ps || Mute
        || FnL || FnR || LeftPaddle || RightPaddle || Touching;

    public bool AnyMouseButtonHeld =>
        Cross || Circle || Square || Triangle || L1 || R1 || TouchpadClick;
}
