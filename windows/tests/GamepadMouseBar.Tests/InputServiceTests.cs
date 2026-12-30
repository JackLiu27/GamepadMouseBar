using System.Buffers.Binary;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class InputServiceProtocolTests
{
    static readonly InputRecord Move = InputRecord.Mouse(-12, 34, 0, 0x2001);
    static readonly InputRecord Abs = InputRecord.Mouse(65535, 0, 0, 0x0001 | 0x2000 | 0x4000 | 0x8000);
    static readonly InputRecord Wheel = InputRecord.Mouse(0, 0, unchecked((uint)-120), 0x0800);
    static readonly InputRecord KeyUp = InputRecord.Key(0x5B, 0, 0x0001 | 0x0002);
    static readonly InputRecord Unicode = InputRecord.Key(0, 0x4E2D, 0x0004);

    [Fact]
    public void RequestRoundTripKeepsEveryField()
    {
        var records = new[] { Move, Abs, Wheel, KeyUp, Unicode };
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 77, records);
        Assert.Equal(InputServiceProtocol.HeaderSize + records.Length * InputServiceProtocol.RecordSize, frame.Length);
        Assert.Equal(FrameError.None, InputServiceProtocol.TryParseRequest(frame, out var h, out var parsed));
        Assert.Equal(InputOp.SendInput, h.Op);
        Assert.Equal(77u, h.Seq);
        Assert.Equal(records, parsed);
    }

    [Fact]
    public void PingHasNoRecords()
    {
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.Ping, 1, ReadOnlySpan<InputRecord>.Empty);
        Assert.Equal(InputServiceProtocol.HeaderSize, frame.Length);
        Assert.Equal(FrameError.None, InputServiceProtocol.TryParseRequest(frame, out var h, out var parsed));
        Assert.Equal(InputOp.Ping, h.Op);
        Assert.Empty(parsed);
    }

    [Fact]
    public void FullBatchIsAcceptedOneMoreIsRejected()
    {
        var max = Enumerable.Repeat(Move, InputServiceProtocol.MaxBatch).ToArray();
        Assert.Equal(FrameError.None, InputServiceProtocol.TryParseRequest(InputServiceProtocol.EncodeRequest(InputOp.SendInput, 2, max), out _, out var parsed));
        Assert.Equal(InputServiceProtocol.MaxBatch, parsed.Length);

        var tooMany = Enumerable.Repeat(Move, InputServiceProtocol.MaxBatch + 1).ToArray();
        Assert.Throws<ArgumentException>(() => InputServiceProtocol.EncodeRequest(InputOp.SendInput, 3, tooMany));

        // A hostile header claiming 65 (or 65535) records is refused before any payload is read.
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 4, new[] { Move });
        foreach (ushort count in new ushort[] { InputServiceProtocol.MaxBatch + 1, ushort.MaxValue })
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), count);
            Assert.Equal(FrameError.BadCount, InputServiceProtocol.TryParseHeader(frame, out _));
        }
    }

    [Fact]
    public void EmptySendAndPingWithRecordsAreRejected()
    {
        byte[] ping = InputServiceProtocol.EncodeRequest(InputOp.Ping, 1, ReadOnlySpan<InputRecord>.Empty);
        BinaryPrimitives.WriteUInt16LittleEndian(ping.AsSpan(6), (ushort)InputOp.SendInput);
        Assert.Equal(FrameError.BadCount, InputServiceProtocol.TryParseHeader(ping, out _));

        byte[] send = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 1, new[] { Move });
        BinaryPrimitives.WriteUInt16LittleEndian(send.AsSpan(6), (ushort)InputOp.Ping);
        Assert.Equal(FrameError.BadCount, InputServiceProtocol.TryParseHeader(send, out _));
        Assert.Throws<ArgumentException>(() => InputServiceProtocol.EncodeRequest(InputOp.SendInput, 1, ReadOnlySpan<InputRecord>.Empty));
    }

    [Fact]
    public void TruncatedFramesAreRejected()
    {
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 9, new[] { Move, KeyUp });
        for (int len = 0; len < frame.Length; len++)
        {
            var e = InputServiceProtocol.TryParseRequest(frame.AsSpan(0, len), out _, out var parsed);
            Assert.Equal(FrameError.Truncated, e);
            Assert.Empty(parsed);
        }
        Assert.Equal(FrameError.Truncated, InputServiceProtocol.TryParseRecords(frame.AsSpan(16, 30), 2, new InputRecord[2]));
    }

    [Fact]
    public void TrailingBytesAreRejected()
    {
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 9, new[] { Move });
        Assert.NotEqual(FrameError.None, InputServiceProtocol.TryParseRequest(frame.Concat(new byte[] { 0 }).ToArray(), out _, out _));
    }

    [Theory]
    [InlineData(0, 0x00000000u, FrameError.BadMagic)]
    [InlineData(4, 0x00000002u, FrameError.BadVersion)]
    public void BadMagicAndVersion(int offset, uint value, FrameError expected)
    {
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 1, new[] { Move });
        if (offset == 0) BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), value);
        else BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(offset), (ushort)value);
        Assert.Equal(expected, InputServiceProtocol.TryParseHeader(frame, out _));
        Assert.Equal(expected == FrameError.BadVersion ? InputStatus.BadVersion : InputStatus.BadFrame, InputServiceProtocol.StatusFor(expected));
    }

    [Fact]
    public void UnknownOpAndRecordSizeAreRejected()
    {
        byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 1, new[] { Move });
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), 99);
        Assert.Equal(FrameError.BadOp, InputServiceProtocol.TryParseHeader(frame, out _));

        frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 1, new[] { Move });
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(10), 40); // a raw x64 INPUT is not accepted
        Assert.Equal(FrameError.BadRecordSize, InputServiceProtocol.TryParseHeader(frame, out _));
    }

    [Fact]
    public void RecordValidation()
    {
        static FrameError Patch(InputRecord r, int offset, Action<byte[], int> patch)
        {
            byte[] f = InputServiceProtocol.EncodeRequest(InputOp.SendInput, 1, new[] { r });
            patch(f, InputServiceProtocol.HeaderSize + offset);
            return InputServiceProtocol.TryParseRequest(f, out _, out _);
        }
        // INPUT_HARDWARE (2) and junk kinds.
        Assert.Equal(FrameError.BadKind, Patch(Move, 0, (f, o) => f[o] = 2));
        Assert.Equal(FrameError.BadKind, Patch(Move, 0, (f, o) => f[o] = 0xFF));
        Assert.Equal(FrameError.BadReserved, Patch(Move, 1, (f, o) => f[o] = 1));
        Assert.Equal(FrameError.BadReserved, Patch(Move, 6, (f, o) => f[o] = 1));
        // Unknown flag bits (e.g. MOUSEEVENTF 0x10000, KEYEVENTF 0x10).
        Assert.Equal(FrameError.BadFlags, Patch(Move, 20, (f, o) => BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(o), 0x10000)));
        Assert.Equal(FrameError.BadFlags, Patch(KeyUp, 20, (f, o) => BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(o), 0x10)));
        // Fields of the other union member must be zero.
        Assert.Equal(FrameError.BadReserved, Patch(KeyUp, 8, (f, o) => BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(o), 5)));
        Assert.Equal(FrameError.BadReserved, Patch(Move, 2, (f, o) => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(o), 0x41)));
    }

    [Fact]
    public void RandomGarbageNeverThrows()
    {
        var rng = new Random(1234);
        var dest = new InputRecord[InputServiceProtocol.MaxBatch];
        for (int i = 0; i < 20000; i++)
        {
            var buf = new byte[rng.Next(0, 200)];
            rng.NextBytes(buf);
            if (buf.Length >= 4 && rng.Next(2) == 0) BinaryPrimitives.WriteUInt32LittleEndian(buf, InputServiceProtocol.RequestMagic);
            if (buf.Length >= 6 && rng.Next(2) == 0) BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4), InputServiceProtocol.Version);
            var e = InputServiceProtocol.TryParseHeader(buf, out var h);
            if (e == FrameError.None)
            {
                Assert.InRange(h.Count, 0, InputServiceProtocol.MaxBatch);
                InputServiceProtocol.TryParseRecords(buf.AsSpan(InputServiceProtocol.HeaderSize), h.Count, dest);
            }
            InputServiceProtocol.TryParseRequest(buf, out _, out _);
            InputServiceProtocol.TryParseResponse(buf, 1, out _);
        }
    }

    [Fact]
    public void ResponseRoundTrip()
    {
        var r = new InputResponse(InputStatus.Partial, 42, 1, 5, -1920, 1080, true, true);
        byte[] bytes = InputServiceProtocol.EncodeResponse(r);
        Assert.Equal(InputServiceProtocol.ResponseSize, bytes.Length);
        Assert.True(InputServiceProtocol.TryParseResponse(bytes, 42, out var back));
        Assert.Equal(r, back);
    }

    [Fact]
    public void ResponseWithWrongSequenceOrMagicIsRejected()
    {
        byte[] bytes = InputServiceProtocol.EncodeResponse(new InputResponse(InputStatus.Ok, 42, 1, 0, 0, 0, false, false));
        Assert.False(InputServiceProtocol.TryParseResponse(bytes, 43, out _));
        Assert.False(InputServiceProtocol.TryParseResponse(bytes.AsSpan(0, 31), 42, out _));
        bytes[0] ^= 0xFF;
        Assert.False(InputServiceProtocol.TryParseResponse(bytes, 42, out _));

        // An error for a header that couldn't be parsed carries seq 0 and is still understood.
        byte[] bad = InputServiceProtocol.EncodeResponse(new InputResponse(InputStatus.BadVersion, 0, 0, 0, 0, 0, false, false));
        Assert.True(InputServiceProtocol.TryParseResponse(bad, 7, out var r));
        Assert.Equal(InputStatus.BadVersion, r.Status);
        byte[] okZero = InputServiceProtocol.EncodeResponse(new InputResponse(InputStatus.Ok, 0, 1, 0, 0, 0, false, false));
        Assert.False(InputServiceProtocol.TryParseResponse(okZero, 7, out _));
    }
}

