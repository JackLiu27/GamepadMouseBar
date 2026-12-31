using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using GamepadMouseBar.Core;
using Microsoft.Win32.SafeHandles;

namespace GamepadMouseBar;

/// <summary>
/// <c>GamepadMouseBar.exe --input-worker</c>: started by the SYSTEM service in the active console
/// session (SYSTEM token, winsta0\default). Serves \\.\pipe\GamepadMouseBarInputService and replays
/// each validated SendInput request on whatever desktop currently receives input — Default, or the
/// Winlogon secure desktop (UAC prompt, lock screen) — like Sunshine's syncThreadDesktop. No tray,
/// no HUD, no HID, no audio, no single-instance mutex.
/// </summary>
internal static class InputWorker
{
    /// <summary>Pipe instances: one listening plus up to three connected clients.</summary>
    const int MaxInstances = 4;
    const int MaxClients = MaxInstances - 1;
    const uint PipeBufferBytes = 4096;

    static uint _session = WorkerSupervisorPolicy.NoSession;
    /// <summary>Our build id (BuildIdentity short id) once hashed; -1 until then. Ping replies carry it.</summary>
    static long _buildId = -1;
    static readonly SemaphoreSlim Slots = new(MaxClients, MaxClients);

    public static int Run(int? servicePid)
    {
        SvcNative.SetProcessDpiAwarenessContext(SvcNative.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            using var me = WindowsIdentity.GetCurrent();
            if (!me.IsSystem)
            {
                Logger.Write("input worker: refusing to run as " + me.Name + " (it is started by the " + InputServiceNames.ServiceName + " service as SYSTEM)");
                return 2;
            }
        }
        catch (Exception ex)
        {
            Logger.Write("input worker: identity check failed: " + ex.Message);
            return 2;
        }

        _session = SvcNative.CurrentSessionId();
        if (servicePid is int pid) WatchService(pid);
        else Logger.Write("input worker: no " + InputServiceArgs.ServicePidFlag + "; runs until killed");

        string? user = SessionUserSid(_session);
        string sddl = InputPipeSecurity.BuildSddl(user);
        if (!SvcNative.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SvcNative.SDDL_REVISION_1, out IntPtr sd, out _))
        {
            Logger.Write("input worker: bad pipe security descriptor err=" + Marshal.GetLastWin32Error() + " sddl=" + sddl);
            return 3;
        }
        // Lives as long as the process: every pipe instance is created with it.
        var sa = new SvcNative.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SvcNative.SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
        StartBuildIdentity();
        Logger.Write("input worker: started pid=" + Environment.ProcessId + " session=" + _session + " pipe user=" + (user ?? "(nobody logged on: SYSTEM / Administrators only)"));

