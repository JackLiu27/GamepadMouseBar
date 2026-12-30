using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// DS5Dongle / wired DualSense audio on Windows. HD haptics pulses go to channels 3/4 of the
/// controller's OWN render endpoint through WASAPI shared mode (channels 1/2 stay silent). The
/// default playback / recording device is never touched, and nothing is ever recorded: Voice Typing
/// (Win+H) uses whatever input Windows is set to.
/// Pairing a pad with an endpoint: one wired-class pad and one controller endpoint bind 1:1;
/// several of each stay unpaired (🧪 container-id pairing is the next step once hardware is here).
/// All COM / audio work runs on its own worker thread, never on the cursor thread.
/// </summary>
internal sealed class ControllerAudioWindows : IDisposable
{
    public sealed record Endpoint(string Id, string Name, int Channels, int SampleRate);

    readonly ActionWorker _worker = new("GMB-Audio");
    readonly object _gate = new();
    List<Endpoint> _render = new();
    List<string> _captureNames = new();
    string? _pairedPad;
    Endpoint? _pairedEndpoint;
    Renderer? _renderer;              // worker thread only
    double _lastScan = -100;
    bool _rendererReady;
    bool _openPending;
    /// <summary>Open / recovery failures retry with backoff instead of disabling HD haptics for good.</summary>
    readonly HapticsRetryBackoff _backoff = new();
    readonly HapticsRateGate _recoveryGate = new(HapticsOutputHealth.RecoveryInterval);   // worker
    double _levelCheckedAt = -100;    // worker
    int _openGeneration;
    readonly System.Threading.Timer _livenessTimer;
    int _livenessSerial;
    FeedbackIntent _livenessIntent;

