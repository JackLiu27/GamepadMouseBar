namespace GamepadMouseBar.Core;

public enum HidReadResult { Report, Timeout, Failed }

/// <summary>One open handle to a controller. Once a read fails the link is dead and must be replaced.</summary>
public interface IHidLink : IDisposable
{
    string Name { get; }
    ushort ProductId { get; }
    int InputReportLength { get; }
    HidReadResult Read(byte[] buffer, int timeoutMs, out int count, out int error);
    /// <summary>Bluetooth address when known (HID serial on Bluetooth, feature report 0x09 on USB).</summary>
    string? Mac => null;
    PadTransport Transport => PadTransport.Usb;
    bool TransportConfirmed => false;
}

/// <summary>
/// Owns one HID path. A streaming host can destroy and recreate its virtual pad under the
/// same path, which kills the open handle while the path still enumerates. The session drops
/// the dead link, releases everything the pad was holding, and reopens the path.
/// </summary>
public sealed class HidPadSession
{
    public const int ReadTimeoutMs = 250;
    public const int MinRetryMs = 50;
    public const int MaxRetryMs = 1000;
    const int MaxQueuedEvents = 256;

    readonly object _gate = new();
    readonly Func<IHidLink?> _open;
    readonly Func<double> _clock;
    readonly Action<string> _log;
    readonly List<HidTouchEvent> _events = new();
    readonly TouchContact[] _contacts = new TouchContact[2];

    IHidLink? _link;
    byte[] _buffer = Array.Empty<byte>();
    PadSnapshot? _latest;
    double _openedAt;
    long _reports;
    bool _sawInput, _loggedParseError, _lost, _quiet, _sawEdgeBits, _sawTouch;
    int _retryMs = MinRetryMs;

    /// <summary>Recommended live values: a streamed virtual pad (Vibepollo VHF / usbip) needs a moment
    /// after it appears, and a re-created one can hand us a handle that only ever reads neutral.</summary>
    public const double LiveSettleSeconds = 0.4;
    public const double LiveNeutralReopenSeconds = 5;
    public const double MaxNeutralReopenSeconds = 30;

    readonly double _settleSeconds;
    double _settleUntil;
    double _neutralReopenAfter;
    volatile bool _sawInputVolatile;

    /// <param name="settleSeconds">Wait this long after the path appears / after a lost link before opening it.</param>
    /// <param name="neutralReopenSeconds">
    /// If a link has delivered reports for this long but never any input, close and reopen it (backing
    /// off up to 30 s). The last snapshot is kept, so the pad keeps its seat. 0 disables.
    /// </param>
    public HidPadSession(string path, Func<IHidLink?> open, Func<double> clock, Action<string> log,
        double settleSeconds = 0, double neutralReopenSeconds = 0)
    {
        Path = path;
        _open = open;
        _clock = clock;
        _log = log;
        _settleSeconds = settleSeconds;
        _settleUntil = settleSeconds > 0 ? clock() + settleSeconds : 0;
        _neutralReopenAfter = neutralReopenSeconds;
        _neutralReopenBase = neutralReopenSeconds;
    }

    readonly double _neutralReopenBase;

    /// <summary>The current link has delivered real input (rumble is only written to such links).</summary>
    public bool SawInput => _sawInputVolatile;



    public string Path { get; }

    /// <summary>The current link, or null while the pad is being reopened.</summary>
    public IHidLink? Link { get { lock (_gate) return _link; } }

    /// <summary>True once the current link has delivered a report.</summary>
    public bool Live { get { lock (_gate) return _latest != null; } }

    /// <summary>Opens the path or performs one read. Returns how long to wait before the next step.</summary>
    public int Step()
    {
        var link = Link;
        if (link == null)
        {
            double now = _clock();
            if (now < _settleUntil) return Math.Max(1, (int)Math.Ceiling((_settleUntil - now) * 1000 - 1e-6));
            link = _open();
            if (link == null) return NextRetry();
            Attach(link);
        }
        else if (_neutralReopenAfter > 0 && !_sawInput && _reports > 0 && _clock() - _openedAt >= _neutralReopenAfter)
        {
            ReopenNeutral(link);
            return MinRetryMs;
        }

        switch (link.Read(_buffer, ReadTimeoutMs, out int count, out int error))
        {
            case HidReadResult.Report:
                Handle(_buffer.AsSpan(0, count), link);
                return 0;
            case HidReadResult.Timeout:
                // Virtual pads only report on change, so silence is not a disconnect.
                return 0;
            default:
                Drop(error);
                return NextRetry();
        }
    }