public class InputPipeSecurityTests
{
    const string User = "S-1-5-21-1004336348-1177238915-682003330-1001";
    const string OtherUser = "S-1-5-21-1004336348-1177238915-682003330-1002";
    const string Everyone = "S-1-1-0", AuthenticatedUsers = "S-1-5-11", Interactive = "S-1-5-4", Anonymous = "S-1-5-7",
        Users = "S-1-5-32-545", AllAppPackages = "S-1-15-2-1";

    static readonly string Sddl = InputPipeSecurity.BuildSddl(User);
    const uint Client = InputPipeSecurity.ClientAccess;

    [Fact]
    public void DescriptorShape()
    {
        Assert.Equal("O:SYG:SYD:P(A;;FA;;;SY)(A;;0x120083;;;BA)(A;;0x120083;;;" + User + ")S:(ML;;NWNR;;;ME)", Sddl);
        var sd = InputPipeSecurity.Parse(Sddl);
        Assert.Equal(InputPipeSecurity.SystemSid, sd.Owner);
        Assert.True(sd.DaclProtected);
        Assert.Equal(3, sd.Dacl.Count);
        Assert.All(sd.Dacl, a => Assert.Equal("A", a.Type));
        Assert.Equal(new InputPipeSecurity.Label(IntegrityLevel.Medium, NoWriteUp: true, NoReadUp: true), sd.MandatoryLabel);
        Assert.Equal(0x120083u, Client);
    }

