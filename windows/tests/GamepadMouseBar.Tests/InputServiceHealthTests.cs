using System.Buffers.Binary;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Temp folder with fake builds (exe / dlls) for the identity tests.</summary>
sealed class TempBuildDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gmb-id-" + Guid.NewGuid().ToString("N"));
    public TempBuildDir() => Directory.CreateDirectory(Path);
    public string Write(string name, string content)
    {
        string p = System.IO.Path.Combine(Path, name);
        File.WriteAllText(p, content);
        return p;
    }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public class BuildIdentityTests
{
    const string Exe = InputServicePaths.ExeName;

    [Fact]
    public void SameContentSameIdDifferentContentDiffers()
    {
        using var a = new TempBuildDir();
        using var b = new TempBuildDir();
        a.Write(Exe, "build one");
        b.Write(Exe, "build one");
        var cache = new FileHashCache();
        var ha = BuildIdentity.Compute(cache, BuildIdentity.Files(a.Path, Exe, singleFile: true));
        var hb = BuildIdentity.Compute(cache, BuildIdentity.Files(b.Path, Exe, singleFile: true));
        Assert.NotNull(ha);
        Assert.Equal(ha, hb);
        Assert.Equal(ServiceSyncState.InSync, ServiceVersionCompare.Compare(ha, hb, null));

        b.Write(Exe, "build two");
        File.SetLastWriteTimeUtc(System.IO.Path.Combine(b.Path, Exe), DateTime.UtcNow.AddMinutes(1));
        var hb2 = BuildIdentity.Compute(cache, BuildIdentity.Files(b.Path, Exe, singleFile: true));
        Assert.NotEqual(ha, hb2);
        Assert.Equal(ServiceSyncState.Differs, ServiceVersionCompare.Compare(ha, hb2, null));
    }

    [Fact]
    public void DevBuildsWithTheSameApphostAndFileVersionButOtherDllDiffer()
    {
        // Two local builds, both "2.0.1.0": the apphost exe is byte-identical, only the dll changed.
        using var a = new TempBuildDir();
        using var b = new TempBuildDir();
        foreach (var d in new[] { a, b })
        {
            d.Write(Exe, "apphost FileVersion=2.0.1.0");
            d.Write(BuildIdentity.CoreDll, "core");
        }
        a.Write(BuildIdentity.AppDll, "app IL v1 FileVersion=2.0.1.0");
        b.Write(BuildIdentity.AppDll, "app IL v2 FileVersion=2.0.1.0");
        Assert.False(BuildIdentity.IsSingleFileLayout(a.Path));
        var cache = new FileHashCache();
        var ha = BuildIdentity.Compute(cache, BuildIdentity.Files(a.Path, Exe, singleFile: false));
        var hb = BuildIdentity.Compute(cache, BuildIdentity.Files(b.Path, Exe, singleFile: false));
        Assert.Equal(ServiceSyncState.Differs, ServiceVersionCompare.Compare(ha, hb, null));
        // The exe alone would not have seen it.
        Assert.Equal(cache.TryHash(System.IO.Path.Combine(a.Path, Exe)), cache.TryHash(System.IO.Path.Combine(b.Path, Exe)));
    }

    [Fact]
    public void MissingOrUnreadableIsUnknownNotDiffers()
    {
        using var a = new TempBuildDir();
        using var empty = new TempBuildDir();
        a.Write(Exe, "x");
        var cache = new FileHashCache();
        var app = BuildIdentity.Compute(cache, BuildIdentity.Files(a.Path, Exe, true));
        var missing = BuildIdentity.Compute(cache, BuildIdentity.Files(empty.Path, Exe, true));
        Assert.Null(missing);
        Assert.Null(cache.TryHash(System.IO.Path.Combine(empty.Path, "nope.exe")));
        Assert.Null(cache.TryHash(""));
        Assert.Equal(ServiceSyncState.Unknown, ServiceVersionCompare.Compare(app, missing, null));
        Assert.Equal(ServiceSyncState.Unknown, ServiceVersionCompare.Compare(null, app, null));
        // Dev layout with one dll missing: unknown too.
        Assert.Null(BuildIdentity.Compute(cache, BuildIdentity.Files(a.Path, Exe, singleFile: false)));
        Assert.Null(BuildIdentity.Combine(Array.Empty<byte[]?>()));
    }

    [Fact]
    public void HashIsCachedBySizeAndMtime()
    {
        using var a = new TempBuildDir();
        string exe = a.Write(Exe, "seventy megabytes, pretend");
        var cache = new FileHashCache();
        var h1 = cache.TryHash(exe);
        for (int i = 0; i < 50; i++) Assert.Equal(h1, cache.TryHash(exe));
        Assert.Equal(1, cache.HashesComputed);

        File.WriteAllText(exe, "a different, longer build");
        var h2 = cache.TryHash(exe);
        Assert.NotEqual(h1, h2);
        Assert.Equal(2, cache.HashesComputed);

        // Same size, other mtime: rehashed too.
        File.WriteAllText(exe, "a different, longer BUILD");
        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddHours(2));
        Assert.NotEqual(h2, cache.TryHash(exe));
        Assert.Equal(3, cache.HashesComputed);
    }

    [Fact]
    public void WorkerBuildIdIsUsedWhenReported()
    {
        using var a = new TempBuildDir();
        a.Write(Exe, "app");
        var app = BuildIdentity.Compute(new FileHashCache(), BuildIdentity.Files(a.Path, Exe, true))!;
        var same = new ServiceProbe(ServiceProbeOutcome.Identified, 1, BuildIdentity.ShortId(app));
        var other = new ServiceProbe(ServiceProbeOutcome.Identified, 1, BuildIdentity.ShortId(app) ^ 1);
        // Files on disk unknown, worker says same / other build.
        Assert.Equal(ServiceSyncState.InSync, ServiceVersionCompare.Compare(app, null, same));
        Assert.Equal(ServiceSyncState.Differs, ServiceVersionCompare.Compare(app, null, other));
        // Files equal but an old worker is still running.
        Assert.Equal(ServiceSyncState.Differs, ServiceVersionCompare.Compare(app, app, other));
        // Worker current but the files changed underneath.
        var changed = (byte[])app.Clone();
        changed[31] ^= 0xFF;
        Assert.Equal(ServiceSyncState.Differs, ServiceVersionCompare.Compare(app, changed, same));
        // Legacy / pending identity: file comparison decides.
        Assert.Equal(ServiceSyncState.InSync, ServiceVersionCompare.Compare(app, app, new ServiceProbe(ServiceProbeOutcome.Legacy)));
        Assert.Equal(ServiceSyncState.Differs, ServiceVersionCompare.Compare(app, changed, new ServiceProbe(ServiceProbeOutcome.Pending, 1)));
    }
}

