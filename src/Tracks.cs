using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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
        public volatile bool Cancel, Paused;   // Paused: only the search for the black bars waits, between two points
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
            bool disc = Directory.Exists(path); if (!disc && !File.Exists(path)) throw new IOException(L.T("File not found: ", "File non trovato: ") + path);
            Film f = new Film { FullPath = path, Name = Path.GetFileName(path), IsDisc = disc, Probe = disc ? null : path, Size = Disc.Size(path), Hdr = null }; if (disc) f.Probe = Scanner.Media(f);
            try { Scanner.Read(f, probe, false); }
            catch (Exception ex) { throw new IOException(L.T("Could not read the file: ", "Non riesco a leggere il file: ") + ex.Message); }
            if (f.Err != null) throw new IOException(f.Err);
            Frame(f, probe, out width, out height);
            return f;
        }
        static void Frame(Film f, string probe, out int width, out int height)
        {
            width = height = 0; string err, xml = Scanner.RunProbe(probe, "-select_streams v:0 -show_entries stream=width,height", f, out err);
            if (xml == null) throw new IOException(err == "" ? L.T("Could not read the video", "Non riesco a leggere il video") : err);
            try
            {
                XElement s = XDocument.Parse(xml).Descendants("stream").FirstOrDefault();
                if (s != null) { width = (int?)s.Attribute("width") ?? 0; height = (int?)s.Attribute("height") ?? 0; }
            }
            catch (Exception ex) { throw new IOException(L.T("Could not read the video: ", "Non riesco a leggere il video: ") + ex.Message); }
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

        // need: bytes of the new file, if known better than all the sources together
        void CheckTarget(string target, IList<Source> sources, long need = 0)
        {
            if (!Mkv(target)) throw new IOException(L.T("The target must be an MKV file", "Il file di destinazione deve essere MKV"));
            if (File.Exists(target)) throw new IOException(L.T("The target file already exists", "Il file di destinazione esiste gi\u00e0"));
            Room(target, need == 0 ? sources.Sum(s => s.Size) : need);
        }
        static void Room(string target, long need)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(target));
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
        static long BytesRead(Process p) { return 0; }