    [Fact]
    public void OnlySystemCanCreatePipeInstancesOrChangeSecurity()
    {
        const uint create = InputPipeSecurity.FileCreatePipeInstance;
        Assert.True(InputPipeSecurity.AccessCheck(Sddl, new[] { InputPipeSecurity.SystemSid }, IntegrityLevel.System, InputPipeSecurity.FileAllAccess));
        foreach (var sids in new[] { new[] { User }, new[] { User, InputPipeSecurity.AdministratorsSid } })
        {
            Assert.False(InputPipeSecurity.AccessCheck(Sddl, sids, IntegrityLevel.High, create));
            Assert.False(InputPipeSecurity.AccessCheck(Sddl, sids, IntegrityLevel.High, InputPipeSecurity.WriteDac));
            Assert.False(InputPipeSecurity.AccessCheck(Sddl, sids, IntegrityLevel.High, InputPipeSecurity.WriteOwner));
        }
        // GENERIC_WRITE on a pipe maps to FILE_GENERIC_WRITE, which includes FILE_APPEND_DATA (= create instance).
        Assert.Equal(0u, Client & create);
    }

    [Fact]
    public void LegitimateClientsCanConnect()
    {
        // Non-elevated app: standard user, or an admin's filtered token (Administrators is deny-only).
        Assert.True(InputPipeSecurity.AccessCheck(Sddl, new[] { User, Everyone, AuthenticatedUsers, Interactive, Users }, IntegrityLevel.Medium, Client));
        // Elevated app.
        Assert.True(InputPipeSecurity.AccessCheck(Sddl, new[] { User, InputPipeSecurity.AdministratorsSid, Everyone }, IntegrityLevel.High, Client));
        // Another admin account that elevated (Administrators enabled).
        Assert.True(InputPipeSecurity.AccessCheck(Sddl, new[] { OtherUser, InputPipeSecurity.AdministratorsSid }, IntegrityLevel.High, Client));
    }

