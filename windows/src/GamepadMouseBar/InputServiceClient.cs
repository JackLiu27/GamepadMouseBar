using System.Runtime.InteropServices;
using GamepadMouseBar.Core;
using Microsoft.Win32.SafeHandles;

namespace GamepadMouseBar;

/// <summary>
/// Client end of \\.\pipe\GamepadMouseBarInputService. Overlapped I/O with short timeouts, so the
/// cursor thread is never held for long by a stuck or missing worker. Not thread-safe: InputInjector
/// serialises every call. Refuses a pipe whose owner is not SYSTEM (a squatter while the service is
/// stopped) and a server in another session, and opens it at SECURITY_IDENTIFICATION only.
/// </summary>
internal sealed class InputServiceClient : IDisposable
{
    const uint BusyWaitMs = 20, WriteTimeoutMs = 50, ReadTimeoutMs = 100;

    SafeFileHandle? _pipe;
    readonly IntPtr _event;
    readonly IntPtr _overlapped;
    readonly IntPtr _buffer;
    readonly byte[] _managed = new byte[InputServiceProtocol.MaxRequestSize];
    readonly uint _session = SvcNative.CurrentSessionId();
    uint _seq;
    bool _disposed;

    public InputServiceClient()
    {
        _event = SvcNative.CreateEventW(IntPtr.Zero, true, false, null);
        _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        _buffer = Marshal.AllocHGlobal(InputServiceProtocol.MaxRequestSize);
    }

    public bool Connected => _pipe != null;
    public const string NotRunningMessage = "service not running";

    /// <summary>Not-installed / not-running errors: expected, and quiet in the log.</summary>
    public static bool IsNotRunning(int err) => err == SvcNative.ERROR_FILE_NOT_FOUND;