        bool first = true;
        var retry = new RetryBackoff(0.2, 5);
        while (true)
        {
            // FIRST_PIPE_INSTANCE: if someone else already owns the name, fail instead of joining their pipe.
            uint openMode = SvcNative.PIPE_ACCESS_DUPLEX | (first ? SvcNative.FILE_FLAG_FIRST_PIPE_INSTANCE : 0);
            var pipe = SvcNative.CreateNamedPipeW(InputServiceNames.PipePath, openMode,
                SvcNative.PIPE_TYPE_BYTE | SvcNative.PIPE_READMODE_BYTE | SvcNative.PIPE_WAIT | SvcNative.PIPE_REJECT_REMOTE_CLIENTS,
                MaxInstances, PipeBufferBytes, PipeBufferBytes, 0, ref sa);
            if (pipe.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                pipe.Dispose();
                if (first && err == SvcNative.ERROR_ACCESS_DENIED)
                {
                    Logger.Write("input worker: pipe name is already in use by another process; exiting");
                    return 4;
                }
                double delay = retry.Fail(0);
                if (retry.Failures <= 3 || retry.Failures % 50 == 0)
                    Logger.Write("input worker: CreateNamedPipe failed err=" + err + " (failure " + retry.Failures + ")");
                Thread.Sleep(TimeSpan.FromSeconds(delay));
                continue;
            }
            first = false;
            retry.Reset();
            bool connected = SvcNative.ConnectNamedPipe(pipe, IntPtr.Zero) || Marshal.GetLastWin32Error() == SvcNative.ERROR_PIPE_CONNECTED;
            if (!connected)
            {
                pipe.Dispose();
                continue;
            }
            // Three clients served at most; a fourth waits here (connected, unserved) until one leaves.
            Slots.Wait();
            var serving = pipe;
            new Thread(() =>
            {
                try { Serve(serving); }
                catch (Exception ex) { Logger.Write("input worker: client failed: " + ex.Message); }
                finally
                {
                    serving.Dispose();
                    Slots.Release();
                }
            }) { IsBackground = true, Name = "GMB-InputPipe" }.Start();
        }
    }

    /// <summary>
    /// Hashes our own binaries (the same BuildIdentity the app computes) on a background thread, so the
    /// pipe is served at once; until it is done Ping replies say "revision 1, build id pending".
    /// </summary>
    static void StartBuildIdentity()
    {
        new Thread(() =>
        {
            try
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length == 0) return;
                string dir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
                bool single = BuildIdentity.IsSingleFileLayout(AppContext.BaseDirectory);
                var hash = BuildIdentity.Compute(new FileHashCache(), BuildIdentity.Files(dir, Path.GetFileName(exe), single));
                if (hash == null) { Logger.Write("input worker: build id unavailable (could not read own binaries)"); return; }
                Interlocked.Exchange(ref _buildId, BuildIdentity.ShortId(hash));
                Logger.Write("input worker: build " + AppBuild.InformationalVersion + " id=" + BuildIdentity.ShortHex(hash) + (single ? " (single-file)" : " (framework build)"));
            }
            catch (Exception ex) { Logger.Write("input worker: build id failed: " + ex.Message); }
        }) { IsBackground = true, Name = "GMB-BuildId", Priority = ThreadPriority.BelowNormal }.Start();
    }

    /// <summary>Exit as soon as the service process is gone (the job object also kills us).</summary>
    static void WatchService(int pid)
    {
        IntPtr h = SvcNative.OpenProcess(SvcNative.SYNCHRONIZE, false, (uint)pid);
        if (h == IntPtr.Zero)
        {
            Logger.Write("input worker: service process " + pid + " not found; exiting");
            Environment.Exit(5);
        }
        new Thread(() =>
        {
            SvcNative.WaitForSingleObject(h, SvcNative.INFINITE);
            Logger.Write("input worker: service process exited; exiting");
            Environment.Exit(0);
        }) { IsBackground = true, Name = "GMB-ServiceWatch" }.Start();
    }

    /// <summary>SID of the user logged on to the session, or null (logon screen: nobody yet).</summary>
    static string? SessionUserSid(uint session)
    {
        if (!SvcNative.WTSQueryUserToken(session, out IntPtr token)) return null;
        try
        {
            using var id = new WindowsIdentity(token);
            return id.User?.Value;
        }
        catch { return null; }
        finally { SvcNative.CloseHandle(token); }
    }

    static void Serve(SafePipeHandle pipe)
    {
        if (!SvcNative.GetNamedPipeClientSessionId(pipe, out uint clientSession) || clientSession != _session)
        {
            Logger.Write("input worker: rejected client from session " + clientSession + " (worker session " + _session + ")");
            return;
        }
        SvcNative.GetNamedPipeClientProcessId(pipe, out uint clientPid);
        Logger.Write("input worker: client connected pid=" + clientPid + " image=" + SvcNative.ProcessImagePath(clientPid));

        using var stream = new NamedPipeServerStream(PipeDirection.InOut, false, true, pipe);
        using var desktop = new DesktopSync();
        var header = new byte[InputServiceProtocol.HeaderSize];
        var payload = new byte[InputServiceProtocol.MaxBatch * InputServiceProtocol.RecordSize];
        var reply = new byte[InputServiceProtocol.ResponseSize];
        var records = new InputRecord[InputServiceProtocol.MaxBatch];
        var inputs = new Native.INPUT[InputServiceProtocol.MaxBatch];
        int inputSize = Marshal.SizeOf<Native.INPUT>();
        long requests = 0;

        while (true)
        {
            if (!ReadExact(stream, header, header.Length)) break;
            var e = InputServiceProtocol.TryParseHeader(header, out var h);
            if (e == FrameError.None && h.PayloadLength > 0 && !ReadExact(stream, payload, h.PayloadLength)) break;
            if (e == FrameError.None) e = InputServiceProtocol.TryParseRecords(payload.AsSpan(0, h.PayloadLength), h.Count, records);
            if (e != FrameError.None)
            {
                Logger.Write("input worker: bad frame from pid " + clientPid + ": " + e + "; disconnecting");
                InputServiceProtocol.EncodeResponse(new InputResponse(InputServiceProtocol.StatusFor(e), h.Seq, 0, 0, 0, 0, false, false), reply);
                TryWrite(stream, reply);
                break;
            }

            // Follow the input desktop before every request: Default <-> Winlogon (UAC / lock screen).
            desktop.Sync();
            int sent = 0, error = 0;
            if (h.Op == InputOp.SendInput)
            {
                for (int i = 0; i < h.Count; i++) inputs[i] = ToInput(records[i]);
                sent = (int)Native.SendInput((uint)h.Count, inputs, inputSize);
                if (sent == 0)
                {
                    error = Marshal.GetLastWin32Error();
                    // The desktop may have switched between the sync and SendInput: once more.
                    if (desktop.Sync(force: true))
                    {
                        sent = (int)Native.SendInput((uint)h.Count, inputs, inputSize);
                        error = sent == 0 ? Marshal.GetLastWin32Error() : 0;
                    }
                }
                else if (sent < h.Count) error = Marshal.GetLastWin32Error();
            }
            bool cursor = Native.GetCursorPos(out var pt);
            var status = h.Op == InputOp.Ping || sent == h.Count ? InputStatus.Ok
                : sent == 0 ? InputStatus.SendFailed : InputStatus.Partial;
            // Ping replies also carry revision + build id in bits an older client never reads (see
            // InputServiceProtocol); SendInput replies stay byte-identical to before.
            long id = h.Op == InputOp.Ping ? Interlocked.Read(ref _buildId) : -1;
            InputServiceProtocol.EncodeResponse(new InputResponse(status, h.Seq, sent, error, pt.X, pt.Y, cursor, desktop.OnSecureDesktop,
                h.Op == InputOp.Ping ? InputServiceProtocol.Revision : (byte)0, id >= 0, id >= 0 ? (uint)id : 0), reply);
            if (!TryWrite(stream, reply)) break;
            requests++;
        }
        Logger.Write("input worker: client pid=" + clientPid + " disconnected after " + requests + " requests");
    }

    static Native.INPUT ToInput(in InputRecord r) => r.Kind == InputKind.Keyboard
        ? new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = r.Vk, wScan = r.Scan, dwFlags = r.Flags } }
        }
        : new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dx = r.Dx, dy = r.Dy, mouseData = r.MouseData, dwFlags = r.Flags } }
        };

    static bool ReadExact(Stream s, byte[] buf, int count)
    {
        int done = 0;
        try
        {
            while (done < count)
            {
                int n = s.Read(buf, done, count - done);
                if (n <= 0) return false;
                done += n;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    static bool TryWrite(Stream s, byte[] buf)
    {
        try { s.Write(buf, 0, buf.Length); return true; }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// syncThreadDesktop: keeps the calling thread on the input desktop. Holds exactly one desktop
    /// handle (the current one); the previous one is closed after switching away from it. The thread
    /// must own no windows or hooks (SetThreadDesktop would fail), which holds for the pipe threads.
    /// </summary>
    sealed class DesktopSync : IDisposable
    {
        readonly IntPtr _original = GetThreadDesktop(GetCurrentThreadId());
        IntPtr _desk;
        string _name = "";
        int _openFailures;

        public bool OnSecureDesktop => _name.Length > 0 && !string.Equals(_name, "Default", StringComparison.OrdinalIgnoreCase);

        /// <summary>Returns true when the thread switched desktops.</summary>
        public bool Sync(bool force = false)
        {
            IntPtr d = SvcNative.OpenInputDesktop(0, false, SvcNative.GENERIC_ALL);
            if (d == IntPtr.Zero)
            {
                // E.g. mid-switch, or the session is disconnected: keep the current desktop.
                int err = Marshal.GetLastWin32Error();
                if (++_openFailures <= 3 || _openFailures % 1000 == 0)
                    Logger.Write("input worker: OpenInputDesktop failed err=" + err + " (" + _openFailures + ")");
                return false;
            }
            _openFailures = 0;
            string name = SvcNative.DesktopName(d);
            if (!force && _desk != IntPtr.Zero && name.Length > 0 && string.Equals(name, _name, StringComparison.OrdinalIgnoreCase))
            {
                SvcNative.CloseDesktop(d);
                return false;
            }
            if (!SvcNative.SetThreadDesktop(d))
            {
                Logger.Write("input worker: SetThreadDesktop(" + name + ") failed err=" + Marshal.GetLastWin32Error());
                SvcNative.CloseDesktop(d);
                return false;
            }
            IntPtr old = _desk;
            bool changed = !string.Equals(name, _name, StringComparison.OrdinalIgnoreCase);
            _desk = d;
            _name = name;
            if (old != IntPtr.Zero) SvcNative.CloseDesktop(old);
            if (changed) Logger.Write("input worker: input desktop -> " + (name.Length > 0 ? name : "?"));
            return true;
        }

        public void Dispose()
        {
            if (_desk == IntPtr.Zero) return;
            // A desktop in use by this thread can't be closed: go back to the original first.
            if (_original != IntPtr.Zero) SvcNative.SetThreadDesktop(_original);
            SvcNative.CloseDesktop(_desk);
            _desk = IntPtr.Zero;
        }

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetThreadDesktop(uint dwThreadId);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    }
}
