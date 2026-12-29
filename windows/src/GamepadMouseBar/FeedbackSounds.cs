using System.Media;

namespace GamepadMouseBar;

internal enum FeedbackKind { Click, Tick, ModeChange, Confirm }

internal sealed class FeedbackSounds
{
    readonly Dictionary<FeedbackKind, SoundPlayer[]> _players = new();
    readonly Dictionary<FeedbackKind, int> _idx = new();
    readonly object _gate = new();
    double _lastTick = -1;
    public bool Enabled { get; set; } = true;
    public bool Yielded { get; set; }

    public FeedbackSounds()
    {
        Prepare(FeedbackKind.Click, Wav(new[] { (1900.0, 0.030, 1.0, 0.004) }, 0.007));
        Prepare(FeedbackKind.Tick, Wav(new[] { (3300.0, 0.016, 0.8, 0.002) }, 0.0035));
        Prepare(FeedbackKind.ModeChange, Wav(new[] { (1320.0, 0.045, 0.9, 0.004), (1980.0, 0.070, 0.9, 0.004) }, 0.018, 0.012));
        Prepare(FeedbackKind.Confirm, Wav(new[] { (520.0, 0.060, 0.9, 0.004), (260.0, 0.060, 0.5, 0.0) }, 0.020));
    }

    /// <summary>Called from the engine thread and the UI thread (on-screen keyboard).</summary>
    public void Play(FeedbackKind kind)
    {
        if (!Enabled || Yielded) return;
        lock (_gate)
        {
            double now = Native.NowSeconds();
            if (kind == FeedbackKind.Tick)
            {
                if (_lastTick >= 0 && now - _lastTick < 0.035) return;
                _lastTick = now;
            }
            if (!_players.TryGetValue(kind, out var pool) || pool.Length == 0) return;
            int i = _idx.GetValueOrDefault(kind) % pool.Length;
            _idx[kind] = i + 1;
            try { pool[i].Stop(); pool[i].Play(); } catch { /* audio device optional */ }
        }
    }

    void Prepare(FeedbackKind kind, byte[] wav)
    {
        var pool = new SoundPlayer[3];
        for (int i = 0; i < pool.Length; i++)
        {
            var ms = new MemoryStream(wav);
            pool[i] = new SoundPlayer(ms);
            try { pool[i].Load(); } catch { }
        }
        _players[kind] = pool;
    }

    static byte[] Wav((double freq, double dur, double amp, double attack)[] tones, double decay, double gap = 0, int rate = 44100)
    {
        var samples = new List<short>();
        for (int idx = 0; idx < tones.Length; idx++)
        {
            var (freq, dur, amp, attack) = tones[idx];
            int n = (int)(dur * rate);
            bool overlay = tones.Length == 2 && idx == 1 && freq < 600;
            for (int i = 0; i < n; i++)
            {
                double time = (double)i / rate;
                double env = Math.Min(1.0, attack > 0 ? time / attack : 1.0) * Math.Exp(-time / decay);
                double v = Math.Sin(2 * Math.PI * freq * time) * env * amp * 0.6;
                short s = (short)Math.Clamp((int)(v * 32767), -32767, 32767);
                if (overlay)
                {
                    if (i < samples.Count)
                        samples[i] = (short)Math.Clamp(samples[i] + s, -32767, 32767);
                }
                else samples.Add(s);
            }
            if (gap > 0 && idx < tones.Length - 1)
                samples.AddRange(Enumerable.Repeat((short)0, (int)(gap * rate)));
        }
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataSize = samples.Count * 2;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataSize);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(rate);
        bw.Write(rate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataSize);
        foreach (var s in samples) bw.Write(s);
        return ms.ToArray();
    }
}