    [Fact]
    public void EveryoneElseIsDenied()
    {
        // Another user (fast user switching / RDP), even when interactive.
        Assert.False(InputPipeSecurity.AccessCheck(Sddl, new[] { OtherUser, Everyone, AuthenticatedUsers, Interactive, Users }, IntegrityLevel.Medium, Client));
        Assert.False(InputPipeSecurity.AccessCheck(Sddl, new[] { Anonymous, Everyone }, IntegrityLevel.Medium, Client));
        // AppContainer (not listed) and well-known groups never appear in the DACL.
        Assert.False(InputPipeSecurity.AccessCheck(Sddl, new[] { AllAppPackages, Everyone }, IntegrityLevel.Low, Client));
        var sids = InputPipeSecurity.Parse(Sddl).Dacl.Select(a => a.Sid).ToList();
        Assert.DoesNotContain(Everyone, sids);
        Assert.DoesNotContain(AuthenticatedUsers, sids);
        Assert.DoesNotContain(Interactive, sids);
        Assert.DoesNotContain(Users, sids);
        Assert.DoesNotContain(AllAppPackages, sids);
    }

    [Theory]
    [InlineData(IntegrityLevel.Untrusted)]
    [InlineData(IntegrityLevel.Low)]
    public void LowIntegrityProcessesOfTheSameUserCannotReadOrWrite(IntegrityLevel il)
    {
        Assert.False(InputPipeSecurity.AccessCheck(Sddl, new[] { User }, il, Client));
        Assert.False(InputPipeSecurity.AccessCheck(Sddl, new[] { User }, il, InputPipeSecurity.FileWriteData));
        Assert.False(InputPipeSecurity.AccessCheck(Sddl, new[] { User }, il, InputPipeSecurity.FileReadData));
        Assert.True(InputPipeSecurity.AccessCheck(Sddl, new[] { User }, IntegrityLevel.Medium, InputPipeSecurity.FileWriteData));
    }