public class PingCompatibilityTests
{
    /// <summary>TryParseResponse exactly as shipped before build ids (main @ fc86b3a): what an OLD client runs.</summary>
    static bool LegacyTryParseResponse(ReadOnlySpan<byte> src, uint expectedSeq, out InputResponse response)
    {
        response = default;
        if (src.Length < 32) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(src) != 0x52424D47) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(src[4..]) != 1) return false;
        ushort status = BinaryPrimitives.ReadUInt16LittleEndian(src[6..]);
        if (status > 5) return false;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(src[8..]);
        if (seq != expectedSeq && !(seq == 0 && status is 3 or 4)) return false;
        int sent = BinaryPrimitives.ReadUInt16LittleEndian(src[12..]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(src[14..]);
        response = new InputResponse((InputStatus)status, seq, sent,
            BinaryPrimitives.ReadInt32LittleEndian(src[16..]), BinaryPrimitives.ReadInt32LittleEndian(src[20..]),
            BinaryPrimitives.ReadInt32LittleEndian(src[24..]), (flags & 1) != 0, (flags & 2) != 0);
        return true;
    }

    /// <summary>The reply an OLD service writes: flags bits 0-1 only, reserved u32 at 28 = 0.</summary>
    static byte[] LegacyReply(uint seq, bool secure)
    {
        var b = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0x52424D47);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), seq);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), (ushort)(1 | (secure ? 2 : 0)));
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20), 100);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), 200);
        return b;
    }

    [Fact]
    public void LegacyReplyWithReservedZeroIsLegacyAndAlive()
    {
        var p = InputServiceProtocol.ClassifyPingReply(LegacyReply(9, secure: true), 9);
        Assert.Equal(ServiceProbeOutcome.Legacy, p.Outcome);
        Assert.True(p.WorkerAlive);
        Assert.True(p.Compatible);
        Assert.True(p.OnSecureDesktop);
        Assert.Equal(0u, p.BuildId);
        Assert.True(InputServiceProtocol.TryParseResponse(LegacyReply(9, false), 9, out var r));
        Assert.Equal(0, r.Revision);
        Assert.False(r.HasBuildId);
    }

    [Fact]
    public void NewReplyCarriesRevisionAndBuildId()
    {
        var r = new InputResponse(InputStatus.Ok, 5, 0, 0, -1920, 1080, true, false, InputServiceProtocol.Revision, true, 0xDEADBEEF);
        byte[] bytes = InputServiceProtocol.EncodeResponse(r);
        Assert.Equal(InputServiceProtocol.ResponseSize, bytes.Length);
        Assert.Equal(32, bytes.Length);
        Assert.Equal(0xDEADBEEFu, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28)));
        Assert.True(InputServiceProtocol.TryParseResponse(bytes, 5, out var back));
        Assert.Equal(r, back);
        var p = InputServiceProtocol.ClassifyPingReply(bytes, 5);
        Assert.Equal(ServiceProbeOutcome.Identified, p.Outcome);
        Assert.Equal(InputServiceProtocol.Revision, p.Revision);
        Assert.Equal(0xDEADBEEFu, p.BuildId);

        // Revision 1 while the worker is still hashing itself: alive, id pending.
        var pending = InputServiceProtocol.EncodeResponse(r with { HasBuildId = false, BuildId = 0 });
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(pending.AsSpan(28)));
        Assert.Equal(ServiceProbeOutcome.Pending, InputServiceProtocol.ClassifyPingReply(pending, 5).Outcome);
    }

    [Fact]
    public void OldClientParsesNewReplyUnchanged()
    {
        var r = new InputResponse(InputStatus.Ok, 77, 0, 0, 10, 20, true, true, InputServiceProtocol.Revision, true, 0x12345678);
        byte[] bytes = InputServiceProtocol.EncodeResponse(r);
        Assert.True(LegacyTryParseResponse(bytes, 77, out var old));
        Assert.Equal(new InputResponse(InputStatus.Ok, 77, 0, 0, 10, 20, true, true), old);
        // Every field an old client checks is byte-identical to the legacy encoding.
        byte[] legacy = InputServiceProtocol.EncodeResponse(r with { Revision = 0, HasBuildId = false, BuildId = 0 });
        Assert.Equal(legacy.AsSpan(0, 14).ToArray(), bytes.AsSpan(0, 14).ToArray());
        Assert.Equal(legacy.AsSpan(16, 12).ToArray(), bytes.AsSpan(16, 12).ToArray());
        Assert.Equal(BinaryPrimitives.ReadUInt16LittleEndian(legacy.AsSpan(14)) & 3, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(14)) & 3);
    }

    [Fact]
    public void DefaultResponsesStayByteIdenticalToLegacy()
    {
        // SendInput replies (and anything built without the new fields) don't change on the wire.
        var r = new InputResponse(InputStatus.Partial, 3, 1, 5, 7, 8, true, true);
        byte[] bytes = InputServiceProtocol.EncodeResponse(r);
        var legacy = LegacyReply(3, true);
        BinaryPrimitives.WriteUInt16LittleEndian(legacy.AsSpan(6), (ushort)InputStatus.Partial);
        BinaryPrimitives.WriteUInt16LittleEndian(legacy.AsSpan(12), 1);
        BinaryPrimitives.WriteInt32LittleEndian(legacy.AsSpan(16), 5);
        BinaryPrimitives.WriteInt32LittleEndian(legacy.AsSpan(20), 7);
        BinaryPrimitives.WriteInt32LittleEndian(legacy.AsSpan(24), 8);
        Assert.Equal(legacy, bytes);
    }

    [Fact]
    public void ProbeRequestIsThePlainPingEveryServiceAccepts()
    {
        // The probe sends op 2 with no records, version 1: exactly what an old service's parser accepts.
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.Ping, 4, ReadOnlySpan<InputRecord>.Empty);
        Assert.Equal(16, frame.Length);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(6)));
        Assert.Equal(FrameError.None, InputServiceProtocol.TryParseHeader(frame, out var h));
        Assert.Equal(InputOp.Ping, h.Op);
    }

    [Fact]
    public void ErrorRepliesClassify()
    {
        byte[] badVersion = InputServiceProtocol.EncodeResponse(new InputResponse(InputStatus.BadVersion, 0, 0, 0, 0, 0, false, false));
        Assert.Equal(ServiceProbeOutcome.Incompatible, InputServiceProtocol.ClassifyPingReply(badVersion, 3).Outcome);
        Assert.True(new ServiceProbe(ServiceProbeOutcome.Incompatible).WorkerAlive);
        Assert.False(new ServiceProbe(ServiceProbeOutcome.Incompatible).Compatible);

        // A future service answering with its own frame version: incompatible, not garbage.
        var v2 = LegacyReply(3, false);
        BinaryPrimitives.WriteUInt16LittleEndian(v2.AsSpan(4), 2);
        Assert.Equal(ServiceProbeOutcome.Incompatible, InputServiceProtocol.ClassifyPingReply(v2, 3).Outcome);

        byte[] badFrame = InputServiceProtocol.EncodeResponse(new InputResponse(InputStatus.BadFrame, 3, 0, 0, 0, 0, false, false));
        Assert.Equal(ServiceProbeOutcome.Rejected, InputServiceProtocol.ClassifyPingReply(badFrame, 3).Outcome);

        Assert.Equal(ServiceProbeOutcome.Unreachable, InputServiceProtocol.ClassifyPingReply(new byte[32], 3).Outcome);
        Assert.Equal(ServiceProbeOutcome.Unreachable, InputServiceProtocol.ClassifyPingReply(LegacyReply(3, false).AsSpan(0, 31), 3).Outcome);
        Assert.Equal(ServiceProbeOutcome.Unreachable, InputServiceProtocol.ClassifyPingReply(LegacyReply(4, false), 3).Outcome);
    }

    [Fact]
    public void ClassifyNeverThrowsOnGarbage()
    {
        var rng = new Random(7);
        for (int i = 0; i < 5000; i++)
        {
            var buf = new byte[rng.Next(0, 40)];
            rng.NextBytes(buf);
            if (buf.Length >= 4 && rng.Next(2) == 0) BinaryPrimitives.WriteUInt32LittleEndian(buf, InputServiceProtocol.ResponseMagic);
            InputServiceProtocol.ClassifyPingReply(buf, 1);
        }
    }
}

