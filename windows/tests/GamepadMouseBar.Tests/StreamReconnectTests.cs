using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// Regression: "退出串流再回来，手柄在 PC 上的鼠标就不动了". JackPC log sequence:
/// lost link err=1167 -> removed; attached 0x0CE6 (neutral only, input=none) -> lost after 4.2 s;
/// attached 0x0CE6 again -> neutral first report -> cursor never moved.
/// Simulates stream disconnect -> virtual display change -> controller reattach -> cursor works.
/// </summary>
public class StreamReconnectTests
{
    sealed class Link : IHidLink
    {
        readonly Func<byte[]?> _next;
        public Link(Func<byte[]?> next) => _next = next;
        public string Name => "DualSense Wireless Controller";
        public ushort ProductId => DualSenseReportParser.ProductDualSense;   // Vibepollo: 0x0CE6
        public int InputReportLength => 64;
        public bool Disposed { get; private set; }
        public PadTransport Transport => PadTransport.StreamVirtual;
        public HidReadResult Read(byte[] buffer, int timeoutMs, out int count, out int error)
        {
            error = 0; count = 0;
            var data = _next();
            if (data == null) return HidReadResult.Timeout;
            data.CopyTo(buffer, 0);
            count = data.Length;
            return HidReadResult.Report;
        }
        public void Dispose() => Disposed = true;
    }

    static byte[] Neutral()
    {
        var r = new byte[64];
        Convert.FromHexString("01808080800000010800000000000000").CopyTo(r, 0);
        r[33] = r[37] = 0x80;
        return r;
    }

    static byte[] StickRight()
    {
        var r = Neutral();
        r[1] = 255;
        return r;
    }

    static string Key(PadSnapshot p) => PadIdentity.StableKey(p.Mac, null, PadFamily.DualSense, p.Name);

    [Fact]
    public void FullStreamReconnect_CursorMovesAgain()
    {
        var log = new List<string>();
        double now = 0;
        var seats = new ControllerMouseModes();
        var identities = new IdentityResolver();

        // 1. In the stream: the Vibepollo pad is 1P, used, mouse mode on.
        var before = new PadSnapshot { Connected = true, Id = "vhf-path-1", Name = "DualSense Wireless Controller", IsDualSense = true, Used = true, Transport = PadTransport.StreamVirtual };
        string k1 = identities.Resolve(before.Id, null, null, PadFamily.DualSense, before.Transport, before.Name, now);
        seats.Sync(new[] { new SeatPad(before.Id, k1, 1, true) }, now);
        Assert.True(seats.IsEnabled(before.Id));
        Assert.True(seats.Toggle(before.Id) == false);   // even if the user had switched it off before leaving

        // 2. Stream exit: the virtual pad disappears.
        now = 10;
        identities.Depart(before.Id, now);
        seats.Sync(Array.Empty<SeatPad>(), now);

        // 3. The virtual 4K display is torn down and re-created: the cursor must be re-read.
        Assert.True(CursorSync.ShouldResync(hasVirtual: true, distanceToSystem: 0, idle: true, environmentChanged: true));

        // 4. Stream re-entry: a stale instance (neutral only) and the fresh one both enumerate,
        //    neither with a MAC, so they share a model key.
        now = 40;
        var staleSession = new HidPadSession("vhf-path-stale", () => new Link(Neutral), () => now, log.Add);
        var freshSession = new HidPadSession("vhf-path-2", () => new Link(StickRight), () => now, log.Add);
        staleSession.Step();
        freshSession.Step();
        var pads = new List<PadSnapshot>();
        var events = new List<HidTouchEvent>();
        staleSession.Poll(pads, events);
        freshSession.Poll(pads, events);
        Assert.Equal(2, pads.Count);

        var sources = pads.Select(p => new SourceDedup.Source(p.Id,
            identities.Resolve(p.Id, p.Mac, null, PadFamily.DualSense, p.Transport, p.Name, now), p.Transport)).ToList();
        // Same model key, no MAC: both stay visible (the old dedup made the live one a shadow).
        Assert.Equal(new[] { "vhf-path-stale", "vhf-path-2" }, SourceDedup.Active(sources));

        seats.Sync(sources.Select((s, i) => new SeatPad(s.Id, s.Key, 1, pads[i].Used)).ToList(), now);
        seats.Sync(sources.Select((s, i) => new SeatPad(s.Id, s.Key, 1, pads[i].Used)).ToList(), now + 0.5);

        // 5. The pad that actually delivers input drives the mouse, as 1P.
        var fresh = pads.Single(p => p.Id == "vhf-path-2");
        Assert.True(fresh.Used);
        Assert.True(seats.IsEnabled("vhf-path-2"));
        Assert.True(seats.IsPrimary("vhf-path-2"));
        Assert.True(seats.IsActive("vhf-path-2", paused: false));
        var merged = PadMerge.Merge(pads.Where(p => seats.IsEnabled(p.Id)).ToList());
        Assert.True(merged.LeftX > 0.99);

        // 6. Absolute positioning uses the re-created desktop's bounds.
        Assert.Equal(1234, AbsoluteMapping.ToPixel(AbsoluteMapping.ToNormalized(1234, 0, 3840), 0, 3840));
    }