#else
        [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes; }
        [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr process, out IoCounters io);
        static long BytesRead(Process p) { IoCounters io; try { return GetProcessIoCounters(p.Handle, out io) ? (long)io.ReadBytes : 0; } catch { return 0; } }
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
                mine = true; Copy(a.ToString(), part, s.Size - f.Tracks.Except(audio).Sum(t => TrackChoice.Bytes(f, t)), source); Bars.Keep(source, part); Unchanged(new Source[] { s }); Verify(part, f, w, h, audio, subtitles); Stopped(); return part;
            }
            catch (OperationCanceledException) { if (mine) Remove(part); throw; }
            catch (Exception ex) { if (mine) Remove(part); if (Cancel) throw new OperationCanceledException(); if (ex is IOException) throw; throw new IOException(L.T("Could not copy the tracks: ", "Non riesco a copiare le tracce: ") + ex.Message); }
        }

        // The same for a Blu-ray folder: the new one is a whole disc, without the packets of the tracks left out
        public string Trim(Film f, ICollection<int> keep, string target)
        {
            string part = target + ".mqc.part"; bool mine = false;
            try
            {
                Stopped(); Step = L.T("Making the new disc", "Creo il nuovo disco"); Percent = 0;
                string main = Path.GetFileNameWithoutExtension(f.Probe), bdmv = Path.GetDirectoryName(Path.GetDirectoryName(f.Probe)); List<Track> audio = Kept(f, keep); List<int> left = f.Tracks.Except(audio).Select(t => t.Pid).ToList();
                if (audio.Count == 0) throw new IOException(L.T("Keep at least one audio track", "Conserva almeno una traccia audio"));
                if (Directory.Exists(target) || Directory.Exists(part)) throw new IOException(L.T("The target folder already exists: ", "La cartella di destinazione esiste gi\u00e0: ") + (Directory.Exists(target) ? target : part));
                if (Directory.Exists(Path.Combine(bdmv, "STREAM", "SSIF"))) throw new IOException(L.T("3D discs are not supported", "I dischi 3D non sono supportati"));
                // A movie can be split into several files, joined by a playlist: the same tracks leave all of them
                HashSet<string> clips = new HashSet<string> { main }; foreach (string x in Directory.GetFiles(Path.Combine(bdmv, "PLAYLIST"), "*.mpls")) { List<string> l = Disc.Clips(File.ReadAllBytes(x)); if (l.Contains(main)) clips.UnionWith(l); }
                Dictionary<string, Disc.Clip> thin = new Dictionary<string, Disc.Clip>();
                foreach (string x in clips) { Disc.Clip c = new Disc.Clip(File.ReadAllBytes(Path.Combine(bdmv, "CLIPINF", x + ".clpi")), left); if (c.Gone.Count > 0) thin[x] = c; }
                if (!thin.ContainsKey(main) || thin[main].Gone.Count != left.Count) throw Disc.Odd();
                List<FileInfo> files = new DirectoryInfo(f.FullPath).GetFiles("*", SearchOption.AllDirectories).OrderBy(x => x.Extension.ToLowerInvariant() != ".m2ts").ToList(); long all = Math.Max(1, files.Sum(x => x.Length)), done = 0; Room(target, all);
                mine = true; Directory.CreateDirectory(part); foreach (string d in Directory.GetDirectories(f.FullPath, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(part + d.Substring(f.FullPath.Length));
                foreach (FileInfo x in files)   // the movie files first: the tables need the new position of each packet
                {
                    string to = part + x.FullName.Substring(f.FullPath.Length), kind = x.Extension.ToLowerInvariant(); Disc.Clip c; thin.TryGetValue(Path.GetFileNameWithoutExtension(x.Name), out c);
                    Action<int> step = n => { Stopped(); done += n; Percent = (float)Math.Min(99, 100.0 * done / all); };
                    if (kind == ".m2ts") Disc.Filter(x.FullName, to, c, step);
                    else if (kind == ".clpi" && c != null) File.WriteAllBytes(to, c.Table());
                    else if (kind == ".mpls") File.WriteAllBytes(to, Disc.Playlist(File.ReadAllBytes(x.FullName), n => thin.ContainsKey(n) ? thin[n].Gone : null));
                    else { Stopped(); File.Copy(x.FullName, to); }
                }
                Unchanged(files.Select(x => new Source { Path = x.FullName, Size = x.Length, Written = x.LastWriteTimeUtc.Ticks }));
                Step = L.T("Checking the new disc", "Controllo il nuovo disco"); Film now = new Film { FullPath = part, Name = f.Name, IsDisc = true, Probe = part + f.Probe.Substring(f.FullPath.Length) }; Scanner.Read(now, probe, false);
                if (now.Err != null || !now.Tracks.Select(t => t.Pid).OrderBy(p => p).SequenceEqual(audio.Select(t => t.Pid).OrderBy(p => p)) || Math.Abs(now.Seconds - f.Seconds) > .5) throw new IOException(L.T("The new disc does not match the original", "Il nuovo disco non corrisponde all'originale"));
                Percent = 100; Stopped(); return part;
            }
            catch (Exception ex)
            {
                if (mine) try { Directory.Delete(part, true); } catch { }
                if (Cancel || ex is OperationCanceledException) throw new OperationCanceledException(); if (ex is IOException) throw; throw new IOException(L.T("Could not copy the disc: ", "Non riesco a copiare il disco: ") + ex.Message);
            }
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
                Source sa = CheckSource(a), sb = CheckSource(b);
                int wa, ha, wb, hb; Film fa = Read(a, probe, out wa, out ha), fb = Read(b, probe, out wb, out hb);
                List<Track> aa = Kept(fa, keepA), bb = Kept(fb, keepB); if (aa.Count + bb.Count == 0) throw new IOException(L.T("Keep at least one audio track", "Conserva almeno una traccia audio"));
                CheckTarget(target, new Source[] { sa, sb }, bb.Any(t => t.Kbps == 0) ? 0 : sa.Size + (long)(bb.Sum(t => TrackChoice.Bytes(fb, t)) * 1.1) + (1L << 30));   // one movie, the added tracks, and some room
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
                mine = true; Copy(x.ToString(), part, sa.Size - fa.Tracks.Except(aa).Sum(t => TrackChoice.Bytes(fa, t)) + bb.Sum(t => TrackChoice.Bytes(fb, t))); Bars.Keep(a, part); Unchanged(new Source[] { sa, sb }); List<Track> all = aa.Concat(bb).ToList(); Verify(part, fa, wa, ha, all, subA + subB);
                int ia = aa.FindIndex(t => !t.Extra), ib = bb.FindIndex(t => !t.Extra);
                if (ia >= 0 && ib >= 0 && Math.Abs(Align(part, ia, part, aa.Count + ib, fa.Seconds)) > .1)
                    throw new IOException(L.T("The copied audio tracks do not line up", "Le tracce audio copiate non sono allineate"));
                Stopped(); return part;
            }
            catch (OperationCanceledException) { if (mine) Remove(part); throw; }
            catch (Exception ex) { if (mine) Remove(part); if (Cancel) throw new OperationCanceledException(); if (ex is IOException) throw; throw new IOException(L.T("Could not merge the tracks: ", "Non riesco a unire le tracce: ") + ex.Message); }
        }

        // Black lines at the edges, left, top, right, bottom: only those black in every point checked. A dark scene has more of them, a full picture none
        // With a full picture there is nothing to hide: a few more points only tell whether the format changes.
        // Some movies have a few taller scenes (IMAX): only what is black in those too may be hidden. So one point every 30 seconds, without the logos at the
        // start and the cards at the end, and in an order that covers the whole movie from the first points: on a slow drive it can stop earlier
        public int[] Main;   // lines hidden in most of the movie, if some scenes are taller; null = always the same format
        int tall;   // points with a picture as tall as the tallest
        // Shape in most of the movie, "" = always the same. One tall point alone could be a logo or a title
        public string Mostly(string whole, int w, int h) { return Main != null && tall > 1 ? Bars.Rest(whole, Main, w, h) : ""; }
        public int[] Measure(string path, int w, int h, double seconds, out int points, int most = 240)
        {
            int n = (int)Math.Max(8, Math.Min(most, seconds / 30)), step = (int)(n * .618), tried = 0; points = 0; Main = null; if (seconds <= 0) throw new IOException(L.T("The duration of the movie is not known", "La durata del film non \u00e8 nota"));
            while (Enumerable.Range(2, step).Any(k => step % k == 0 && n % k == 0)) step++;   // so every point is visited once
            double first = seconds > 1200 ? 90 : 0, length = seconds > 1200 ? seconds - 150 : seconds; DateTime start = DateTime.UtcNow; List<int[]> seen = new List<int[]>(); int[] least = { w, h, w, h }; bool full = false;
            for (int i = 0; i < n; i++, tried++)
            {
                DateTime held = DateTime.UtcNow; while (Paused && !Cancel) Thread.Sleep(100); start += DateTime.UtcNow - held;
                double time = (DateTime.UtcNow - start).TotalMinutes / 4; if (time > 1 && (full || points >= 40) || full && points >= (seen.Any(s => (s[1] + s[3]) * 50 > h) ? 40 : 12)) break;
                Step = L.T("Looking for the black bars", "Cerco le bande nere"); Percent = (float)(100 * Math.Max((double)i / n, Math.Min(i / 40.0, Math.Min(time, 1))));
                string args = "-v info -nostdin -nostats -skip_frame nokey -ss " + Number(first + length * ((long)i * step % n + .5) / n) + " -t 20 -i " + Os.Quote(path) + " -map 0:v:0 -frames:v " + (most > 40 ? 2 : 1) + " -vf cropdetect=limit=0.08:round=2:skip=0:reset=0 -f null -";   // for the mark in the list one picture is enough: a third less to read
                Match last = Regex.Matches(Errors(args), @"crop=(\d+):(\d+):(\d+):(\d+)").Cast<Match>().LastOrDefault(); if (last == null) continue;   // black, or not readable
                int[] edges = Edges(last, w, h); if (edges == null) continue;
                points++; seen.Add(edges); for (int k = 0; k < 4; k++) least[k] = Math.Min(least[k], edges[k]);
                full = (least[0] + least[2]) * 100 < w && (least[1] + least[3]) * 100 < h;
            }
            Stopped(); if (!full && points < tried / 2.0) throw new IOException(L.T("Too few readable pictures to recognise the black bars", "Troppo poche immagini leggibili per riconoscere le bande nere"));
            return Judge(seen, w, h);
        }
        // What cropdetect says, as black lines on the left, top, right, bottom; null = a black picture
        static int[] Edges(Match m, int w, int h)
        {
            int[] v = Enumerable.Range(1, 4).Select(k => int.Parse(m.Groups[k].Value)).ToArray();
            return v[0] == 0 || v[1] == 0 ? null : new int[] { v[2], v[3], w - v[2] - v[0], h - v[3] - v[1] };
        }
        int[] Judge(List<int[]> seen, int w, int h)
        {
            Main = null; int[] cut = Enumerable.Range(0, 4).Select(k => seen.Min(s => s[k])).ToArray();
            for (int i = 0; i < 2; i++) if ((cut[i] + cut[i + 2]) * 100 < (i == 0 ? w : h)) cut[i] = cut[i + 2] = 0;   // under 1%: a thin edge, not a bar
            // A dark scene also looks lower, but not always by the same amount
            List<int[]> low = seen.Where(s => (s[1] + s[3] - cut[1] - cut[3]) * 50 > h && Math.Abs(s[1] - s[3]) * 50 < h).GroupBy(s => (s[1] + s[3]) / 8).OrderByDescending(g => g.Count()).Select(g => g.ToList()).FirstOrDefault();
            if (low != null && low.Count >= 3 && low.Count * 4 >= seen.Count) Main = new int[] { cut[0], low.Min(s => s[1]), cut[2], low.Min(s => s[3]) };
            tall = seen.Count(s => (s[1] + s[3] - cut[1] - cut[3]) * 50 <= h);
            return cut;
        }
        // The same from single pictures put aside while the whole movie was being read for its sound (see Speakers.Measure): nothing is read twice
        int[] FromPictures(string file, int w, int h)
        {
            List<int[]> seen = Regex.Matches(Errors("-v info -nostdin -nostats -i " + Os.Quote(file) + " -map 0:v:0 -vf cropdetect=limit=0.08:round=2:skip=0:reset=1 -f null -"), @"crop=(\d+):(\d+):(\d+):(\d+)").Cast<Match>().Select(m => Edges(m, w, h)).Where(e => e != null).ToList();
            if (seen.Count < 8) throw new IOException(L.T("Too few readable pictures to recognise the black bars", "Troppo poche immagini leggibili per riconoscere le bande nere"));
            return Judge(seen, w, h);
        }
        // Shape of the picture without the black bars recorded in it, "" = no bars. Fewer points than for hiding them: it is only a mark in the list. Sets f.Mostly too
        public string Real(Film f, string pictures = null)
        {
            string path = Scanner.Media(f); if (Mkv(path)) try { if (Bars.Any(Bars.Get(path))) { f.Mostly = f.Mostly ?? ""; return ""; } } catch (IOException) { }   // already hidden
            int w, h, points; Frame(new Film { Probe = path }, probe, out w, out h); string real = Bars.Rest(f.Shape, pictures != null ? FromPictures(pictures, w, h) : Measure(path, w, h, f.Seconds, out points, 40), w, h); f.Mostly = Mostly(f.Shape, w, h); return real;
        }
        // What ffmpeg writes about the pictures it reads
        public bool Gentle;   // set by the check of the whole list
        public static long Far = 400L << 20;   // a picture normally needs a few MB. Without a good index ffmpeg reads the movie from the start, every time
        public string Errors(string args)
        {
            Stopped(); ProcessStartInfo si = new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using (Process p = new Process { StartInfo = si })
                try { p.Start(); if (Gentle) Os.Background(p); lock (childLock) children.Add(p); if (Cancel) try { p.Kill(); } catch { }
                    string text; bool far = false;
                    using (new System.Threading.Timer(x => { if (BytesRead(p) > Far) { far = true; try { p.Kill(); } catch { } } }, null, 100, 250)) { text = p.StandardError.ReadToEnd(); p.WaitForExit(); }
                    Stopped(); if (far) throw new IOException(L.T("The index of the file is missing or damaged: finding a picture would mean reading the whole movie", "L'indice del file manca o \u00e8 danneggiato: per trovare un'immagine andrebbe letto tutto il film")); return text;
                }
                finally { lock (childLock) children.Remove(p); try { if (!p.HasExited) p.Kill(); } catch { } }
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
        // Where the merged file goes, null = next to the video. Pick: shows the choice of a folder, starting from the given one
        public string Folder; public Func<string, string> Pick;
        readonly Label where = new Label { AutoSize = true, UseMnemonic = false, MaximumSize = new Size(730, 0), Margin = new Padding(3, 7, 3, 0) };
        public string Where { get { return Folder ?? Path.GetDirectoryName(from[Video].FullPath); } }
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
        public static string NewName(string movie, string more, string folder = null, bool disc = false)
        {
            if (disc) { string to = movie + " (" + more, dir = to + ")"; for (int n = 2; Directory.Exists(dir); n++) dir = to + " " + n + ")"; return dir; }
            string stem = Path.Combine(folder ?? Path.GetDirectoryName(movie), Path.GetFileNameWithoutExtension(movie) + " (" + more), path = stem + ").mkv"; for (int n = 2; File.Exists(path); n++) path = stem + " " + n + ").mkv"; return path;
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
            if (merge)
            {
                box.Controls.Add(Subtitles);
                Button browse = new Button { AutoSize = true, Text = L.T("Save in...", "Salva in...") }; browse.Click += (s, e) => { string d = Pick == null ? null : Pick(Where); if (d != null) { Folder = d; Total(-1, false); } };
                FlowLayoutPanel row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false }; row.Controls.Add(browse); row.Controls.Add(where); box.Controls.Add(row);
            }
            else
            {
                Forever = !Mover.HasBin(from[0].FullPath);
                Replace.Text = !Forever ? L.T("Replace the original when the new file is ready and checked. The original goes to the Recycle Bin.", "Sostituisci l'originale quando il nuovo file \u00e8 pronto e controllato. L'originale va nel Cestino.")
                    : L.T("Replace the original when the new file is ready and checked. The original will be DELETED FOR GOOD: that drive has no Recycle Bin, or the movie is too large for it.", "Sostituisci l'originale quando il nuovo file \u00e8 pronto e controllato. L'originale verr\u00e0 ELIMINATO PER SEMPRE: su quel disco non c'\u00e8 il Cestino, o il film \u00e8 troppo grande per starci."); box.Controls.Add(Replace);
            }
            if (from[0].IsDisc) say(L.T("The result is still a Blu-ray folder, with menus and Dolby Vision. The menu of the disc may then start the wrong language: choose the track in the player.", "Il risultato resta una cartella Blu-ray, con menu e Dolby Vision. Il menu del disco potrebbe per\u00f2 avviare la lingua sbagliata: scegli la traccia nel lettore."));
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
            if (merge)
            {
                string free = ""; try { free = L.T("\nFree there: ", "\nSpazio libero: ") + MainForm.Fmt(new DriveInfo(Path.GetPathRoot(Where)).AvailableFreeSpace); } catch { }   // not known for a network path
                where.Text = Where + free;
            }
            warning.Text = !kept.Contains(true) ? L.T("Keep at least one audio track.", "Tieni almeno una traccia audio.") : tracks.Any(t => t.Is3D) && !tracks.Where((t, i) => kept[i]).Any(t => t.Is3D) ? L.T("You are removing the only Atmos or DTS:X sound.", "Stai togliendo l'unico audio Atmos o DTS:X.") : "";
            ok.Enabled = kept.Contains(true) && (merge || kept.Contains(false));
        }
    }

    // Leaves audio tracks out of a Blu-ray folder: the packets of the other tracks, their times, the menus and the chapters stay the same. What changes with them is
    // the table with the packet of each moment (CLIPINF) and the list of the tracks (PLAYLIST). Big-endian numbers; layouts as read by libbluray
    public static class Disc
    {
        const int PACKET = 192, UNIT = 32;
        static int U16(byte[] b, int p) { return b[p] << 8 | b[p + 1]; }
        static long U32(byte[] b, int p) { return ((long)U16(b, p) << 16) + U16(b, p + 2); }
        static void Put(byte[] b, int p, long v, int n) { while (n-- > 0) { b[p + n] = (byte)v; v >>= 8; } }
        static byte[] Cut(byte[] b, List<int[]> cuts) { List<byte> r = new List<byte>(); int at = 0; foreach (int[] c in cuts.OrderBy(c => c[0])) { r.AddRange(b.Skip(at).Take(c[0] - at)); at = c[0] + c[1]; } r.AddRange(b.Skip(at)); return r.ToArray(); }
        public static IOException Odd() { return new IOException(L.T("This disc is not of a type I can change", "Questo disco non \u00e8 di un tipo che so modificare")); }
        static IOException Broken(string file) { return new IOException(Path.GetFileName(file) + ": " + L.T("incomplete, still downloading or encrypted", "incompleto, ancora in download o cifrato")); }
        // Bytes of a movie: for a disc the sum of its video files, as in the list
        public static long Size(string path) { return Directory.Exists(path) ? new DirectoryInfo(Path.Combine(path, "BDMV", "STREAM")).GetFiles("*.m2ts").Sum(x => x.Length) : new FileInfo(path).Length; }

        static List<int> Items(byte[] m)
        {
            if (m.Length < 40 || Encoding.ASCII.GetString(m, 0, 4) != "MPLS") throw Odd();
            List<int> r = new List<int>(); int p = (int)U32(m, 8), n = U16(m, p + 6); p += 10; for (; n > 0; n--) { r.Add(p); p += 2 + U16(m, p); } return r;
        }
        static string Name(byte[] m, int item) { return Encoding.ASCII.GetString(m, item + 2, 5); }
        public static List<string> Clips(byte[] m) { return Items(m).Select(i => Name(m, i)).ToList(); }

        // The playlist without the tracks that each of its files has lost
        public static byte[] Playlist(byte[] m, Func<string, HashSet<int>> gone)
        {
            byte[] b = (byte[])m.Clone(); List<int[]> cuts = new List<int[]>(); int total = 0;
            foreach (int item in Items(m))
            {
                HashSet<int> pids = gone(Name(m, item)); if (pids == null) continue; if ((m[item + 12] & 0x10) != 0) throw new IOException(L.T("Movies with several angles are not supported", "I film con pi\u00f9 angolazioni non sono supportati"));
                int s = item + 34, p = s + 16, before = cuts.Count; List<int> first = new List<int>(), second = new List<int>();   // new number of each track, 0 = left out
                Func<int> next = () => { int at = p; p += 1 + m[p]; p += 1 + m[p]; return at; };
                Func<int, List<int>, bool> leaves = (at, l) => { bool x = m[at + 1] == 1 && pids.Contains(U16(m, at + 2)); l.Add(x ? 0 : l.Count(k => k > 0) + 1); return x; };
                Action<List<int>> links = l =>   // numbers of the tracks that can play together with this one
                {
                    int n = m[p], at = p + 2, end = at + n + n % 2;
                    if (l != null)
                    {
                        byte[] k = m.Skip(at).Take(n).Select(v => v > 0 && v <= l.Count ? (byte)l[v - 1] : v).Where(v => v > 0).ToArray(); b[p] = (byte)k.Length; k.CopyTo(b, at); int size = k.Length + k.Length % 2; if (size > k.Length) b[at + k.Length] = 0;
                        if (at + size < end) cuts.Add(new int[] { at + size, end - at - size });
                    }
                    p = end;
                };
                for (int i = 0; i < m[s + 4]; i++) next();
                for (int i = 0; i < m[s + 5]; i++) { int at = next(); if (leaves(at, first)) cuts.Add(new int[] { at, p - at }); }
                for (int i = 0; i < m[s + 6] + m[s + 10] + m[s + 7]; i++) next();   // subtitles and menus
                for (int i = 0; i < m[s + 8]; i++) { int at = next(); if (leaves(at, second)) { links(null); cuts.Add(new int[] { at, p - at }); } else links(first); }
                for (int i = 0; i < m[s + 9]; i++) { next(); links(second); links(null); }
                if (p > s + 2 + U16(m, s)) throw Odd();
                b[s + 5] = (byte)first.Count(k => k > 0); b[s + 8] = (byte)second.Count(k => k > 0);
                int less = cuts.Skip(before).Sum(c => c[1]); total += less; Put(b, s, U16(m, s) - less, 2); Put(b, item, U16(m, item) - less, 2);
            }
            int list = (int)U32(m, 8); Put(b, list, U32(m, list) - total, 4); foreach (int at in new int[] { 12, 16 }) if (U32(m, at) > list) Put(b, at, U32(m, at) - total, 4);
            return Cut(b, cuts);
        }

        // One video file of the disc, with its table
        public class Clip
        {
            readonly byte[] c; public readonly HashSet<int> Gone = new HashSet<int>(); public readonly int Pmt; public readonly long[] Old, New; public readonly long Before; public long Packets;   // Old, New: numbers of the packets named in the table, before and after. Before, Packets: how many there are
            public Clip(byte[] table, ICollection<int> left)
            {
                c = table; if (c.Length < 60 || Encoding.ASCII.GetString(c, 0, 4) != "HDMV") throw Odd(); Before = U32(c, 56);
                List<int> audio = Streams().Where(s => s[3] >= 0x80 && s[3] <= 0x86 || s[3] == 0xA1 || s[3] == 0xA2).Select(s => s[2]).Distinct().ToList(); if (audio.Any(p => !left.Contains(p))) Gone.UnionWith(audio.Where(left.Contains));   // never a file without sound
                List<int> programs = Programs(); if (programs.Count != 1 && Gone.Count > 0) throw Odd(); Pmt = programs.Count == 0 ? -1 : U16(c, programs[0] + 4);
                HashSet<long> n = new HashSet<long>(); foreach (int p in Numbers()) n.Add(U32(c, p)); Moments(x => { n.Add(x); return x; }); Old = n.OrderBy(x => x).ToArray(); New = new long[Old.Length];
            }
            List<int> Programs() { List<int> r = new List<int>(); int p = (int)U32(c, 12), k = c[p + 5]; p += 6; for (; k > 0; k--) { r.Add(p); int n = c[p + 6]; p += 8; for (; n > 0; n--) p += 3 + c[p + 2]; } return r; }
            List<int[]> Streams() { List<int[]> r = new List<int[]>(); foreach (int g in Programs()) { int p = g + 8; for (int n = c[g + 6]; n > 0; n--) { r.Add(new int[] { p, 3 + c[p + 2], U16(c, p), c[p + 3], g }); p += 3 + c[p + 2]; } } return r; }   // place, size, id, type, program
            // Where the packet numbers are, apart from the moments
            List<int> Numbers()
            {
                List<int> r = Programs(); int p = (int)U32(c, 8), n = c[p + 5]; p += 6;
                for (; n > 0; n--) { r.Add(p); int k = c[p + 4]; p += 6; for (; k > 0; k--) { r.Add(p + 2); p += 14; } } return r;
            }
            // Table of the moments with other packet numbers. Each has a coarse entry, shared by those with the same upper bits of time and number, and a fine one
            public byte[] Moments(Func<long, long> move)
            {
                int q = (int)U32(c, 16), size = (int)U32(c, q); if (size == 0) return new byte[4]; if ((c[q + 5] & 15) != 1) throw Odd();
                int map = q + 6, n = c[map + 1]; List<byte> r = new List<byte>(c.Skip(map).Take(2 + 12 * n)); byte[] head = r.ToArray(); r.Clear();
                for (int i = 0; i < n; i++)
                {
                    int e = map + 2 + 12 * i; long v = (long)U16(c, e + 2) << 32 | U32(c, e + 4); int many = (int)(v >> 18 & 0xFFFF), fines = (int)(v & 0x3FFFF), t = map + (int)U32(c, e + 8), at = t + (int)U32(c, t); byte[] fine = new byte[4 * fines]; List<long[]> coarse = new List<long[]>();
                    for (int k = 0; k < many; k++)
                    {
                        long w = U32(c, t + 4 + 8 * k), high = U32(c, t + 8 + 8 * k) & ~0x1FFFFL; int from = (int)(w >> 14), to = k + 1 < many ? (int)(U32(c, t + 12 + 8 * k) >> 14) : fines;
                        for (int j = from; j < to; j++) { long x = U32(c, at + 4 * j), s = move(high + (x & 0x1FFFF)); if (j == from || s >> 17 != coarse[coarse.Count - 1][1] >> 17) coarse.Add(new long[] { ((long)j << 14) + (w & 0x3FFF), s }); Put(fine, 4 * j, x & ~0x1FFFFL | s & 0x1FFFF, 4); }
                    }
                    int place = 2 + 12 * i; v = v & ~(0xFFFFL << 18) | (long)coarse.Count << 18; Put(head, place + 2, v >> 32, 2); Put(head, place + 4, v, 4); Put(head, place + 8, head.Length + r.Count, 4);
                    byte[] table = new byte[4 + 8 * coarse.Count]; Put(table, 0, table.Length, 4); for (int k = 0; k < coarse.Count; k++) { Put(table, 4 + 8 * k, coarse[k][0], 4); Put(table, 8 + 8 * k, coarse[k][1], 4); } r.AddRange(table); r.AddRange(fine);
                }
                byte[] start = new byte[6]; Put(start, 0, 2 + head.Length + r.Count, 4); start[4] = c[q + 4]; start[5] = c[q + 5]; return start.Concat(head).Concat(r).ToArray();
            }
            long Moved(long old) { return New[Array.BinarySearch(Old, old)]; }
            public byte[] Table()
            {
                byte[] b = (byte[])c.Clone(); Put(b, 56, Packets, 4); foreach (int p in Numbers()) Put(b, p, Moved(U32(c, p)), 4);
                List<int[]> cuts = Streams().Where(s => Gone.Contains(s[2])).ToList(); foreach (int[] s in cuts) b[s[4] + 6]--;
                int programs = (int)U32(c, 12); int[] places = new int[] { 8, 12, 16, 20, 24 }.Where(p => U32(c, p) > 0).OrderBy(p => U32(c, p)).ToArray(); List<byte> r = new List<byte>(b.Take((int)U32(c, places[0])));
                foreach (int place in places)
                {
                    int at = (int)U32(c, place), size = 4 + (int)U32(c, at); byte[] x;
                    if (place == 16) x = Moments(Moved);
                    else if (place == 12) { x = Cut(b.Skip(at).Take(size).ToArray(), cuts.Select(s => new int[] { s[0] - at, s[1] }).ToList()); Put(x, 0, x.Length - 4, 4); }
                    else x = b.Skip(at).Take(size).ToArray();
                    while (r.Count % 4 != 0) r.Add(0); byte[] pointer = new byte[4]; Put(pointer, 0, r.Count, 4); for (int i = 0; i < 4; i++) r[place + i] = pointer[i]; r.AddRange(x);
                }
                while (r.Count % 4 != 0) r.Add(0); return r.ToArray();
            }
        }

        static uint Crc(byte[] b, int n) { uint r = 0xFFFFFFFF; for (int i = 0; i < n; i++) { r ^= (uint)b[i] << 24; for (int k = 0; k < 8; k++) r = (r & 0x80000000) != 0 ? r << 1 ^ 0x04C11DB7 : r << 1; } return r; }
        static int Read(Stream f, byte[] b) { int got = 0, k; while (got < b.Length && (k = f.Read(b, got, b.Length - got)) > 0) got += k; return got; }
        // List of the tracks inside the video file: the original packets of one copy, and those that take their place. It is repeated all along the file
        static void Lists(string file, Clip clip, out List<byte[]> old, out List<byte[]> fresh)
        {
            old = new List<byte[]>(); List<byte> all = new List<byte>(); int need = int.MaxValue; byte[] b = new byte[PACKET * UNIT * 1024];
            using (FileStream f = File.OpenRead(file))
                for (int got, turn = 0; need > 0 && turn < 16 && (got = Read(f, b)) > 0; turn++)
                    for (int o = 0; o + PACKET <= got && need > 0; o += PACKET)
                    {
                        if (b[o + 4] != 0x47) throw Broken(file); if (((b[o + 5] & 0x1F) << 8 | b[o + 6]) != clip.Pmt) continue; bool first = (b[o + 5] & 0x40) != 0; if (!first && old.Count == 0) continue; if ((b[o + 7] & 0x30) != 0x10 || first && (old.Count > 0 || b[o + 8] != 0)) throw Odd();
                        old.Add(b.Skip(o + 8).Take(184).ToArray()); all.AddRange(old[old.Count - 1]); if (all.Count >= 4) { need = 4 + ((all[2] & 15) << 8 | all[3]) - all.Count; }
                    }
            if (need > 0) throw Odd();
            byte[] a = all.ToArray(); int end = 4 + ((a[2] & 15) << 8 | a[3]) - 4, p = 13 + ((a[11] & 15) << 8 | a[12]); if (a[1] != 2 || Crc(a.Skip(1).ToArray(), end + 3) != 0) throw Odd(); List<byte> r = new List<byte>(a.Take(p));   // 1 byte before the table, and its checksum at the end
            while (p < end) { int size = 5 + ((a[p + 3] & 15) << 8 | a[p + 4]); if (!clip.Gone.Contains((a[p + 1] & 0x1F) << 8 | a[p + 2])) r.AddRange(a.Skip(p).Take(size)); p += size; }
            int length = r.Count; r[2] = (byte)(a[2] & 0xF0 | length >> 8); r[3] = (byte)length; byte[] sum = new byte[4]; Put(sum, 0, Crc(r.Skip(1).ToArray(), r.Count - 1), 4); r.AddRange(sum);
            while (r.Count % 184 != 0) r.Add(0xFF); fresh = new List<byte[]>(); for (int i = 0; i < r.Count; i += 184) fresh.Add(r.Skip(i).Take(184).ToArray());
        }

        // Copies a video file; with clip, without the tracks it loses, and tells it the new packet numbers. Each packet starts with its mark: a hole left by a download does not pass
        public static void Filter(string from, string to, Clip clip, Action<int> step)
        {
            bool[] gone = new bool[8192]; int pmt = -1, nth = -1, count = 0, w = 0; List<byte[]> old = null, fresh = null; long read = 0, kept = 0; byte[] b = new byte[PACKET * UNIT * 2048], o = new byte[b.Length], last = null;
            if (clip != null) { foreach (int p in clip.Gone) gone[p] = true; pmt = clip.Pmt; Lists(from, clip, out old, out fresh); }
            using (FileStream f = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1), g = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
            {
                for (int got; (got = Read(f, b)) > 0; step(got))
                {
                    int n = 0; if (got % PACKET != 0) throw Broken(from);
                    for (int i = 0; i < got; i += PACKET, read++)
                    {
                        if (b[i + 4] != 0x47) throw Broken(from); if (clip == null) continue; int pid = (b[i + 5] & 0x1F) << 8 | b[i + 6];
                        while (w < clip.Old.Length && clip.Old[w] <= read) clip.New[w++] = kept;
                        if (gone[pid]) continue;
                        if (pid == pmt)
                        {
                            nth = (b[i + 5] & 0x40) != 0 ? 0 : nth < 0 ? -1 : nth + 1; if (nth < 0 || nth >= old.Count) throw Odd(); for (int k = 0; k < 184; k++) if (b[i + 8 + k] != old[nth][k]) throw Odd();
                            if (nth >= fresh.Count) continue; b[i + 7] = (byte)(b[i + 7] & 0xF0 | count++ & 15); Buffer.BlockCopy(fresh[nth], 0, b, i + 8, 184);
                        }
                        Buffer.BlockCopy(b, i, o, n, PACKET); n += PACKET; kept++;
                    }
                    if (clip == null) g.Write(b, 0, got); else { g.Write(o, 0, n); if (n > 0) last = o.Skip(n - PACKET).Take(4).ToArray(); }
                }
                if (clip == null) return; if (read != clip.Before) throw Broken(from);
                while (w < clip.Old.Length) clip.New[w++] = kept;
                byte[] empty = Enumerable.Repeat((byte)0xFF, PACKET).ToArray(); last.CopyTo(empty, 0); empty[4] = 0x47; empty[5] = 0x1F; empty[7] = 0x10; for (; kept % UNIT != 0; kept++) g.Write(empty, 0, PACKET);   // whole units of 32 packets
                clip.Packets = kept;
            }
        }
    }

    // The header of an MKV can tell the player not to show the edges of the picture (PixelCrop). Only the Tracks element is rewritten, in its own
    // space and in the empty one after it: the rest of the file does not move, and the change can be undone
    public static class Bars
    {
        const long SEGMENT = 0x18538067, TRACKS = 0x1654AE6B, CLUSTER = 0x1F43B675, VOID = 0xEC, CRC = 0xBF, TRACK = 0xAE, TYPE = 0x83, VIDEO = 0xE0, WIDTH = 0xB0, HEIGHT = 0xBA, SHOWN_W = 0x54B0, SHOWN_H = 0x54BA, UNIT = 0x54B2;
        static readonly long[] EDGES = { 0x54CC, 0x54BB, 0x54DD, 0x54AA };   // left, top, right, bottom
        class Node { public long Id; public byte[] Data; }

        static IOException Odd() { return new IOException(L.T("The header of this file is not one I can change", "L'intestazione di questo file non \u00e8 di un tipo che so modificare")); }
        static long Id(byte[] b, ref int p) { int n = 1; for (int m = 0x80; n < 5 && (b[p] & m) == 0; m >>= 1) n++; if (n > 4) throw Odd(); long v = 0; while (n-- > 0) v = v << 8 | b[p++]; return v; }
        static long Length(byte[] b, ref int p)
        {
            int n = 1, m = 0x80; while (m > 0 && (b[p] & m) == 0) { m >>= 1; n++; } if (m == 0) throw Odd();
            long v = b[p++] & (m - 1); bool open = v == m - 1; while (--n > 0) { open &= b[p] == 0xFF; v = v << 8 | b[p++]; } return open ? -1 : v;   // -1: not stated
        }
        static List<Node> Split(byte[] b)
        {
            List<Node> r = new List<Node>(); int p = 0;
            while (p < b.Length) { long id = Id(b, ref p), n = Length(b, ref p); if (n < 0 || n > b.Length - p) throw Odd(); r.Add(new Node { Id = id, Data = b.Skip(p).Take((int)n).ToArray() }); p += (int)n; }
            return r;
        }
        static byte[] Bytes(long v) { List<byte> r = new List<byte>(); do { r.Insert(0, (byte)v); v >>= 8; } while (v > 0); return r.ToArray(); }
        static byte[] Size(long v, int least = 1) { int n = least; while (v >= (1L << 7 * n) - 1) n++; byte[] r = new byte[n]; long x = v | 1L << 7 * n; for (int i = n - 1; i >= 0; i--) { r[i] = (byte)x; x >>= 8; } return r; }
        static byte[] Join(IEnumerable<Node> l) { return l.Where(e => e.Id != VOID && e.Id != CRC).SelectMany(e => Bytes(e.Id).Concat(Size(e.Data.Length)).Concat(e.Data)).ToArray(); }   // the checksum is optional, and would be wrong
        static long Value(List<Node> l, long id, long missing) { Node e = l.FirstOrDefault(x => x.Id == id); return e == null ? missing : e.Data.Aggregate(0L, (v, x) => v << 8 | x); }

        static byte[] At(Stream f, long at, int n) { byte[] b = new byte[n]; f.Position = at; int got = 0, k; while (got < n && (k = f.Read(b, got, n - got)) > 0) got += k; return b; }
        // Where the Tracks element starts, its content, and the bytes it can take with the empty space after it
        static byte[] Find(Stream f, out long at, out long room)
        {
            at = 0;
            while (at < f.Length)
            {
                byte[] b = At(f, at, 16); int p = 0; long id = Id(b, ref p), n = Length(b, ref p);
                if (id == SEGMENT) { at += p; continue; }
                if (id == CLUSTER || n < 0) break;
                if (id != TRACKS) { at += p + n; continue; }
                if (n > 64 << 20) break;
                byte[] tracks = At(f, at + p, (int)n); room = p + n; b = At(f, at + room, 16); p = 0; if (b[0] == VOID) { p = 1; long empty = Length(b, ref p); if (empty >= 0) room += p + empty; } return tracks;
            }
            throw Odd();
        }
        static Node Track(List<Node> tracks, out List<Node> track, out List<Node> video)
        {
            foreach (Node e in tracks.Where(e => e.Id == TRACK)) { track = Split(e.Data); Node v = track.FirstOrDefault(x => x.Id == VIDEO); if (Value(track, TYPE, 0) == 1 && v != null) { video = Split(v.Data); return e; } }
            throw Odd();
        }
        static T Safely<T>(Func<T> what) { try { return what(); } catch (IndexOutOfRangeException) { throw Odd(); } }

        public static bool Any(int[] cut) { return cut.Take(4).Any(x => x != 0); }
        // Shape of what is left of a picture w x h shown as "whole", "" = nothing to cut
        public static string Rest(string whole, int[] cut, int w, int h)
        {
            string[] s = (whole ?? "").Split(':'); if (s.Length != 2 || !Any(cut)) return "";
            long cw = w - cut[0] - cut[2], ch = h - cut[1] - cut[3], a = long.Parse(s[0]) * h, b = long.Parse(s[1]) * w; if (a == b) return cw + ":" + ch;
            return Film.Simple(a * cw, b * ch) ?? Math.Round((double)a * cw / b) + ":" + ch;   // pixels not square
        }
        // Hidden lines: left, top, right, bottom; then width and height of the whole picture
        public static int[] Get(string path)
        {
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return Safely(() => Get(f));
        }
        static int[] Get(Stream f) { long at, room; List<Node> track, video; Track(Split(Find(f, out at, out room)), out track, out video); return EDGES.Select(id => (int)Value(video, id, 0)).Concat(new int[] { (int)Value(video, WIDTH, 0), (int)Value(video, HEIGHT, 0) }).ToArray(); }

        // All zeros = shows everything again. The date of the file stays, so the index recognises it
        public static void Set(string path, int[] cut)
        {
            DateTime written = File.GetLastWriteTimeUtc(path);
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                long at = 0; byte[] fresh = Safely(() => Fresh(f, cut, out at)), old = At(f, at, fresh.Length); bool ok = false;
                try { f.Position = at; f.Write(fresh, 0, fresh.Length); f.Flush(true); ok = At(f, at, fresh.Length).SequenceEqual(fresh) && Get(f).Take(4).SequenceEqual(cut.Take(4)); }
                finally { if (!ok) { f.Position = at; f.Write(old, 0, old.Length); f.Flush(true); } }
                if (!ok) throw Odd();
            }
            try { File.SetLastWriteTimeUtc(path, written); } catch { }
        }
        static byte[] Fresh(Stream f, int[] cut, out long at)
        {
            long room; List<Node> tracks = Split(Find(f, out at, out room)), track, video; Node entry = Track(tracks, out track, out video);
            long w = Value(video, WIDTH, 0), h = Value(video, HEIGHT, 0), wasW = w - Value(video, EDGES[0], 0) - Value(video, EDGES[2], 0), wasH = h - Value(video, EDGES[1], 0) - Value(video, EDGES[3], 0), nowW = w - cut[0] - cut[2], nowH = h - cut[1] - cut[3];
            if (wasW <= 0 || wasH <= 0 || nowW <= 0 || nowH <= 0 || cut.Take(4).Any(x => x < 0)) throw Odd();
            // Size on screen: that of the picture left, unless the pixels are not square. Always written: MPC-BE would otherwise stretch the picture
            long a = nowW, b = nowH, shownW = Value(video, SHOWN_W, wasW), shownH = Value(video, SHOWN_H, wasH);
            if (Value(video, UNIT, 0) < 4 && shownW > 0 && shownH > 0 && shownW * wasH != shownH * wasW)
            {
                a = shownW * wasH * nowW; b = shownH * wasW * nowH; long x = a, y = b; while (y != 0) { long z = x % y; x = y; y = z; } a /= x; b /= x;
                long k = (nowW + a - 1) / a; a *= k; b *= k;
            }
            video.RemoveAll(e => EDGES.Contains(e.Id) || e.Id == SHOWN_W || e.Id == SHOWN_H || e.Id == UNIT);
            for (int i = 0; i < 4; i++) if (cut[i] > 0) video.Add(new Node { Id = EDGES[i], Data = Bytes(cut[i]) });
            video.Add(new Node { Id = SHOWN_W, Data = Bytes(a) }); video.Add(new Node { Id = SHOWN_H, Data = Bytes(b) });
            track.First(e => e.Id == VIDEO).Data = Join(video); entry.Data = Join(track); byte[] body = Join(tracks), size = Size(body.Length); long left = room - 4 - size.Length - body.Length;
            if (left < 0) throw new IOException(L.T("There is no room for the note in the header of this file", "Nell'intestazione di questo file non c'\u00e8 spazio per l'indicazione"));
            if (left == 1) { size = Size(body.Length, size.Length + 1); left = 0; }
            IEnumerable<byte> all = Bytes(TRACKS).Concat(size).Concat(body); if (left > 0) all = all.Concat(Empty(left));
            return all.ToArray();
        }
        // Start of an empty space of this size, at least 2: what is inside does not matter
        static byte[] Empty(long size) { return new byte[] { (byte)VOID }.Concat(size < 10 ? Size(size - 2) : Size(size - 9, 8)).ToArray(); }

        // Year of the movie: the standard tag DATE_RELEASED, in an element of its own that takes the place of empty space before the pictures. Nothing else moves
        static byte[] Element(long id, params byte[][] inside) { byte[] all = inside.SelectMany(x => x).ToArray(); return Bytes(id).Concat(Size(all.Length)).Concat(all).ToArray(); }
        static byte[] Dated(string year) { return Element(0x1254C367, Element(0x7373, Element(0x63C0, Element(0x68CA, new byte[] { 50 })), Element(0x67C8, Element(0x45A3, Encoding.ASCII.GetBytes("DATE_RELEASED")), Element(0x4487, Encoding.ASCII.GetBytes(year))))); }
        // 0 = takes away the year written here. good: does the file now say that year? If not, the header goes back as it was
        public static void Year(string path, int year, Func<bool> good)
        {
            byte[] tag = Dated(year.ToString("0000")), fresh = null, old; long place = -1; int size = tag.Length;
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) old = Safely(() =>
            {
                for (long at = 0; at < f.Length; )
                {
                    byte[] b = At(f, at, 16); int p = 0; long id = Id(b, ref p), n = Length(b, ref p); if (id == SEGMENT) { at += p; continue; } if (id == CLUSTER || n < 0) break; long all = p + n;
                    if (all == size && At(f, at, size - 4).SequenceEqual(tag.Take(size - 4))) { place = at; fresh = year > 0 ? tag : Empty(size); break; }   // written before: same place
                    if (id == VOID && year > 0 && (all == size || all >= size + 2) && all < 1 << 20) { place = at; fresh = new byte[all]; if (all > size) Empty(all - size).CopyTo(fresh, 0); tag.CopyTo(fresh, all - size); }   // at the end: the first part stays free for the note about the black bars
                    at += all;
                }
                if (fresh == null) throw new IOException(year > 0 ? L.T("There is no room for the year in the header of this file. Put it in the name instead (F2): Movie (1999)", "Nell'intestazione di questo file non c'\u00e8 spazio per l'anno. Mettilo nel nome (F2): Film (1999)") : L.T("This file has no year written by this app", "In questo file non c'\u00e8 un anno scritto da questa app"));
                return At(f, place, fresh.Length);
            });
            Write(path, place, fresh); bool ok = false;
            try { ok = good(); } finally { if (!ok) Write(path, place, old); }
            if (!ok) throw new IOException(L.T("The file already states another year in its metadata, or cannot be read: nothing has changed", "Il file dichiara gi\u00e0 un altro anno nei metadati, o non si riesce a leggere: non \u00e8 cambiato niente"));
        }
        static void Write(string path, long at, byte[] b)
        {
            DateTime written = File.GetLastWriteTimeUtc(path);
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { f.Position = at; f.Write(b, 0, b.Length); f.Flush(true); }
            try { File.SetLastWriteTimeUtc(path, written); } catch { }
        }
        // A copy made by ffmpeg keeps the hidden lines but not the size on screen
        public static void Keep(string from, string to) { try { int[] cut = Get(from); if (Any(cut)) Set(to, cut); } catch (IOException) { } }
    }

    // Progress of a copy; the main window stays usable meanwhile
    public class TrackWindow : Form
    {
        readonly TrackCopy copy; Thread thread; DateTime start; bool swapping; float shown = -2; DateTime since; static Point last; public Func<int> Waiting = () => 0;   // movies in the queue
        public bool Quick;   // a short check: Cancel does not ask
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
            FormClosing += (s, e) => { if (!Running) { timer.Stop(); return; } e.Cancel = e.CloseReason == CloseReason.UserClosing; if (e.Cancel && (Quick && !swapping || Ask())) { copy.Stop(); stop.Enabled = false; } };
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        bool Ask() { return !swapping && MessageBox.Show(this, L.T("Stop the copy? The original of this movie is not touched.", "Interrompo la copia? L'originale di questo film non viene toccato.") + (Waiting() > 0 ? L.T("\nThe queue is emptied too.", "\nAnche la coda viene svuotata.") : ""), "Movie quality checker", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes; }
        // The app is closing: false = the user prefers to wait
        public bool MayClose(bool ask)
        {
            if (Running && ask && !Quick && !Ask()) return false;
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
            if (swapping && !Quick) { text = L.T("Replacing the original...", "Sostituisco l'originale..."); percent = -1; }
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