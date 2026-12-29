using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class HidPadSessionTests
{
    const int DeviceNotConnected = 1167;

    sealed class FakeLink : IHidLink
    {
        readonly Queue<(HidReadResult Result, byte[] Data, int Error)> _reads = new();
        public string Name => "DualSense";
        public ushort ProductId => DualSenseReportParser.ProductDualSense;
        public int InputReportLength => 64;
        public bool Disposed { get; private set; }

        public FakeLink Report(byte[] data) { _reads.Enqueue((HidReadResult.Report, data, 0)); return this; }
        public FakeLink Fail(int error) { _reads.Enqueue((HidReadResult.Failed, Array.Empty<byte>(), error)); return this; }

        public HidReadResult Read(byte[] buffer, int timeoutMs, out int count, out int error)
        {
            Assert.False(Disposed);
            Assert.Equal(InputReportLength, buffer.Length);
            count = 0; error = 0;
            if (_reads.Count == 0) return HidReadResult.Timeout;
            var next = _reads.Dequeue();
            next.Data.CopyTo(buffer, 0);
            count = next.Data.Length;
            error = next.Error;
            return next.Result;
        }

        public void Dispose() => Disposed = true;
    }

    sealed class Rig
    {
        readonly Queue<IHidLink?> _opens;
        public readonly List<string> Log = new();
        public readonly HidPadSession Session;
        public double Now;
        public Rig(params IHidLink?[] opens)
        {
            _opens = new(opens);
            Session = new HidPadSession("pad", () => _opens.Count > 0 ? _opens.Dequeue() : null, () => Now, Log.Add);
        }
        public (List<PadSnapshot> Pads, List<HidTouchEvent> Events) Poll()
        {
            var pads = new List<PadSnapshot>();
            var events = new List<HidTouchEvent>();
            Session.Poll(pads, events);
            return (pads, events);
        }
    }

    /// <summary>The first report logged on JackPC, with both touch contacts lifted.</summary>
    static byte[] Neutral()
    {
        var r = new byte[64];
        Convert.FromHexString("01808080800000010800000000000000").CopyTo(r, 0);
        r[33] = r[37] = 0x80;
        return r;
    }

    static byte[] With(Action<byte[]> change) { var r = Neutral(); change(r); return r; }

    [Fact]
    public void NeutralReport_IsLiveButNotYetUsed()
    {
        var rig = new Rig(new FakeLink().Report(Neutral()));
        rig.Session.Step();
        var pad = Assert.Single(rig.Poll().Pads);
        Assert.False(pad.HasInput);
        Assert.False(pad.Used);
        Assert.True(PadSource.NeedsXInput(new[] { pad }));
    }

    [Fact]
    public void Input_StaysAvailableWhileThePadIsSilent()
    {
        var rig = new Rig(new FakeLink().Report(With(r => { r[1] = 255; r[9] = 0x20; })));
        rig.Session.Step();
        for (int i = 0; i < 20; i++) { rig.Now += 0.25; Assert.Equal(0, rig.Session.Step()); }
        var pad = Assert.Single(rig.Poll().Pads);
        Assert.True(pad.LeftX > 0.99);
        Assert.True(pad.Options);
        Assert.False(PadSource.NeedsXInput(new[] { pad }));
    }

    [Fact]
    public void Error1167_ReleasesThePadAndReopensTheSamePath()
    {
        var dead = new FakeLink().Report(With(r => { r[1] = 255; r[8] = 0x28; })).Fail(DeviceNotConnected);
        var fresh = new FakeLink().Report(With(r => r[2] = 0));
        var rig = new Rig(dead, fresh);
        rig.Session.Step();
        Assert.True(Assert.Single(rig.Poll().Pads).Cross);

        rig.Now = 5;
        Assert.Equal(HidPadSession.MinRetryMs, rig.Session.Step());
        Assert.True(dead.Disposed);
        Assert.Empty(rig.Poll().Pads);
        Assert.False(rig.Session.Live);
        Assert.Contains(rig.Log, l => l.Contains("err=1167 after 5.0s reports=1 input=yes"));

        rig.Session.Step();
        var pad = Assert.Single(rig.Poll().Pads);
        Assert.False(pad.Cross);
        Assert.True(pad.LeftY > 0.99);
        Assert.Contains(rig.Log, l => l.StartsWith("hid: reopened"));
    }

    [Fact]
    public void FailedOpens_BackOffAndRecover()
    {
        var rig = new Rig(null, null, null, null, null, null, new FakeLink().Report(Neutral()).Fail(DeviceNotConnected));
        var waits = Enumerable.Range(0, 6).Select(_ => rig.Session.Step()).ToArray();
        Assert.Equal(new[] { 50, 100, 200, 400, 800, 1000 }, waits);
        Assert.Equal(0, rig.Session.Step());
        Assert.Equal(HidPadSession.MinRetryMs, rig.Session.Step());
    }

    [Fact]
    public void LinksThatDieBeforeAnyReport_LogOnce()
    {
        var rig = new Rig(Enumerable.Range(0, 20).Select(_ => (IHidLink)new FakeLink().Fail(DeviceNotConnected)).ToArray());
        for (int i = 0; i < 20; i++) rig.Session.Step();
        Assert.Equal(2, rig.Log.Count);
    }

    [Fact]
    public void Swipe_MovesTheCursorAndNeverClicks()
    {
        var link = new FakeLink();
        for (int i = 0; i < 40; i++) link.Report(Touch(400 + i * 12, 500));
        link.Report(Neutral());
        var rig = new Rig(link);
        var (dx, taps) = Drive(rig, reports: 41, ticksPerReport: 4);
        Assert.True(dx > 100, "dx=" + dx);
        Assert.Equal(0, taps);
    }

    [Fact]
    public void RestingFinger_ThenNudgeAndLift_DoesNotClick()
    {
        // The pad is silent for 2 s while the finger rests. That must not restart the gesture.
        var link = new FakeLink().Report(Touch(800, 500));
        var rig = new Rig(link);
        var engine = new TouchpadEngine();
        int taps = Tick(rig, engine, 1).Taps;
        taps += Tick(rig, engine, 2000).Taps;
        link.Report(Touch(805, 500));
        taps += Tick(rig, engine, 4).Taps;
        link.Report(Neutral());
        taps += Tick(rig, engine, 4).Taps;
        Assert.Equal(0, taps);
    }

    [Fact]
    public void QuickTouch_StillClicks()
    {
        var link = new FakeLink().Report(Touch(800, 500));
        var rig = new Rig(link);
        var engine = new TouchpadEngine();
        Tick(rig, engine, 80);
        link.Report(Neutral());
        Assert.Equal(1, Tick(rig, engine, 4).Taps);
    }

    static byte[] Touch(int x, int y) => With(r =>
    {
        r[33] = 0x05;
        r[34] = (byte)x;
        r[35] = (byte)((x >> 8) | ((y & 0x0F) << 4));
        r[36] = (byte)(y >> 4);
    });

    static (double Dx, int Taps) Drive(Rig rig, int reports, int ticksPerReport)
    {
        var engine = new TouchpadEngine();
        double dx = 0; int taps = 0;
        for (int i = 0; i < reports; i++)
        {
            var o = Tick(rig, engine, ticksPerReport);
            dx += o.Dx; taps += o.Taps;
        }
        return (dx, taps);
    }

    /// <summary>One report, then 1 ms engine ticks, the way the reader and cursor threads interleave.</summary>
    static (double Dx, int Taps) Tick(Rig rig, TouchpadEngine engine, int ticks)
    {
        rig.Session.Step();
        double dx = 0; int taps = 0;
        for (int i = 0; i < ticks; i++)
        {
            rig.Now += 0.001;
            var (pads, events) = rig.Poll();
            var p = pads[0];
            var o = engine.Process(rig.Now, 0.001, p.HidLive, events, p.TouchpadClick,
                p.Touch0.X, p.Touch0.Y, p.Touch1.X, p.Touch1.Y, p.IsDualSense);
            dx += o.Dx;
            if (o.TapLeftClick || o.TapRightClick) taps++;
        }
        return (dx, taps);
    }
}