    [Fact]
    public void SingleInstanceReconnect_1PIsBackOnEvenIfItWasOff()
    {
        var seats = new ControllerMouseModes();
        seats.Sync(new[] { new SeatPad("a", "model:DualSense:DualSense Wireless Controller", 1) }, 0);
        Assert.False(seats.Toggle("a"));
        seats.Sync(Array.Empty<SeatPad>(), 5);
        seats.Sync(new[] { new SeatPad("b", "model:DualSense:DualSense Wireless Controller", 1) }, 30);
        Assert.True(seats.IsEnabled("b"));
        Assert.True(seats.IsPrimary("b"));
    }

    [Fact]
    public void UnusedPrimary_YieldsToTheLivePad()
    {
        var seats = new ControllerMouseModes();
        seats.Sync(new[] { new SeatPad("stale", "k", 1, false) }, 0);
        seats.Sync(new[] { new SeatPad("stale", "k", 1, false) }, 3);       // fallback: sole pad switched on
        Assert.True(seats.IsEnabled("stale"));
        seats.Sync(new[] { new SeatPad("stale", "k", 1, false), new SeatPad("live", "k#2", 1, false) }, 4);
        seats.Sync(new[] { new SeatPad("stale", "k", 1, false), new SeatPad("live", "k#2", 1, true) }, 9);
        Assert.True(seats.IsEnabled("live"));
        Assert.True(seats.IsPrimary("live"));
    }

    [Fact]
    public void NewVirtualPad_IsOpenedOnlyAfterItSettles()
    {
        double now = 100;
        int opens = 0;
        var s = new HidPadSession("p", () => { opens++; return new Link(Neutral); }, () => now, _ => { },
            HidPadSession.LiveSettleSeconds, HidPadSession.LiveNeutralReopenSeconds);
        int wait = s.Step();
        Assert.Equal(0, opens);
        Assert.InRange(wait, 1, 400);
        now += 0.41;
        s.Step();
        Assert.Equal(1, opens);
    }

    [Fact]
    public void NeutralOnlyLink_IsReopened_KeepingTheSeat_UntilInputArrives()
    {
        double now = 0;
        var log = new List<string>();
        var links = new List<Link>();
        bool live = false;
        var s = new HidPadSession("p", () => { var l = new Link(() => live ? StickRight() : Neutral()); links.Add(l); return l; },
            () => now, log.Add, 0, HidPadSession.LiveNeutralReopenSeconds);
        s.Step();
        for (int i = 0; i < 49; i++) { now += 0.1; s.Step(); }
        Assert.Single(links);
        now += 0.2;
        s.Step();                                   // 5 s of neutral reports: soft reopen
        Assert.True(links[0].Disposed);
        Assert.Contains(log, l => l.Contains("no input"));
        var pads = new List<PadSnapshot>();
        s.Poll(pads, new List<HidTouchEvent>());
        Assert.Single(pads);                        // the pad keeps its seat while reopening
        s.Step();
        Assert.Equal(2, links.Count);
        live = true;
        now += 0.1;
        s.Step();
        Assert.True(s.SawInput);
        pads.Clear();
        s.Poll(pads, new List<HidTouchEvent>());
        Assert.True(Assert.Single(pads).Used);
        for (int i = 0; i < 100; i++) { now += 0.1; s.Step(); }
        Assert.Equal(2, links.Count);               // no reopen once input was seen
    }

    [Fact]
    public void CursorResync_Rules()
    {
        Assert.True(CursorSync.ShouldResync(false, 0, false, false));
        Assert.True(CursorSync.ShouldResync(true, 0, false, true));
        Assert.True(CursorSync.ShouldResync(true, 2, true, false));
        Assert.False(CursorSync.ShouldResync(true, 2, false, false));
        Assert.True(CursorSync.ShouldResync(true, 61, false, false));
        Assert.False(CursorSync.ShouldResync(true, 0.5, true, false));
    }
}