    /// <summary>Appends the pad state and the touch events that led to it as one consistent view.</summary>
    public void Poll(List<PadSnapshot> pads, List<HidTouchEvent> events)
    {
        lock (_gate)
        {
            events.AddRange(_events);
            _events.Clear();
            if (_latest != null)
            {
                var pad = _latest.Clone();
                // Liveness for the stale rule: a silent pad with an open handle is idle, not gone.
                pad.LinkAlive = _link != null;
                pads.Add(pad);
            }
        }
    }

    public void Close()
    {
        IHidLink? link;
        lock (_gate)
        {
            link = _link;
            _link = null;
            ReleasePad();
        }
        link?.Dispose();
    }

    void Attach(IHidLink link)
    {
        _buffer = new byte[link.InputReportLength];
        _openedAt = _clock();
        _reports = 0;
        _sawInput = false;
        _sawInputVolatile = false;
        _loggedParseError = false;
        lock (_gate) _link = link;
        if (!_quiet) _log($"hid: {(_lost ? "reopened" : "attached")} {link.Name} pid=0x{link.ProductId:X4} reportLen={link.InputReportLength} transport={link.Transport}{(link.TransportConfirmed ? "" : " (inferred)")} mac={(link.Mac == null ? "unknown" : "yes")}");
    }

    /// <summary>Soft reopen: the pad keeps its last snapshot (and seat); only the handle is replaced.</summary>
    void ReopenNeutral(IHidLink link)
    {
        _log($"hid: link delivered {_reports} reports but no input in {_clock() - _openedAt:F1}s, reopening (next check {Math.Min(_neutralReopenAfter * 2, MaxNeutralReopenSeconds):F0}s)");
        _neutralReopenAfter = Math.Min(_neutralReopenAfter * 2, MaxNeutralReopenSeconds);
        lock (_gate)
        {
            _link = null;
            _events.Clear();
        }
        link.Dispose();
        _lost = true;
        _settleUntil = _clock() + _settleSeconds;
    }

    void Drop(int error)
    {
        _settleUntil = _clock() + _settleSeconds;
        if (!_quiet) _log($"hid: lost link err={error} after {_clock() - _openedAt:F1}s reports={_reports} input={(_sawInput ? "yes" : "none")}, reopening");
        _lost = true;
        // A pad that keeps dying before its first report would otherwise log on every retry.
        _quiet = _reports == 0;
        Close();
    }

    int NextRetry()
    {
        int wait = _retryMs;
        _retryMs = Math.Min(_retryMs * 2, MaxRetryMs);
        return wait;
    }

    void Handle(ReadOnlySpan<byte> report, IHidLink link)
    {
        double now = _clock();
        _quiet = false;
        if (_reports++ == 0)
            _log($"hid: first report len={report.Length} bytes={Convert.ToHexString(report[..Math.Min(report.Length, 16)])}");

        if (!DualSenseReportParser.TryParse(report, now, out var pad, out var touches))
        {
            if (!_loggedParseError)
            {
                _loggedParseError = true;
                _log($"hid: parse failed len={report.Length} id=0x{(report.Length > 0 ? report[0] : 0):X2}");
            }
            return;
        }

        _retryMs = MinRetryMs;
        pad.Id = Path;
        pad.Name = link.Name;
        pad.IsDualSenseEdge = link.ProductId == DualSenseReportParser.ProductDualSenseEdge;
        pad.LastReportAt = now;
        pad.Mac = link.Mac;
        pad.Transport = link.Transport;
        pad.TransportConfirmed = link.TransportConfirmed;
        if ((pad.ButtonMask & (PadButtons.LeftPaddle | PadButtons.RightPaddle | PadButtons.Fn)) != 0) _sawEdgeBits = true;
        if (pad.Touch0.Active || pad.Touch1.Active) _sawTouch = true;
        pad.SawEdgeBits = _sawEdgeBits;
        pad.SawTouch = _sawTouch;
        if (!_sawInput && pad.HasInput)
        {
            _sawInput = true;
            _sawInputVolatile = true;
            _neutralReopenAfter = _neutralReopenBase;
            _log($"hid: first input {now - _openedAt:F1}s after open");
        }
        pad.Used = _sawInput;

        lock (_gate)
        {
            _latest = pad;
            foreach (var t in touches) RecordTouch(t);
        }
    }

    void RecordTouch(HidTouchEvent t)
    {
        ref var last = ref _contacts[t.Slot];
        bool changed = t.Active != last.Active
            || (t.Active && (t.TouchId != last.TouchId || t.X != last.X || t.Y != last.Y));
        if (!changed) return;
        if (_events.Count >= MaxQueuedEvents) _events.RemoveAt(0);
        _events.Add(new HidTouchEvent(t.Slot, t.Active, t.TouchId, t.X, t.Y, t.Time, Path));
        last = new TouchContact { Active = t.Active, TouchId = t.TouchId, X = t.X, Y = t.Y };
    }

    void ReleasePad()
    {
        _latest = null;
        _events.Clear();
        Array.Clear(_contacts);
    }
}
