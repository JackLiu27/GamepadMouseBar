using System.Runtime.InteropServices;
using System.Security.Principal;
using GamepadMouseBar.Core;
using Microsoft.Win32.SafeHandles;

namespace GamepadMouseBar;

/// <summary>
/// Win32 glue for the single-instance protocol (decisions: <see cref="SingleInstancePolicy"/>).
/// Named kernel objects are created through CreateMutexW / CreateEventW with explicit security
/// descriptors, so an elevated and a standard instance of the same user can always see each other:
/// <list type="bullet">
/// <item>the mutex, the activate event and the marker are labelled Medium (no-write-up) and grant
/// the user full access — a standard instance can open what an elevated one created;</item>
/// <item>the yield event (only a standard instance creates it) grants access to SYSTEM and elevated
/// Administrators only — nothing but a genuinely elevated process can make it exit.</item>
/// </list>
/// The mutex is owned by the thread that acquired it (Main) and released by <see cref="Dispose"/> on
/// that same thread. Nothing here ever shows UI.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    const uint WaitObject0 = 0, WaitAbandoned = 0x80, WaitTimeout = 0x102;
    const int ErrorAlreadyExists = 183, ErrorAccessDenied = 5, ErrorFileNotFound = 2, ErrorInvalidHandle = 6;
    const uint Synchronize = 0x00100000, EventModifyState = 0x0002;

    readonly SafeWaitHandle? _mutex;
    bool _owned;
    readonly bool _elevated;
    SafeWaitHandle? _marker;
    RawWaitHandle? _activate;
    RawWaitHandle? _yield;
    readonly ManualResetEvent _stop = new(false);
    Thread? _listener;
    volatile bool _exiting;

    SingleInstance(SafeWaitHandle? mutex, bool owned, bool elevated)
    {
        _mutex = mutex;
        _owned = owned;
        _elevated = elevated;
    }

    /// <summary>Creates / opens the mutex. Never throws; <paramref name="instance"/> carries the handle
    /// (owned or not) for <see cref="WaitForOwnership"/> and <see cref="Dispose"/>.</summary>
    public static InstanceLockResult Acquire(bool elevated, out SingleInstance instance)
    {
        try
        {
            IntPtr h;
            int err;
            using (var sa = SecurityAttributes.Create(SharedSddl()))
            {
                h = CreateMutexW(sa.Pointer, true, SingleInstancePolicy.MutexName);
                err = Marshal.GetLastWin32Error();
                if (h == IntPtr.Zero && err != ErrorAccessDenied && sa.Pointer != IntPtr.Zero)
                {
                    // The descriptor (label) was refused: default security still beats no mutex.
                    Logger.Write("single instance: CreateMutex with descriptor failed err=" + err + ", retrying with default security");
                    h = CreateMutexW(IntPtr.Zero, true, SingleInstancePolicy.MutexName);
                    err = Marshal.GetLastWin32Error();
                }
            }
            if (h == IntPtr.Zero)
            {
                instance = new SingleInstance(null, false, elevated);
                if (err == ErrorAccessDenied) return InstanceLockResult.AccessDenied;
                Logger.Write("single instance: CreateMutex failed err=" + err);
                return InstanceLockResult.Failed;
            }
            var handle = new SafeWaitHandle(h, ownsHandle: true);
            if (err == ErrorAlreadyExists)
            {
                // A handle without ownership: someone else is running (or just exited, abandoned).
                instance = new SingleInstance(handle, false, elevated);
                return InstanceLockResult.AlreadyExists;
            }
            instance = new SingleInstance(handle, true, elevated);
            return InstanceLockResult.Acquired;
        }
        catch (Exception ex)
        {
            Logger.Write("single instance: mutex failed: " + ex.Message);
            instance = new SingleInstance(null, false, elevated);
            return InstanceLockResult.Failed;
        }
    }

    /// <summary>Waits (bounded) for the mutex to be released by the running instance.</summary>
    public YieldWaitResult WaitForOwnership(int timeoutMs)
    {
        if (_mutex == null || _mutex.IsInvalid) return YieldWaitResult.Failed;
        if (_owned) return YieldWaitResult.Acquired;
        try
        {
            uint r = WaitForSingleObject(_mutex, (uint)Math.Max(0, timeoutMs));
            switch (r)
            {
                case WaitObject0: _owned = true; return YieldWaitResult.Acquired;
                // The old owner died holding it: Windows hands it to us. Treat as acquired.
                case WaitAbandoned: _owned = true; return YieldWaitResult.Abandoned;
                case WaitTimeout: return YieldWaitResult.TimedOut;
                default:
                    Logger.Write("single instance: wait failed r=0x" + r.ToString("X") + " err=" + Marshal.GetLastWin32Error());
                    return YieldWaitResult.Failed;
            }
        }
        catch (Exception ex)
        {
            Logger.Write("single instance: wait failed: " + ex.Message);
            return YieldWaitResult.Failed;
        }
    }

    /// <summary>Reads the running instance's elevation from its marker, waiting up to
    /// <see cref="SingleInstancePolicy.PeerProbeMs"/> for an instance that is still starting.</summary>
    public static PeerElevation ProbePeer(bool lockHeld)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var peer = SingleInstancePolicy.PeerFromMarkers(Exists(SingleInstancePolicy.ElevatedMarkerName),
                Exists(SingleInstancePolicy.StandardMarkerName), lockHeld);
            if (!SingleInstancePolicy.ShouldProbeAgain(peer, (int)sw.ElapsedMilliseconds)) return peer;
            Thread.Sleep(SingleInstancePolicy.PeerProbeStepMs);
        }
    }

    /// <summary>Second instance: "show already running". False if the event is missing / not openable.</summary>
    public static bool SignalActivate() => Signal(SingleInstancePolicy.ActivateEventName);

    /// <summary>Elevated newcomer: "please exit". Only succeeds from an elevated administrator token.</summary>
    public static bool SignalYield() => Signal(SingleInstancePolicy.YieldEventName);

    /// <summary>Elevated newcomer: "I am waiting to take over" (dispose to withdraw). Null on failure,
    /// in which case the running instance will not yield — safe, it just keeps running.</summary>
    public static IDisposable? CreateYieldWaiter()
    {
        try
        {
            using var sa = SecurityAttributes.Create(SharedSddl());
            var h = CreateEvent(sa.Pointer, SingleInstancePolicy.YieldWaiterName, out int err);
            if (h == null) Logger.Write("single instance: yield waiter not created err=" + err);
            return h;
        }
        catch (Exception ex)
        {
            Logger.Write("single instance: yield waiter failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>The running instance: publish the events and the marker. Failures are logged; the
    /// app runs either way.</summary>
    public void Publish()
    {
        // Order matters: the events first, the marker last. A newcomer that sees our marker can rely
        // on the yield / activate events already being there.
        if (!_elevated)
        {
            try
            {
                using var sa = SecurityAttributes.Create(SingleInstancePolicy.YieldEventSddl);
                if (sa.Pointer == IntPtr.Zero) Logger.Write("single instance: no yield event (descriptor unavailable)");
                else _yield = Wrap(CreateEvent(sa.Pointer, SingleInstancePolicy.YieldEventName, out int yErr, fallback: false), yErr, "yield");
            }
            catch (Exception ex) { Logger.Write("single instance: yield event failed: " + ex.Message); }
        }
        try
        {
            using var sa = SecurityAttributes.Create(SharedSddl());
            _activate = Wrap(CreateEvent(sa.Pointer, SingleInstancePolicy.ActivateEventName, out int aErr), aErr, "activate");
            string markerName = _elevated ? SingleInstancePolicy.ElevatedMarkerName : SingleInstancePolicy.StandardMarkerName;
            _marker = CreateEvent(sa.Pointer, markerName, out int mErr);
            if (_marker == null) Logger.Write("single instance: marker not created err=" + mErr);
        }
        catch (Exception ex) { Logger.Write("single instance: publish failed: " + ex.Message); }
    }

    /// <summary>Listens on a background thread; <paramref name="onActivate"/> / <paramref name="onYield"/>
    /// run on that thread and must marshal UI work themselves.</summary>
    public void Listen(Action onActivate, Action onYield)
    {
        if (_activate == null && _yield == null) return;
        _listener = new Thread(() => ListenLoop(onActivate, onYield)) { IsBackground = true, Name = "GMB-Instance" };
        _listener.Start();
    }

    /// <summary>The app is shutting down for another reason: a late yield request is not honoured twice.</summary>
    public void MarkExiting() => _exiting = true;

    void ListenLoop(Action onActivate, Action onYield)
    {
        var handles = new List<WaitHandle> { _stop };
        if (_activate != null) handles.Add(_activate);
        if (_yield != null) handles.Add(_yield);
        var arr = handles.ToArray();
        var activateLog = new RateLimiter(5);
        while (true)
        {
            int i;
            try { i = WaitHandle.WaitAny(arr); }
            catch (Exception ex) { Logger.Write("single instance: listener failed: " + ex.Message); return; }
            if (i == 0) return;
            try
            {
                if (arr[i] == _activate)
                {
                    if (activateLog.TryAcquire(Native.NowSeconds(), out int suppressed))
                        Logger.Write("single instance: another launch detected, showing notice" + (suppressed > 0 ? " (+" + suppressed + ")" : ""));
                    onActivate();
                }
                else if (arr[i] == _yield)
                {
                    bool waiter = Exists(SingleInstancePolicy.YieldWaiterName);
                    if (!SingleInstancePolicy.ShouldHonorYield(_elevated, _exiting, waiter))
                    {
                        Logger.Write("single instance: yield request ignored (elevated=" + _elevated + " exiting=" + _exiting + " waiter=" + waiter + ")");
                        continue;
                    }
                    _exiting = true;
                    Logger.Write("single instance: an elevated instance asked us to yield; exiting");
                    onYield();
                    return;
                }
            }
            catch (Exception ex) { Logger.Write("single instance: listener callback failed: " + ex.Message); }
        }
    }

    /// <summary>Main thread (the mutex owner): stop listening, release and close everything.</summary>
    public void Dispose()
    {
        try { _stop.Set(); } catch { }
        if (_listener != null && Thread.CurrentThread != _listener) _listener.Join(1000);
        if (_owned && _mutex != null && !_mutex.IsInvalid)
        {
            try { ReleaseMutex(_mutex); } catch { }
            _owned = false;
        }
        try { _mutex?.Dispose(); } catch { }
        try { _marker?.Dispose(); } catch { }
        try { _activate?.Dispose(); } catch { }
        try { _yield?.Dispose(); } catch { }
    }

    // ---- helpers ----

    static string? SharedSddl()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            string? sid = id.User?.Value;
            return sid == null ? null : SingleInstancePolicy.SharedSddl(sid);
        }
        catch { return null; }
    }

    static RawWaitHandle? Wrap(SafeWaitHandle? h, int err, string what)
    {
        if (h == null) { Logger.Write("single instance: " + what + " event not created err=" + err); return null; }
        if (err == ErrorAlreadyExists) Logger.Write("single instance: " + what + " event already existed");
        return new RawWaitHandle(h);
    }

    /// <param name="fallback">Retry with default security if the descriptor is refused. Never for the
    /// yield event: without its admin-only DACL it must not exist at all (no yield then, both stay safe).</param>
    static SafeWaitHandle? CreateEvent(IntPtr sa, string name, out int error, bool fallback = true)
    {
        IntPtr h = CreateEventW(sa, false, false, name);
        error = Marshal.GetLastWin32Error();
        if (h == IntPtr.Zero && fallback && error != ErrorAccessDenied && sa != IntPtr.Zero)
        {
            h = CreateEventW(IntPtr.Zero, false, false, name);
            error = Marshal.GetLastWin32Error();
        }
        return h == IntPtr.Zero ? null : new SafeWaitHandle(h, ownsHandle: true);
    }

    static bool Exists(string name)
    {
        IntPtr h = OpenEventW(Synchronize, false, name);
        if (h != IntPtr.Zero) { CloseHandle(h); return true; }
        int err = Marshal.GetLastWin32Error();
        // Access denied: it exists, we just may not touch it. Not found / other type: no.
        return err == ErrorAccessDenied;
    }

    static bool Signal(string name)
    {
        try
        {
            IntPtr h = OpenEventW(EventModifyState, false, name);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Logger.Write("single instance: cannot open " + name + " err=" + err +
                    (err == ErrorFileNotFound ? " (not there)" : err == ErrorAccessDenied ? " (access denied)" : err == ErrorInvalidHandle ? " (name taken)" : ""));
                return false;
            }
            try { return SetEvent(h); }
            finally { CloseHandle(h); }
        }
        catch (Exception ex)
        {
            Logger.Write("single instance: signal " + name + " failed: " + ex.Message);
            return false;
        }
    }

    sealed class RawWaitHandle : WaitHandle
    {
        public RawWaitHandle(SafeWaitHandle h) { SafeWaitHandle = h; }
    }

    /// <summary>SECURITY_ATTRIBUTES from SDDL; a null / unparsable SDDL yields default security.</summary>
    sealed class SecurityAttributes : IDisposable
    {
        IntPtr _sd, _sa;
        public IntPtr Pointer => _sa;

        public static SecurityAttributes Create(string? sddl)
        {
            var r = new SecurityAttributes();
            if (sddl == null) return r;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out r._sd, IntPtr.Zero))
                {
                    Logger.Write("single instance: SDDL rejected err=" + Marshal.GetLastWin32Error() + ", using default security");
                    r._sd = IntPtr.Zero;
                    return r;
                }
                r._sa = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_ATTRIBUTES>());
                Marshal.StructureToPtr(new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = r._sd, bInheritHandle = 0 }, r._sa, false);
            }
            catch (Exception ex)
            {
                Logger.Write("single instance: security descriptor failed: " + ex.Message);
                r.Dispose();
                r = new SecurityAttributes();
            }
            return r;
        }

        public void Dispose()
        {
            if (_sa != IntPtr.Zero) { Marshal.FreeHGlobal(_sa); _sa = IntPtr.Zero; }
            if (_sd != IntPtr.Zero) { LocalFree(_sd); _sd = IntPtr.Zero; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReleaseMutex(SafeWaitHandle hMutex);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string lpName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenEventW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor, uint revision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr hMem);
}
