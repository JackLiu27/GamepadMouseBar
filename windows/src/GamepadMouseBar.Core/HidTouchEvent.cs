namespace GamepadMouseBar.Core;

public readonly struct HidTouchEvent
{
    public HidTouchEvent(int slot, bool active, int touchId, double x, double y, double time, string deviceId = "")
    {
        Slot = slot;
        Active = active;
        TouchId = touchId;
        X = x;
        Y = y;
        Time = time;
        DeviceId = deviceId ?? "";
    }

    public int Slot { get; }
    public bool Active { get; }
    public int TouchId { get; }
    public double X { get; }
    public double Y { get; }
    public double Time { get; }
    public string DeviceId { get; }
}