public class ServiceIncompatibilityRecoveryTests
{
    [Fact]
    public void LatchIsSetByBadVersionAndClearedByACompatibleProbe()
    {
        var latch = new ServiceIncompatibilityLatch();
        Assert.True(latch.Set());      // route got BadVersion: logged once
        Assert.False(latch.Set());
        Assert.True(latch.Active);
        // Transport failures (service restarting) neither clear nor set it.
        Assert.Equal(0, latch.OnProbe(ServiceProbeOutcome.NotRunning));
        Assert.Equal(0, latch.OnProbe(ServiceProbeOutcome.Unreachable));
        Assert.Equal(0, latch.OnProbe(ServiceProbeOutcome.Incompatible));
        Assert.True(latch.Active);
        // Reinstalled: the next periodic probe answers compatibly, no app restart needed.
        Assert.Equal(-1, latch.OnProbe(ServiceProbeOutcome.Identified));
        Assert.False(latch.Active);
        Assert.Equal(0, latch.OnProbe(ServiceProbeOutcome.Legacy));
        Assert.Equal(1, latch.OnProbe(ServiceProbeOutcome.Incompatible));
        Assert.Equal(-1, latch.OnProbe(ServiceProbeOutcome.Legacy));
        Assert.False(latch.Clear());
    }

