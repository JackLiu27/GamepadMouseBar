using System.Net;
using System.Net.Sockets;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal sealed class EdgeRelayReceiver : IDisposable
{
    readonly int _port;
    readonly string _secret;
    readonly Action<EdgeRelayPacketType, string?> _dispatch;
    readonly EdgeRelayReplayWindow _replay = new();
    UdpClient? _udp;
    Thread? _thread;
    volatile bool _running;
    double _lastErrorLog;
    const double ErrorLogInterval = 10.0;

    volatile bool _voiceActive;
    const double VoiceSafetyTimeoutSec = 60.0;
    System.Threading.Timer? _voiceTimer;

    public EdgeRelayReceiver(int port, string secret, Action<EdgeRelayPacketType, string?> dispatch)
    {
        _port = port;
        _secret = secret;
        _dispatch = dispatch;
    }

    public string LastReceivedDescription { get; private set; } = "";

    public void Start()
    {
        if (_running) return;
        _running = true;
        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, _port));
        }
        catch (SocketException ex)
        {
            _running = false;
            Logger.Write($"edgeRelay: failed to bind port {_port}: {ex.Message}");
            return;
        }
        _thread = new Thread(ListenLoop) { Name = "GMB-EdgeRelay", IsBackground = true };
        _thread.Start();
        Logger.Write($"edgeRelay: receiver started on port {_port}");
    }

    void ListenLoop()
    {
        while (_running)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                byte[] data = _udp!.Receive(ref remote);
                ProcessPacket(data, data.Length, remote);
            }
            catch (SocketException) when (!_running) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                LogError("receive error: " + ex.Message);
            }
        }
    }

    void ProcessPacket(byte[] data, int length, IPEndPoint remote)
    {
        string addr = remote.Address.ToString();
        if (!EdgeRelayNetwork.IsPrivateIP(addr))
        {
            LogError($"rejected non-private IP: {addr}");
            return;
        }

        var split = EdgeRelayCodec.Split(data, length);
        if (split == null)
        {
            LogError("malformed packet (no HMAC separator)");
            return;
        }
        var (json, hmac) = split.Value;

        if (!EdgeRelayHmac.Verify(json, hmac, _secret))
        {
            LogError("HMAC verification failed");
            return;
        }

        var packet = EdgeRelayCodec.Decode(json);
        if (packet == null)
        {
            LogError("failed to decode packet JSON");
            return;
        }

        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var replayResult = _replay.Check(packet.Sender, packet.Timestamp, packet.Sequence, now);
        if (replayResult != EdgeRelayReplayWindow.Result.Ok)
        {
            LogError($"replay check failed: {replayResult}");
            return;
        }

        if (packet.Type == EdgeRelayPacketType.Ping)
        {
            SendPong(remote, now);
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
        _dispatch(packet.Type, packet.Slot);
    }

    void SendPong(IPEndPoint remote, double now)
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
            _udp?.Send(data, data.Length, remote);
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
            if (_voiceActive)
            {
                Logger.Write("edgeRelay: voice safety timeout, dispatching voice_up");
                _voiceActive = false;
                _dispatch(EdgeRelayPacketType.VoiceUp, null);
            }
        }, null, TimeSpan.FromSeconds(VoiceSafetyTimeoutSec), Timeout.InfiniteTimeSpan);
    }

    void StopVoiceTimer()
    {
        _voiceTimer?.Dispose();
        _voiceTimer = null;
    }

    void LogError(string msg)
    {
        double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        if (now - _lastErrorLog < ErrorLogInterval) return;
        _lastErrorLog = now;
        Logger.Write("edgeRelay: " + msg);
    }

    public void Dispose()
    {
        _running = false;
        StopVoiceTimer();
        try { _udp?.Close(); } catch { }
        _udp?.Dispose();
        _thread?.Join(2000);
        Logger.Write("edgeRelay: receiver stopped");
    }
}
