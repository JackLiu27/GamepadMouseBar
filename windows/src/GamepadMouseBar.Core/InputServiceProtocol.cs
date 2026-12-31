using System.Buffers.Binary;

namespace GamepadMouseBar.Core;

/// <summary>Names shared by the service, the worker, the installer and the client.</summary>
public static class InputServiceNames
{
    public const string ServiceName = "GamepadMouseBarInputService";
    public const string DisplayName = "GamepadMouseBar Input Service";
    public const string Description =
        "Optional. Lets GamepadMouseBar's Mouse Mode click the UAC secure desktop and the lock screen. " +
        "Idle unless GamepadMouseBar is in Mouse Mode and the normal input path is blocked.";
    /// <summary>Pipe name without the \\.\pipe\ prefix.</summary>
    public const string PipeName = "GamepadMouseBarInputService";
    public const string PipePath = @"\\.\pipe\" + PipeName;
}

/// <summary>One SendInput record: a MOUSEINPUT or KEYBDINPUT without time / dwExtraInfo (always 0).</summary>
public enum InputKind : byte { Mouse = 0, Keyboard = 1 }

public readonly record struct InputRecord(InputKind Kind, int Dx, int Dy, uint MouseData, uint Flags, ushort Vk = 0, ushort Scan = 0)
{
    public static InputRecord Mouse(int dx, int dy, uint data, uint flags) => new(InputKind.Mouse, dx, dy, data, flags);
    public static InputRecord Key(ushort vk, ushort scan, uint flags) => new(InputKind.Keyboard, 0, 0, 0, flags, vk, scan);
}

public enum InputOp : ushort
{
    /// <summary>SendInput the records in the frame, then report the cursor position.</summary>
    SendInput = 1,
    /// <summary>No input; reports the cursor position on the input desktop.</summary>
    Ping = 2,
}

public enum InputStatus : ushort
{
    Ok = 0,
    /// <summary>SendInput inserted fewer events than requested (Win32Error says why).</summary>
    Partial = 1,
    /// <summary>SendInput inserted nothing (blocked, or no input desktop).</summary>
    SendFailed = 2,
    BadFrame = 3,
    BadVersion = 4,
    Forbidden = 5,
}

public enum FrameError
{
    None,
    Truncated,
    BadMagic,
    BadVersion,
    BadOp,
    BadRecordSize,
    BadCount,
    BadKind,
    BadFlags,
    BadReserved,
}

public readonly record struct InputRequestHeader(InputOp Op, int Count, uint Seq)
{
    public int PayloadLength => Count * InputServiceProtocol.RecordSize;
}

/// <param name="Revision">Feature revision of the v1 frame format the server speaks (flags bits 8-15).
/// 0 = a service from before build identities (always 0 there: those bits were never set).</param>
/// <param name="HasBuildId">The server put its build id in the formerly reserved u32 at offset 28.</param>
/// <param name="BuildId">First 4 bytes (LE) of the server's <see cref="BuildIdentity"/> content hash.</param>
public readonly record struct InputResponse(
    InputStatus Status, uint Seq, int Sent, int Win32Error, int CursorX, int CursorY, bool CursorValid, bool OnSecureDesktop,
    byte Revision = 0, bool HasBuildId = false, uint BuildId = 0);