    [Fact]
    public void IncompatibleServiceIsReprobedSoonerThanAHealthyOne()
    {
        var t = new ServiceHealthTracker();
        Assert.Equal(ServiceHealthSchedule.NormalSeconds, ServiceHealthSchedule.NextDelay(InputServiceState.Running, t));
        t.OnProbe(new ServiceProbe(ServiceProbeOutcome.Incompatible));
        Assert.True(t.Incompatible);
        double d = ServiceHealthSchedule.NextDelay(InputServiceState.Running, t);
        Assert.InRange(d, 15, 30);
        Assert.False(t.CanServeSecureDesktop(scmRunning: true));
        t.OnProbe(new ServiceProbe(ServiceProbeOutcome.Identified, 1, 42));
        Assert.False(t.Incompatible);
        Assert.True(t.CanServeSecureDesktop(true));
        Assert.Equal(ServiceHealthSchedule.NormalSeconds, ServiceHealthSchedule.NextDelay(InputServiceState.Running, t));
        Assert.InRange(ServiceHealthSchedule.NormalSeconds, 30, 60);
    }

    [Fact]
    public void RecoverySequenceEndToEnd()
    {
        // Route: BadVersion. Health: incompatible every 15 s. Service reinstalled. Next probe clears.
        var latch = new ServiceIncompatibilityLatch();
        var tracker = new ServiceHealthTracker();
        var router = new InputRouter();
        router.OnServiceIncompatible(100);
        latch.Set();
        // The routing hold is unchanged by the probe path.
        Assert.False(router.ServiceUsable(100 + InputRouter.IncompatibleHoldSeconds - 1));
        foreach (var o in new[] { ServiceProbeOutcome.Incompatible, ServiceProbeOutcome.NotRunning, ServiceProbeOutcome.Pending })
        {
            var p = new ServiceProbe(o, o == ServiceProbeOutcome.Pending ? (byte)1 : (byte)0);
            tracker.OnProbe(p);
            latch.OnProbe(p.Outcome);
        }
        Assert.False(latch.Active);
        Assert.True(tracker.WorkerAlive);
        var health = InputServiceHealthPolicy.Evaluate(InputServiceState.Running, false, latch.Active, ServiceSyncState.Unknown, tracker.WorkerAlive);
        Assert.Equal(InputServiceHealth.Running, health);
        Assert.False(router.ServiceUsable(100 + InputRouter.IncompatibleHoldSeconds - 1));
        Assert.True(router.ServiceUsable(100 + InputRouter.IncompatibleHoldSeconds));
    }

