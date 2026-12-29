using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;

namespace MovieQualityChecker
{
    // Copies Matroska tracks without changing the source files or decoding their video.
    public class TrackCopy
    {
        readonly string ffmpeg, probe;
        readonly List<Process> children = new List<Process>();
        readonly object childLock = new object();
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public volatile bool Cancel;
        public volatile string Step;
        public volatile float Percent;   // of this step, -1 = unknown

        class Source
        {
            public string Path; public long Size, Written;
        }

        public TrackCopy(string ffmpeg, string probe)
        {
            this.ffmpeg = ffmpeg; this.probe = probe; Percent = -1;
        }

        public void Stop()
        {
            Cancel = true;
            lock (childLock) foreach (Process p in children) try { p.Kill(); } catch { }
        }

        void Stopped()
        {
            if (Cancel) throw new OperationCanceledException();
        }

        static bool Mkv(string path) { return path != null && path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase); }

        // Fresh data: the stream numbers are not in the index. Throws IOException if it cannot be read
        public static Film Read(string path, string probe, out int width, out int height)
        {
            width = height = 0;
            if (!File.Exists(path)) throw new IOException(L.T("File not found: ", "File non trovato: ") + path);
            Film f = new Film { FullPath = path, Name = Path.GetFileName(path), Probe = path, Size = new FileInfo(path).Length, Hdr = null };
            try { Scanner.Read(f, probe, false); }
            catch (Exception ex) { throw new IOException(L.T("Could not read the file: ", "Non riesco a leggere il file: ") + ex.Message); }
            if (f.Err != null) throw new IOException(f.Err);
            string err, xml = Scanner.RunProbe(probe, "-select_streams v:0 -show_entries stream=width,height", f, out err);
            if (xml == null) throw new IOException(err == "" ? L.T("Could not read the video", "Non riesco a leggere il video") : err);
            try
            {
                XElement s = XDocument.Parse(xml).Descendants("stream").FirstOrDefault();
                if (s != null) { width = (int?)s.Attribute("width") ?? 0; height = (int?)s.Attribute("height") ?? 0; }
            }
            catch (Exception ex) { throw new IOException(L.T("Could not read the video: ", "Non riesco a leggere il video: ") + ex.Message); }
            return f;
        }

        Source CheckSource(string path)
        {
            Stopped();
            if (!Mkv(path)) throw new IOException(L.T("Only MKV files can be copied", "Si possono copiare solo file MKV"));
            FileInfo f;
            try { f = new FileInfo(path); if (!f.Exists) throw new FileNotFoundException(); }
            catch { throw new IOException(L.T("File not found: ", "File non trovato: ") + path); }
            Step = L.T("Checking the original file", "Controllo il file originale"); Percent = -1; string gaps = Integrity.Check(path, () => Cancel);
            Stopped();
            if (gaps == null) throw new IOException(L.T("This file could not be checked", "Non riesco a controllare questo file"));
            if (gaps != "") throw new IOException(L.T("This file is incomplete or still downloading", "Questo file \u00e8 incompleto o si sta ancora scaricando"));
            return new Source { Path = path, Size = f.Length, Written = f.LastWriteTimeUtc.Ticks };
        }