    public ControllerAudioWindows()
    {
        _livenessTimer = new System.Threading.Timer(_ => _worker.Post("hd haptics check", CheckLiveness), null,
            System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
    }

    /// <summary>Bumped on every successful (re)open: the engine re-asserts audio-haptics mode.</summary>
    public int OpenGeneration => Volatile.Read(ref _openGeneration);

    /// <summary>Cursor thread: keep the endpoint list fresh (scanned on the worker every few seconds).</summary>
    public void Refresh(IReadOnlyList<string> wiredPads, double now)
    {
        bool reopen = false;
        lock (_gate)
        {
            string? next = wiredPads.Count == 1 ? wiredPads[0] : null;
            if (next != _pairedPad)
            {
                _pairedPad = next;
                Logger.Write("audio: wired-class pads=" + wiredPads.Count + (next != null ? ", pairing " + next : ", no 1:1 pairing"));
            }
            // A failed output retries as soon as its backoff allows, not only at the next scan.
            if (!_rendererReady && !_openPending && _backoff.Failures > 0 && _pairedEndpoint != null && _backoff.CanAttempt(now))
                reopen = _openPending = true;
        }
        if (reopen) _worker.Post("audio reopen", TryOpen);
        if (now - _lastScan < 5) return;
        _lastScan = now;
        _worker.Post("audio scan", Scan);
    }

    public bool HapticsReady(string padId)
    {
        lock (_gate)
            return _rendererReady && _pairedPad == padId && _pairedEndpoint is { } e && HapticWaveform.HapticChannels(e.Channels) != null;
    }

    public bool MicAvailable(string padId)
    {
        lock (_gate) return _pairedPad == padId && _captureNames.Count == 1;
    }

    /// <summary>Explicit recovery: clears the failure backoff so the output reopens right away.</summary>
    public void RequestRecovery(string source)
    {
        lock (_gate)
        {
            if (_backoff.Failures > 0) Logger.Write("audio: HD haptics recovery requested (" + source + "); backoff cleared");
            _backoff.Succeeded();
        }
        _lastScan = -100;
    }

    /// <summary>Any thread. Returns false when the pad has no usable HD haptics output.</summary>
    public bool Play(FeedbackIntent intent, string padId)
    {
        if (!HapticsReady(padId)) return false;
        _worker.Post("hd haptics", () => PlayOnWorker(intent));
        return true;
    }

    void PlayOnWorker(FeedbackIntent intent)
    {
        if (_renderer == null) return;
        double now = Native.NowSeconds();
        try
        {
            // Watchdog before the pulse: endpoint invalidated, or the last pulse never drained.
            if (HapticsOutputHealth.Fault(_renderer.Probe(now)) is HapticsOutputFault fault && !Recover(fault, now, null)) return;
            CheckLevels(now, force: false);
            QueueAndWatch(intent, now);
        }
        catch (Exception ex)
        {
            if (!Recover(FaultFor(ex), now, ex.Message)) return;
            try { QueueAndWatch(intent, now); }
            catch (Exception ex2) { Fail(now, "replay after recovery: " + ex2.Message); }
        }
    }

    void QueueAndWatch(FeedbackIntent intent, double now)
    {
        if (_renderer == null) return;
        _livenessSerial = _renderer.Play(intent, now);
        _livenessIntent = intent;
        _livenessTimer.Change((int)((HapticsOutputHealth.StallWindow + 0.05) * 1000), System.Threading.Timeout.Infinite);
    }

    /// <summary>Worker: shortly after a pulse the buffer must have drained. If not, reopen and replay.</summary>
    void CheckLiveness()
    {
        if (_renderer == null || _renderer.Serial != _livenessSerial) return;
        double now = Native.NowSeconds();
        try
        {
            if (HapticsOutputHealth.Fault(_renderer.Probe(now)) is not HapticsOutputFault fault) return;
            if (Recover(fault, now, null)) QueueAndWatch(_livenessIntent, now);
        }
        catch (Exception ex)
        {
            if (Recover(FaultFor(ex), now, ex.Message))
            {
                try { QueueAndWatch(_livenessIntent, now); }
                catch (Exception ex2) { Fail(now, "replay after recovery: " + ex2.Message); }
            }
        }
    }

    static HapticsOutputFault FaultFor(Exception ex) =>
        ex.HResult == AudclntEDeviceInvalidated ? HapticsOutputFault.Invalidated : HapticsOutputFault.StartFailed;

    /// <summary>Worker: tears the stream down and reopens it cleanly. One log line per recovery (rate-limited).</summary>
    bool Recover(HapticsOutputFault fault, double now, string? detail)
    {
        string what = fault.ToString() + (detail != null ? " (" + detail + ")" : "");
        if (!_recoveryGate.Allow(now, out int suppressed))
        {
            // Recovered < 2 s ago: an unusable stream falls back to rumble until the backoff retry.
            if (fault is HapticsOutputFault.Invalidated or HapticsOutputFault.DeviceGone or HapticsOutputFault.StartFailed)
                Fail(now, what);
            return false;
        }
        string extra = suppressed > 0 ? " (+" + suppressed + " suppressed)" : "";
        Endpoint? e;
        lock (_gate) e = _pairedEndpoint;
        _renderer?.Dispose();
        _renderer = null;
        if (e == null)
        {
            lock (_gate) _rendererReady = false;
            return false;
        }
        try
        {
            _renderer = Renderer.Open(e);
            Interlocked.Increment(ref _openGeneration);
            lock (_gate) { _backoff.Succeeded(); _rendererReady = true; }
            Logger.Write("audio: HD haptics recovery on " + e.Name + ": " + what + " -> reopened" + extra);
            CheckLevels(now, force: true);
            return true;
        }
        catch (Exception ex)
        {
            _renderer = null;
            double delay;
            lock (_gate) { _rendererReady = false; delay = _backoff.Failed(now); }
            Logger.Write("audio: HD haptics recovery on " + e.Name + ": " + what + " -> reopen failed: " + ex.Message + ", retry in " + delay.ToString("0") + " s" + extra);
            return false;
        }
    }

    void Fail(double now, string why)
    {
        _renderer?.Dispose();
        _renderer = null;
        double delay;
        lock (_gate) { _rendererReady = false; delay = _backoff.Failed(now); }
        Logger.Write("audio: HD haptics failed, rumble fallback, retry in " + delay.ToString("0") + " s: " + why);
    }

    /// <summary>Worker: the controller's own endpoint muted / at zero volume -> unmute, lift volume, log.</summary>
    void CheckLevels(double now, bool force)
    {
        if (_renderer == null) return;
        if (!force && now - _levelCheckedAt < HapticsOutputHealth.LevelCheckInterval) return;
        _levelCheckedAt = now;
        try
        {
            var (muted, volume) = _renderer.ReadLevel();
            if (!HapticsOutputHealth.LevelNeedsRestore(muted, volume)) return;
            bool ok = _renderer.RestoreLevel(HapticsOutputHealth.RestoreVolume);
            Logger.Write("audio: controller endpoint was muted=" + (muted?.ToString() ?? "-") + " volume=" + (volume?.ToString("0.00") ?? "-")
                + "; restored=" + ok + " (unmute, volume " + HapticsOutputHealth.RestoreVolume + ")");
        }
        catch (Exception ex) { Logger.Write("audio: endpoint level check failed: " + ex.Message); }
    }

    void TryOpen()
    {
        double now = Native.NowSeconds();
        Endpoint? e;
        lock (_gate) { e = _pairedEndpoint; _openPending = false; }
        if (e == null) return;
        try
        {
            if (_renderer == null || _renderer.EndpointId != e.Id || _renderer.Channels != e.Channels)
            {
                _renderer?.Dispose();
                _renderer = null;
                _renderer = Renderer.Open(e);
                Interlocked.Increment(ref _openGeneration);
                Logger.Write("audio: HD haptics output open on " + e.Name + " (" + _renderer.Channels + " ch @ " + _renderer.SampleRate + " Hz, haptics on channels 3/4)");
                CheckLevels(now, force: true);
            }
            lock (_gate) { _rendererReady = true; _backoff.Succeeded(); }
        }
        catch (Exception ex)
        {
            Fail(now, "open: " + ex.Message);
        }
    }

    void Scan()
    {
        try
        {
            var render = Enumerate(EDataFlow.Render).Where(e => ControllerAudio.IsController(e.Name)).ToList();
            var capture = Enumerate(EDataFlow.Capture).Where(e => ControllerAudio.IsController(e.Name)).Select(e => e.Name).ToList();
            bool shouldOpen;
            double now = Native.NowSeconds();
            lock (_gate)
            {
                bool changed = render.Count != _render.Count || render.Zip(_render).Any(p => p.First.Id != p.Second.Id || p.First.Channels != p.Second.Channels);
                _render = render;
                _captureNames = capture;
                _pairedEndpoint = render.Count == 1 ? render[0] : null;
                if (changed)
                {
                    _backoff.Succeeded();
                    _rendererReady = false;
                    foreach (var e in render) Logger.Write("audio: controller endpoint " + e.Name + " ch=" + e.Channels + " rate=" + e.SampleRate);
                    if (render.Count > 1) Logger.Write("audio: several controller endpoints; HD haptics stays off until pairing is unambiguous");
                }
                shouldOpen = _pairedEndpoint != null && !_rendererReady && _backoff.CanAttempt(now);
            }
            if (shouldOpen) TryOpen();
        }
        catch (Exception ex)
        {
            Logger.Write("audio: endpoint scan failed: " + ex.Message);
        }
    }

    static List<Endpoint> Enumerate(EDataFlow flow)
    {
        var result = new List<Endpoint>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, DeviceStateActive, out var collection));
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) != 0) continue;
                try
                {
                    device.GetId(out string id);
                    string name = FriendlyName(device);
                    int channels = 0, rate = 0;
                    if (flow == EDataFlow.Render) (channels, rate) = MixFormat(device);
                    result.Add(new Endpoint(id, name, channels, rate));
                }
                finally { Marshal.ReleaseComObject(device); }
            }
            Marshal.ReleaseComObject(collection);
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return result;
    }

    static string FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(StgmRead, out var store) != 0) return "";
        try
        {
            var key = PkeyDeviceFriendlyName;
            if (store.GetValue(ref key, out var value) != 0) return "";
            try { return value.vt == VtLpwstr ? Marshal.PtrToStringUni(value.pointer) ?? "" : ""; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    static (int Channels, int Rate) MixFormat(IMMDevice device)
    {
        var iid = typeof(IAudioClient).GUID;
        if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out object o) != 0) return (0, 0);
        var client = (IAudioClient)o;
        try
        {
            if (client.GetMixFormat(out IntPtr fmt) != 0) return (0, 0);
            try
            {
                var wf = Marshal.PtrToStructure<WaveFormatEx>(fmt);
                return (wf.nChannels, (int)wf.nSamplesPerSec);
            }
            finally { Marshal.FreeCoTaskMem(fmt); }
        }
        finally { Marshal.ReleaseComObject(client); }
    }

    public void Dispose()
    {
        _livenessTimer.Dispose();
        _worker.Post("audio close", () => { _renderer?.Dispose(); _renderer = null; });
        _worker.Dispose();
    }

    /// <summary>Shared-mode WASAPI stream on one endpoint. Worker thread only.</summary>
    sealed class Renderer : IDisposable
    {
        public string EndpointId { get; }
        public int Channels { get; }
        public int SampleRate { get; }
        /// <summary>Serial of the last queued pulse (liveness watchdog).</summary>
        public int Serial { get; private set; }
        readonly IAudioClient _client;
        readonly IAudioRenderClient _render;
        readonly IAudioEndpointVolume? _volume;
        readonly bool _float;
        readonly int _bytesPerSample;
        readonly uint _bufferFrames;
        bool _started;
        uint _queuedFrames;
        double _queuedAt;

        Renderer(string id, IAudioClient client, IAudioRenderClient render, IAudioEndpointVolume? volume, int channels, int rate, bool isFloat, int bytesPerSample, uint frames)
        {
            EndpointId = id; _client = client; _render = render; _volume = volume; Channels = channels; SampleRate = rate;
            _float = isFloat; _bytesPerSample = bytesPerSample; _bufferFrames = frames;
        }

        public static Renderer Open(Endpoint e)
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                Marshal.ThrowExceptionForHR(enumerator.GetDevice(e.Id, out var device));
                try
                {
                    var iid = typeof(IAudioClient).GUID;
                    Marshal.ThrowExceptionForHR(device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out object o));
                    var client = (IAudioClient)o;
                    IAudioEndpointVolume? volume = null;
                    var vid = typeof(IAudioEndpointVolume).GUID;
                    if (device.Activate(ref vid, ClsctxAll, IntPtr.Zero, out object v) == 0) volume = v as IAudioEndpointVolume;
                    try
                    {
                        Marshal.ThrowExceptionForHR(client.GetMixFormat(out IntPtr fmt));
                        try
                        {
                            var wf = Marshal.PtrToStructure<WaveFormatEx>(fmt);
                            bool isFloat = wf.wFormatTag == WaveFormatIeeeFloat
                                || (wf.wFormatTag == WaveFormatExtensible && Marshal.PtrToStructure<WaveFormatExtensibleTail>(fmt + Marshal.SizeOf<WaveFormatEx>()).SubFormat == KsDataFormatSubtypeIeeeFloat);
                            if (wf.nChannels < 4) throw new InvalidOperationException("endpoint has " + wf.nChannels + " channels");
                            if (!isFloat && wf.wBitsPerSample != 16) throw new InvalidOperationException("unsupported mix format " + wf.wBitsPerSample + " bit");
                            const long hundredMs = 1_000_000;   // REFERENCE_TIME units (100 ns)
                            Marshal.ThrowExceptionForHR(client.Initialize(AudclntSharemodeShared, 0, hundredMs, 0, fmt, IntPtr.Zero));
                            Marshal.ThrowExceptionForHR(client.GetBufferSize(out uint frames));
                            var rid = typeof(IAudioRenderClient).GUID;
                            Marshal.ThrowExceptionForHR(client.GetService(ref rid, out object r));
                            return new Renderer(e.Id, client, (IAudioRenderClient)r, volume, wf.nChannels, (int)wf.nSamplesPerSec, isFloat, wf.wBitsPerSample / 8, frames);
                        }
                        finally { Marshal.FreeCoTaskMem(fmt); }
                    }
                    catch
                    {
                        Marshal.ReleaseComObject(client);
                        if (volume != null) Marshal.ReleaseComObject(volume);
                        throw;
                    }
                }
                finally { Marshal.ReleaseComObject(device); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }

        /// <summary>Health relative to the last queued pulse: invalidated endpoint, or a buffer that never drained.</summary>
        public HapticsOutputProbe Probe(double now)
        {
            if (!_started || _queuedFrames == 0) return new HapticsOutputProbe(ClaimedRunning: false);
            int hr = _client.GetCurrentPadding(out uint padding);
            if (hr == AudclntEDeviceInvalidated) return new HapticsOutputProbe(DeviceAlive: false);
            Marshal.ThrowExceptionForHR(hr);
            ulong consumed = padding >= _queuedFrames ? 0 : _queuedFrames - padding;
            return new HapticsOutputProbe(ClaimedRunning: true, ProgressAtQueue: 0, ProgressNow: consumed, Elapsed: now - _queuedAt);
        }

        /// <summary>Latest wins: drops what is still queued, then writes the new pulse. Returns its serial.</summary>
        public int Play(FeedbackIntent intent, double now)
        {
            var mono = HapticWaveform.Synthesize(intent, SampleRate);
            var frames = HapticWaveform.Interleave(mono, Channels, HapticWaveform.HapticChannels(Channels)!);
            if (_started)
            {
                Marshal.ThrowExceptionForHR(_client.Stop());
                Marshal.ThrowExceptionForHR(_client.Reset());
                _started = false;
            }
            Serial++;
            _queuedFrames = 0;
            uint count = (uint)Math.Min(mono.Length, (int)_bufferFrames);
            if (count == 0) return Serial;
            Marshal.ThrowExceptionForHR(_render.GetBuffer(count, out IntPtr data));
            int samples = (int)count * Channels;
            if (_float) Marshal.Copy(frames, 0, data, samples);
            else
            {
                var pcm = new short[samples];
                for (int i = 0; i < samples; i++) pcm[i] = (short)Math.Clamp((int)(frames[i] * 32767), -32767, 32767);
                Marshal.Copy(pcm, 0, data, samples);
            }
            Marshal.ThrowExceptionForHR(_render.ReleaseBuffer(count, 0));
            Marshal.ThrowExceptionForHR(_client.Start());
            _started = true;
            _queuedFrames = count;
            _queuedAt = now;
            return Serial;
        }

        /// <summary>Endpoint mute and the lowest of master / haptic channel 3-4 volume scalars; null when unavailable.</summary>
        public (bool? Muted, double? Volume) ReadLevel()
        {
            if (_volume == null) return (null, null);
            bool? muted = _volume.GetMute(out bool m) == 0 ? m : null;
            double? volume = null;
            if (_volume.GetMasterVolumeLevelScalar(out float master) == 0) volume = master;
            if (_volume.GetChannelCount(out uint n) == 0)
                for (uint ch = 2; ch < Math.Min(n, 4u); ch++)
                    if (_volume.GetChannelVolumeLevelScalar(ch, out float c) == 0) volume = Math.Min(volume ?? 1, c);
            return (muted, volume);
        }

        /// <summary>Unmutes, lifts a zero master to <paramref name="volume"/> and zero haptic channels to unity.</summary>
        public bool RestoreLevel(double volume)
        {
            if (_volume == null) return false;
            var ctx = Guid.Empty;
            bool ok = true;
            if (_volume.GetMute(out bool m) == 0 && m) ok &= _volume.SetMute(false, ref ctx) == 0;
            if (_volume.GetMasterVolumeLevelScalar(out float master) == 0 && master <= 0.001f)
                ok &= _volume.SetMasterVolumeLevelScalar((float)volume, ref ctx) == 0;
            if (_volume.GetChannelCount(out uint n) == 0)
                for (uint ch = 2; ch < Math.Min(n, 4u); ch++)
                    if (_volume.GetChannelVolumeLevelScalar(ch, out float c) == 0 && c <= 0.001f)
                        ok &= _volume.SetChannelVolumeLevelScalar(ch, 1f, ref ctx) == 0;
            return ok;
        }

        public void Dispose()
        {
            try { if (_started) _client.Stop(); } catch { }
            try { Marshal.ReleaseComObject(_render); } catch { }
            try { Marshal.ReleaseComObject(_client); } catch { }
            try { if (_volume != null) Marshal.ReleaseComObject(_volume); } catch { }
        }
    }

    // ---- WASAPI / MMDevice interop (shared mode only) ----

    const uint DeviceStateActive = 0x1;
    const uint StgmRead = 0;
    const uint ClsctxAll = 0x17;
    const int AudclntSharemodeShared = 0;
    const ushort VtLpwstr = 31;
    const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    const ushort WaveFormatIeeeFloat = 3;
    const ushort WaveFormatExtensible = 0xFFFE;
    static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    enum EDataFlow { Render = 0, Capture = 1 }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public PropertyKey(Guid f, uint p) { fmtid = f; pid = p; }
    }

    [StructLayout(LayoutKind.Explicit)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
        [FieldOffset(8)] public long padding;
        [FieldOffset(16)] public long padding2;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WaveFormatExtensibleTail
    {
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant pvar);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    /// <summary>Endpoint volume (vtable order up to GetMute; nothing later is called).</summary>
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint flags);
    }
}
