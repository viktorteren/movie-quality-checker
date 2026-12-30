// Atmos MIX (Windows only): plays a movie in MPC-BE or Kodi with the dubbed track in front and the 3D objects of the original
// TrueHD Atmos track at the sides, behind and above. It is computed while the movie plays: nothing is written to the movie.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Linq;

namespace MovieQualityChecker
{
    public static class Mix
    {
        public static bool IsFront(double y, double z) { return y > 0.85 && z < 0.15; }   // on the screen: voices and music, taken from the dubbed track

        // Original Atmos track to take the objects from, null if there is none that can be decoded
        public static Track Objects(IEnumerable<Track> tracks) { return tracks.Where(t => t.Atmos && t.Codec == "truehd" && !t.Extra).OrderByDescending(t => t.Lang == "eng").FirstOrDefault(); }
        // Dubbed tracks that can be mixed with it: one for each language that has no 3D audio of its own
        public static List<Track> Dubs(IEnumerable<Track> tracks)
        {
            Track o = Objects(tracks); if (o == null) return new List<Track>();
            return tracks.Where(t => !t.Extra && !t.Is3D && t.Ch >= 6 && t.Lang != "" && t.Lang != o.Lang && !tracks.Any(x => x.Is3D && x.Lang == t.Lang)).GroupBy(t => t.Lang).Select(g => g.OrderByDescending(t => t.Rank).First()).ToList();
        }