    [Fact]
    public void WorkerDeadAfterTwoFailedProbesThenRecovers()
    {
        var t = new ServiceHealthTracker();
        Assert.Null(t.WorkerAlive);
        Assert.True(t.CanServeSecureDesktop(true));    // unknown: trust SCM, as before
        Assert.False(t.CanServeSecureDesktop(false));
        t.OnProbe(new ServiceProbe(ServiceProbeOutcome.Unreachable));
        Assert.Null(t.WorkerAlive);
        Assert.True(t.CanServeSecureDesktop(true));    // one blip doesn't cost the UAC prompt
        Assert.Equal(ServiceHealthSchedule.ReprobeSeconds, ServiceHealthSchedule.NextDelay(InputServiceState.Running, t));
        t.OnProbe(new ServiceProbe(ServiceProbeOutcome.NotRunning));
        Assert.False(t.WorkerAlive);
        Assert.False(t.CanServeSecureDesktop(true));
        Assert.Equal(InputServiceHealth.NotResponding,
            InputServiceHealthPolicy.Evaluate(InputServiceState.Running, false, false, ServiceSyncState.InSync, t.WorkerAlive));
        t.OnProbe(new ServiceProbe(ServiceProbeOutcome.Legacy));
        Assert.True(t.WorkerAlive);
        Assert.True(t.CanServeSecureDesktop(true));
        Assert.Null(t.LastIdentity);
        t.OnProbe(new ServiceProbe(ServiceProbeOutcome.Identified, 1, 7));
        Assert.Equal(7u, t.LastIdentity!.Value.BuildId);
        t.Reset();
        Assert.Null(t.WorkerAlive);
        Assert.Null(t.LastIdentity);
    }
}