        void CheckTarget(string target, IList<Source> sources)
        {
            if (!Mkv(target)) throw new IOException(L.T("The target must be an MKV file", "Il file di destinazione deve essere MKV"));
            if (File.Exists(target)) throw new IOException(L.T("The target file already exists", "Il file di destinazione esiste gi\u00e0"));
           try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(target));
                long need = sources.Sum(s => s.Size);
                if (root != null && new DriveInfo(root).AvailableFreeSpace < need)
                    throw new IOException(string.Format(Inv, L.T("Not enough free space: {0:0.0} GB are needed", "Spazio libero insufficiente: servono {0:0.0} GB"), need / 1073741824.0));
            }
            catch (IOException) { throw; }
            catch { }   // a network path need not have a DriveInfo
        }

        static List<Track> Kept(Film film, ICollection<int> keep)
        {
            HashSet<int> wanted = new HashSet<int>(keep ?? new int[0]);
            if (wanted.Any(n => !film.Tracks.Any(t => t.Stream == n))) throw new IOException(L.T("An audio track no longer exists in the source", "Una traccia audio non esiste pi\u00f9 nel file sorgente"));
            return film.Tracks.Where(t => wanted.Contains(t.Stream)).OrderBy(t => t.Stream).ToList();
        }

        static int SubtitleCount(string probe, string path)
        {
            Film f = new Film { Probe = path, FullPath = path, Name = Path.GetFileName(path) };
            string err, xml = Scanner.RunProbe(probe, "-select_streams s -show_entries stream=index", f, out err);
            if (xml == null) throw new IOException(err == "" ? L.T("Could not read subtitles", "Non riesco a leggere i sottotitoli") : err);
            try { return XDocument.Parse(xml).Descendants("stream").Count(); }
            catch (Exception ex) { throw new IOException(L.T("Could not read subtitles: ", "Non riesco a leggere i sottotitoli: ") + ex.Message); }
        }

        void Unchanged(IEnumerable<Source> sources)
        {
            foreach (Source s in sources)
            {
                FileInfo f = new FileInfo(s.Path);
                if (!f.Exists || f.Length != s.Size || f.LastWriteTimeUtc.Ticks != s.Written)
                    throw new IOException(L.T("A source file changed while it was being copied", "Un file sorgente \u00e8 cambiato durante la copia"));
            }
        }

        static bool Same(Track a, Track b)
        {
            return a.Codec == b.Codec && a.Profile == b.Profile && a.Ch == b.Ch && a.Lang == b.Lang && a.Title == b.Title;
        }

        void Verify(string part, Film video, int width, int height, IList<Track> audio, int subtitles)
        {
            Step = L.T("Checking the copied file", "Controllo il file copiato"); Percent = -1;
            int w, h; Film got = Read(part, probe, out w, out h);
            if ((got.Hdr ?? "") != (video.Hdr ?? "") || got.Dv != video.Dv || w != width || h != height)
                throw new IOException(L.T("The copied video is different", "Il video copiato \u00e8 diverso"));
            if (got.Tracks.Count != audio.Count) throw new IOException(L.T("The copied file has a different number of audio tracks", "Il file copiato ha un numero diverso di tracce audio"));
            for (int i = 0; i < audio.Count; i++) if (!Same(got.Tracks[i], audio[i]))
                throw new IOException(L.T("Copied audio track " + (i + 1) + " is different", "La traccia audio copiata " + (i + 1) + " \u00e8 diversa"));
            if (SubtitleCount(probe, part) != subtitles) throw new IOException(L.T("The copied file has a different number of subtitle tracks", "Il file copiato ha un numero diverso di tracce dei sottotitoli"));
            if (got.Seconds + 2 < video.Seconds) throw new IOException(L.T("The copied file is too short", "Il file copiato \u00e8 troppo corto"));
        }

        static string Number(double n) { return n.ToString("0.########", Inv); }

#if LINUX
        static void ReadAhead(string path, Process p) { }
#else
        [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes; }
        [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr process, out IoCounters io);
        // ffmpeg reads in small pieces, and a hard disk loses its time moving between them and the new file.
        // The movie is read here first, in large bursts: ffmpeg then finds it in the file cache of Windows
        static void ReadAhead(string path, Process p)
        {
            const long AHEAD = 512L << 20;
            try
            {
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
                {
                    byte[] block = new byte[16 << 20]; bool burst = true; IoCounters io;
                    while (!p.HasExited && GetProcessIoCounters(p.Handle, out io))
                    {
                        long at = (long)io.ReadBytes; if (f.Position < at) f.Position = at;
                        if (f.Position - at < AHEAD / 4) burst = true; else if (f.Position - at >= AHEAD) burst = false;
                        if (!burst) Thread.Sleep(20); else if (f.Read(block, 0, block.Length) == 0) return;
                    }
                }
            }
            catch { }   // only a help: ffmpeg reads the file by itself anyway
        }
