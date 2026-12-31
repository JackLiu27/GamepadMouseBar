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
    /// <summary>Clock time of the HID report this snapshot came from (0 for XInput).</summary>
    public double LastReportAt;
    /// <summary>HID only: the handle that produced this snapshot is still open with a read pending
    /// (set at poll time). An idle pad that only reports on change is silent, not gone.</summary>
    public bool LinkAlive;
    /// <summary>Transport layer facts (see PadModel.cs).</summary>
    public PadTransport Transport = PadTransport.XInput;
    public bool TransportConfirmed;
    public string? Mac;
    public bool SawEdgeBits, SawTouch;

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

    /// <summary>Digital controls as <see cref="PadButtons"/> bits.</summary>
    public uint ButtonMask
    {
        get
        {
            uint m = 0;
            if (Cross) m |= PadButtons.Cross;
            if (Circle) m |= PadButtons.Circle;
            if (Square) m |= PadButtons.Square;
            if (Triangle) m |= PadButtons.Triangle;
            if (L1) m |= PadButtons.L1;
            if (R1) m |= PadButtons.R1;
            if (L3) m |= PadButtons.L3;
            if (R3) m |= PadButtons.R3;
            if (DpadUp) m |= PadButtons.Up;
            if (DpadDown) m |= PadButtons.Down;
            if (DpadLeft) m |= PadButtons.Left;
            if (DpadRight) m |= PadButtons.Right;
            if (Options) m |= PadButtons.Options;
            if (Create) m |= PadButtons.Create;
            if (TouchpadClick) m |= PadButtons.TouchpadClick;
            if (Touch0.Active || Touch1.Active) m |= PadButtons.Touching;
            if (Mute) m |= PadButtons.Mute;
            if (LeftPaddle) m |= PadButtons.LeftPaddle;
            if (RightPaddle) m |= PadButtons.RightPaddle;
            if (FnL) m |= PadButtons.FnL;
            if (FnR) m |= PadButtons.FnR;
            if (Ps) m |= PadButtons.Ps;
            return m;
        }
    }

    public bool AnyMouseButtonHeld =>
        Cross || Circle || Square || Triangle || L1 || R1 || TouchpadClick;
}
