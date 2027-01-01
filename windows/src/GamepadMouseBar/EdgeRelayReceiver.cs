using System.Net;
using System.Net.Sockets;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal sealed class EdgeRelayReceiver : IDisposable
{
    readonly int _port;
    readonly string _secret;
    readonly Action<EdgeRelayPacket> _dispatch;
    readonly EdgeRelayReplayWindow _replay = new();
    // type_text retransmits (new seq, same msg_id) pass the replay window; this types them once.
    readonly EdgeRelayMsgIdDedup _textDedup = new();
    /// <summary>A Mac sends at most 900 bytes per packet; anything far larger is dropped.</summary>
    const int MaxTextBytesAccepted = EdgeRelaySpec.MaxTextBytesAccepted;
    // Edge Relay v2 (EdgeRelayV2.cs). Receive thread only.
    readonly Func<(PcHealth Health, string? RemoteSender)>? _health;
    readonly EdgeRelayRateLimiter _remoteLimiter = new();
    readonly RateLimiter _remoteDropLog = RateLimiter.Synchronized(ErrorLogInterval);
    readonly RateLimiter _skewReply = new(1.0);
    long _replySeq;
    /// <summary>Replies carry their own sender id: a restarted PC app is a new replay-window key on the Mac.</summary>
    readonly string _replySender = Environment.MachineName + "#" + Random.Shared.Next().ToString("x", System.Globalization.CultureInfo.InvariantCulture);
    volatile UdpClient? _udp;
    Thread? _thread;
    volatile bool _running;
    volatile bool _bound;
    volatile bool _rebind;
    int _bindAttempt;
    int _bindFailures;
    readonly ManualResetEvent _stop = new(false);
    readonly AutoResetEvent _kick = new(false);
    // Bind failures: the first is logged at once, then at most once a minute (with the count).
    readonly RateLimiter _bindLog = RateLimiter.Synchronized(60);
    readonly RateLimiter _errorLog = RateLimiter.Synchronized(ErrorLogInterval);
    readonly EdgeRelayDropDiagnostics _drops = new();
    readonly Action<double>? _onPersistentSkew;
    const double ErrorLogInterval = 10.0;
    /// <summary>Receive errors in a row (no packet in between) before the socket is rebuilt.</summary>
    const int MaxConsecutiveReceiveErrors = 20;
    /// <summary>WSAIoctl SIO_UDP_CONNRESET: stop ICMP "port unreachable" (after a pong to a Mac that
    /// went away) from surfacing as WSAECONNRESET on the next Receive.</summary>
    const int SioUdpConnReset = -1744830452;

    volatile bool _voiceActive;
    /// <summary>voice_status partial packets since the last other voice_status (receive thread).</summary>
    int _partialCount;
    /// <summary>listening keepalives (same sender + session as the last logged listening) since the
    /// last logged voice_status; the Mac re-sends listening every 5 s for the HUD (receive thread).</summary>
    int _keepaliveCount;
    string? _lastListeningKey;
    const double VoiceSafetyTimeoutSec = EdgeRelaySpec.PcVoiceDownSafetySeconds;
    System.Threading.Timer? _voiceTimer;

    /// <param name="onPersistentSkew">Called (receive thread, rate limited) when every packet has been
    /// rejected for clock skew for a while; the argument is the observed skew in seconds.</param>
    /// <param name="health">Engine health snapshot for pc_status (any thread, cheap). Null: answer pings
    /// with the legacy pong only.</param>
    public EdgeRelayReceiver(int port, string secret, Action<EdgeRelayPacket> dispatch, Action<double>? onPersistentSkew = null,
        Func<(PcHealth Health, string? RemoteSender)>? health = null)
    {
        _port = port;
        _secret = secret;
        _dispatch = dispatch;
        _onPersistentSkew = onPersistentSkew;
        _health = health;
    }

    public string LastReceivedDescription { get; private set; } = "";

    /// <summary>True while the UDP port is bound and the receive loop runs.</summary>
    public bool IsBound => _bound;

    /// <summary>
    /// Starts the receive thread. Binding is retried for as long as the receiver lives (1 s, 2 s, 5 s,
    /// then every 10 s): at boot / resume the network stack may not be ready yet, or another process
    /// may hold the port for a moment. One failure never disables the relay for the whole session.
    /// </summary>
    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { Name = "GMB-EdgeRelay", IsBackground = true };
        _thread.Start();
    }

    /// <summary>Resume / network change: if the port is not bound, retry now (backoff restarts).</summary>
    public void EnsureBound(string reason)
    {
        if (!_running || _bound) return;
        Interlocked.Exchange(ref _bindAttempt, 0);
        Logger.Write("edgeRelay: not bound, retrying now (" + reason + ")");
        _kick.Set();
    }

    /// <summary>Closes and rebinds the socket (e.g. after the network stack was reset).</summary>
    public void Rebind(string reason)
    {
        if (!_running) return;
        Logger.Write("edgeRelay: rebind requested (" + reason + ")");
        _rebind = true;
        Interlocked.Exchange(ref _bindAttempt, 0);
        try { _udp?.Close(); } catch { /* the loop rebinds */ }
        _kick.Set();
    }

    void Run()
    {
        var waits = new WaitHandle[] { _stop, _kick };
        while (_running)
        {
            UdpClient? udp = null;
            try
            {
                udp = TryBind();
                if (udp == null)
                {
                    int attempt = Interlocked.Increment(ref _bindAttempt) - 1;
                    if (WaitHandle.WaitAny(waits, BindRetrySchedule.DelayMs(attempt)) == 0) break;
                    continue;
                }
                ListenLoop(udp);
            }
            catch (Exception ex)
            {
                // Never let the relay thread die: log, back off, bind again.
                if (_errorLog.TryAcquire(Now())) Logger.Write("edgeRelay: receiver loop failed: " + ex.Message);
                if (_stop.WaitOne(1000)) break;
            }
            finally
            {
                _bound = false;
                _udp = null;
                try { udp?.Dispose(); } catch { }
            }
            // The socket died or a rebind was asked for: a short pause so a broken stack cannot spin.
            if (_running && !_rebind && _stop.WaitOne(500)) break;
            _rebind = false;
        }
    }

    UdpClient? TryBind()
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, _port));
            try { udp.Client.IOControl(SioUdpConnReset, new byte[] { 0 }, null); }
            catch { /* optional; not available off Windows */ }
            _udp = udp;
            _bound = true;
            int failures = Interlocked.Exchange(ref _bindFailures, 0);
            Interlocked.Exchange(ref _bindAttempt, 0);
            Logger.Write($"edgeRelay: receiver started on port {_port}" + (failures > 0 ? $" (after {failures} failed bind attempt(s))" : ""));
            return udp;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            try { udp?.Dispose(); } catch { }
            int failures = Interlocked.Increment(ref _bindFailures);
            int attempt = Volatile.Read(ref _bindAttempt);
            if (_bindLog.TryAcquire(Now(), out int suppressed))
                Logger.Write($"edgeRelay: failed to bind port {_port}: {ex.Message} (attempt {failures}" +
                    (suppressed > 0 ? $", {suppressed} more since the last log" : "") +
                    $"); retrying in {BindRetrySchedule.DelaySeconds(attempt):0} s");
            return null;
        }
    }

    void ListenLoop(UdpClient udp)
    {
        int errors = 0;
        while (_running && !_rebind)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = udp.Receive(ref remote);
                errors = 0;
                ProcessPacket(udp, data, data.Length, remote);
            }
            catch (SocketException) when (!_running || _rebind) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex)
            {
                LogError("receive error: " + ex.Message);
                if (++errors >= MaxConsecutiveReceiveErrors)
                {
                    Logger.Write("edgeRelay: " + errors + " receive errors in a row, rebuilding the socket");
                    return;
                }
                if (ex is SocketException && _stop.WaitOne(50)) return;
            }
        }
    }

    static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    void Drop(EdgeRelayDropReason reason, double skew = 0, string? detail = null)
    {
        var d = _drops.OnDrop(reason, Now(), skew, detail);
        if (d.Log) Logger.Write("edgeRelay: " + d.Message);
        if (d.ShowNotice)
        {
            Logger.Write("edgeRelay: persistent clock skew " + skew.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture) + " s, notifying");
            try { _onPersistentSkew?.Invoke(skew); }
            catch (Exception ex) { LogError("skew notice failed: " + ex.Message); }
        }
    }

    void ProcessPacket(UdpClient udp, byte[] data, int length, IPEndPoint remote)
    {
        string addr = remote.Address.ToString();
        if (!EdgeRelayNetwork.IsPrivateIP(addr))
        {
            Drop(EdgeRelayDropReason.NonPrivateSource, detail: addr);
            return;
        }
        // Size first: nothing large is ever parsed, hashed or deduplicated.
        if (length > EdgeRelaySpec.MaxPacketBytes)
        {
            Drop(EdgeRelayDropReason.Oversize, detail: length + " bytes from " + addr);
            return;
        }

        var split = EdgeRelayCodec.Split(data, length);
        if (split == null)
        {
            Drop(EdgeRelayDropReason.Malformed, detail: addr);
            return;
        }
        var (json, hmac) = split.Value;

        if (!EdgeRelayHmac.Verify(json, hmac, _secret))
        {
            Drop(EdgeRelayDropReason.HmacMismatch, detail: addr);
            return;
        }

        var packet = EdgeRelayCodec.Decode(json);
        if (packet == null)
        {
            Drop(EdgeRelayDropReason.Undecodable, detail: addr);
            return;
        }

        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var replayResult = _replay.Check(packet.Sender, packet.Timestamp, packet.Sequence, now);
        if (replayResult is EdgeRelayReplayWindow.Result.TimestampTooOld or EdgeRelayReplayWindow.Result.TimestampTooNew)
        {
            // A signed ping from a Mac whose clock is off: answer with pc_status anyway (at most once a
            // second, health data only, nothing is executed) so the Mac can show the skew on its HUD.
            if (packet.Type == EdgeRelayPacketType.Ping && _health != null && _skewReply.TryAcquire(now))
                SendPcStatus(udp, remote, packet, now);
            // Sender timestamp − our clock: the clocks must agree within ±30 s (anti-replay).
            Drop(EdgeRelayDropReason.ClockSkew, packet.Timestamp - now, (packet.Sender ?? "unknown") + " " + addr);
            return;
        }
        if (replayResult != EdgeRelayReplayWindow.Result.Ok)
        {
            Drop(EdgeRelayDropReason.Replay, detail: (packet.Sender ?? "unknown") + " " + addr);
            return;
        }
        _drops.OnAccepted();

        if (packet.Type == EdgeRelayPacketType.Ping)
        {
            if (_health != null) SendPcStatus(udp, remote, packet, now);
            else SendPong(udp, remote, now);
            return;
        }

        if (packet.Type is EdgeRelayPacketType.PcStatus or EdgeRelayPacketType.TypeTextAck or EdgeRelayPacketType.Pong)
            return;   // PC -> Mac types: never acted on here

        if (packet.Type == EdgeRelayPacketType.RemoteMode || EdgeRelaySpec.IsRemoteInput(packet.Type))
        {
            // 60-100 Hz while the emergency mouse runs: rate limited, never logged per packet. The
            // engine applies the acceptance gate (session + 0 controllers) on the cursor thread.
            if (!_remoteLimiter.TryAcquire(packet.Type, now))
            {
                if (_remoteDropLog.TryAcquire(now, out int suppressed))
                    Logger.Write("edgeRelay: rate limited " + EdgeRelayCodec.TypeToString(packet.Type) + " from " + (packet.Sender ?? "unknown")
                        + (suppressed > 0 ? " (" + suppressed + " more)" : ""));
                return;
            }
            if (packet.Type == EdgeRelayPacketType.RemoteMode)
                LastReceivedDescription = "remote_mode " + (packet.Enabled == true ? "on" : "off") + " · " + DateTime.Now.ToString("HH:mm:ss");
            _dispatch(packet);
            return;
        }

        if (packet.Type == EdgeRelayPacketType.TypeText)
        {
            // Size before dedup: an oversize copy never claims the msg_id of a valid one.
            int bytes = System.Text.Encoding.UTF8.GetByteCount(packet.Text ?? "");
            if (bytes > MaxTextBytesAccepted)
            {
                SendAck(udp, remote, packet.MsgId, "rejected", now);
                Drop(EdgeRelayDropReason.Oversize, detail: "type_text " + bytes + " bytes");
                return;
            }
            // Retransmits are expected (3 copies per chunk): every copy is acked (an ack can be lost
            // too), only the first is typed.
            bool first = _textDedup.TryAccept(packet.Sender, packet.MsgId);
            SendAck(udp, remote, packet.MsgId, first ? "accepted" : "duplicate", now);
            if (!first) return;
            // Never log the dictated text itself, only its size.
            Logger.Write($"edgeRelay: type_text msg_id={packet.MsgId} ({bytes} bytes) from {packet.Sender ?? "unknown"} ({addr})");
            LastReceivedDescription = "type_text · " + DateTime.Now.ToString("HH:mm:ss");
            _dispatch(packet);
            return;
        }

        if (packet.Type == EdgeRelayPacketType.VoiceStatus)
        {
            // Live caption updates arrive up to ~7 per second: log the first of a session and the
            // count with the next status; never the text itself.
            string session = packet.Session is int sid ? " session=" + sid : "";
            if (packet.State == VoiceRelayHud.PartialState)
            {
                if (_partialCount++ == 0)
                    Logger.Write($"edgeRelay: voice_status partial (live caption){session} from {packet.Sender ?? "unknown"} ({addr})");
                _dispatch(packet);
                return;
            }
            if (packet.State == "listening" && packet.Session is int ks)
            {
                string key = (packet.Sender ?? "") + "#" + ks;
                if (key == _lastListeningKey)
                {
                    _keepaliveCount++;   // HUD keepalive of a running session: dispatched, not logged
                    _dispatch(packet);
                    return;
                }
                _lastListeningKey = key;
            }
            else _lastListeningKey = null;
            Logger.Write($"edgeRelay: voice_status {packet.State}{session}" +
                         (packet.Reason != null ? " reason=" + packet.Reason : "") +
                         (_partialCount > 0 ? $" after {_partialCount} live caption update(s)" : "") +
                         (_keepaliveCount > 0 ? $" and {_keepaliveCount} keepalive(s)" : "") +
                         $" from {packet.Sender ?? "unknown"} ({addr})");
            _partialCount = 0;
            _keepaliveCount = 0;
            LastReceivedDescription = "voice_status " + packet.State + " · " + DateTime.Now.ToString("HH:mm:ss");
            _dispatch(packet);
            return;
        }

        if (packet.Type == EdgeRelayPacketType.VoiceDown)
        {
            _voiceActive = true;
            StartVoiceTimer();
        }
        else if (packet.Type == EdgeRelayPacketType.VoiceUp)
        {
            _voiceActive = false;
            StopVoiceTimer();
        }

        var typeStr = EdgeRelayCodec.TypeToString(packet.Type);
        Logger.Write($"edgeRelay: {typeStr}" +
                     (packet.Slot != null ? $" slot={packet.Slot}" : "") +
                     $" from {packet.Sender ?? "unknown"} ({addr})");
        LastReceivedDescription = typeStr + (packet.Slot != null ? " " + packet.Slot : "") +
            " · " + DateTime.Now.ToString("HH:mm:ss");
        _dispatch(packet);
    }

    ulong NextReplySeq() => (ulong)Interlocked.Increment(ref _replySeq);

    void SendPcStatus(UdpClient udp, IPEndPoint remote, EdgeRelayPacket ping, double now)
    {
        try
        {
            var (health, remoteSender) = _health!();
            bool remoteAccepted = remoteSender != null && remoteSender == (ping.Sender ?? "") && health.Controllers == 0;
            Reply(udp, remote, EdgeRelayPcStatus.Build(health, ping.Sequence, remoteAccepted, _replySender, NextReplySeq(), now));
        }
        catch (Exception ex)
        {
            LogError("pc_status failed: " + ex.Message);
        }
    }

    void SendAck(UdpClient udp, IPEndPoint remote, string? msgId, string status, double now)
    {
        if (string.IsNullOrEmpty(msgId)) return;
        try { Reply(udp, remote, EdgeRelayPcStatus.Ack(msgId, status, _replySender, NextReplySeq(), now)); }
        catch (Exception ex) { LogError("type_text_ack failed: " + ex.Message); }
    }

    /// <summary>Signs and sends a reply on the bound socket to the datagram's source endpoint.</summary>
    void Reply(UdpClient udp, IPEndPoint remote, EdgeRelayPacket packet)
    {
        string json = EdgeRelayCodec.CanonicalJson(packet);
        string hmac = EdgeRelayHmac.Compute(json, _secret);
        byte[] data = EdgeRelayCodec.Encode(packet, hmac);
        udp.Send(data, data.Length, remote);
    }

    void SendPong(UdpClient udp, IPEndPoint remote, double now)
    {
        try
        {
            var pong = new EdgeRelayPacket
            {
                Version = 1,
                Type = EdgeRelayPacketType.Pong,
                Timestamp = now,
                Sequence = 0,
                Sender = Environment.MachineName,
            };
            string json = EdgeRelayCodec.CanonicalJson(pong);
            string hmac = EdgeRelayHmac.Compute(json, _secret);
            byte[] data = EdgeRelayCodec.Encode(pong, hmac);
            udp.Send(data, data.Length, remote);
        }
        catch (Exception ex)
        {
            LogError("pong failed: " + ex.Message);
        }
    }

    void StartVoiceTimer()
    {
        StopVoiceTimer();
        _voiceTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                if (_voiceActive)
                {
                    Logger.Write("edgeRelay: voice safety timeout, dispatching voice_up");
                    _voiceActive = false;
                    _dispatch(new EdgeRelayPacket { Type = EdgeRelayPacketType.VoiceUp });
                }
            }
            catch (Exception ex) { Logger.Write("edgeRelay: voice safety timeout failed: " + ex.Message); }
        }, null, TimeSpan.FromSeconds(VoiceSafetyTimeoutSec), Timeout.InfiniteTimeSpan);
    }

    void StopVoiceTimer()
    {
        _voiceTimer?.Dispose();
        _voiceTimer = null;
    }

    void LogError(string msg)
    {
        if (_errorLog.TryAcquire(Now(), out int suppressed))
            Logger.Write("edgeRelay: " + msg + (suppressed > 0 ? $" ({suppressed} more suppressed)" : ""));
    }

    public void Dispose()
    {
        _running = false;
        _stop.Set();
        StopVoiceTimer();
        try { _udp?.Close(); } catch { }
        if (_thread != null && Thread.CurrentThread != _thread) _thread.Join(2000);
        try { _udp?.Dispose(); } catch { }
        Logger.Write("edgeRelay: receiver stopped");
    }
}