/// <summary>
/// Compact little-endian wire protocol on \\.\pipe\GamepadMouseBarInputService (byte mode).
/// Request = 16-byte header + Count × 24-byte records; response = fixed 32 bytes.
/// The stream can't be resynchronised after a bad frame, so the server answers BadFrame and
/// disconnects. Every field is validated before anything reaches SendInput.
/// <code>
/// header  0 u32 magic "GMB1"  4 u16 version  6 u16 op  8 u16 count  10 u16 recordSize  12 u32 seq
/// record  0 u8 kind  1 u8 0  2 u16 vk  4 u16 scan  6 u16 0  8 i32 dx  12 i32 dy  16 u32 data  20 u32 flags
/// reply   0 u32 magic "GMBR"  4 u16 version  6 u16 status  8 u32 seq  12 u16 sent  14 u16 flags
///         16 i32 win32Error  20 i32 cursorX  24 i32 cursorY  28 u32 buildId (0 unless flags bit 2)
/// reply flags  bit0 cursorValid  bit1 secureDesktop  bit2 hasBuildId  bits 8-15 revision
/// </code>
/// Build identity (revision 1) is carried without changing anything an older peer checks: the
/// request side is untouched (the client only ever sends op 1 / op 2, which every service accepts),
/// the reply stays exactly 32 bytes, and it only uses bits an older client never reads (flags bits
/// 2-15 and the reserved u32 at 28; the old parser tests flags bits 0 and 1 only). An older service
/// leaves those bits 0, which a newer client reads as "revision 0, no build id" (legacy).
/// </summary>
public static class InputServiceProtocol
{
    public const uint RequestMagic = 0x31424D47;   // "GMB1"
    public const uint ResponseMagic = 0x52424D47;  // "GMBR"
    public const ushort Version = 1;
    /// <summary>Feature revision within <see cref="Version"/>: 1 = Ping replies carry the build id.</summary>
    public const byte Revision = 1;
    public const int HeaderSize = 16;
    public const int RecordSize = 24;
    public const int ResponseSize = 32;
    /// <summary>The app sends one event per frame; chords stay far below this.</summary>
    public const int MaxBatch = 64;
    public const int MaxRequestSize = HeaderSize + MaxBatch * RecordSize;

    const ushort FlagCursorValid = 1, FlagSecureDesktop = 2, FlagHasBuildId = 4;
    const int RevisionShift = 8;

    /// <summary>MOUSEEVENTF_ MOVE … XUP (0x1FF), WHEEL, HWHEEL, MOVE_NOCOALESCE, VIRTUALDESK, ABSOLUTE.</summary>
    public const uint AllowedMouseFlags = 0x01FF | 0x0800 | 0x1000 | 0x2000 | 0x4000 | 0x8000;
    /// <summary>KEYEVENTF_ EXTENDEDKEY, KEYUP, UNICODE, SCANCODE.</summary>
    public const uint AllowedKeyFlags = 0x000F;