#endif

        // expected: size of the new file, for the progress. ffmpeg does not always tell the time it has reached
        void Copy(string args, string part, double expected, string source = null)
        {
            Stopped(); Step = L.T("Copying tracks", "Copia delle tracce"); Percent = 0;
            List<string> errors = new List<string>(); object errorLock = new object(); long total = -1;
            ProcessStartInfo si = new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            si.StandardOutputEncoding = Encoding.UTF8; si.StandardErrorEncoding = Encoding.UTF8;
            using (Process p = new Process { StartInfo = si })
            {
                Thread ahead = null;
                try
                {
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errorLock) { if (errors.Count < 20) errors.Add(e.Data); } };
                    p.Start(); lock (childLock) children.Add(p);
                    try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    if (Cancel) try { p.Kill(); } catch { }
                    p.BeginErrorReadLine();
                    if (source != null) { ahead = new Thread(() => ReadAhead(source, p)) { IsBackground = true }; ahead.Start(); }
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        if (line.StartsWith("total_size=") && long.TryParse(line.Substring(11), out total) && expected > 0) Percent = (float)Math.Max(0, Math.Min(99, 100.0 * total / expected));
                    }
                    p.WaitForExit(); Stopped();
                    lock (errorLock)
                    {
                        if (p.ExitCode != 0 || errors.Count != 0) throw new IOException(errors.Count == 0 ? L.T("ffmpeg failed with error ", "ffmpeg ha dato errore ") + p.ExitCode : string.Join("\n", errors.ToArray()));
                    }
                    if (total < 0 || !File.Exists(part) || new FileInfo(part).Length != total) throw new IOException(L.T("The copied file was not written completely", "Il file copiato non \u00e8 stato scritto completamente"));
                    Percent = 100;
                }
                finally
                {
                    lock (childLock) children.Remove(p);
                    try { if (!p.HasExited) p.Kill(); } catch { }
                    if (ahead != null) ahead.Join();   // the original must be free before it is replaced
                }
            }
        }

        void Remove(string part)
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
        }

        public string Trim(string source, ICollection<int> keep, string target)
        {
            string part = target + ".mqc.part"; bool mine = false;
            try
            {
                Source s = CheckSource(source); CheckTarget(target, new Source[] { s });
                int w, h; Film f = Read(source, probe, out w, out h); List<Track> audio = Kept(f, keep);
                if (audio.Count == 0) throw new IOException(L.T("Keep at least one audio track", "Conserva almeno una traccia audio"));
                int subtitles = SubtitleCount(probe, source);
                StringBuilder a = new StringBuilder("-y -v error -nostdin -nostats -progress pipe:1 -i ").Append(Os.Quote(source)).Append(" -map 0");
                foreach (Track t in f.Tracks.Where(t => !audio.Any(k => k.Stream == t.Stream))) a.Append(" -map -0:a:").Append(t.Stream.ToString(Inv));
                a.Append(" -c copy -default_mode passthrough -disposition:v:0 +default -f matroska ").Append(Os.Quote(part));
                mine = true; Copy(a.ToString(), part, s.Size - f.Tracks.Except(audio).Sum(t => TrackChoice.Bytes(f, t)), source); Unchanged(new Source[] { s }); Verify(part, f, w, h, audio, subtitles); Stopped(); return part;
            }
            catch (OperationCanceledException) { if (mine) Remove(part); throw; }
            catch (Exception ex) { if (mine) Remove(part); if (Cancel) throw new OperationCanceledException(); if (ex is IOException) throw; throw new IOException(L.T("Could not copy the tracks: ", "Non riesco a copiare le tracce: ") + ex.Message); }
        }

        static Track Reference(Film a, Film b, out Track other)
        {
            foreach (Track t in a.Tracks.Where(t => !t.Extra && !t.Unstated))
            {
                Track q = b.Tracks.FirstOrDefault(x => !x.Extra && !x.Unstated && x.Lang == t.Lang);
                if (q != null) { other = q; return t; }
            }
            Track first = a.Tracks.FirstOrDefault(t => !t.Extra); other = b.Tracks.FirstOrDefault(t => !t.Extra);
            return first;
        }

        public string Merge(string a, ICollection<int> keepA, string b, ICollection<int> keepB, bool subtitlesOfB, string target, out double shift)
        {
            shift = 0; string part = target + ".mqc.part"; bool mine = false;
            try
            {
                Source sa = CheckSource(a), sb = CheckSource(b); CheckTarget(target, new Source[] { sa, sb });
                int wa, ha, wb, hb; Film fa = Read(a, probe, out wa, out ha), fb = Read(b, probe, out wb, out hb);
                List<Track> aa = Kept(fa, keepA), bb = Kept(fb, keepB); if (aa.Count + bb.Count == 0) throw new IOException(L.T("Keep at least one audio track", "Conserva almeno una traccia audio"));
                Track rb; Track ra = Reference(fa, fb, out rb); if (ra == null || rb == null) throw new IOException(L.T("There is no audio track to align", "Non c'\u00e8 una traccia audio da allineare"));
                Step = L.T("Aligning the two files", "Allineamento dei due file"); shift = Align(a, ra.Stream, b, rb.Stream, Math.Min(fa.Seconds, fb.Seconds));
                int subA = SubtitleCount(probe, a), subB = subtitlesOfB ? SubtitleCount(probe, b) : 0;
                StringBuilder x = new StringBuilder("-y -v error -nostdin -nostats -progress pipe:1 -i ").Append(Os.Quote(a)).Append(shift < 0 ? " -ss " : " -itsoffset ").Append(Number(Math.Abs(shift))).Append(" -i ")   /* earlier: the beginning of b is skipped, so that the video of a still starts at 0 */.Append(Os.Quote(b)).Append(" -map 0:v");
                foreach (Track t in aa) x.Append(" -map 0:a:").Append(t.Stream.ToString(Inv));
                foreach (Track t in bb) x.Append(" -map 1:a:").Append(t.Stream.ToString(Inv));
                x.Append(" -map 0:s?"); if (subtitlesOfB) x.Append(" -map 1:s?"); x.Append(" -map 0:t?"); if (subtitlesOfB) x.Append(" -map 1:t?");
                x.Append(" -map_metadata 0 -map_chapters 0 -copypriorss 0");
                for (int i = 0; i < bb.Count; i++) x.Append(" -disposition:a:").Append((aa.Count + i).ToString(Inv)).Append(" -default");
                if (subtitlesOfB) for (int i = 0; i < subB; i++) x.Append(" -disposition:s:").Append((subA + i).ToString(Inv)).Append(" -default");
                x.Append(" -c copy -default_mode passthrough -disposition:v:0 +default -f matroska ").Append(Os.Quote(part));
                mine = true; Copy(x.ToString(), part, sa.Size - fa.Tracks.Except(aa).Sum(t => TrackChoice.Bytes(fa, t)) + bb.Sum(t => TrackChoice.Bytes(fb, t))); Unchanged(new Source[] { sa, sb }); List<Track> all = aa.Concat(bb).ToList(); Verify(part, fa, wa, ha, all, subA + subB);
                int ia = aa.FindIndex(t => !t.Extra), ib = bb.FindIndex(t => !t.Extra);
                if (ia >= 0 && ib >= 0 && Math.Abs(Align(part, ia, part, aa.Count + ib, fa.Seconds)) > .1)
                    throw new IOException(L.T("The copied audio tracks do not line up", "Le tracce audio copiate non sono allineate"));
                Stopped(); return part;
            }
            catch (OperationCanceledException) { if (mine) Remove(part); throw; }
            catch (Exception ex) { if (mine) Remove(part); if (Cancel) throw new OperationCanceledException(); if (ex is IOException) throw; throw new IOException(L.T("Could not merge the tracks: ", "Non riesco a unire le tracce: ") + ex.Message); }
        }

        byte[] Sound(string file, int stream, double start, double length)
        {
            Stopped();
            string args = "-v error -nostdin -ss " + Number(start) + " -t " + Number(length) + " -i " + Os.Quote(file) + " -map 0:a:" + stream.ToString(Inv) + " -ac 1 -ar 8000 -af aresample=async=1:first_pts=0 -f s16le -";
            ProcessStartInfo si = new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (Process p = new Process { StartInfo = si })
            {
                try
                {
                    p.Start(); lock (childLock) children.Add(p); try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    Task<string> error = p.StandardError.ReadToEndAsync(); MemoryStream bytes = new MemoryStream(); byte[] block = new byte[65536]; int n;
                    while ((n = p.StandardOutput.BaseStream.Read(block, 0, block.Length)) > 0) bytes.Write(block, 0, n);
                    p.WaitForExit(); Stopped(); string err = error.Result.Trim();
                    if (p.ExitCode != 0 || bytes.Length == 0) throw new IOException(err == "" ? L.T("Could not decode the audio", "Non riesco a decodificare l'audio") : err);
                    return bytes.ToArray();
                }
                finally { lock (childLock) children.Remove(p); try { if (!p.HasExited) p.Kill(); } catch { } }
            }
        }

        static double[] Envelope(byte[] bytes)
        {
            int n = bytes.Length / 160; if (n < 100) return new double[0]; double[] e = new double[n];
            for (int i = 0; i < n; i++)
            {
                double sum = 0; int end = Math.Min(bytes.Length / 2, (i + 1) * 80);
                for (int k = i * 80; k < end; k++) { short v = (short)(bytes[k * 2] | bytes[k * 2 + 1] << 8); sum += v * (double)v; }
                e[i] = Math.Log(Math.Sqrt(sum / Math.Max(1, end - i * 80)) + 1);
            }
            double[] r = new double[n]; double running = 0;
            for (int i = 0; i < n; i++) { running += e[i]; if (i >= 100) running -= e[i - 100]; r[i] = Math.Max(-1.5, Math.Min(1.5, e[i] - running / Math.Min(100, i + 1))); }   // limited, or a few silent milliseconds would count more than all the rest
            return r;
        }

        static bool Peak(double[] a, double[] b, out int lag, out double best, out double next)
        {
            lag = 0; best = next = -2; int n = Math.Min(a.Length, 6000); if (n < 100 || b.Length < n) return false;
            double sa = 0, aa = 0; for (int i = 0; i < n; i++) { sa += a[i]; aa += a[i] * a[i]; }
            for (int at = 0; at + n <= b.Length; at++)
            {
                double sb = 0, bb = 0, ab = 0;
                for (int i = 0; i < n; i++) { double q = b[at + i]; sb += q; bb += q * q; ab += a[i] * q; }
                double den = (aa - sa * sa / n) * (bb - sb * sb / n);
                double r = den > 1e-12 ? (ab - sa * sb / n) / Math.Sqrt(den) : -2;
                if (r > best) { best = r; lag = at; }
            }
            for (int at = 0; at + n <= b.Length; at++)
            {
                if (Math.Abs(at - lag) < 50) continue;
                double sb = 0, bb = 0, ab = 0;
                for (int i = 0; i < n; i++) { double q = b[at + i]; sb += q; bb += q * q; ab += a[i] * q; }
                double den = (aa - sa * sa / n) * (bb - sb * sb / n);
                if (den > 1e-12) next = Math.Max(next, (ab - sa * sb / n) / Math.Sqrt(den));
            }
            return best >= .35 && best - next >= .15;
        }

        public double Align(string a, int streamA, string b, int streamB, double seconds)
        {
            Stopped();
            int wa, ha, wb, hb; Film fa = Read(a, probe, out wa, out ha), fb = Read(b, probe, out wb, out hb);
            double length = Math.Min(fa.Seconds, fb.Seconds); if (seconds > 0) length = Math.Min(length, seconds);
            if (length <= 0) throw new IOException(L.T("The two files do not line up (different cut or speed)", "I due file non sono allineati (taglio o velocit\u00e0 diversi)"));
            List<double[]> found = new List<double[]>(); double window = length < 600 ? Math.Min(60, Math.Max(10, length / 6)) : 60;
            // Nine points from start to end. Every one that can be measured must agree, because a different cut can begin at any moment; good dubs wander by a few hundredths
            for (int p = 1; p <= 9; p++)
            {
                Stopped(); Step = L.T("Comparing the sound of the two versions", "Confronto l'audio delle due versioni"); Percent = p * 10;
                double at = length * p / 10.0, begin = Math.Max(0, at - 30);
                double[] one = Envelope(Sound(a, streamA, at, window)), two = Envelope(Sound(b, streamB, begin, 120));
                int lag; double r1, r2; if (!Peak(one, two, out lag, out r1, out r2)) continue;
                double shift = (at - begin) - lag / 100.0; double[] other = found.FirstOrDefault(x => Math.Abs(x[1] - shift) > .1);
                if (other != null) throw new IOException(string.Format(Inv, L.T("The two versions have a different cut or speed: the sound is {0:0.00} seconds apart at minute {1:0} and {2:0.00} at minute {3:0}. Joined, it would go out of sync.", "Le due versioni hanno montaggio o velocit\u00e0 diversi: l'audio \u00e8 sfasato di {0:0.00} secondi al minuto {1:0} e di {2:0.00} al minuto {3:0}. Unendole andrebbe fuori sincrono."), other[1], other[0] / 60, shift, at / 60));
                found.Add(new double[] { at, shift, p });
            }
            if (found.Count < 5 || found.All(x => x[2] > 3) || found.All(x => x[2] < 7)) throw new IOException(string.Format(Inv, L.T("The sound of the two versions could be compared in only {0} points out of 9: not enough to be sure that they stay in sync.", "L'audio delle due versioni si \u00e8 potuto confrontare solo in {0} punti su 9: troppo pochi per essere sicuri della sincronia."), found.Count));
            return found.Select(x => x[1]).OrderBy(x => x).ElementAt(found.Count / 2);
        }
    }

    // Which tracks go into the new file: one movie = remove tracks, two = best video and the sound of both
    public class TrackChoice : Form
    {
        readonly Film[] from; readonly int[] height; readonly List<int> owner = new List<int>(); readonly List<Track> tracks = new List<Track>();
        readonly RadioButton[] video = new RadioButton[2]; readonly Label total = new Label { AutoSize = true, Margin = new Padding(3, 8, 3, 0) }, warning = new Label { AutoSize = true, ForeColor = Color.DarkRed, MaximumSize = new Size(860, 0) };
        readonly Button ok = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = L.T("Create", "Crea"), DialogResult = DialogResult.OK };
        public readonly CheckedListBox List = new CheckedListBox { CheckOnClick = true, HorizontalScrollbar = true, Width = 860 };
        public readonly CheckBox Subtitles = new CheckBox { AutoSize = true, Checked = true, Text = L.T("Also the subtitles of the other file", "Anche i sottotitoli dell'altro file") };
        public readonly bool Forever;   // the original would not go to the Recycle Bin
        public readonly CheckBox Replace = new CheckBox { AutoSize = true, MaximumSize = new Size(860, 0) };
        public int Video { get { return video[1] != null && video[1].Checked ? 1 : 0; } }
        public int[] Kept(int file) { return Enumerable.Range(0, tracks.Count).Where(i => owner[i] == file && List.GetItemChecked(i)).Select(i => tracks[i].Stream).ToArray(); }

        // Languages with a column in the list, tracks without a language, and in any case the first Atmos or DTS:X
        public static bool[] Defaults(List<Track> all, ICollection<string> shown)
        {
            int best = all.FindIndex(t => t.Is3D && !t.Extra); return all.Select((t, i) => i == best || t.Lang == "" || shown.Contains(t.Lang)).ToArray();
        }
        // 0 or 1: clearly more pixels, then the best HDR, then the higher bitrate
        public static int Better(Film a, long pixelsA, Film b, long pixelsB)
        {
            if (pixelsA >= pixelsB * 1.5) return 0; if (pixelsB >= pixelsA * 1.5) return 1;
            return a.HdrRank != b.HdrRank ? (a.HdrRank > b.HdrRank ? 0 : 1) : a.Video >= b.Video ? 0 : 1;
        }
        // Never the name of a file that exists
        public static string NewName(string movie, string more)
        {
            string stem = Path.Combine(Path.GetDirectoryName(movie), Path.GetFileNameWithoutExtension(movie) + " (" + more), path = stem + ").mkv"; for (int n = 2; File.Exists(path); n++) path = stem + " " + n + ").mkv"; return path;
        }
        public static long Bytes(Film f, Track t) { return (long)(t.Kbps * 125.0 * f.Seconds); }

        public TrackChoice(Film[] from, int[] width, int[] height, ICollection<string> shown, string count = null)
        {
            this.from = from; this.height = height; bool merge = from.Length == 2;
            Text = merge ? L.T("Merge two versions", "Unisci due versioni") : L.T("Remove audio tracks", "Togli tracce audio") + (count == null ? "" : "  (" + count + ")"); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Font = new Font("Segoe UI", 9.5f);
            FlowLayoutPanel box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Padding = new Padding(12) };
            Action<string> say = x => box.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(860, 0), UseMnemonic = false, Text = x, Margin = new Padding(3, 3, 3, 6) });
            if (merge)
            {
                say(L.T("Video, chapters and subtitles from:", "Video, capitoli e sottotitoli da:")); int best = Better(from[0], (long)width[0] * height[0], from[1], (long)width[1] * height[1]);
                for (int i = 0; i < 2; i++) { video[i] = new RadioButton { AutoSize = true, UseMnemonic = false, Checked = i == best, Text = (i + 1) + ":  " + from[i].Name + "\n" + width[i] + " x " + height[i] + ",  " + from[i].HdrLabel + ",  " + from[i].VideoLabel + ",  " + MainForm.Fmt(from[i].Size) + ",  " + TimeSpan.FromSeconds(from[i].Seconds).ToString(@"h\:mm\:ss") }; box.Controls.Add(video[i]); }
                video[0].CheckedChanged += (s, e) => Total(-1, false);
                double apart = Math.Abs(from[0].Seconds - from[1].Seconds);
                if (apart > 1) box.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(860, 0), ForeColor = Color.DarkRed, Text = string.Format(L.T("The two durations differ by {0:0.0} seconds. The sound is compared from start to end first: if it does not stay in sync, no file is made.", "Le due durate differiscono di {0:0.0} secondi. Prima l'audio viene confrontato dall'inizio alla fine: se non resta in sincrono, il file non viene creato."), apart) });
            }
            say(merge ? L.T("Audio tracks of the new file:", "Tracce audio del nuovo file:") : from[0].Name + "\n\n" + L.T("Audio tracks to keep:", "Tracce audio da tenere:"));
            for (int k = 0; k < from.Length; k++)
            {
                bool[] on = merge ? null : Defaults(from[0].Tracks, shown);
                for (int i = 0; i < from[k].Tracks.Count; i++) { Track t = from[k].Tracks[i]; owner.Add(k); tracks.Add(t); List.Items.Add((merge ? (k + 1) + ":  " : "") + (t.Lang == "" ? L.T("Language not stated", "Lingua non dichiarata") : MainForm.Title(t.Lang)) + ",  " + t.Label + (t.Kbps > 0 ? ",  " + MainForm.Fmt(Bytes(from[k], t)) : "") + (t.Title == "" ? "" : ",  \"" + t.Title + "\""), merge || on[i]); }
            }
            List.Height = Math.Min(16, tracks.Count + 1) * (List.ItemHeight + 3) + 8; List.ItemCheck += (s, e) => Total(e.Index, e.NewValue == CheckState.Checked); box.Controls.Add(List);
            if (merge) box.Controls.Add(Subtitles);
            else
            {
                Forever = !Mover.HasBin(from[0].FullPath);
                Replace.Text = !Forever ? L.T("Replace the original when the new file is ready and checked. The original goes to the Recycle Bin.", "Sostituisci l'originale quando il nuovo file \u00e8 pronto e controllato. L'originale va nel Cestino.")
                    : L.T("Replace the original when the new file is ready and checked. The original will be DELETED FOR GOOD: that drive has no Recycle Bin, or the movie is too large for it.", "Sostituisci l'originale quando il nuovo file \u00e8 pronto e controllato. L'originale verr\u00e0 ELIMINATO PER SEMPRE: su quel disco non c'\u00e8 il Cestino, o il film \u00e8 troppo grande per starci."); box.Controls.Add(Replace);
            }
            box.Controls.Add(total); box.Controls.Add(warning);
            FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 8, 0, 0) }; Button no = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = count == null ? L.T("Cancel", "Annulla") : L.T("Skip this movie", "Salta questo film"), DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(ok); buttons.Controls.Add(no); box.Controls.Add(buttons); Controls.Add(box); AcceptButton = ok; CancelButton = no; Total(-1, false);
        }
        // changing: the item being ticked or cleared, whose state is still the old one
        void Total(int changing, bool on)
        {
            bool merge = from.Length == 2; bool[] kept = Enumerable.Range(0, tracks.Count).Select(i => i == changing ? on : List.GetItemChecked(i)).ToArray(); long size = from[Video].Size, less = 0;
            for (int i = 0; i < kept.Length; i++) { long n = Bytes(from[owner[i]], tracks[i]); if (owner[i] == Video && !kept[i]) less += n; else if (owner[i] != Video && kept[i]) size += n; }
            total.Text = L.T("New file: about ", "Nuovo file: circa ") + MainForm.Fmt(size - less) + (merge ? "" : ",  " + MainForm.Fmt(less) + L.T(" less", " in meno")) + "\n" + L.T("Nothing is re-encoded. The app first checks that the file is complete, then makes a new one and checks it.", "Niente viene ricodificato. L'app controlla prima che il file sia completo, poi ne crea uno nuovo e lo controlla.");
            warning.Text = !kept.Contains(true) ? L.T("Keep at least one audio track.", "Tieni almeno una traccia audio.") : tracks.Any(t => t.Is3D) && !tracks.Where((t, i) => kept[i]).Any(t => t.Is3D) ? L.T("You are removing the only Atmos or DTS:X sound.", "Stai togliendo l'unico audio Atmos o DTS:X.") : "";
            ok.Enabled = kept.Contains(true) && (merge || kept.Contains(false));
        }
    }

    // Progress of a copy; the main window stays usable meanwhile
    public class TrackWindow : Form
    {
        readonly TrackCopy copy; Thread thread; DateTime start; bool swapping; float shown = -2; DateTime since; static Point last; public Func<int> Waiting = () => 0;   // movies in the queue
        readonly Label step = new Label { AutoSize = true }, time = new Label { AutoSize = true }; readonly ProgressBar bar = new ProgressBar { Width = 460, Height = 18 };
        readonly Button stop = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = L.T("Cancel", "Annulla") }; readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };
        bool Running { get { return thread != null && thread.IsAlive; } }

        public TrackWindow(TrackCopy copy, string title)
        {
            this.copy = copy; Text = "Movie quality checker"; FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Font = new Font("Segoe UI", 9.5f);
            FlowLayoutPanel box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Padding = new Padding(12) };
            box.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(460, 0), UseMnemonic = false, Text = title, Margin = new Padding(3, 3, 3, 10) });
            foreach (Control c in new Control[] { step, bar, time, stop }) box.Controls.Add(c); Controls.Add(box);
            stop.Click += (s, e) => Close(); timer.Tick += (s, e) => Show(copy.Step, copy.Percent);
            if (!last.IsEmpty) { StartPosition = FormStartPosition.Manual; Location = last; } FormClosed += (s, e) => last = Location;
            FormClosing += (s, e) => { if (!Running) { timer.Stop(); return; } e.Cancel = e.CloseReason == CloseReason.UserClosing; if (e.Cancel && Ask()) { copy.Stop(); stop.Enabled = false; } };
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        bool Ask() { return !swapping && MessageBox.Show(this, L.T("Stop the copy? The original of this movie is not touched.", "Interrompo la copia? L'originale di questo film non viene toccato.") + (Waiting() > 0 ? L.T("\nThe queue is emptied too.", "\nAnche la coda viene svuotata.") : ""), "Movie quality checker", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes; }
        // The app is closing: false = the user prefers to wait
        public bool MayClose(bool ask)
        {
            if (Running && ask && !Ask()) return false;
            if (!swapping) copy.Stop(); if (thread != null) thread.Join(swapping ? 60000 : 5000); return true;
        }
        // Time left in words, without a false precision
        public static string TimeLeft(double seconds)
        {
            int m = (int)Math.Round(seconds / 60); if (seconds < 60) return L.T("less than a minute", "meno di un minuto"); if (m >= 10) m = (m + 2) / 5 * 5;
            return m < 60 ? string.Format(m == 1 ? L.T("about {0} minute", "circa {0} minuto") : L.T("about {0} minutes", "circa {0} minuti"), m) : string.Format(L.T("about {0} h {1:00} min", "circa {0} h {1:00} min"), m / 60, m % 60);
        }
        void Show(string text, float percent)
        {
            if (swapping) { text = L.T("Replacing the original...", "Sostituisco l'originale..."); percent = -1; }
            step.Text = text + (percent > 0 ? "  " + (int)percent + "%" : ""); bar.Style = percent < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous; if (percent >= 0) bar.Value = Math.Min(100, (int)percent);
            if (percent < shown || shown < 0) since = DateTime.Now; shown = percent; double gone = (DateTime.Now - since).TotalSeconds;
            string left = percent < 0 || percent >= 100 ? "" : gone > 5 && percent > 0.05 ? TimeLeft(gone * (100 - percent) / percent) : L.T("working it out...", "lo sto calcolando...");
            Text = (percent > 0 ? (int)percent + "%  -  " : "") + "Movie quality checker"; int n = Waiting();
            time.Text = (left == "" ? "" : L.T("Time left: ", "Tempo rimanente: ") + left + "\n") + L.T("Elapsed: ", "Trascorsi: ") + (DateTime.Now - start).ToString(@"h\:mm\:ss") + (n == 0 ? "" : "\n" + L.T("Movies in the queue: ", "Film in coda: ") + n);
        }        // Runs in the background, then calls done in the window with the error or null. swap: it can no longer be cancelled
        public void Work(Action what, bool swap, Action<Exception> done)
        {
            swapping = swap; stop.Enabled = !swap; start = DateTime.Now; shown = -2; timer.Start(); Show(copy.Step, -1);
            thread = new Thread(() =>
            {
                Exception error = null; try { what(); } catch (Exception ex) { error = ex; }
                try { BeginInvoke(new Action(() => { thread.Join(); done(error); })); } catch { }
            }) { IsBackground = true };
            thread.Start();
        }
    }
}