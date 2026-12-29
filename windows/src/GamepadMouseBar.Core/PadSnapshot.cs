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

    public bool AnyMouseButtonHeld =>
        Cross || Circle || Square || Triangle || L1 || R1 || TouchpadClick;
}
