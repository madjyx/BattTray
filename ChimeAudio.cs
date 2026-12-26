using System;
using System.IO;
using System.Text;

namespace BattTray
{
    /// <summary>
    /// Generates soft, pleasant, gamer-friendly chime WAV buffers in memory
    /// and plays them asynchronously via winmm PlaySound (zero overlays, zero focus steal).
    /// </summary>
    internal static class ChimeAudio
    {
        private static readonly byte[] LowChimeWav;
        private static readonly byte[] CriticalChimeWav;

        static ChimeAudio()
        {
            // Gentle warm descending bell interval (E5 -> B4) — unmistakable yet calm over game audio
            LowChimeWav = BuildChimeWav(new[]
            {
                new Note(659.25, 0.00, 0.34, 0.22), // E5
                new Note(493.88, 0.16, 0.52, 0.20)  // B4
            });

            // Soft 3-note crystal chime (G5 -> E5 -> B4) for critical <= 10%
            CriticalChimeWav = BuildChimeWav(new[]
            {
                new Note(783.99, 0.00, 0.28, 0.24), // G5
                new Note(659.25, 0.14, 0.32, 0.22), // E5
                new Note(493.88, 0.28, 0.56, 0.22)  // B4
            });
        }

        private struct Note
        {
            public double Freq;
            public double StartSec;
            public double DurSec;
            public double Amp;
            public Note(double f, double s, double d, double a)
            {
                Freq = f; StartSec = s; DurSec = d; Amp = a;
            }
        }

        private static byte[] BuildChimeWav(Note[] notes)
        {
            const int sampleRate = 44100;
            double totalSec = 0;
            foreach (var n in notes)
            {
                if (n.StartSec + n.DurSec > totalSec) totalSec = n.StartSec + n.DurSec;
            }
            totalSec += 0.06;
            int totalSamples = (int)(totalSec * sampleRate);
            double[] mix = new double[totalSamples];

            foreach (var n in notes)
            {
                int startIdx = (int)(n.StartSec * sampleRate);
                int len = (int)(n.DurSec * sampleRate);
                for (int i = 0; i < len && (startIdx + i) < totalSamples; i++)
                {
                    double t = (double)i / sampleRate;
                    // Smooth 6ms attack + silky exponential bell decay
                    double attack = t < 0.006 ? (t / 0.006) : 1.0;
                    double env = attack * Math.Exp(-t * 6.2);
                    // Warm celesta/marimba timbre: fundamental + gentle 2nd & subtle 3rd harmonic
                    double wave =
                        0.76 * Math.Sin(2.0 * Math.PI * n.Freq * t) +
                        0.18 * Math.Sin(2.0 * Math.PI * n.Freq * 2.0 * t) * Math.Exp(-t * 4.0) +
                        0.06 * Math.Sin(2.0 * Math.PI * n.Freq * 3.0 * t) * Math.Exp(-t * 8.0);
                    mix[startIdx + i] += wave * env * n.Amp;
                }
            }

            using (var ms = new MemoryStream(44 + totalSamples * 2))
            using (var bw = new BinaryWriter(ms, Encoding.ASCII))
            {
                int dataBytes = totalSamples * 2;
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataBytes);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1); // PCM
                bw.Write((short)1); // Mono
                bw.Write(sampleRate);
                bw.Write(sampleRate * 2);
                bw.Write((short)2);
                bw.Write((short)16);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataBytes);

                for (int i = 0; i < totalSamples; i++)
                {
                    double v = mix[i];
                    if (v > 0.95) v = 0.95;
                    if (v < -0.95) v = -0.95;
                    bw.Write((short)(v * 32767.0));
                }
                return ms.ToArray();
            }
        }

        public static void PlayLow()
        {
            NativeWin32.PlaySound(LowChimeWav, IntPtr.Zero,
                NativeWin32.SND_MEMORY | NativeWin32.SND_ASYNC | NativeWin32.SND_NODEFAULT);
        }

        public static void PlayCritical()
        {
            NativeWin32.PlaySound(CriticalChimeWav, IntPtr.Zero,
                NativeWin32.SND_MEMORY | NativeWin32.SND_ASYNC | NativeWin32.SND_NODEFAULT);
        }
    }
}