    [Fact]
    public void NobodyLoggedOnMeansSystemAndAdministratorsOnly()
    {
        string sddl = InputPipeSecurity.BuildSddl(null);
        Assert.Equal(2, InputPipeSecurity.Parse(sddl).Dacl.Count);
        Assert.False(InputPipeSecurity.AccessCheck(sddl, new[] { User }, IntegrityLevel.Medium, Client));
        Assert.True(InputPipeSecurity.AccessCheck(sddl, new[] { User, InputPipeSecurity.AdministratorsSid }, IntegrityLevel.High, Client));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("S-1-1-0")]              // Everyone
    [InlineData("S-1-5-11")]             // Authenticated Users
    [InlineData("S-1-5-4")]              // INTERACTIVE
    [InlineData("S-1-5-32-545")]         // BUILTIN\Users
    [InlineData("WD")]
    [InlineData("S-1-5-21-1-2-3-1001)(A;;FA;;;WD")] // SDDL injection
    [InlineData("S-1-5-21-1-2-3-1001 ")]
    public void OnlyRealUserSidsAreAdded(string? sid)
    {
        Assert.False(InputPipeSecurity.IsValidUserSid(sid));
        Assert.Equal(InputPipeSecurity.BuildSddl(null), InputPipeSecurity.BuildSddl(sid));
    }

    [Theory]
    [InlineData(User)]
    [InlineData("S-1-12-1-3570128826-1231849539-2617428136-1563640583")] // Entra ID account
    public void UserSidsAreAccepted(string sid) => Assert.True(InputPipeSecurity.IsValidUserSid(sid));
}

public class InputRoutingTests
{
    [Theory]
    [InlineData(false, false, true, InputRoute.Local)]
    [InlineData(false, false, false, InputRoute.Local)]
    [InlineData(true, false, true, InputRoute.Service)]
    [InlineData(false, true, true, InputRoute.Service)]
    [InlineData(true, true, true, InputRoute.Service)]
    [InlineData(true, false, false, InputRoute.Local)]
    [InlineData(false, true, false, InputRoute.Local)]
    public void Decide(bool secure, bool localBlocked, bool serviceUsable, InputRoute expected) =>
        Assert.Equal(expected, InputRouting.Decide(secure, localBlocked, serviceUsable));

    [Fact]
    public void NormalDesktopAlwaysUsesTheFastPath()
    {
        var r = new InputRouter();
        for (double t = 0; t < 10; t += 0.001) Assert.Equal(InputRoute.Local, r.Decide(t));
    }

    [Fact]
    public void SecureDesktopUsesTheServiceUntilItCloses()
    {
        var r = new InputRouter();
        Assert.True(r.SetSecureDesktop(true));
        Assert.False(r.SetSecureDesktop(true));
        Assert.Equal(InputRoute.Service, r.Decide(1));
        r.OnServiceOk();
        Assert.Equal(InputRoute.Service, r.Decide(2));
        Assert.True(r.SetSecureDesktop(false));
        Assert.Equal(InputRoute.Local, r.Decide(3));
    }

    [Fact]
    public void LocalFailureUsesTheServiceBrieflyThenRetriesLocal()
    {
        var r = new InputRouter();
        r.OnLocalBlocked(10);
        Assert.Equal(InputRoute.Service, r.Decide(10.1));
        Assert.Equal(InputRoute.Service, r.Decide(10 + InputRouter.LocalRetrySeconds - 0.01));
        Assert.Equal(InputRoute.Local, r.Decide(10 + InputRouter.LocalRetrySeconds));
    }