    /// <summary>Writes a request into <paramref name="dest"/>; returns its length.</summary>
    public static int EncodeRequest(InputOp op, uint seq, ReadOnlySpan<InputRecord> records, Span<byte> dest)
    {
        if (records.Length > MaxBatch) throw new ArgumentException("batch larger than " + MaxBatch, nameof(records));
        if (op == InputOp.Ping && records.Length != 0) throw new ArgumentException("ping carries no records", nameof(records));
        if (op == InputOp.SendInput && records.Length == 0) throw new ArgumentException("empty batch", nameof(records));
        int length = HeaderSize + records.Length * RecordSize;
        if (dest.Length < length) throw new ArgumentException("buffer too small", nameof(dest));
        BinaryPrimitives.WriteUInt32LittleEndian(dest, RequestMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[6..], (ushort)op);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[8..], (ushort)records.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[10..], RecordSize);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], seq);
        for (int i = 0; i < records.Length; i++)
        {
            var r = records[i];
            var d = dest.Slice(HeaderSize + i * RecordSize, RecordSize);
            d[0] = (byte)r.Kind;
            d[1] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(d[2..], r.Vk);
            BinaryPrimitives.WriteUInt16LittleEndian(d[4..], r.Scan);
            BinaryPrimitives.WriteUInt16LittleEndian(d[6..], 0);
            BinaryPrimitives.WriteInt32LittleEndian(d[8..], r.Dx);
            BinaryPrimitives.WriteInt32LittleEndian(d[12..], r.Dy);
            BinaryPrimitives.WriteUInt32LittleEndian(d[16..], r.MouseData);
            BinaryPrimitives.WriteUInt32LittleEndian(d[20..], r.Flags);
        }
        return length;
    }

    public static byte[] EncodeRequest(InputOp op, uint seq, ReadOnlySpan<InputRecord> records)
    {
        var buf = new byte[HeaderSize + records.Length * RecordSize];
        EncodeRequest(op, seq, records, buf);
        return buf;
    }

    /// <summary>Validates the fixed header. On success the caller reads exactly <see cref="InputRequestHeader.PayloadLength"/> more bytes.</summary>
    public static FrameError TryParseHeader(ReadOnlySpan<byte> src, out InputRequestHeader header)
    {
        header = default;
        if (src.Length < HeaderSize) return FrameError.Truncated;
        if (BinaryPrimitives.ReadUInt32LittleEndian(src) != RequestMagic) return FrameError.BadMagic;
        if (BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) != Version) return FrameError.BadVersion;
        ushort op = BinaryPrimitives.ReadUInt16LittleEndian(src[6..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(src[8..]);
        ushort recordSize = BinaryPrimitives.ReadUInt16LittleEndian(src[10..]);
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(src[12..]);
        if (op != (ushort)InputOp.SendInput && op != (ushort)InputOp.Ping) return FrameError.BadOp;
        if (recordSize != RecordSize) return FrameError.BadRecordSize;
        if (count > MaxBatch) return FrameError.BadCount;
        if (op == (ushort)InputOp.SendInput && count == 0) return FrameError.BadCount;
        if (op == (ushort)InputOp.Ping && count != 0) return FrameError.BadCount;
        header = new InputRequestHeader((InputOp)op, count, seq);
        return FrameError.None;
    }

    /// <summary>Decodes and validates <paramref name="count"/> records into <paramref name="dest"/>.</summary>
    public static FrameError TryParseRecords(ReadOnlySpan<byte> src, int count, Span<InputRecord> dest)
    {
        if (count < 0 || count > MaxBatch || count > dest.Length) return FrameError.BadCount;
        if (src.Length < count * RecordSize) return FrameError.Truncated;
        for (int i = 0; i < count; i++)
        {
            var s = src.Slice(i * RecordSize, RecordSize);
            byte kind = s[0];
            if (s[1] != 0 || BinaryPrimitives.ReadUInt16LittleEndian(s[6..]) != 0) return FrameError.BadReserved;
            ushort vk = BinaryPrimitives.ReadUInt16LittleEndian(s[2..]);
            ushort scan = BinaryPrimitives.ReadUInt16LittleEndian(s[4..]);
            int dx = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
            int dy = BinaryPrimitives.ReadInt32LittleEndian(s[12..]);
            uint data = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
            switch (kind)
            {
                case (byte)InputKind.Mouse:
                    if ((flags & ~AllowedMouseFlags) != 0) return FrameError.BadFlags;
                    if (vk != 0 || scan != 0) return FrameError.BadReserved;
                    break;
                case (byte)InputKind.Keyboard:
                    if ((flags & ~AllowedKeyFlags) != 0) return FrameError.BadFlags;
                    if (dx != 0 || dy != 0 || data != 0) return FrameError.BadReserved;
                    break;
                default:
                    return FrameError.BadKind;
            }
            dest[i] = new InputRecord((InputKind)kind, dx, dy, data, flags, vk, scan);
        }
        return FrameError.None;
    }

    /// <summary>Header + records from one buffer (tests, and callers that already hold the whole frame).</summary>
    public static FrameError TryParseRequest(ReadOnlySpan<byte> frame, out InputRequestHeader header, out InputRecord[] records)
    {
        records = Array.Empty<InputRecord>();
        var e = TryParseHeader(frame, out header);
        if (e != FrameError.None) return e;
        if (frame.Length != HeaderSize + header.PayloadLength)
            return frame.Length < HeaderSize + header.PayloadLength ? FrameError.Truncated : FrameError.BadCount;
        var dest = new InputRecord[header.Count];
        e = TryParseRecords(frame[HeaderSize..], header.Count, dest);
        if (e != FrameError.None) { header = default; return e; }
        records = dest;
        return FrameError.None;
    }

    public static InputStatus StatusFor(FrameError e) => e == FrameError.BadVersion ? InputStatus.BadVersion : InputStatus.BadFrame;

    public static void EncodeResponse(in InputResponse r, Span<byte> dest)
    {
        if (dest.Length < ResponseSize) throw new ArgumentException("buffer too small", nameof(dest));
        BinaryPrimitives.WriteUInt32LittleEndian(dest, ResponseMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[4..], Version);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[6..], (ushort)r.Status);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..], r.Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(dest[12..], (ushort)Math.Clamp(r.Sent, 0, ushort.MaxValue));
        ushort flags = (ushort)((r.CursorValid ? FlagCursorValid : 0) | (r.OnSecureDesktop ? FlagSecureDesktop : 0)
                                | (r.HasBuildId ? FlagHasBuildId : 0) | (r.Revision << RevisionShift));
        BinaryPrimitives.WriteUInt16LittleEndian(dest[14..], flags);
        BinaryPrimitives.WriteInt32LittleEndian(dest[16..], r.Win32Error);
        BinaryPrimitives.WriteInt32LittleEndian(dest[20..], r.CursorX);
        BinaryPrimitives.WriteInt32LittleEndian(dest[24..], r.CursorY);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[28..], r.HasBuildId ? r.BuildId : 0);
    }

    public static byte[] EncodeResponse(in InputResponse r)
    {
        var buf = new byte[ResponseSize];
        EncodeResponse(r, buf);
        return buf;
    }

    /// <summary>Client side. A response with another magic / version / sequence is rejected (the connection is dropped).</summary>
    public static bool TryParseResponse(ReadOnlySpan<byte> src, uint expectedSeq, out InputResponse response)
    {
        response = default;
        if (src.Length < ResponseSize) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(src) != ResponseMagic) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) != Version) return false;
        ushort status = BinaryPrimitives.ReadUInt16LittleEndian(src[6..]);
        if (status > (ushort)InputStatus.Forbidden) return false;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(src[8..]);
        // Error replies to a header that could not be parsed carry seq 0.
        if (seq != expectedSeq && !(seq == 0 && status is (ushort)InputStatus.BadFrame or (ushort)InputStatus.BadVersion)) return false;
        int sent = BinaryPrimitives.ReadUInt16LittleEndian(src[12..]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(src[14..]);
        bool hasId = (flags & FlagHasBuildId) != 0;
        response = new InputResponse((InputStatus)status, seq, sent,
            BinaryPrimitives.ReadInt32LittleEndian(src[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(src[20..]),
            BinaryPrimitives.ReadInt32LittleEndian(src[24..]),
            (flags & FlagCursorValid) != 0, (flags & FlagSecureDesktop) != 0,
            (byte)(flags >> RevisionShift), hasId, hasId ? BinaryPrimitives.ReadUInt32LittleEndian(src[28..]) : 0);
        return true;
    }

    /// <summary>
    /// Health probe: classifies the raw 32-byte reply to a Ping (op 2, the request every service
    /// version accepts). Never throws. A reply with our magic but another frame version, or status
    /// BadVersion, is a service that speaks another protocol (Incompatible) — distinct from garbage.
    /// </summary>
    public static ServiceProbe ClassifyPingReply(ReadOnlySpan<byte> src, uint expectedSeq)
    {
        if (src.Length < ResponseSize || BinaryPrimitives.ReadUInt32LittleEndian(src) != ResponseMagic)
            return new ServiceProbe(ServiceProbeOutcome.Unreachable);
        if (BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) != Version)
            return new ServiceProbe(ServiceProbeOutcome.Incompatible);
        if (!TryParseResponse(src, expectedSeq, out var r)) return new ServiceProbe(ServiceProbeOutcome.Unreachable);
        return r.Status switch
        {
            InputStatus.BadVersion => new ServiceProbe(ServiceProbeOutcome.Incompatible),
            InputStatus.BadFrame or InputStatus.Forbidden => new ServiceProbe(ServiceProbeOutcome.Rejected),
            _ when r.Revision == 0 => new ServiceProbe(ServiceProbeOutcome.Legacy, 0, 0, r.OnSecureDesktop),
            _ when !r.HasBuildId => new ServiceProbe(ServiceProbeOutcome.Pending, r.Revision, 0, r.OnSecureDesktop),
            _ => new ServiceProbe(ServiceProbeOutcome.Identified, r.Revision, r.BuildId, r.OnSecureDesktop),
        };
    }
}
