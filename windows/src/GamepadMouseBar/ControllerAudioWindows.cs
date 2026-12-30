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
    Renderer? _renderer;
    double _lastScan = -100;
    bool _failed;
    bool _rendererReady;

    /// <summary>Cursor thread: keep the endpoint list fresh (scanned on the worker every few seconds).</summary>
    public void Refresh(IReadOnlyList<string> wiredPads, double now)
    {
        lock (_gate)
        {
            string? next = wiredPads.Count == 1 ? wiredPads[0] : null;
            if (next != _pairedPad)
            {
                _pairedPad = next;
                Logger.Write("audio: wired-class pads=" + wiredPads.Count + (next != null ? ", pairing " + next : ", no 1:1 pairing"));
            }
        }
        if (now - _lastScan < 5) return;
        _lastScan = now;
        _worker.Post("audio scan", Scan);
    }

    public bool HapticsReady(string padId)
    {
        lock (_gate)
            return !_failed && _rendererReady && _pairedPad == padId && _pairedEndpoint is { } e && HapticWaveform.HapticChannels(e.Channels) != null;
    }

    public bool MicAvailable(string padId)
    {
        lock (_gate) return _pairedPad == padId && _captureNames.Count == 1;
    }

    /// <summary>Any thread. Returns false when the pad has no usable HD haptics output.</summary>
    public bool Play(FeedbackIntent intent, string padId)
    {
        if (!HapticsReady(padId)) return false;
        _worker.Post("hd haptics", () =>
        {
            try
            {
                if (_renderer == null) return;
                _renderer.Play(intent);
            }
            catch (Exception ex)
            {
                lock (_gate) { _failed = true; _rendererReady = false; }
                _renderer?.Dispose();
                _renderer = null;
                Logger.Write("audio: HD haptics failed, falling back to rumble: " + ex.Message);
            }
        });
        return true;
    }

    void TryOpen()
    {
        try
        {
            Endpoint? e;
            lock (_gate) e = _pairedEndpoint;
            if (e == null) return;
            if (_renderer == null || _renderer.EndpointId != e.Id)
            {
                _renderer?.Dispose();
                _renderer = Renderer.Open(e);
                Logger.Write("audio: HD haptics output open on " + e.Name + " (" + _renderer.Channels + " ch @ " + _renderer.SampleRate + " Hz, haptics on channels 3/4)");
            }
            lock (_gate) _rendererReady = true;
        }
        catch (Exception ex)
        {
            lock (_gate) { _failed = true; _rendererReady = false; }
            _renderer?.Dispose();
            _renderer = null;
            Logger.Write("audio: HD haptics failed, falling back to rumble: " + ex.Message);
        }
    }

    void Scan()
    {
        try
        {
            var render = Enumerate(EDataFlow.Render).Where(e => ControllerAudio.IsController(e.Name)).ToList();
            var capture = Enumerate(EDataFlow.Capture).Where(e => ControllerAudio.IsController(e.Name)).Select(e => e.Name).ToList();
            bool shouldOpen;
            lock (_gate)
            {
                bool changed = render.Count != _render.Count || render.Zip(_render).Any(p => p.First.Id != p.Second.Id);
                _render = render;
                _captureNames = capture;
                _pairedEndpoint = render.Count == 1 ? render[0] : null;
                if (changed)
                {
                    _failed = false;
                    _rendererReady = false;
                    foreach (var e in render) Logger.Write("audio: controller endpoint " + e.Name + " ch=" + e.Channels + " rate=" + e.SampleRate);
                    if (render.Count > 1) Logger.Write("audio: several controller endpoints; HD haptics stays off until pairing is unambiguous");
                }
                shouldOpen = _pairedEndpoint != null && !_rendererReady && !_failed;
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
        _worker.Post("audio close", () => { _renderer?.Dispose(); _renderer = null; });
        _worker.Dispose();
    }

    /// <summary>Shared-mode WASAPI stream on one endpoint. Worker thread only.</summary>
    sealed class Renderer : IDisposable
    {
        public string EndpointId { get; }
        public int Channels { get; }
        public int SampleRate { get; }
        readonly IAudioClient _client;
        readonly IAudioRenderClient _render;
        readonly bool _float;
        readonly int _bytesPerSample;
        readonly uint _bufferFrames;
        bool _started;

        Renderer(string id, IAudioClient client, IAudioRenderClient render, int channels, int rate, bool isFloat, int bytesPerSample, uint frames)
        {
            EndpointId = id; _client = client; _render = render; Channels = channels; SampleRate = rate;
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
                        return new Renderer(e.Id, client, (IAudioRenderClient)r, wf.nChannels, (int)wf.nSamplesPerSec, isFloat, wf.wBitsPerSample / 8, frames);
                    }
                    finally { Marshal.FreeCoTaskMem(fmt); }
                }
                finally { Marshal.ReleaseComObject(device); }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }

        /// <summary>Latest wins: drops what is still queued, then writes the new pulse.</summary>
        public void Play(FeedbackIntent intent)
        {
            var mono = HapticWaveform.Synthesize(intent, SampleRate);
            var frames = HapticWaveform.Interleave(mono, Channels, HapticWaveform.HapticChannels(Channels)!);
            if (_started)
            {
                _client.Stop();
                _client.Reset();
                _started = false;
            }
            uint count = (uint)Math.Min(mono.Length, (int)_bufferFrames);
            if (count == 0) return;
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
        }

        public void Dispose()
        {
            try { if (_started) _client.Stop(); } catch { }
            Marshal.ReleaseComObject(_render);
            Marshal.ReleaseComObject(_client);
        }
    }

    // ---- WASAPI / MMDevice interop (shared mode only) ----

    const uint DeviceStateActive = 0x1;
    const uint StgmRead = 0;
    const uint ClsctxAll = 0x17;
    const int AudclntSharemodeShared = 0;
    const ushort VtLpwstr = 31;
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

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint flags);
    }
}