    [Fact]
    public void MissingServiceBacksOffAndFallsBackToLocal()
    {
        var r = new InputRouter();
        r.SetSecureDesktop(true);
        Assert.Equal(1, r.OnServiceFailed(0));
        Assert.Equal(InputRoute.Local, r.Decide(0.5));
        Assert.Equal(InputRoute.Service, r.Decide(1.0));
        Assert.Equal(2, r.OnServiceFailed(1));
        Assert.Equal(4, r.OnServiceFailed(3));
        for (int i = 0; i < 20; i++) r.OnServiceFailed(100);
        Assert.Equal(InputRouter.ServiceRetryMaxSeconds, r.Service.NextAttemptAt - 100);
        Assert.Equal(InputRoute.Local, r.Decide(129));
        r.OnServiceOk();
        Assert.Equal(InputRoute.Service, r.Decide(129));
        Assert.Equal(0, r.Service.Failures);
    }

    [Fact]
    public void IncompatibleServiceIsLeftAloneForAMinute()
    {
        var r = new InputRouter();
        r.SetSecureDesktop(true);
        r.OnServiceIncompatible(0);
        Assert.Equal(InputRoute.Local, r.Decide(InputRouter.IncompatibleHoldSeconds - 1));
        Assert.Equal(InputRoute.Service, r.Decide(InputRouter.IncompatibleHoldSeconds));
    }
}

public class SecureDesktopPolicyTests
{
    static AutoPauseInput NoForeground(FullscreenNotifyState notify = FullscreenNotifyState.None, bool steam = false, bool secure = false) =>
        new(new ForegroundIdentity(""), "", false, notify, SteamGameRunning: steam, SecureDesktop: secure);

    [Fact]
    public void ForegroundNullWithoutSecureDesktopDoesNotPause()
    {
        // GetForegroundWindow() == NULL (focus in transit, or our own probe failed): nothing to pause for.
        Assert.Null(AutoPausePolicy.Decide(NoForeground()).Reason);
    }

    [Theory]
    [InlineData(FullscreenNotifyState.None, false)]
    [InlineData(FullscreenNotifyState.Busy, false)]
    [InlineData(FullscreenNotifyState.D3DFullScreen, false)]
    [InlineData(FullscreenNotifyState.Presentation, true)]
    [InlineData(FullscreenNotifyState.Busy, true)]
    public void SecureDesktopNeverAutoPauses(FullscreenNotifyState notify, bool steam)
    {
        var d = AutoPausePolicy.Decide(NoForeground(notify, steam, secure: true), new[] { "" }, null);
        Assert.Null(d.Reason);
        Assert.False(d.FullscreenVideo);
        // Without the secure desktop the same inputs keep their old behaviour.
        if (steam) Assert.Equal("Steam game", AutoPausePolicy.Decide(NoForeground(notify, steam)).Reason);
        else if (notify != FullscreenNotifyState.None) Assert.Equal("fullscreen game", AutoPausePolicy.Decide(NoForeground(notify)).Reason);
    }

    [Fact]
    public void SecureDesktopEvenOverridesAPauseListGame()
    {
        var game = new AutoPauseInput(new ForegroundIdentity("eldenring"), "ELDEN RING", true, FullscreenNotifyState.D3DFullScreen, SecureDesktop: true);
        Assert.Null(AutoPausePolicy.Decide(game, new[] { "eldenring" }).Reason);
        Assert.Equal("eldenring", AutoPausePolicy.Decide(game with { SecureDesktop = false }, new[] { "eldenring" }).Reason);
    }

    [Fact]
    public void UacOverAGameKeepsTheOptionsOverride()
    {
        var t = new GameExitOverrideTracker();
        Assert.False(t.Update("Steam game", secureDesktop: false, manualPaused: false, anyOverride: true));
        // UAC prompt: PauseMonitor reports no reason, but that is not the game exiting.
        Assert.False(t.Update(null, secureDesktop: true, manualPaused: false, anyOverride: true));
        Assert.False(t.Update(null, secureDesktop: true, manualPaused: false, anyOverride: true));
        // Back on the desktop with the game still in front.
        Assert.False(t.Update("Steam game", secureDesktop: false, manualPaused: false, anyOverride: true));
        // The game really exits: the override goes.
        Assert.True(t.Update(null, secureDesktop: false, manualPaused: false, anyOverride: true));
    }