public class InputServiceHealthPolicyTests
{
    [Theory]
    [InlineData(InputServiceState.NotInstalled, true, true, ServiceSyncState.Differs, false, InputServiceHealth.NotInstalled)]
    [InlineData(InputServiceState.Running, true, false, ServiceSyncState.Differs, true, InputServiceHealth.Updating)]
    [InlineData(InputServiceState.Stopped, true, false, ServiceSyncState.Differs, null, InputServiceHealth.Updating)]
    [InlineData(InputServiceState.Running, false, true, ServiceSyncState.InSync, true, InputServiceHealth.Incompatible)]
    [InlineData(InputServiceState.Running, false, false, ServiceSyncState.Differs, true, InputServiceHealth.OutOfDate)]
    [InlineData(InputServiceState.Stopped, false, false, ServiceSyncState.Differs, null, InputServiceHealth.OutOfDate)]
    [InlineData(InputServiceState.Stopped, false, false, ServiceSyncState.InSync, null, InputServiceHealth.Stopped)]
    [InlineData(InputServiceState.Starting, false, false, ServiceSyncState.Unknown, null, InputServiceHealth.Starting)]
    [InlineData(InputServiceState.Running, false, false, ServiceSyncState.InSync, false, InputServiceHealth.NotResponding)]
    [InlineData(InputServiceState.Running, false, false, ServiceSyncState.InSync, true, InputServiceHealth.Synced)]
    [InlineData(InputServiceState.Running, false, false, ServiceSyncState.InSync, null, InputServiceHealth.Synced)]
    [InlineData(InputServiceState.Running, false, false, ServiceSyncState.Unknown, true, InputServiceHealth.Running)]
    [InlineData(InputServiceState.Unknown, false, false, ServiceSyncState.Unknown, null, InputServiceHealth.Unknown)]
    public void Evaluate(InputServiceState scm, bool updating, bool incompatible, ServiceSyncState sync, bool? alive, InputServiceHealth expected) =>
        Assert.Equal(expected, InputServiceHealthPolicy.Evaluate(scm, updating, incompatible, sync, alive));

    [Fact]
    public void NeedsUpdateOnlyForOutOfDateAndIncompatible()
    {
        foreach (var h in Enum.GetValues<InputServiceHealth>())
            Assert.Equal(h is InputServiceHealth.OutOfDate or InputServiceHealth.Incompatible, InputServiceHealthPolicy.NeedsUpdate(h));
    }

    [Fact]
    public void BilingualText()
    {
        foreach (var h in Enum.GetValues<InputServiceHealth>())
            foreach (bool zh in new[] { true, false })
            {
                Assert.False(string.IsNullOrWhiteSpace(InputServiceText.Health(h, zh)));
                Assert.False(string.IsNullOrWhiteSpace(InputServiceText.Detail(h, zh)));
                Assert.StartsWith(InputServiceText.Title(zh), InputServiceText.MenuLabel(h, zh));
            }
        Assert.Equal("安全桌面输入服务：运行中（已同步）", InputServiceText.MenuLabel(InputServiceHealth.Synced, zh: true));
        Assert.Equal("Secure Desktop Input Service: Out of date", InputServiceText.MenuLabel(InputServiceHealth.OutOfDate, zh: false));
        Assert.Equal("Secure Desktop Input Service: Updating", InputServiceText.MenuLabel(InputServiceHealth.Updating, zh: false));
        Assert.Contains("reinstall", InputServiceText.Detail(InputServiceHealth.OutOfDate, zh: false));
        Assert.Contains("administrator", InputServiceText.Detail(InputServiceHealth.OutOfDate, zh: false, elevated: false));
        Assert.Contains("reinstall", InputServiceText.Detail(InputServiceHealth.Incompatible, zh: false));
    }
}

public class ServiceAutoSyncPolicyTests
{
    static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    static readonly HashSet<string> None = new();
    const string K = "app=aa;installed=bb;worker=?";