        // Delay in samples of b after a, by phase correlation added to sum (length 2^18, kept between calls). sharp: how clear the peak is
        public static int Delay(float[] a, float[] b, double[] sum, int max, out double sharp)
        {
            int n = sum.Length; double[] re = new double[n], im = new double[n];
            for (int i = 0; i < Math.Min(n / 2, a.Length); i++) { re[i] = a[i]; im[i] = b[i]; }   // two real signals in one transform
            Fft(re, im);
            double[] xr = new double[n], xi = new double[n];
            for (int k = 0; k < n; k++)
            {
                int m = (n - k) & (n - 1);
                double ar = re[k] + re[m], ai = im[k] - im[m], br = im[k] + im[m], bi = re[m] - re[k];
                double r = br * ar + bi * ai, j = bi * ar - br * ai, l = Math.Sqrt(r * r + j * j) + 1e-12;
                xr[k] = r / l; xi[k] = -j / l;   // conjugate: a second forward transform then gives the inverse
            }
            Fft(xr, xi);
            double rms = Math.Sqrt(xr.Sum(x => x * x) / n) + 1e-12; int best = 0;
            for (int k = 0; k < n; k++) sum[k] += xr[k] / rms;
            for (int d = -max; d <= max; d++) if (sum[(d + n) % n] > sum[(best + n) % n]) best = d;
            sharp = sum[(best + n) % n] / (Math.Sqrt(sum.Sum(x => x * x) / n) + 1e-12);
            return best;
        }
        // Which part of the sound of an object at x, y ends up in each channel of a plain surround track (FL FR FC LFE BL BR SL SR); rear, side: which pairs the track has
        public static void Fold(double x, double y, bool rear, bool side, double[] to)
        {
            double front = Math.Max(0, Math.Min(1, y)), back = 1 - front, behind = !rear ? 0 : !side ? 1 : Math.Max(0, Math.Min(1, -y)), right = Math.Max(0, Math.Min(1, (1 + x) / 2));
            to[0] = Math.Sqrt(front * Math.Max(0, Math.Min(1, -x))); to[1] = Math.Sqrt(front * Math.Max(0, Math.Min(1, x))); to[2] = to[3] = 0;   // the centre is never touched: it has the voices
            to[4] = Math.Sqrt(back * behind * (1 - right)); to[5] = Math.Sqrt(back * behind * right); to[6] = Math.Sqrt(back * (1 - behind) * (1 - right)); to[7] = Math.Sqrt(back * (1 - behind) * right);
        }
        public static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit;
                if (i < j) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            double[] c = new double[n / 2], s = new double[n / 2];
            for (int i = 0; i < n / 2; i++) { c[i] = Math.Cos(2 * Math.PI * i / n); s[i] = -Math.Sin(2 * Math.PI * i / n); }
            for (int len = 2; len <= n; len <<= 1)
                for (int i = 0; i < n; i += len)
                    for (int k = 0, w = 0; k < len / 2; k++, w += n / len)
                    {
                        int p = i + k, q = p + len / 2; double r = re[q] * c[w] - im[q] * s[w], m = re[q] * s[w] + im[q] * c[w];
                        re[q] = re[p] - r; im[q] = im[p] - m; re[p] += r; im[p] += m;
                    }
        }
    }

    // The sound of a movie from a given second on, decoded in the background into a circular buffer. Sample 0 is second Start
    public sealed class MixSource : IDisposable
    {
        public const int RATE = 48000, BLOCK = 480, BLOCKS = 2048, RING = BLOCK * BLOCKS, BED = 8, SLOTS = 16;
        const int KEEP = 3 * RATE;   // already played sound kept, for small jumps back
        public readonly double Start;
        public readonly float[][] Dub = new float[BED + 2][];   // FL FR FC LFE BL BR SL SR, then front left and right of the original track
        public readonly float[][] Obj = new float[SLOTS][];
        public readonly float[][] Moved = new float[BED + SLOTS][];   // for the mix: what is taken away from each dubbed channel (negative), and the same sound at each object
        public readonly float[] Pos = new float[BLOCKS * SLOTS * 3], Gain = new float[BLOCKS];
        public volatile int Lfe = -1, Used;   // slot of the low frequency effects; slots in use
        public volatile string Error;
        public volatile bool Ended;
        public double DelayMs, Sharp;   // measured delay of the dubbed track after the original
        public int Decoded, Silent;   // parts of the original track: decoded, left without objects
        long dubEnd, objEnd, movedEnd = -HOP, play;
        volatile bool stop, dubDone;
        readonly string ffmpeg, truehdd, file, dir; readonly int dub, original; readonly bool drc;
        readonly List<Process> children = new List<Process>();
        readonly Dictionary<int, int> slots = new Dictionary<int, int>();
        readonly float[] last = new float[SLOTS * 3];

        public MixSource(string ffmpeg, string truehdd, string file, Track dub, Track original, double start)
        {
            this.ffmpeg = ffmpeg; this.truehdd = truehdd; this.file = file; this.dub = dub.Stream; this.original = original.Stream; Start = start;
            drc = dub.Codec == "ac3" || dub.Codec == "eac3";
            for (int i = 0; i < Dub.Length; i++) Dub[i] = new float[RING];
            for (int i = 0; i < SLOTS; i++) Obj[i] = new float[RING];
            for (int i = 0; i < Moved.Length; i++) Moved[i] = new float[RING];
            dir = Path.Combine(Path.GetTempPath(), Speakers.PREFIX + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
            foreach (ThreadStart t in new ThreadStart[] { ReadDub, ReadObjects }) { ThreadStart run = t; new Thread(() => { try { run(); } catch (Exception e) { if (!stop) Error = e.Message; } }) { IsBackground = true }.Start(); }
        }
        public void Dispose()
        {
            stop = true;
            lock (children) foreach (Process p in children) try { p.Kill(); } catch { }
            new Thread(() => { for (int i = 0; i < 20 && Directory.Exists(dir); i++) { try { Directory.Delete(dir, true); } catch { } Thread.Sleep(100); } }).Start();   // not in the background: the app waits for it when it closes
        }

        public long End { get { return Interlocked.Read(ref movedEnd); } }
        public long Play { get { return Interlocked.Read(ref play); } set { Interlocked.Exchange(ref play, value); } }
        public bool Ready(long at, int n) { return at >= 0 && at + n <= End; }
        // Still in the buffer: a small jump needs no new decoding
        public bool Has(long at) { return at >= Math.Max(0, Play - KEEP + RATE / 2) && at + RATE / 2 < End; }

        Process Child(string exe, string args)
        {
            Process p = new Process { StartInfo = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            p.ErrorDataReceived += (s, e) => { };
            lock (children) { if (stop) throw new OperationCanceledException(); p.Start(); children.Add(p); }
            p.BeginErrorReadLine(); return p;
        }
        void Done(Process p) { lock (children) children.Remove(p); try { if (!p.HasExited) p.Kill(); } catch { } p.Dispose(); }
        byte[] Output(string exe, string args)
        {
            Process p = Child(exe, args);
            try { MemoryStream m = new MemoryStream(); p.StandardOutput.BaseStream.CopyTo(m); p.WaitForExit(); return m.ToArray(); } finally { Done(p); }
        }
        // Waits for room in the buffer; false = closed
        bool Room(long end) { while (!stop && end - Play > RING - KEEP) Thread.Sleep(20); return !stop; }
        static int Fill(Stream s, byte[] b, int n) { int got = 0, r; while (got < n && (r = s.Read(b, got, n - got)) > 0) got += r; return got; }
        string From { get { return " -ss " + Start.ToString("0.000", CultureInfo.InvariantCulture) + " -i " + Os.Quote(file); } }

        void ReadDub()
        {
            const string R = "aresample=48000:async=1:first_pts=0";
            Process p = Child(ffmpeg, "-v error -nostdin" + (drc ? " -drc_scale 0" : "") + From + " -filter_complex \"[0:a:" + dub + "]" + R + ",aformat=channel_layouts=7.1[x];[0:a:" + original + "]" + R + ",pan=stereo|c0=FL|c1=FR[y];[x][y]amerge=inputs=2[o]\" -map [o] -f f32le -");
            try
            {
                int n = Dub.Length; byte[] b = new byte[4800 * n * 4]; float[] f = new float[4800 * n]; long at = 0; int got;
                while ((got = Fill(p.StandardOutput.BaseStream, b, b.Length)) > 0 && Room(at + 4800))
                {
                    Array.Clear(f, 0, f.Length); Buffer.BlockCopy(b, 0, f, 0, got);
                    for (int c = 0; c < n; c++) { float[] to = Dub[c]; for (int i = 0; i < 4800; i++) to[(at + i) % RING] = f[i * n + c]; }
                    Interlocked.Exchange(ref dubEnd, at += 4800);
                }
                if (!stop && at == 0) throw new IOException(L.T("the audio tracks cannot be read", "non riesco a leggere le tracce audio"));
            }
            finally { dubDone = true; Done(p); }
        }

        // The TrueHD stream is cut where it can be decoded on its own ("major sync"), so every part has an exact number of samples
        void ReadObjects()
        {
            Process p = Child(ffmpeg, "-v error -nostdin" + From + " -map 0:a:" + original + " -c copy -f truehd -");
            try
            {
                Stream s = p.StandardOutput.BaseStream; byte[] u = new byte[8192]; MemoryStream part = new MemoryStream(); int units = 0; long at = 0;
                while (!stop)
                {
                    int size = 0; bool more = Fill(s, u, 8) == 8;
                    if (more) { size = ((u[0] & 15) << 8 | u[1]) * 2; if (size < 8) throw new IOException(L.T("the Atmos track is damaged", "la traccia Atmos \u00e8 rovinata")); }
                    bool sync = more && u[4] == 0xF8 && u[5] == 0x72 && u[6] == 0x6F && u[7] == 0xBA;
                    if (units > 0 && (!more || sync && units >= (at < 4 * RATE ? 2400 : 6000)))   // 2 seconds at the start, then 5
                    {
                        Part(part.ToArray(), units * 40, at); at += units * 40; part.SetLength(0); units = 0;
                    }
                    if (!more) break;
                    if (Fill(s, u, size, 8) < size) break;
                    if (units > 0 || sync) { part.Write(u, 0, size); units++; }
                }
                if (!stop && at == 0) throw new IOException(L.T("the Atmos track cannot be read", "non riesco a leggere la traccia Atmos"));
                Ended = true;
                // the end of the dubbed track may come later: there are no objects left
                while (!stop) { long e = Interlocked.Read(ref dubEnd); Clear(e); if (dubDone) break; Thread.Sleep(50); }
            }
            finally { Done(p); }
        }
        static int Fill(Stream s, byte[] b, int n, int from) { int got = from, r; while (got < n && (r = s.Read(b, got, n - got)) > 0) got += r; return got; }

        // Silence from the last object sample up to end
        void Clear(long end)
        {
            for (long i = Interlocked.Read(ref objEnd); i < end; i += BLOCK)
            {
                if (!Room(i + BLOCK)) return;
                int n = (int)Math.Min(BLOCK, end - i); foreach (float[] o in Obj) for (int k = 0; k < n; k++) o[(i + k) % RING] = 0;
                Block(i); Interlocked.Exchange(ref objEnd, i + n); Move();
            }
        }
        void Block(long at) { int b = (int)(at / BLOCK % BLOCKS); Array.Copy(last, 0, Pos, b * SLOTS * 3, last.Length); Gain[b] = gain; }

        long offset; bool aligned; int delay; double eDub, eOrig; float gain = 1;
        readonly double[] correlation = new double[1 << 18];

        float[] Reference(int channel, long at, int n) { float[] r = new float[n]; for (int i = 0; i < n; i++) { long k = at + i; if (k >= 0) r[i] = Dub[channel][k % RING] + Dub[channel + 1][k % RING]; } return r; }

        void Part(byte[] data, int n, long at)
        {
            string thd = Path.Combine(dir, "p.thd"), o = Path.Combine(dir, "o"); File.WriteAllBytes(thd, data);
            // 1. where the part belongs in the movie: its front channels are looked for in the same track, read with its times
            byte[] raw = Output(ffmpeg, "-v error -nostdin -i " + Os.Quote(thd) + " -af \"pan=stereo|c0=FL|c1=FR\" -f f32le -");
            float[] mono = new float[raw.Length / 8]; { float[] f = new float[raw.Length / 4]; Buffer.BlockCopy(raw, 0, f, 0, f.Length * 4); for (int i = 0; i < mono.Length; i++) mono[i] = f[2 * i] + f[2 * i + 1]; }
            while (!stop && !dubDone && Interlocked.Read(ref dubEnd) < at + offset + n + RATE) { if (Interlocked.Read(ref dubEnd) - Play > RING - KEEP - 4800) break; Thread.Sleep(10); }
            Locate(mono, at);
            if (!aligned)   // before the first second asked for, or silent so far
            {
                if (mono.All(x => Math.Abs(x) < 1e-3)) Clear(at + n);
                else if (at > 15 * RATE) throw new IOException(L.T("the two audio tracks cannot be aligned", "non riesco ad allineare le due tracce audio"));
                Silent++; return;
            }
            // 2. delay of the dubbed track, and level of the objects against it
            long first = at + offset; const int W = 1 << 17;
            if (mono.Length > W && first >= 0)
            {
                double sharp; int d = Mix.Delay(Reference(BED, first, W), Reference(0, first, W), correlation, RATE * 3 / 10, out sharp); Sharp = sharp;
                if (sharp > 12 && Math.Abs(d - delay) > 24) { delay = d; DelayMs = d * 1000.0 / RATE; }
            }
            // 3. the objects
            Dictionary<int, List<KeyValuePair<long, double[]>>> moves = null; float[] sound = null; int ch = 0;
            try
            {
                foreach (string x in new string[] { ".atmos", ".atmos.audio", ".atmos.metadata" }) File.Delete(o + x);
                Output(truehdd, "decode " + Os.Quote(thd) + " --output-path " + Os.Quote(o) + " --loglevel off");
                moves = Speakers.Positions(File.ReadLines(o + ".atmos.metadata")).ToDictionary(e => e.Key, e => e.Value); ch = moves.Count;
                raw = Output(ffmpeg, "-v error -nostdin -i " + Os.Quote(o + ".atmos.audio") + " -f f32le -");
                if (raw.Length != (long)n * ch * 4) throw new IOException("unexpected length");
                sound = new float[raw.Length / 4]; Buffer.BlockCopy(raw, 0, sound, 0, raw.Length); Decoded++;
            }
            catch (Exception)
            {
                if (stop) return;
                if (++Silent >= 5 && Decoded == 0) throw new IOException(L.T("the objects of the Atmos track cannot be decoded", "non riesco a decodificare gli oggetti della traccia Atmos"));
                sound = null;   // this part has no objects
            }
            Place(first + delay, n, ch, moves, sound);
        }

        void Locate(float[] mono, long at)
        {
            const int W = 4096; long end = Interlocked.Read(ref dubEnd), old = Math.Max(0, Play - KEEP);
            for (int third = 2; third >= 0; third--)
            {
                int best = -1; double most = W * 1e-7;   // loudest moment of each third; -70 dB is silence
                for (int i = mono.Length * third / 3; i + W <= mono.Length * (third + 1) / 3; i += W) { double e = 0; for (int k = 0; k < W; k++) e += mono[i + k] * mono[i + k]; if (e > most) { most = e; best = i; } }
                if (best < 0) continue;
                Func<long, double, double> error = (off, limit) =>
                {
                    long q = at + best + off; if (q < old || q + W > end) return double.MaxValue;
                    double e = 0; for (int k = 0; k < W && e < limit; k++) { long r = (q + k) % RING; double x = Dub[BED][r] + Dub[BED + 1][r] - mono[best + k]; e += x * x; }
                    return e;
                };
                double least = most * 0.01;
                if (aligned && error(offset, least) < least) return;
                bool found = false; long where = 0;
                for (long off = offset - 12 * RATE; off <= offset + 2 * RATE; off++) { double e = error(off, least); if (e < least) { least = e; where = off; found = true; } }
                if (found) { offset = where; aligned = true; return; }
            }
        }

        void Place(long at, int n, int ch, Dictionary<int, List<KeyValuePair<long, double[]>>> moves, float[] sound)
        {
            Clear(at);
            int skip = (int)Math.Max(0, Interlocked.Read(ref objEnd) - at);
            int[] ids = moves == null ? new int[0] : moves.Keys.OrderBy(k => k).ToArray(), to = new int[ids.Length], next = new int[ids.Length];
            for (int k = 0; k < ids.Length; k++)
            {
                int slot; if (!slots.TryGetValue(ids[k], out slot))
                {
                    slot = slots.Count < SLOTS ? slots.Count : -1; if (slot < 0) { to[k] = -1; continue; }
                    slots[ids[k]] = slot; Used = slots.Count; if (ids[k] == 3) Lfe = slot; last[slot * 3 + 1] = 1;
                }
                to[k] = slot;
            }
            if (eOrig == 0) for (int i = 0; i < n; i += 8) Energy(at + i, 1);   // starting level
            for (int i = 0; i < n; )
            {
                long t = at + i; int len = (int)Math.Min(n - i, BLOCK - ((t % BLOCK) + BLOCK) % BLOCK);
                for (int k = 0; k < ids.Length; k++)
                {
                    var e = moves[ids[k]];
                    while (next[k] < e.Count && e[next[k]].Key < i + len) { double[] p = e[next[k]++].Value; if (to[k] >= 0) for (int a = 0; a < 3; a++) last[to[k] * 3 + a] = (float)p[a]; }
                }
                if (i + len > skip)
                {
                    if (!Room(t + len)) return;
                    for (int j = 0; j < len; j += 8) Energy(t + j, 1 - 8.0 / (2 * RATE));
                    if (eOrig > 0) gain = (float)Math.Max(0.25, Math.Min(1.4, Math.Sqrt(eDub / eOrig)));
                    foreach (float[] f in Obj) for (int j = Math.Max(0, skip - i); j < len; j++) f[(t + j) % RING] = 0;
                    if (sound != null) for (int k = 0; k < ids.Length; k++) if (to[k] >= 0) { float[] f = Obj[to[k]]; for (int j = Math.Max(0, skip - i); j < len; j++) f[(t + j) % RING] = sound[(i + j) * ch + k]; }
                    Block(t); Interlocked.Exchange(ref objEnd, t + len); Move();
                }
                i += len;
            }
        }
        // The mix has only the sound of the dubbed track, so nobody speaks another language. For each frequency, the original only says how much of
        // it comes from which object: that part of the dubbed channels is moved there, at the level it has in the original.
        const int WIN = 2048, HOP = WIN / 2;
        readonly double[][] re = Enumerable.Range(0, BED + SLOTS).Select(i => new double[WIN]).ToArray(), im = Enumerable.Range(0, BED + SLOTS).Select(i => new double[WIN]).ToArray();
        readonly double[][] power = Enumerable.Range(0, SLOTS).Select(i => new double[HOP + 1]).ToArray(), fold = Enumerable.Range(0, SLOTS).Select(i => new double[BED]).ToArray();
        readonly double[] window = Enumerable.Range(0, WIN).Select(i => Math.Sin(Math.PI * (i + 0.5) / WIN)).ToArray(); readonly double[] want = new double[SLOTS], got = new double[SLOTS]; bool rear, side;
        void Move()
        {
            for (long h; (h = Interlocked.Read(ref movedEnd)) + WIN <= Math.Min(Interlocked.Read(ref dubEnd), Interlocked.Read(ref objEnd)); Interlocked.Exchange(ref movedEnd, h + HOP))
            {
                int used = Used, place = (int)((h + HOP) / BLOCK % BLOCKS) * SLOTS * 3; bool[] apart = new bool[SLOTS];
                for (int c = 0; c < BED + used; c++)
                {
                    float[] x = c < BED ? Dub[c] : Obj[c - BED]; double e = 0; Array.Clear(im[c], 0, WIN);
                    for (int i = 0; i < WIN; i++) { long k = h + i; double v = k < 0 ? 0 : x[k % RING] * window[i]; re[c][i] = v; e += v * v; }
                    if (c == 4 || c == 5) rear |= e > 1e-4; if (c == 6 || c == 7) side |= e > 1e-4;
                    if (c != 2 && c != 3 && c - BED != Lfe) Mix.Fft(re[c], im[c]);
                }
                for (int s = 0; s < used; s++)
                {
                    if (s == Lfe) continue; double x = Pos[place + s * 3], y = Pos[place + s * 3 + 1];
                    Mix.Fold(x, y, rear, side, fold[s]); apart[s] = !Mix.IsFront(y, Pos[place + s * 3 + 2]); double[] r = re[BED + s], m = im[BED + s];
                    for (int f = 0; f <= HOP; f++) power[s][f] = 0.6 * power[s][f] + 0.4 * (r[f] * r[f] + m[f] * m[f]);
                    Array.Clear(r, 0, WIN); Array.Clear(m, 0, WIN);
                }
                for (int c = 0; c < BED; c++)
                {
                    if (c == 2 || c == 3) continue; double[] r = re[c], m = im[c];
                    for (int f = 0; f <= HOP; f++)
                    {
                        double all = 1e-4, gone = 0, a = r[f], b = m[f];
                        for (int s = 0; s < used; s++) if (s != Lfe) all += fold[s][c] * Math.Sqrt(power[s][f]);
                        for (int s = 0; s < used; s++) if (s != Lfe && apart[s] && fold[s][c] > 0) { double part = fold[s][c] * Math.Sqrt(power[s][f]) / all; gone += part; re[BED + s][f] += part * a; im[BED + s][f] += part * b; }
                        r[f] = -gone * a; m[f] = -gone * b;
                    }
                }
                for (int s = 0; s < used; s++)   // sharing out makes the moved sounds weaker than in the original: raised to its level, by 10 dB at most
                {
                    if (s == Lfe || !apart[s]) continue; double[] r = re[BED + s], m = im[BED + s]; double w = 0, g = 0, level = Gain[place / (SLOTS * 3)];
                    for (int f = 0; f <= HOP; f++) { w += power[s][f]; g += r[f] * r[f] + m[f] * m[f]; }
                    want[s] = 0.8 * want[s] + 0.2 * w * level * level; got[s] = 0.8 * got[s] + 0.2 * g; double up = Math.Max(1, Math.Min(3.2, Math.Sqrt(want[s] / (got[s] + 1e-9))));
                    for (int f = 0; f <= HOP; f++) { r[f] *= up; m[f] *= up; }
                }
                for (int c = 0; c < BED + SLOTS; c++)
                {
                    bool any = c < BED ? c != 2 && c != 3 : c - BED < used && c - BED != Lfe; double[] r = re[c], m = im[c]; float[] to = Moved[c];
                    if (any) { for (int f = 1; f < HOP; f++) { r[WIN - f] = r[f]; m[WIN - f] = -m[f]; } for (int f = 0; f < WIN; f++) m[f] = -m[f]; Mix.Fft(r, m); }   // conjugate: a forward transform gives the inverse
                    for (int i = h < 0 ? HOP : 0; i < WIN; i++) { float v = any ? (float)(r[i] / WIN * window[i]) : 0; int k = (int)((h + i) % RING); if (i < HOP) to[k] += v; else to[k] = v; }
                }
            }
        }
        void Energy(long t, double keep)
        {
            long r = t - delay; if (r < 0 || t < 0 || t >= Interlocked.Read(ref dubEnd)) return;
            float a = Dub[0][t % RING], b = Dub[1][t % RING], c = Dub[BED][r % RING], d = Dub[BED + 1][r % RING];
            eDub = eDub * keep + a * a + b * b; eOrig = eOrig * keep + c * c + d * d;
        }

        // Volume of a channel in a mode: 0 dubbed track, 1 mix, 2 original Atmos, 3 wide mix (everything around from the original, with the people around speaking its language).
        // Channels: 0-7 dubbed bed, then the objects, then the same again for what the mix moves from the bed to the objects
        public float Level(int mode, int c, int block)
        {
            if (c >= BED + SLOTS) return mode == 1 ? 1 : 0;
            if (c < BED) return mode < 2 || mode == 3 && c < 4 ? 1 : 0;
            int s = c - BED; if (mode < 2 || s >= Used) return 0;
            if (s == Lfe) return mode == 2 ? Gain[block] : 0;
            int p = (block * SLOTS + s) * 3;
            return mode == 2 || !Mix.IsFront(Pos[p + 1], Pos[p + 2]) ? Gain[block] : 0;
        }
        public float[] Channel(int c) { return c < BED ? Dub[c] : c < BED + SLOTS ? Obj[c - BED] : Moved[c - BED - SLOTS]; }
    }

    // Sends the sound to Windows as spatial audio: a fixed bed plus objects with a position (Dolby Atmos for home theater must be on)
    public sealed class MixOutput : IDisposable
    {
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDevices { [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr list); [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice d); }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDevice { [PreserveSig] int Activate(ref Guid iid, int context, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
        [ComImport, Guid("BBF8E066-AAAA-49BE-9A4D-FD2A858EA27F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISpatialClient
        {
            void a(); void b(); [PreserveSig] int GetMaxDynamicObjectCount(out uint n); void c(); void d(); void e(); void f();
            [PreserveSig] int ActivateSpatialAudioStream(IntPtr p, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        }
        [ComImport, Guid("BAB5F473-B423-477B-85F5-B5A332A04153"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IStream3D
        {
            void a(); void b(); [PreserveSig] int Start(); [PreserveSig] int Stop(); [PreserveSig] int Reset();
            [PreserveSig] int BeginUpdatingAudioObjects(out uint free, out uint frames); [PreserveSig] int EndUpdatingAudioObjects(); [PreserveSig] int ActivateSpatialAudioObject(int type, out IObject o);
        }
        [ComImport, Guid("DDE28967-521B-46E5-8F00-BD6F2BC8AB1D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IObject { [PreserveSig] int GetBuffer(out IntPtr p, out uint bytes); void a(); void b(); void c(); [PreserveSig] int SetPosition(float x, float y, float z); [PreserveSig] int SetVolume(float v); }
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Devices { }

        static readonly int[] BED = { 2, 4, 8, 0x10, 0x80, 0x100, 0x20, 0x40 };   // FL FR FC LFE BL BR SL SR
        const int DYNAMIC = MixSource.SLOTS - 1;   // the low frequency effects go to the bed

        public volatile int Mode; public volatile bool Paused = true, Starving; public volatile string Error; public float Volume = 1;
        volatile MixSource source; volatile bool stop; long stamp; int adjust; readonly Thread thread;
        readonly float[] level = new float[2 * (MixSource.BED + MixSource.SLOTS)];

        public MixOutput() { thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest }; thread.Start(); }
        public void Dispose() { stop = true; thread.Join(2000); }

        public MixSource Source { get { return source; } set { source = value; Interlocked.Exchange(ref adjust, 0); } }
        // Second of the movie being sent now
        public double Now { get { MixSource s = source; if (s == null) return 0; long at = Interlocked.Read(ref stamp); return s.Start + s.Play / (double)MixSource.RATE + (Paused ? 0 : (Stopwatch.GetTimestamp() - at) / (double)Stopwatch.Frequency); } }
        // Small corrections are spread over time, large ones are a jump. Seconds, positive = go forward
        public void Correct(double by)
        {
            MixSource s = source; if (s == null) return;
            if (Math.Abs(by) < 0.04) { Interlocked.Exchange(ref adjust, (int)(by * MixSource.RATE)); return; }
            Interlocked.Exchange(ref adjust, 0); jump = (long)(by * MixSource.RATE); jumping = true;
        }
        long jump; volatile bool jumping;
        public bool Correcting { get { return jumping || Math.Abs(Thread.VolatileRead(ref adjust)) > 48; } }

        static void Ok(int h, string what) { if (h < 0) throw new IOException(what + " (0x" + h.ToString("x8") + ")"); }
        // The TV drops the sound output for a moment when it changes picture mode (Dolby Vision): it is opened again
        void Run()
        {
            for (int tries = 0; !stop; tries++)
            {
                int began = Environment.TickCount; string e = Session(); if (e == null) return;
                if (Environment.TickCount - began > 10000) tries = 0;
                if (tries >= 5) { Error = e; return; }
                for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(50);
            }
        }
        // null = closed on request, otherwise what went wrong
        string Session()
        {
            IStream3D stream = null; IntPtr format = Marshal.AllocHGlobal(18), settings = Marshal.AllocHGlobal(40), variant = Marshal.AllocHGlobal(24); AutoResetEvent wake = new AutoResetEvent(false);
            try
            {
                string open = L.T("the audio output cannot be opened: close other players and try again", "non riesco ad aprire l'uscita audio: chiudi gli altri lettori e riprova");
                Marshal.Copy(new byte[] { 3, 0, 1, 0, 0x80, 0xBB, 0, 0, 0, 0xEE, 2, 0, 4, 0, 32, 0, 0, 0 }, 0, format, 18);   // one channel, 48 kHz, float
                IDevice device; Ok(((IDevices)new Devices()).GetDefaultAudioEndpoint(0, 1, out device), open);
                Guid iid = typeof(ISpatialClient).GUID; object o; Ok(device.Activate(ref iid, 23, IntPtr.Zero, out o), open);
                ISpatialClient client = (ISpatialClient)o; uint max; Ok(client.GetMaxDynamicObjectCount(out max), open);
                if (max < DYNAMIC) throw new IOException(L.T("the audio output has no 3D objects: in the Windows sound settings turn on spatial sound, Dolby Atmos for home theater", "l'uscita audio non accetta oggetti 3D: nelle impostazioni audio di Windows attiva l'audio spaziale, Dolby Atmos per home theater"));
                Marshal.WriteIntPtr(settings, 0, format); Marshal.WriteInt32(settings, 8, BED.Sum()); Marshal.WriteInt32(settings, 12, DYNAMIC); Marshal.WriteInt32(settings, 16, DYNAMIC);
                Marshal.WriteInt32(settings, 20, 10 /* movie */); Marshal.WriteIntPtr(settings, 24, wake.SafeWaitHandle.DangerousGetHandle()); Marshal.WriteIntPtr(settings, 32, IntPtr.Zero);
                Marshal.WriteInt64(variant, 0, 65 /* VT_BLOB */); Marshal.WriteInt64(variant, 8, 40); Marshal.WriteIntPtr(variant, 16, settings);
                iid = typeof(IStream3D).GUID; Ok(client.ActivateSpatialAudioStream(variant, ref iid, out o), open); stream = (IStream3D)o;
                IObject[] fixedOut = new IObject[BED.Length], moving = new IObject[MixSource.SLOTS]; float[] buf = new float[8192];
                Ok(stream.Start(), open);
                while (!stop)
                {
                    string lost = L.T("the audio output stopped", "l'uscita audio si \u00e8 fermata");
                    if (!wake.WaitOne(1000)) throw new IOException(lost);
                    uint free, frames; Ok(stream.BeginUpdatingAudioObjects(out free, out frames), lost); int n = (int)frames;
                    MixSource s = source; bool on = false; int take = n; long at = 0; int block = 0;
                    if (s != null)
                    {
                        if (jumping) { long to = s.Play + jump; if (s.Has(to)) s.Play = to; jumping = false; }
                        at = s.Play; block = (int)(at / MixSource.BLOCK % MixSource.BLOCKS);
                        take = n + Math.Max(-2, Math.Min(2, Thread.VolatileRead(ref adjust)));
                        on = s.Ready(at, take + 1); if (!Paused) Starving = !on && !s.Ended;
                    }
                    bool run = on && !Paused;
                    for (int c = 0; c < BED.Length + MixSource.SLOTS; c++)
                    {
                        int slot = c - BED.Length; if (s != null && slot >= 0 && slot == s.Lfe) continue;
                        IObject x = slot < 0 ? fixedOut[c] : moving[slot];
                        if (x == null)
                        {
                            if (slot >= 0 && (s == null || slot >= s.Used)) continue;
                            Ok(stream.ActivateSpatialAudioObject(slot < 0 ? BED[c] : 1, out x), lost); if (slot < 0) fixedOut[c] = x; else moving[slot] = x;
                        }
                        IntPtr p; uint bytes; Ok(x.GetBuffer(out p, out bytes), lost); Array.Clear(buf, 0, n);
                        if (on) { Add(s, c, at, n, take, run, block, buf); Add(s, BED.Length + MixSource.SLOTS + c, at, n, take, run, block, buf); if (c == 3 && s.Lfe >= 0) Add(s, BED.Length + s.Lfe, at, n, take, run, block, buf); }
                        if (slot >= 0 && s != null) { int q = (block * MixSource.SLOTS + slot) * 3; x.SetPosition(s.Pos[q], s.Pos[q + 2], -s.Pos[q + 1]); }   // Atmos: y to the screen, z up. Windows: y up, -z to the screen
                        Marshal.Copy(buf, 0, p, n);
                    }
                    Ok(stream.EndUpdatingAudioObjects(), lost);
                    if (run) { s.Play = at + take; if (take != n) Interlocked.Add(ref adjust, n - take); }
                    Interlocked.Exchange(ref stamp, Stopwatch.GetTimestamp());
                }
                stream.Stop(); return null;
            }
            catch (Exception e) { return e.Message; }
            finally { if (stream != null) Marshal.ReleaseComObject(stream); Marshal.FreeHGlobal(format); Marshal.FreeHGlobal(settings); Marshal.FreeHGlobal(variant); }
        }
        // The volume changes gradually over the period, so switching and pausing make no clicks
        void Add(MixSource s, int c, long at, int n, int take, bool run, int block, float[] buf)
        {
            float to = run ? s.Level(Mode, c, block) * Volume : 0, from = level[c]; level[c] = to; if (from == 0 && to == 0) return;
            float[] x = s.Channel(c); double step = take / (double)n;
            for (int i = 0; i < n; i++)
            {
                double w = i * step; int k = (int)w; float f = (float)(w - k), a = x[(at + k) % MixSource.RING];
                if (f > 0) a += (x[(at + k + 1) % MixSource.RING] - a) * f;
                buf[i] += a * (from + (to - from) * i / n);
            }
        }
    }

    // Small window that drives the player (its own audio is off) and keeps the sound in time with the video
    public sealed class MixWindow : Form
    {
        [StructLayout(LayoutKind.Sequential)] struct CopyData { public IntPtr What; public int Size; public IntPtr Data; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, int m, IntPtr w, ref CopyData l, int flags, int ms, out IntPtr r);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int modifiers, int key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        const uint CONNECT = 0x50000000, STATE = 0x50000001, PLAYMODE = 0x50000002, POSITION = 0x50000007, SEEK = 0x50000008, DISCONNECT = 0x5000000B;
        const uint DO_PLAY = 0xA0000004, DO_PAUSE = 0xA0000005, ASK_POSITION = 0xA0003004, SHOW_TEXT = 0xA0005000;
        const double OUTPUT = 0.03;   // about the time from our buffer to the HDMI output; the rest is up to the delay setting

        public static string PlayerArgs = "";   // the tests start it minimised
        readonly string ffmpeg, truehdd, file, mpc; readonly Track dub, original; readonly string[] names;
        readonly RadioButton[] choice = new RadioButton[4]; readonly NumericUpDown late = new NumericUpDown { Minimum = -500, Maximum = 500, Increment = 10, Width = 70 };
        readonly Label state = new Label { AutoSize = false, Dock = DockStyle.Bottom, Height = 48, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 12, 0) };
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 50 };
        public readonly MixOutput Out = new MixOutput(); readonly string address; KodiDriver kodi; Process player; IntPtr hwnd; readonly double from;
        bool loaded, hold, resume, playing, seeking, closing; double seekTo; int seekAt, changedAt, askedAt, pausedAt, decodedAt; readonly List<double> errors = new List<double>();
        public double LastError; public int Corrections, Loads;

        // address: null for MPC-BE; for Kodi, where it reads the movie without sound
        public MixWindow(string address, string ffmpeg, string truehdd, string mpc, string file, string title, Track dub, Track original, string dubName, string originalName, double from)
        {
            this.ffmpeg = ffmpeg; this.truehdd = truehdd; this.address = address; this.mpc = mpc; this.file = file; this.dub = dub; this.original = original; this.from = from;
            Text = "MIX Atmos: " + title; Font = new Font("Segoe UI", 10f); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(760, 298);
            names = new string[] {
                string.Format(L.T("{0}, original track", "{0}, traccia originale"), dubName) + ":  " + dub.Label,
                string.Format(L.T("MIX, not an original track: only {0}, with every sound placed where the {1} Atmos has it", "MIX, non \u00e8 una traccia originale: solo {0}, con i suoni messi dove li ha l'Atmos {1}"), L.It ? dubName.ToLower() : dubName, L.It ? originalName.ToLower() : originalName),
                string.Format(L.T("{0}, original Atmos", "{0}, Atmos originale"), originalName) + ":  " + original.Label,
                string.Format(L.T("Wide MIX: everything around from the Atmos. People around may speak {0}", "MIX ampio: tutto intorno dall'Atmos. Le persone intorno possono parlare in {0}"), L.It ? originalName.ToLower() : originalName) };
            FlowLayoutPanel p = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12, 10, 0, 0) };
            for (int i = 0; i < choice.Length; i++) { int m = i; choice[i] = new RadioButton { Text = "Ctrl+Alt+" + (i + 1) + "   " + names[i], AutoSize = true, UseMnemonic = false, Margin = new Padding(3, 5, 3, 5) }; choice[i].CheckedChanged += (s, e) => { if (choice[m].Checked) SetMode(m); }; p.Controls.Add(choice[i]); }
            FlowLayoutPanel row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
            row.Controls.Add(new Label { Text = L.T("Sound later than the video by (ms):", "Audio in ritardo sul video di (ms):"), AutoSize = true, Margin = new Padding(3, 6, 3, 0) }); row.Controls.Add(late);
            row.Controls.Add(new Label { Text = L.T("a negative number plays it earlier", "un numero negativo lo anticipa"), AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(8, 6, 3, 0) }); p.Controls.Add(row);
            Controls.Add(p); Controls.Add(state);
            late.Value = Math.Max(late.Minimum, Math.Min(late.Maximum, address == null ? Cache.MixDelay : Cache.KodiDelay)); late.ValueChanged += (s, e) => { if (address == null) Cache.MixDelay = (int)late.Value; else Cache.KodiDelay = (int)late.Value; errors.Clear(); };
            Out.Mode = 1; choice[1].Checked = true;
            timer.Tick += (s, e) => Tick();
            Shown += (s, e) => Open();
            FormClosing += (s, e) => { closing = true; timer.Stop(); for (int i = 1; i <= choice.Length; i++) UnregisterHotKey(Handle, i); if (kodi != null) { kodi.Dispose(); KodiDriver.End(player); player = null; } try { if (player != null && !player.HasExited) player.CloseMainWindow(); } catch { } MixSource x = Out.Source; Out.Dispose(); if (x != null) x.Dispose(); Cache.Save(); };
        }

        void Open()
        {
            for (int i = 1; i <= choice.Length; i++) RegisterHotKey(Handle, i, 3 /* Ctrl+Alt */, (int)Keys.D0 + i);
            try
            {
                if (address != null) { player = KodiDriver.Start(mpc, address); kodi = new KodiDriver(KodiLink.PORT, from, (what, t, at) => { try { BeginInvoke(new Action(() => Event(what, what == STATE ? "2" : what == PLAYMODE ? (t < 0 ? "1" : "0") : "", t < 0 ? 0 : t + (what == SEEK || !playing && what == POSITION ? 0 : KodiDriver.Clock - at)))); } catch (InvalidOperationException) { } }); }   // the window may be closing
                else player = Process.Start(mpc, PlayerArgs + "/new /audiorenderer \"Null Audio Renderer (Any)\" /slave " + Handle.ToInt64() + " " + Os.Quote(file) + (from > 0 ? " /start " + (long)(from * 1000) : ""));
            }
            catch (Exception e) { state.Text = e.Message; return; }
            timer.Start();
        }
        void SetMode(int m) { Out.Mode = m; Say(names[m]); }
        // Text over the video, so it is always clear which sound is playing
        void Say(string text)
        {
            if (kodi != null) { kodi.Say(text); return; }
            byte[] b = new byte[8 + 256]; BitConverter.GetBytes(1).CopyTo(b, 0); BitConverter.GetBytes(4000).CopyTo(b, 4);
            if (text.Length > 127) text = text.Substring(0, 127); System.Text.Encoding.Unicode.GetBytes(text).CopyTo(b, 8); Send(SHOW_TEXT, b);
        }
        void Send(uint what, byte[] data = null)
        {
            if (kodi != null) { kodi.Do(what); return; }
            if (hwnd == IntPtr.Zero) return; data = data ?? new byte[2];
            IntPtr p = Marshal.AllocHGlobal(data.Length), r; Marshal.Copy(data, 0, p, data.Length);
            CopyData c = new CopyData { What = new IntPtr((long)what), Size = data.Length, Data = p };
            SendMessageTimeout(hwnd, 0x4A, Handle, ref c, 2, 1000, out r); Marshal.FreeHGlobal(p);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312) { int k = m.WParam.ToInt32() - 1; if (k >= 0 && k < choice.Length) choice[k].Checked = true; return; }
            if (m.Msg != 0x4A) { base.WndProc(ref m); return; }
            CopyData c = (CopyData)Marshal.PtrToStructure(m.LParam, typeof(CopyData)); m.Result = (IntPtr)1; if (closing) return;
            string s = c.Data == IntPtr.Zero ? "" : Marshal.PtrToStringUni(c.Data, c.Size / 2).TrimEnd('\0'); double t; bool number = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out t);
            long h; if ((uint)c.What.ToInt64() == CONNECT && long.TryParse(s, out h)) hwnd = new IntPtr(h);
            if (number || (uint)c.What.ToInt64() != SEEK && (uint)c.What.ToInt64() != POSITION) Event((uint)c.What.ToInt64(), s, t);
        }
        // What the player says, in the terms of MPC-BE. t: second of the movie
        void Event(uint what, string s, double t)
        {
            if (closing) return; int now = Environment.TickCount;
            switch (what)
            {
                case STATE: if (s == "2" && !loaded) { loaded = true; hold = resume = true; playing = true; pausedAt = now - 1700; if (kodi != null) KeepOff(); } break;
                case PLAYMODE:
                    bool play = s == "0"; if (play != playing) changedAt = now; playing = play;
                    if (play && (hold || seeking)) resume = true;   // after a jump MPC-BE starts again only if it was playing
                    if (kodi != null && play && !hold && !seeking && Out.Source != null) { long at = (long)((t + OUTPUT - (double)late.Value / 1000 - Out.Source.Start) * MixSource.RATE); if (Out.Source.Has(at)) Out.Source.Play = at; }   // Kodi tells it a little later
                    if (!hold && !seeking) Out.Paused = !play; errors.Clear(); break;
                case SEEK: if (loaded) Jump(t, now); break;
                case POSITION: Position(t, now); break;
                case DISCONNECT: BeginInvoke(new Action(Close)); break;
            }
        }
        // Another window on the screen of the movie would interrupt Dolby Vision
        void KeepOff()
        {
            try { player.Refresh(); if (player.MainWindowHandle == IntPtr.Zero) return; } catch (InvalidOperationException) { return; }
            Screen busy = Screen.FromHandle(player.MainWindowHandle), free = Screen.AllScreens.FirstOrDefault(x => !x.Equals(busy)); if (free == null || !Screen.FromControl(this).Equals(busy)) return;
            Location = new Point(free.WorkingArea.X + (free.WorkingArea.Width - Width) / 2, free.WorkingArea.Y + (free.WorkingArea.Height - Height) / 2);
        }
        void Jump(double t, int now)
        {
            if (!hold) resume = playing;
            Out.Paused = true; errors.Clear(); seeking = true; seekTo = t; seekAt = now;
        }
        void Position(double t, int now)
        {
            if (loaded && Out.Source == null && !seeking && !playing) { seeking = true; seekTo = t; seekAt = now - 1000; return; }
            if (hold || seeking || Out.Paused || Out.Correcting || now - changedAt < 300) return;
            errors.Add(t + OUTPUT - (double)late.Value / 1000 - Out.Now); if (errors.Count < 5) return;
            double e = errors.OrderBy(x => x).ElementAt(2); errors.Clear(); LastError = e;
            if (Math.Abs(e) > (kodi == null ? 0.006 : 0.012)) { Out.Correct(e); Corrections++; }
        }
        void Decode(double t) { MixSource old = Out.Source; Out.Source = new MixSource(ffmpeg, truehdd, file, dub, original, Math.Max(0, t)); Loads++; decodedAt = Environment.TickCount; if (old != null) old.Dispose(); }

        void Tick()
        {
            if (player != null && player.HasExited) { Close(); return; }
            int now = Environment.TickCount; MixSource s = Out.Source; string error = Out.Error ?? (s == null ? null : s.Error);
            if (error != null) { if (playing) Send(DO_PAUSE); state.Text = L.T("Error: ", "Errore: ") + error; return; }
            if (hold && playing && now - pausedAt > 2000) { pausedAt = now; Send(DO_PAUSE); }   // once: insisting while it is still loading can crash it
            if (seeking && now - seekAt > 200)   // the slider sends many jumps: only the last one counts
            {
                seeking = false; long at = s == null ? -1 : (long)((seekTo - s.Start) * MixSource.RATE);
                if (s != null && s.Has(at)) { s.Play = at; if (!hold) Out.Paused = !playing; }
                else { hold = true; Decode(seekTo); pausedAt = now; if (playing) Send(DO_PAUSE); return; }
            }
            if (!hold && !seeking && Out.Starving && playing) { hold = resume = true; Out.Paused = true; Out.Starving = false; pausedAt = now; Send(DO_PAUSE); }   // slow disk or network: the video waits
            if (hold && !seeking && s != null && (s.Ready(s.Play, now - decodedAt < 1500 ? 3 * MixSource.RATE / 2 : 6 * MixSource.RATE) || s.Ended)   /* a slow disk or network needs a larger reserve */ && !playing) { hold = false; errors.Clear(); if (resume) Send(DO_PLAY); }
            else if (loaded && now - askedAt >= 200 && (s == null ? !playing : playing && !hold)) { askedAt = now; Send(ASK_POSITION); }
            state.Text = hold || seeking || !loaded ? L.T("Preparing the sound: the video starts by itself...", "Preparo l'audio: il video parte da solo...")
                : (playing ? L.T("Playing: ", "In riproduzione: ") : L.T("Paused: ", "In pausa: ")) + names[Out.Mode];
        }
    }

    // Follows and drives Kodi through its local port, speaking to the window in the terms of MPC-BE.
    // Kodi updates its position about five times a second: the exact moment is when the number changes, so it is read often just around it
    public sealed class KodiDriver : IDisposable
    {
        const uint STATE = 0x50000001, PLAYMODE = 0x50000002, POSITION = 0x50000007, SEEK = 0x50000008, DISCONNECT = 0x5000000B, DO_PLAY = 0xA0000004, DO_PAUSE = 0xA0000005, ASK_POSITION = 0xA0003004;
        public static string PlayerArgs = "";   // for the tests
        public static double Clock { get { return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; } }
        readonly int port; readonly double from; readonly Action<uint, double, double> tell; readonly Queue<string[]> todo = new Queue<string[]>(); volatile bool stop, asked;
        // tell: what, second of the movie (-1 = paused, for PLAYMODE), moment of the clock it refers to
        public KodiDriver(int port, double from, Action<uint, double, double> tell) { this.port = port; this.from = from; this.tell = tell; new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start(); }
        public void Dispose() { stop = true; }

        // Settings for this run: Kodi leaves the sound output free. Kodi stores them when it closes, so the user's own are kept aside and put back by Restore
        static readonly string[] SOUND = { "audiooutput.audiodevice", "DIRECTSOUND:default", "audiooutput.guisoundmode", "0", "audiooutput.streamsilence", "0" };
        static string Beside(string name) { return Path.Combine(Path.GetDirectoryName(Cache.FILE), name); }
        public static Process Start(string exe, string address)
        {
            Restore(); string own = Beside("kodi-mix.xml"), data = Path.Combine(Path.GetDirectoryName(exe), "portable_data"), set = Path.Combine(Directory.Exists(data) ? data : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kodi"), "userdata", "guisettings.xml");
            if (!File.Exists(set)) throw new IOException(L.T("Open Kodi once and choose its sound output, then try again.", "Apri Kodi una volta e scegli la sua uscita audio, poi riprova."));
            Directory.CreateDirectory(Path.GetDirectoryName(own));
            new XElement("restore", new XAttribute("file", set), XDocument.Load(set).Root.Elements("setting").Where(x => SOUND.Contains((string)x.Attribute("id")))).Save(Beside("kodi-restore.xml"));
            new XElement("advancedsettings", new XAttribute("version", "1.0"), Enumerable.Range(0, SOUND.Length / 2).Select(i => new XElement("setting", new XAttribute("id", SOUND[2 * i]), SOUND[2 * i + 1]))).Save(own);
            return Process.Start(new ProcessStartInfo(exe, PlayerArgs + Os.Quote("--settings=" + own) + " " + Players.KodiArgs(exe, address)) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
        }
        // Only with Kodi closed. If this app was stopped halfway, it is done before the next start
        public static void Restore()
        {
            string kept = Beside("kodi-restore.xml"); if (!File.Exists(kept)) return;
            XElement k = XElement.Load(kept); string set = (string)k.Attribute("file");
            if (File.Exists(set))
            {
                XDocument d = XDocument.Load(set, LoadOptions.PreserveWhitespace);
                foreach (XElement x in d.Root.Elements("setting").Where(x => SOUND.Contains((string)x.Attribute("id"))).ToList()) { XElement old = k.Elements().FirstOrDefault(o => (string)o.Attribute("id") == (string)x.Attribute("id")); if (old == null) x.Remove(); else x.ReplaceWith(old); }
                string part = set + ".tmp"; d.Save(part); File.Copy(part, set, true); File.Delete(part);
            }
            File.Delete(kept);
        }
        // Closes Kodi and puts its settings back, even while the app is closing
        public static void End(Process p)
        {
            new Thread(() => { try { if (!p.HasExited) { p.CloseMainWindow(); if (!p.WaitForExit(20000)) return; } Restore(); } catch (Exception) { } }).Start();   // what is left is put back before the next start
        }
        void Add(string method, string more) { lock (todo) todo.Enqueue(new string[] { method, more }); }
        public void Do(uint what)
        {
            if (what == ASK_POSITION) asked = true;
            else if (what == DO_PLAY || what == DO_PAUSE) Add("Player.PlayPause", ",\"play\":" + (what == DO_PLAY ? "true" : "false"));
        }
        public void Say(string text) { Add("GUI.ShowNotification", "\"title\":\"MIX Atmos\",\"displaytime\":4000,\"message\":\"" + text.Replace("\\", " ").Replace("\"", "'") + "\""); }

        // Seconds in a reply, -1 if nothing is playing
        public static double Time(string reply)
        {
            string t = Regex.Match(reply, "\"time\":\\{[^}]*\\}").Value.Replace("}", ","); Func<string, double> n = k => { double x; return double.TryParse(Regex.Match(t, "\"" + k + "\":(\\d+)").Groups[1].Value, out x) ? x : 0; };
            return t == "" ? -1 : n("hours") * 3600 + n("minutes") * 60 + n("seconds") + n("milliseconds") / 1000;
        }
        static string Second(double s) { return ",\"value\":{\"time\":{\"hours\":" + (int)(s / 3600) + ",\"minutes\":" + (int)(s / 60) % 60 + ",\"seconds\":" + (int)s % 60 + ",\"milliseconds\":" + (int)(s * 1000) % 1000 + "}}"; }

        // Moves a movie that has just been opened to the given second; false if Kodi has not gone there in time. Asked again only after a while: a slow disc needs its time
        public static bool Seek(int port, double second, int seconds)
        {
            double asked = -1;
            for (double end = Clock + seconds; Clock < end; Thread.Sleep(300))
            {
                try
                {
                    using (KodiLink.Line l = new KodiLink.Line(port))
                    {
                        string id = l.Player(); if (id == null) continue;
                        string r = l.Ask("Player.GetProperties", id + ",\"properties\":[\"time\",\"speed\"]"); double t = Time(r);
                        if (asked >= 0 && Math.Abs(t - second) < 15) return true;
                        if (t < 1 || KodiLink.Value(r, "speed") != "1" || asked >= 0 && Clock - asked < 8) continue;   // not playing yet, or on its way
                        l.Ask("Player.Seek", id + Second(second)); asked = Clock;
                    }
                }
                catch (SocketException) { }   // still starting
                catch (IOException) { }
            }
            return false;
        }

        void Run()
        {
            for (double end = Clock + 60; !stop && Clock < end; Thread.Sleep(300))
            {
                try { using (KodiLink.Line l = new KodiLink.Line(port)) { Follow(l); return; } }
                catch (SocketException) { }   // still starting
                catch (IOException) { break; }
            }
            if (!stop) tell(DISCONNECT, 0, 0);
        }
        void Follow(KodiLink.Line l)
        {
            const string TIME = ",\"properties\":[\"time\",\"speed\"]"; string r = "", id = null;
            // The movie starts, so that the TV settles in Dolby Vision, then it goes back and waits for the sound
            while (!stop) { id = l.Player(); r = id == null ? "" : l.Ask("Player.GetProperties", id + TIME); if (Time(r) > 3 && KodiLink.Value(r, "speed") == "1") break; Thread.Sleep(50); }
            if (stop) return; string ASK = id + TIME;
            l.Ask("Player.PlayPause", id + ",\"play\":false"); l.Ask("Player.Seek", id + Second(from));
            for (double end = Clock + 15; !stop && Clock < end; Thread.Sleep(50)) { r = l.Ask("Player.GetProperties", ASK); if (KodiLink.Value(r, "speed") == "0" && Math.Abs(Time(r) - from) < 2) break; }
            Thread.Sleep(300); if (stop) return; double last = Time(l.Ask("Player.GetProperties", ASK)), seen = 0, before = Clock; bool moving = false; int gone = 0;
            tell(STATE, 0, 0); tell(PLAYMODE, -1, 0);
            while (!stop)
            {
                string[] job = null; lock (todo) if (todo.Count > 0) job = todo.Dequeue();
                if (job != null) l.Ask(job[0], (job[0].StartsWith("Player.") ? id : "") + job[1]);
                r = l.Ask("Player.GetProperties", ASK); double now = Clock, t = Time(r), at = Math.Max(before, now - 0.05), jump = t - last; at = (at + now) / 2; before = now;
                if (t < 0) { if (++gone > 40) break; Thread.Sleep(50); continue; }
                gone = 0;
                if (KodiLink.Value(r, "speed") != "1")
                {
                    if (moving) { moving = false; tell(PLAYMODE, -1, 0); }
                    if (Math.Abs(jump) > 0.3) tell(SEEK, t, now);
                    last = t; if (asked) { asked = false; tell(POSITION, t, now); }
                    Thread.Sleep(20); continue;
                }
                if (jump != 0)
                {
                    if (Math.Abs(moving ? jump - (at - seen) : jump) > 0.5) tell(SEEK, t, at);
                    if (!moving) { moving = true; tell(PLAYMODE, t, at); } else tell(POSITION, t, at);
                    last = t; seen = at;
                }
                else if (moving && now - seen > 0.8) { moving = false; tell(PLAYMODE, -1, 0); }   // waiting for data
                Thread.Sleep(moving && jump != 0 ? 150 : 3);
                if (jump != 0) before = Clock;
            }
            if (!stop) tell(DISCONNECT, 0, 0);
        }
    }
}