    [Fact]
    public void CreateShortPressDoesNothingWithoutAForegroundWindow() =>
        Assert.Equal(CreateShortPressAction.None, CreateShortPress.Decide("", ""));
}

public class InputServiceSupervisorTests
{
    const uint None = WorkerSupervisorPolicy.NoSession;

    [Theory]
    [InlineData(None, false, None, WorkerAction.None)]
    [InlineData(None, true, 1u, WorkerAction.Stop)]
    [InlineData(0u, true, 1u, WorkerAction.Stop)]
    [InlineData(1u, false, None, WorkerAction.Start)]
    [InlineData(1u, true, 1u, WorkerAction.None)]
    [InlineData(2u, true, 1u, WorkerAction.Restart)]
    public void PeriodicReconcile(uint console, bool alive, uint workerSession, WorkerAction expected) =>
        Assert.Equal(expected, WorkerSupervisorPolicy.Reconcile(console, alive, workerSession));

    [Fact]
    public void SessionEvents()
    {
        // Fast user switch: console moves to session 2.
        Assert.Equal(WorkerAction.Restart, WorkerSupervisorPolicy.Reconcile(2, true, 1, SessionChange.ConsoleConnect, 2));
        // Console disconnected (RDP took it): no console session, worker stops.
        Assert.Equal(WorkerAction.Stop, WorkerSupervisorPolicy.Reconcile(None, true, 1, SessionChange.ConsoleDisconnect, 1));
        // User logs on to the console session the worker already serves: restart for the new pipe user.
        Assert.Equal(WorkerAction.Restart, WorkerSupervisorPolicy.Reconcile(1, true, 1, SessionChange.Logon, 1));
        // Unlock / lock of the same session: keep the worker (it already follows Winlogon).
        Assert.Equal(WorkerAction.None, WorkerSupervisorPolicy.Reconcile(1, true, 1, SessionChange.Unlock, 1));
        Assert.Equal(WorkerAction.None, WorkerSupervisorPolicy.Reconcile(1, true, 1, SessionChange.Lock, 1));
        // Unlock with the worker gone: start it.
        Assert.Equal(WorkerAction.Start, WorkerSupervisorPolicy.Reconcile(1, false, None, SessionChange.Unlock, 1));
        // Logoff of the worker's session stops it; a logon in another session doesn't touch it.
        Assert.Equal(WorkerAction.Stop, WorkerSupervisorPolicy.Reconcile(1, true, 1, SessionChange.Logoff, 1));
        Assert.Equal(WorkerAction.None, WorkerSupervisorPolicy.Reconcile(1, true, 1, SessionChange.Logon, 3));
    }

    [Fact]
    public void SpawnBackoffDoublesAndCaps()
    {
        var b = new RetryBackoff(1, 30);
        Assert.True(b.CanAttempt(0));
        Assert.Equal(new double[] { 1, 2, 4, 8, 16, 30, 30 }, Enumerable.Range(0, 7).Select(_ => b.Fail(0)));
        Assert.False(b.CanAttempt(29.9));
        Assert.True(b.CanAttempt(30));
        b.Reset();
        Assert.True(b.CanAttempt(0));
        b.Hold(0, 3);
        Assert.False(b.CanAttempt(2.9));
        Assert.Equal(0, b.Failures);
    }