    public bool TryConnect(out string error, out int win32Error)
    {
        error = "";
        win32Error = 0;
        if (_pipe != null) return true;
        if (_disposed || _event == IntPtr.Zero) { error = "client unavailable"; return false; }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var h = SvcNative.CreateFileW(InputServiceNames.PipePath, InputPipeSecurity.ClientAccess, 0, IntPtr.Zero, SvcNative.OPEN_EXISTING,
                SvcNative.FILE_FLAG_OVERLAPPED | SvcNative.SECURITY_SQOS_PRESENT | SvcNative.SECURITY_IDENTIFICATION, IntPtr.Zero);
            if (h.IsInvalid)
            {
                win32Error = Marshal.GetLastWin32Error();
                h.Dispose();
                if (win32Error == SvcNative.ERROR_PIPE_BUSY && attempt == 0 && SvcNative.WaitNamedPipeW(InputServiceNames.PipePath, BusyWaitMs)) continue;
                error = IsNotRunning(win32Error) ? NotRunningMessage : "connect err=" + win32Error;
                return false;
            }
            if (!OwnerIsSystem(h))
            {
                h.Dispose();
                error = "pipe is not owned by SYSTEM; refusing";
                win32Error = SvcNative.ERROR_ACCESS_DENIED;
                return false;
            }
            if (SvcNative.GetNamedPipeServerSessionId(h, out uint serverSession) && serverSession != _session)
            {
                h.Dispose();
                error = "worker runs in session " + serverSession + ", we are in " + _session;
                win32Error = SvcNative.ERROR_ACCESS_DENIED;
                return false;
            }
            _pipe = h;
            return true;
        }
        error = "pipe busy";
        win32Error = SvcNative.ERROR_PIPE_BUSY;
        return false;
    }

    /// <summary>One request / response round trip. False (and disconnected) on any transport error.</summary>
    /// <param name="mayHaveBeenDelivered">On failure: the request was (at least partly) written, so the
    /// worker may already have injected it. Such a request must not be retried or sent locally again.</param>
    public bool TrySend(InputOp op, ReadOnlySpan<InputRecord> records, out InputResponse response, out string error, out bool mayHaveBeenDelivered)
    {
        response = default;
        mayHaveBeenDelivered = false;
        if (!TryConnect(out error, out _)) return false;
        uint seq = unchecked(++_seq);
        if (seq == 0) seq = ++_seq;
        int length = InputServiceProtocol.EncodeRequest(op, seq, records, _managed);
        Marshal.Copy(_managed, 0, _buffer, length);
        if (!Transfer(write: true, length, WriteTimeoutMs, out error, out int written))
        {
            mayHaveBeenDelivered = written > 0 || error.Contains("timed out", StringComparison.Ordinal);
            Close();
            return false;
        }
        if (!Transfer(write: false, InputServiceProtocol.ResponseSize, ReadTimeoutMs, out error, out _))
        {
            mayHaveBeenDelivered = true;
            Close();
            return false;
        }
        Marshal.Copy(_buffer, _managed, 0, InputServiceProtocol.ResponseSize);
        if (!InputServiceProtocol.TryParseResponse(_managed.AsSpan(0, InputServiceProtocol.ResponseSize), seq, out response))
        {
            error = "malformed response";
            mayHaveBeenDelivered = true;
            Close();
            return false;
        }
        // The worker disconnects after rejecting a frame.
        if (response.Status is InputStatus.BadFrame or InputStatus.BadVersion or InputStatus.Forbidden) Close();
        return true;
    }

    /// <summary>
    /// Health probe (its own client and connection, never the injector's): one Ping, the 32-byte
    /// reply returned unparsed in <paramref name="reply"/> for <see cref="InputServiceProtocol.ClassifyPingReply"/>.
    /// Ping is op 2, which every service version accepts, so this can't trip an older service.
    /// </summary>
    public bool TryPingRaw(byte[] reply, out uint seq, out string error)
    {
        seq = 0;
        if (reply.Length < InputServiceProtocol.ResponseSize) throw new ArgumentException("buffer too small", nameof(reply));
        if (!TryConnect(out error, out _)) return false;
        seq = unchecked(++_seq);
        if (seq == 0) seq = ++_seq;
        int length = InputServiceProtocol.EncodeRequest(InputOp.Ping, seq, ReadOnlySpan<InputRecord>.Empty, _managed);
        Marshal.Copy(_managed, 0, _buffer, length);
        if (!Transfer(write: true, length, WriteTimeoutMs, out error, out _) ||
            !Transfer(write: false, InputServiceProtocol.ResponseSize, ReadTimeoutMs, out error, out _))
        {
            Close();
            return false;
        }
        Marshal.Copy(_buffer, reply, 0, InputServiceProtocol.ResponseSize);
        return true;
    }

    bool Transfer(bool write, int length, uint timeoutMs, out string error, out int done)
    {
        error = "";
        done = 0;
        while (done < length)
        {
            SvcNative.ResetEvent(_event);
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = _event }, _overlapped, false);
            IntPtr p = _buffer + done;
            uint n = (uint)(length - done);
            bool ok = write
                ? SvcNative.WriteFile(_pipe!, p, n, out _, _overlapped)
                : SvcNative.ReadFile(_pipe!, p, n, out _, _overlapped);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != SvcNative.ERROR_IO_PENDING)
                {
                    error = (write ? "write" : "read") + " err=" + err;
                    return false;
                }
            }
            if (SvcNative.WaitForSingleObject(_event, timeoutMs) != SvcNative.WAIT_OBJECT_0)
            {
                SvcNative.CancelIoEx(_pipe!, _overlapped);
                SvcNative.GetOverlappedResult(_pipe!, _overlapped, out _, true);
                error = (write ? "write" : "read") + " timed out after " + timeoutMs + " ms";
                return false;
            }
            if (!SvcNative.GetOverlappedResult(_pipe!, _overlapped, out uint transferred, false))
            {
                error = (write ? "write" : "read") + " err=" + Marshal.GetLastWin32Error();
                return false;
            }
            if (transferred == 0)
            {
                error = "pipe closed";
                return false;
            }
            done += (int)transferred;
        }
        return true;
    }

    static bool OwnerIsSystem(SafeHandle h)
    {
        int rc = SvcNative.GetSecurityInfo(h, SvcNative.SE_KERNEL_OBJECT, SvcNative.OWNER_SECURITY_INFORMATION,
            out IntPtr owner, out _, out _, out _, out IntPtr sd);
        if (rc != 0) return false;
        try { return owner != IntPtr.Zero && SvcNative.IsWellKnownSid(owner, SvcNative.WinLocalSystemSid); }
        finally { if (sd != IntPtr.Zero) SvcNative.LocalFree(sd); }
    }

    public void Close()
    {
        _pipe?.Dispose();
        _pipe = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        if (_event != IntPtr.Zero) SvcNative.CloseHandle(_event);
        Marshal.FreeHGlobal(_overlapped);
        Marshal.FreeHGlobal(_buffer);
    }
}
