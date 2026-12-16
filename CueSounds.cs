using System;
using System.IO;
using NAudio.Wave;

namespace MyDynamicIsland
{
    // 13. MULTIMODAL FEEDBACK — sound companions for the two moments that
    // actually mean something (Utility rule: over-feedback is no feedback):
    //   "ok"   — a download COMPLETED (the commit itself)
    //   "call" — an incoming call card RISES (causality: the ring, not the tap)
    // Synthesized in memory (tiny two-tone sine envelopes), never from disk,
    // and fired on the SAME event that changes the pixels — harmony to the
    // frame. Motion-reduced users keep sound: it is non-vestibular feedback,
    // which accessibility guidance explicitly says to keep.
    internal static class CueSounds
    {
        public static volatile bool Enabled;
        static WaveOutEvent? device;
        static readonly object gate = new();

        sealed class Pcm : IWaveProvider
        {
            readonly byte[] data; int pos;
            public Pcm(byte[] pcm, WaveFormat fmt) { data = pcm; WaveFormat = fmt; }
            public WaveFormat WaveFormat { get; }
            public int Read(byte[] buffer, int offset, int count)
            {
                int n = Math.Min(count, data.Length - pos);
                if (n <= 0) return 0;
                Buffer.BlockCopy(data, pos, buffer, offset, n);
                pos += n; return n;
            }
        }

        static readonly (string name, (float hz, float dur)[] notes, float vol)[] Recipes =
        {
            ("ok",   new[] { (739.99f, 0.055f), (987.77f, 0.075f) }, 0.16f),
            ("call", new[] { (523.25f, 0.070f), (0.0f, 0.030f), (659.25f, 0.090f) }, 0.17f),
            ("warn", new[] { (349.23f, 0.075f), (293.66f, 0.110f) }, 0.14f),
        };

        public static void Play(string kind)
        {
            if (!Enabled) return;
            var recipe = Array.Find(Recipes, r => r.name == kind);
            if (recipe.notes == null) return;
            lock (gate)
            {
                try
                {
                    byte[] pcm = BuildPcm(recipe.notes, recipe.vol);
                    device?.Dispose();
                    device = new WaveOutEvent();
                    device.Init(new Pcm(pcm, new WaveFormat(22050, 16, 1)));
                    device.Play();
                }
                catch { }
            }
        }

        static byte[] BuildPcm((float hz, float dur)[] notes, float vol)
        {
            const int rate = 22050;
            int total = 0;
            foreach (var n in notes) total += (int)(n.dur * rate);
            var pcm = new byte[total * 2];
            int off = 0;
            foreach (var (hz, dur) in notes)
            {
                int len = (int)(dur * rate);
                for (int i = 0; i < len; i++)
                {
                    double tsec = (off + i) / (double)rate;
                    double env = Math.Min(1.0, i / 160.0) * Math.Exp(-3.6 * i / (double)len);
                    double s = hz > 0 ? Math.Sin(2 * Math.PI * hz * tsec) * env : 0.0;
                    short v = (short)(s * vol * short.MaxValue);
                    pcm[(off + i) * 2] = (byte)v;
                    pcm[(off + i) * 2 + 1] = (byte)(v >> 8);
                }
                off += len;
            }
            return pcm;
        }
    }
}