    [Fact]
    public void CommandLineModes()
    {
        Assert.Equal(InputServiceCommand.None, InputServiceArgs.Parse(Array.Empty<string>()).Command);
        Assert.Equal(InputServiceCommand.None, InputServiceArgs.Parse(new[] { "--wait-pid", "12" }).Command);
        Assert.Equal(InputServiceCommand.Service, InputServiceArgs.Parse(new[] { "--input-service" }).Command);
        Assert.Equal(InputServiceCommand.Install, InputServiceArgs.Parse(new[] { "--INSTALL-INPUT-SERVICE" }).Command);
        Assert.Equal(InputServiceCommand.Uninstall, InputServiceArgs.Parse(new[] { "--uninstall-input-service" }).Command);
        var w = InputServiceArgs.Parse(new[] { "--input-worker", "--service-pid", "4242" });
        Assert.Equal(new InputServiceInvocation(InputServiceCommand.Worker, 4242), w);
        Assert.Null(InputServiceArgs.Parse(new[] { "--input-worker", "--service-pid", "-1" }).ServicePid);
        Assert.Null(InputServiceArgs.Parse(new[] { "--input-worker", "--service-pid" }).ServicePid);
        // The startup-task helper is not mistaken for a service mode.
        Assert.Equal(InputServiceCommand.None, InputServiceArgs.Parse(StartupTaskArgs.Build(StartupTaskOp.Create, "PC\\jack")).Command);
    }

    [Fact]
    public void BinPathIsQuotedAndRoundTrips()
    {
        string exe = @"C:\Program Files\GamepadMouseBar\InputService\GamepadMouseBar.exe";
        string bin = InputServiceArgs.ServiceBinPath(exe);
        Assert.Equal("\"" + exe + "\" --input-service", bin);
        Assert.Equal(new[] { exe, "--input-service" }, WinArgs.Split(bin));
        Assert.Equal(new[] { exe, "--input-worker", "--service-pid", "77" }, WinArgs.Split(InputServiceArgs.WorkerCommandLine(exe, 77)));
        Assert.Throws<ArgumentException>(() => InputServiceArgs.ServiceBinPath("C:\\a\" --evil"));
        Assert.Throws<ArgumentException>(() => InputServiceArgs.ServiceBinPath(""));
    }

    [Fact]
    public void InstallPaths()
    {
        Assert.Equal(@"C:\Program Files\GamepadMouseBar\InputService", InputServicePaths.InstallDir(@"C:\Program Files\"));
        Assert.Equal(@"C:\Program Files\GamepadMouseBar\InputService\GamepadMouseBar.exe", InputServicePaths.InstalledExe(@"C:\Program Files"));
        Assert.Equal(@"C:\Program Files\GamepadMouseBar\InputService\logs", InputServicePaths.LogDir(@"C:\Program Files"));
        Assert.True(InputServicePaths.IsInside(@"c:\program files\gamepadmousebar\inputservice\GamepadMouseBar.exe", @"C:\Program Files\GamepadMouseBar\InputService"));
        Assert.False(InputServicePaths.IsInside(@"C:\Program Files\GamepadMouseBar\InputServiceEvil\x.exe", @"C:\Program Files\GamepadMouseBar\InputService"));
        Assert.True(InputServicePaths.SamePath(@"C:/Program Files/GamepadMouseBar/InputService/GamepadMouseBar.exe", InputServicePaths.InstalledExe(@"C:\Program Files")));
    }

    [Fact]
    public void UiText()
    {
        Assert.Equal("安全桌面输入服务：运行中", InputServiceText.MenuLabel(InputServiceState.Running, zh: true));
        Assert.Equal("Secure Desktop Input Service: Not installed", InputServiceText.MenuLabel(InputServiceState.NotInstalled, zh: false));
        Assert.Contains("reinstall", InputServiceText.Detail(InputServiceState.Running, zh: false, needsUpdate: true));
        Assert.DoesNotContain("reinstall", InputServiceText.Detail(InputServiceState.NotInstalled, zh: false, needsUpdate: true));
        foreach (var s in Enum.GetValues<InputServiceState>())
        {
            Assert.False(string.IsNullOrWhiteSpace(InputServiceText.State(s, true)));
            Assert.False(string.IsNullOrWhiteSpace(InputServiceText.State(s, false)));
        }
    }
}