    static AutoSyncInput In(bool elevated = true, InputServiceState scm = InputServiceState.Running, bool self = false,
        ServiceSyncState sync = ServiceSyncState.Differs, bool secure = false, bool busy = false, string key = K) =>
        new(elevated, scm, self, sync, key, secure, busy);

    [Fact]
    public void ElevatedInstalledOutOfDateUpdates() =>
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(), null, None, Now));

    [Fact]
    public void StoppedServiceIsUpdatedToo() =>
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(scm: InputServiceState.Stopped), null, None, Now));

    [Fact]
    public void NeverInstallsNeverTouchesWhenNotElevated()
    {
        Assert.Equal(AutoSyncDecision.SkipNotInstalled, ServiceAutoSyncPolicy.Decide(In(scm: InputServiceState.NotInstalled), null, None, Now));
        Assert.Equal(AutoSyncDecision.SkipNotInstalled, ServiceAutoSyncPolicy.Decide(In(elevated: false, scm: InputServiceState.NotInstalled), null, None, Now));
        Assert.Equal(AutoSyncDecision.SkipNotElevated, ServiceAutoSyncPolicy.Decide(In(elevated: false), null, None, Now));
    }

    [Fact]
    public void SameOrUnknownBuildIsLeftAlone()
    {
        Assert.Equal(AutoSyncDecision.SkipInSync, ServiceAutoSyncPolicy.Decide(In(sync: ServiceSyncState.InSync), null, None, Now));
        Assert.Equal(AutoSyncDecision.SkipUnknown, ServiceAutoSyncPolicy.Decide(In(sync: ServiceSyncState.Unknown), null, None, Now));
        Assert.Equal(AutoSyncDecision.SkipSelfIsService, ServiceAutoSyncPolicy.Decide(In(self: true), null, None, Now));
    }

    [Fact]
    public void DefersOnSecureDesktopBusyAndTransitions()
    {
        Assert.Equal(AutoSyncDecision.DeferSecureDesktop, ServiceAutoSyncPolicy.Decide(In(secure: true), null, None, Now));
        Assert.Equal(AutoSyncDecision.DeferBusy, ServiceAutoSyncPolicy.Decide(In(busy: true), null, None, Now));
        Assert.Equal(AutoSyncDecision.DeferTransition, ServiceAutoSyncPolicy.Decide(In(scm: InputServiceState.Stopping), null, None, Now));
        Assert.Equal(AutoSyncDecision.DeferTransition, ServiceAutoSyncPolicy.Decide(In(scm: InputServiceState.Unknown), null, None, Now));
    }

    [Fact]
    public void OneAttemptPerCombinationPerProcess()
    {
        var tried = new HashSet<string> { K };
        Assert.Equal(AutoSyncDecision.SkipTriedThisRun, ServiceAutoSyncPolicy.Decide(In(), null, tried, Now));
        // A different combination (e.g. the service was changed by hand meanwhile) gets its own attempt.
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(key: "app=aa;installed=cc;worker=?"), null, tried, Now));
    }

    [Fact]
    public void FailingUpdateBacksOffAcrossLaunchesThenGivesUp()
    {
        // Launch 1: attempt, fails.
        var r1 = ServiceAutoSyncPolicy.Finish(ServiceAutoSyncPolicy.BeginAttempt(null, K, Now), "error 5");
        Assert.Equal(1, r1.Attempts);
        // Launch 2, right after (e.g. logon loop): backed off.
        Assert.Equal(AutoSyncDecision.SkipBackoff, ServiceAutoSyncPolicy.Decide(In(), r1, None, Now.AddMinutes(1)));
        var t2 = Now + ServiceAutoSyncPolicy.BackoffAfter(1);
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(), r1, None, t2));
        var r2 = ServiceAutoSyncPolicy.BeginAttempt(r1, K, t2);
        Assert.Equal(2, r2.Attempts);
        Assert.Equal("started", r2.LastResult);
        Assert.Equal(AutoSyncDecision.SkipBackoff, ServiceAutoSyncPolicy.Decide(In(), r2, None, t2 + ServiceAutoSyncPolicy.BackoffAfter(2) - TimeSpan.FromSeconds(1)));
        var t3 = t2 + ServiceAutoSyncPolicy.BackoffAfter(2);
        Assert.True(ServiceAutoSyncPolicy.BackoffAfter(2) > ServiceAutoSyncPolicy.BackoffAfter(1));
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(), r2, None, t3));
        var r3 = ServiceAutoSyncPolicy.BeginAttempt(r2, K, t3);
        Assert.Equal(ServiceAutoSyncPolicy.MaxAttempts, r3.Attempts);
        // Gave up for this combination, however long we wait; the manual Reinstall remains.
        Assert.Equal(AutoSyncDecision.SkipGaveUp, ServiceAutoSyncPolicy.Decide(In(), r3, None, t3.AddDays(365)));
        // A new app build is a new combination: counter starts over.
        const string K2 = "app=dd;installed=bb;worker=?";
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(key: K2), r3, None, t3));
        Assert.Equal(1, ServiceAutoSyncPolicy.BeginAttempt(r3, K2, t3).Attempts);
    }

    [Fact]
    public void ClockFarInTheFutureDoesNotBlockForever()
    {
        var r = new AutoSyncRecord(K, 1, Now.AddYears(5), "error");
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(), r, None, Now));
        var soon = new AutoSyncRecord(K, 1, Now.AddMinutes(5), "error");
        Assert.Equal(AutoSyncDecision.SkipBackoff, ServiceAutoSyncPolicy.Decide(In(), soon, None, Now));
    }

    [Fact]
    public void RecordRoundTripsAndCorruptIsIgnored()
    {
        var r = new AutoSyncRecord(K, 2, Now, "error 1053: new build did not start");
        Assert.Equal(r, ServiceAutoSyncPolicy.Parse(ServiceAutoSyncPolicy.Serialize(r)));
        Assert.Null(ServiceAutoSyncPolicy.Parse(null));
        Assert.Null(ServiceAutoSyncPolicy.Parse(""));
        Assert.Null(ServiceAutoSyncPolicy.Parse("{not json"));
        Assert.Null(ServiceAutoSyncPolicy.Parse("{\"Key\":null,\"Attempts\":1}"));
        Assert.Null(ServiceAutoSyncPolicy.Parse("{\"Key\":\"x\",\"Attempts\":-1}"));
    }

    [Fact]
    public void KeyCoversAppInstalledAndWorker()
    {
        byte[] a = new byte[32], b = new byte[32];
        b[0] = 1;
        string k1 = ServiceAutoSyncPolicy.Key(a, b, null);
        Assert.NotEqual(k1, ServiceAutoSyncPolicy.Key(b, a, null));
        Assert.NotEqual(k1, ServiceAutoSyncPolicy.Key(a, b, new ServiceProbe(ServiceProbeOutcome.Identified, 1, 9)));
        Assert.Equal(k1, ServiceAutoSyncPolicy.Key(a, b, new ServiceProbe(ServiceProbeOutcome.Legacy)));
        Assert.Contains("installed=?", ServiceAutoSyncPolicy.Key(a, null, null));
    }

    [Fact]
    public void UpdatingStateWhileTheSyncRuns()
    {
        // Monitor flow: decide Update → Updating shown → success → in sync → no further attempt.
        Assert.Equal(AutoSyncDecision.Update, ServiceAutoSyncPolicy.Decide(In(), null, None, Now));
        Assert.Equal(InputServiceHealth.Updating,
            InputServiceHealthPolicy.Evaluate(InputServiceState.Stopped, updating: true, false, ServiceSyncState.Differs, null));
        var tried = new HashSet<string> { K };
        const string after = "app=aa;installed=aa;worker=?";
        Assert.Equal(AutoSyncDecision.SkipInSync, ServiceAutoSyncPolicy.Decide(In(sync: ServiceSyncState.InSync, key: after), null, tried, Now));
        Assert.Equal(InputServiceHealth.Synced,
            InputServiceHealthPolicy.Evaluate(InputServiceState.Running, false, false, ServiceSyncState.InSync, true));
    }
}
