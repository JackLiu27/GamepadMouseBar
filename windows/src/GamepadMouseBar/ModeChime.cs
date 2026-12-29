using System.Media;

namespace GamepadMouseBar;

internal static class ModeChime
{
    static readonly byte[] MouseOn = Build(587, 880);
    static readonly byte[] Gamepad = Build(784, 523);

    public static void Play(bool mouseOn)
    {
        byte[] wav = mouseOn ? MouseOn : Gamepad;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                using var ms = new MemoryStream(wav);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch { /* audio device optional */ }
        });
    }

    static byte[] Build(double f0, double f1, int rate = 44100)
    {
        const double dur = 0.060;
        int n = (int)(dur * rate);
        var samples = new short[n * 2];
        WriteTone(samples, 0, n, f0, rate);
        WriteTone(samples, n, n, f1, rate);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataSize = samples.Length * 2;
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

    static void WriteTone(short[] dest, int offset, int n, double freq, int rate)
    {
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / rate;
            double attack = Math.Min(1.0, t / 0.008);
            double release = Math.Min(1.0, (n - 1 - i) / (rate * 0.012));
            double env = attack * release;
            double v = Math.Sin(2 * Math.PI * freq * t) * env * 0.25;
            dest[offset + i] = (short)Math.Clamp((int)(v * 32767), -32767, 32767);
        }
    }
}
