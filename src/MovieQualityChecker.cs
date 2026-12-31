// Movie quality checker: lists the movies (and the separate audio files) of a folder by their real audio: Atmos per language, DTS:X, 7.1, 5.1...
// Read only: files are moved only with "Move selected". Needs ffprobe (in PATH or next to the executable).
// Build with build.ps1 (Windows, csc, with Mix.cs) or with mcs -define:LINUX (Linux, Mono, this file alone).
// Without a window: MovieQualityChecker.exe "D:\Movies" -csv list.csv
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
#if !LINUX
using VB = Microsoft.VisualBasic.FileIO;
using System.IO.Compression;
#endif

[assembly: AssemblyTitle("Movie quality checker")]
[assembly: AssemblyProduct("Movie quality checker")]
[assembly: AssemblyVersion("0.7.26.0")]

namespace MovieQualityChecker
{
    public static class Os
    {
        public static readonly bool Win = Path.DirectorySeparatorChar == '\\';
        public static readonly char Sep = Path.DirectorySeparatorChar;
        public static readonly string S = Sep.ToString();
        [StructLayout(LayoutKind.Sequential)] struct DriveQuestion { public int Property, Kind, More; }
        [StructLayout(LayoutKind.Sequential)] struct DriveAnswer { public int Version, Size, Seeks; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, int share, IntPtr security, int create, int flags, IntPtr template);
        [DllImport("kernel32.dll")] static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, ref DriveQuestion q, int qSize, out DriveAnswer a, int aSize, out int got, IntPtr overlapped);
        // Is the file on an SSD? Hard disks, NAS and drives that do not answer: no. Those slow down everything when two programs read at once
        public static readonly Dictionary<string, bool> Drives = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);   // already asked; the tests change it
        public static bool OnSsd(string path)
        {
            string root = Win ? Path.GetPathRoot(path) ?? "" : ""; bool ssd; if (root.Length != 3 || root[1] != ':') return false;
            if (Drives.TryGetValue(root, out ssd)) return ssd;
            DriveQuestion q = new DriveQuestion { Property = 7 }; DriveAnswer a; int got;   // 7: does it lose time moving between two points?
            using (Microsoft.Win32.SafeHandles.SafeFileHandle h = CreateFile(@"\\.\" + root.Substring(0, 2), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                ssd = !h.IsInvalid && DeviceIoControl(h, 0x2D1400, ref q, 12, out a, 12, out got, IntPtr.Zero) && got == 12 && (a.Seeks & 0xFF) == 0;
            return Drives[root] = ssd;
        }
        [StructLayout(LayoutKind.Sequential)] struct DiskNumber { public int Type, Number, Part; }
        [DllImport("kernel32.dll")] static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr q, int qSize, out DiskNumber a, int aSize, out int got, IntPtr overlapped);
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)] static extern int WNetGetConnection(string drive, StringBuilder name, ref int length);
        static readonly Dictionary<string, string> disks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // What is really being read: two letters can be on the same disk, and all the folders of a NAS share its disks and its cable. Two movies are read at once only if this differs
        public static string Disk(string path)
        {
            string root = Win ? Path.GetPathRoot(path) ?? "" : "", id; if (root.StartsWith(@"\\")) return Server(root); if (root.Length != 3) return "";
            lock (disks) if (disks.TryGetValue(root, out id)) return id;
            StringBuilder far = new StringBuilder(1000); int length = far.Capacity, got; DiskNumber a; id = root.ToUpperInvariant();
            if (WNetGetConnection(root.Substring(0, 2), far, ref length) == 0) id = Server(far.ToString());
            else using (Microsoft.Win32.SafeHandles.SafeFileHandle h = CreateFile(@"\\.\" + root.Substring(0, 2), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                    if (!h.IsInvalid && DeviceIoControl(h, 0x2D1080, IntPtr.Zero, 0, out a, 12, out got, IntPtr.Zero) && got == 12) id = a.Type + ":" + a.Number;
            lock (disks) return disks[root] = id;
        }
        static string Server(string share) { return @"\\" + share.TrimStart('\\').Split('\\')[0].ToLowerInvariant(); }
        [DllImport("ntdll.dll")] static extern int NtSetInformationProcess(IntPtr p, int what, ref int value, int size);
        // Work nobody is waiting for: the other programs come first, for the processor and for the disk (33 = disk priority, 0 = lowest; a NAS ignores it)
        public static bool Background(Process p)
        {
            try { p.PriorityClass = ProcessPriorityClass.Idle; int lowest = 0; return Win && NtSetInformationProcess(p.Handle, 33, ref lowest, 4) == 0; } catch { return false; }
        }
        // Quoted argument for Process.Start: on Linux names can contain " and \
        public static string Quote(string a) { return "\"" + (Win ? a : a.Replace("\\", "\\\\").Replace("\"", "\\\"")) + "\""; }
    }

    // Interface language: English, or Italian. Set by Cache.Load before any text is built
    public static class L
    {
        static string SystemLanguage { get { return System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName; } }
        public static bool It = Pick("");
        // A saved choice wins over the system language
        public static bool Pick(string saved, string system = null) { return saved == "it" || saved != "en" && (system ?? SystemLanguage) == "it"; }
        public static string T(string en, string it) { return It ? it : en; }
        public static string N(int n, string one, string many) { return n + " " + (n == 1 ? one : many); }
    }

    public static class Players
    {
        static readonly string[] CAPABLE = { "mpc-be64", "mpc-be", "mpc-hc64", "mpc-hc", "kodi", "mpv", "PotPlayerMini64", "PotPlayerMini" };
        public static bool Advise(bool threeD, bool mpcBe, string defaultExe, bool isDisc)
        {
            if (!threeD || mpcBe) return false;
            return isDisc || !CAPABLE.Contains(Path.GetFileNameWithoutExtension(defaultExe ?? ""), StringComparer.OrdinalIgnoreCase);
        }
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        static extern int AssocQueryString(int flags, int str, string assoc, string extra, StringBuilder result, ref int length);
        // Program Windows would open the file with, "" if unknown (Windows only)
        public static string DefaultExe(string path)
        {
            try
            {
                int length = 1024; StringBuilder sb = new StringBuilder(length);
                return AssocQueryString(0, 2 /* ASSOCSTR_EXECUTABLE */, Path.GetExtension(path), null, sb, ref length) == 0 ? sb.ToString() : "";
            }
            catch { return ""; }
        }
        public static string NameOf(string exe)
        {
            string name = Path.GetFileNameWithoutExtension(exe);
            if (name == "" || name.Equals("OpenWith", StringComparison.OrdinalIgnoreCase)) return L.T("the default player", "il lettore predefinito");
            try { string d = FileVersionInfo.GetVersionInfo(exe).FileDescription; if (!string.IsNullOrEmpty(d)) return d; } catch { }
            return name;
        }
        public const string URL = "https://github.com/Aleksoid1978/MPC-BE/releases";
        public static string MpcBe { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"MPC-BE\mpc-be64.exe"); } }
        public const string KODI_URL = "https://github.com/dane-9/xbmc-windows-dv/releases";
        // A portable Kodi keeps its settings next to the program and must be told so
        public static string KodiArgs(string exe, string file) { return (Directory.Exists(Path.Combine(Path.GetDirectoryName(exe), "portable_data")) ? "-p " : "") + Os.Quote(file); }
        // Arguments to start a player at a given second, null if the player has no known switch
        public static string Args(string exe, string file, int at)
        {
            string name = Path.GetFileNameWithoutExtension(exe ?? "").ToLowerInvariant();
            if (name == "mpc-be64" || name == "mpc-be" || name == "mpc-hc64" || name == "mpc-hc") return Os.Quote(file) + " /start " + at * 1000L;
            return name == "vlc" ? "--start-time=" + at + " " + Os.Quote(file) : null;
        }
        // DialogResult: OK = play anyway, Yes = get MPC-BE, Cancel = nothing
        public static Form Dialog(string audio, string program, out CheckBox never)
        {
            Form d = new Form { Text = "Movie quality checker", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, KeyPreview = true, Font = new Font("Segoe UI", 9.5f) };
            FlowLayoutPanel all = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Padding = new Padding(12) };
            all.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(3, 3, 3, 12), Text = string.Format(L.T(
                "This movie has {0} audio, but {1} may not send it to your soundbar or receiver: you would hear normal surround sound.\n\nMPC-BE is free and can pass it through unchanged, once passthrough (bitstreaming) is enabled in its audio settings.",
                "Questo film ha l'audio {0}, ma {1} potrebbe non inviarlo alla soundbar o all'amplificatore: sentiresti un normale surround.\n\nMPC-BE \u00e8 gratuito e pu\u00f2 inviarlo intatto, dopo aver attivato il bitstreaming nelle sue impostazioni audio."), audio, program) });
            never = new CheckBox { AutoSize = true, Text = L.T("Don't show this again", "Non mostrare pi\u00f9") };
            all.Controls.Add(never);
            FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            Button get = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = L.T("Get MPC-BE", "Scarica MPC-BE"), DialogResult = DialogResult.Yes };
            Button play = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = L.T("Play anyway", "Apri comunque"), DialogResult = DialogResult.OK };
            buttons.Controls.Add(play); buttons.Controls.Add(get); all.Controls.Add(buttons);
            d.Controls.Add(all); d.AcceptButton = play;
            d.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) d.DialogResult = DialogResult.Cancel; };
            d.Shown += (s, e) => play.Focus();
            return d;
        }
    }

    public class Track
    {
        public string Lang = ""; public bool Guessed, Set, Extra;   // Set = language chosen by the user; Extra = commentary or audio description
        public bool Unstated { get { return Lang == "" || Guessed || Set; } }   // the file does not say the language
        public string Codec = "", Profile = "", Title = ""; public int Ch, Kbps; public bool Measured; public int Stream, Pid;   // Stream: position among the audio streams (ffmpeg 0:a:N), not cached, nor is Pid, its number in a Blu-ray. Kbps = 0: not stated in the file; Measured: measured by us on a few points

        public bool Atmos { get { return Profile.IndexOf("Atmos", StringComparison.OrdinalIgnoreCase) >= 0; } }
        public bool DtsX { get { return Profile.IndexOf("DTS:X", StringComparison.OrdinalIgnoreCase) >= 0; } }
        public bool Is3D { get { return Atmos || DtsX; } }

        public string Layout
        {
            get
            {
                switch (Ch) { case 8: return "7.1"; case 7: return "6.1"; case 6: return "5.1"; case 2: return "2.0"; case 1: return "1.0"; default: return Ch + L.T(" ch", " can."); }
            }
        }
        string CodecName
        {
            get
            {
                switch (Codec)
                {
                    case "truehd": return "TrueHD";
                    case "eac3": return "DD+";
                    case "ac3": return "DD";
                    case "dts": return Profile.StartsWith("DTS-HD") ? (Profile.Contains("MA") ? "DTS-HD MA" : "DTS-HD HRA") : "DTS";
                    default: return Codec.StartsWith("pcm") ? "PCM" : Codec.ToUpperInvariant();
                }
            }
        }
        public string Format { get { return Atmos ? "Atmos " + CodecName : DtsX ? "DTS:X" : CodecName; } }
        public string Label
        {
            get
            {
                string s = Format + " " + Layout + (Kbps > 0 ? " (" + (Measured ? "~ " : "") + Kbps + " kbps)" : "");
                return Guessed ? s + " ?" : s;
            }
        }
        public bool Lossless { get { return Codec == "truehd" || Codec == "mlp" || Codec == "flac" || Codec == "alac" || Codec.StartsWith("pcm") || (Codec == "dts" && Profile.Contains("MA")); } }
        public string Quality { get { return Lossless ? L.T("lossless", "senza perdita") : L.T("lossy", "compressa"); } }
        public string QualityHelp
        {
            get
            {
                return Label + "\n" + (Lossless ? L.T("Lossless: identical to the studio master.\nIts bitrate does not measure the quality: in the order it only counts between equal formats.", "Senza perdita: identica al master dello studio.\nIl bitrate non ne misura la qualit\u00e0: nell'ordine conta solo a parit\u00e0 di formato.")
                    : L.T("Lossy: part of the sound was discarded to save space.\nWith the same format and channels, a higher bitrate is better.", "Compressa: una parte del suono \u00e8 stata scartata per occupare meno.\nA parit\u00e0 di formato e canali, un bitrate pi\u00f9 alto \u00e8 meglio."))
                    + (!Is3D ? "" : "\n" + string.Format(Lossless ? L.T("On a system without {0} you hear its {1}, still lossless: only the height is lost.", "Su un impianto senza {0} si sente il suo {1}, sempre senza perdita: manca solo l'altezza.")
                        : L.T("On a system without {0} it becomes a lossy {1}: there a lossless 7.1 or 5.1 track is better.", "Su un impianto senza {0} diventa un {1} compresso: l\u00ec \u00e8 meglio una traccia 7.1 o 5.1 senza perdita."), Atmos ? "Atmos" : "DTS:X", Layout));
            }
        }
        public long Rank { get { return Score * 1000000L + Kbps; } }   // order: format first, then bitrate
        public int Score
        {
            get
            {
                int c;   // with the same channels the format counts
                switch (Codec)
                {
                    case "truehd": c = 9; break;
                    case "dts": c = Profile.Contains("MA") ? 8 : Profile.StartsWith("DTS-HD") ? 6 : 5; break;
                    case "eac3": c = 4; break;
                    case "ac3": c = 3; break;
                    case "aac": c = 2; break;
                    case "opus": c = 1; break;
                    default: c = Codec == "flac" || Codec.StartsWith("pcm") ? 7 : 0; break;
                }
                // Lossless 3D, then lossless and lossy 3D in the order chosen in the options, then the other surround tracks; stereo is always last
                int group = Is3D && Cache.Has3D ? Lossless ? Atmos ? 6 : 5 : Cache.FidelityFirst ? 2 : 4 : Ch <= 2 ? 0 : Lossless ? 3 : 1;
                return group * 1000 + Ch * 10 + c;
            }
        }
    }

#if !LINUX
    // Kodi cannot be started on a given audio track: it is asked to switch once the movie plays, through the port it opens for programs on this PC
    public static class KodiLink
    {
        public const int PORT = 9090;
        // One connection; Kodi also sends notices on it, which are skipped
        public sealed class Line : IDisposable
        {
            readonly TcpClient c; readonly NetworkStream net; readonly List<byte> got = new List<byte>(); readonly byte[] b = new byte[65536]; int id;
            public Line(int port) { c = new TcpClient("127.0.0.1", port) { NoDelay = true }; net = c.GetStream(); net.ReadTimeout = 3000; }
            public void Dispose() { c.Close(); }
            public string Ask(string method, string more)
            {
                string mine = "\"id\":" + ++id; byte[] q = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\"," + mine + ",\"method\":\"" + method + "\",\"params\":{" + more + "}}"); net.Write(q, 0, q.Length);
                while (true)
                {
                    for (string x = Take(); x != null; x = Take()) if (x.Contains(mine + ",") || x.Contains(mine + "}")) return x;
                    int k = net.Read(b, 0, b.Length); if (k == 0) throw new IOException(); got.AddRange(b.Take(k));
                }
            }
            // "playerid":N of what is playing, null if nothing is: a movie given at startup is not in the usual player 1
            public string Player() { Match m = Regex.Match(Ask("Player.GetActivePlayers", ""), "\"playerid\":\\d+"); return m.Success ? m.Value : null; }
            // First whole message received, null if there is none yet
            string Take()
            {
                int deep = 0; bool text = false;
                for (int i = 0; i < got.Count; i++)
                {
                    byte x = got[i]; if (text) { if (x == '\\') i++; else if (x == '"') text = false; continue; }
                    if (x == '"') text = true; else if (x == '{') deep++; else if (x == '}' && --deep == 0) { string s = Encoding.UTF8.GetString(got.ToArray(), 0, i + 1); got.RemoveRange(0, i + 1); return s; }
                }
                return null;
            }
        }
        static string Ask(int port, string method, string more)
        {
            try { using (Line l = new Line(port)) { string p = l.Player(); return p == null ? "" : l.Ask(method, p + "," + more); } }
            catch (SocketException) { return ""; }
            catch (IOException) { return ""; }
        }
        public static string Value(string json, string key) { return Regex.Match(json, "\"" + key + "\":\"?([^\",}]*)").Groups[1].Value; }
        // Number of the track for Kodi, -1 if not found. Same order as in the file; on discs Kodi may list fewer or more tracks: then same language, format and channels
        public static int Pick(string reply, List<Track> tracks, Track want)
        {
            Match all = Regex.Match(reply, "\"audiostreams\":\\[(.*?)\\](,\"|\\})"); if (!all.Success) return -1;
            List<string> l = Regex.Matches(all.Groups[1].Value, "\\{[^{}]*\\}").Cast<Match>().Select(m => m.Value).ToList(); int at = tracks.IndexOf(want);
            if (l.Count == tracks.Count && at >= 0) return at;
            return l.FindIndex(x => { string lang = Value(x, "language"); return (Scanner.Norm(lang) == want.Lang || lang == want.Lang) && Value(x, "codec").StartsWith(want.Codec) && Value(x, "channels") == want.Ch.ToString(); });
        }
        // false if Kodi has not switched within the given seconds
        public static bool SetAudio(int port, List<Track> tracks, Track want, int seconds)
        {
            for (DateTime end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; Thread.Sleep(700))
            {
                string r = Ask(port, "Player.GetProperties", "\"properties\":[\"audiostreams\",\"currentaudiostream\",\"time\"]"), time = Regex.Match(r, "\"time\":\\{[^}]*\\}").Value;
                if (!Regex.IsMatch(time, "\"(seconds|minutes|hours)\":[1-9]")) continue;   // not playing yet
                int k = Pick(r, tracks, want); if (k < 0) return false;
                if (Value(Regex.Match(r, "\"currentaudiostream\":\\{[^}]*\\}").Value, "index") == k.ToString()) return true;
                Ask(port, "Player.SetAudioStream", "\"stream\":" + k);
            }
            return false;
        }
    }
    // Lets Kodi see a Dolby Vision that the MKV does not declare: serves the movie to this PC only, adding the declaration on the way. The file is never changed
    public static class Declared
    {
        class El { public long Id; public int At, Data; public long Size; public int End { get { return checked((int)(Data + Size)); } } }
        static El Next(byte[] b, int p)
        {
            El e = new El { At = p }; int n = 1, m = 1;
            while (n < 5 && (b[p] & (0x80 >> (n - 1))) == 0) n++;
            for (int i = 0; i < n; i++) e.Id = e.Id * 256 + b[p + i];
            p += n; while (m < 9 && (b[p] & (0x80 >> (m - 1))) == 0) m++;
            if (n > 4 || m > 8) throw new InvalidDataException();
            e.Size = b[p] & (0xFF >> m); for (int i = 1; i < m; i++) e.Size = e.Size * 256 + b[p + i];
            e.Data = p + m; return e;
        }
        static byte[] Make(uint id, params byte[][] parts)
        {
            byte[] c = parts.SelectMany(x => x).ToArray(), n = BitConverter.GetBytes(id).Reverse().SkipWhile(x => x == 0).ToArray();
            return n.Concat(new byte[] { (byte)(0x10 | c.Length >> 24), (byte)(c.Length >> 16), (byte)(c.Length >> 8), (byte)c.Length }).Concat(c).ToArray();
        }
        static byte[] Cut(byte[] b, int from, int to) { byte[] x = new byte[to - from]; Buffer.BlockCopy(b, from, x, 0, x.Length); return x; }
        // Start of the MKV with the declaration in its video track, null if it cannot be added. It takes the room of the empty element after the tracks, so nothing else moves
        public static byte[] Declare(byte[] head, string dv)
        {
            Match v = Regex.Match(dv, @"^(5|7|8\.[146])( \?)?$"); if (!v.Success) return null;
            int profile = dv[0] - '0', compat = profile == 8 ? dv[2] - '0' : profile == 7 ? 6 : 0;
            byte[] conf = new byte[24]; conf[0] = 1; conf[2] = (byte)(profile << 1); conf[3] = (byte)(6 << 3 | 4 | (profile == 7 ? 2 : 0) | 1); conf[4] = (byte)(compat << 4);
            byte[] mapping = Make(0x41E4, Make(0x41A4, Encoding.ASCII.GetBytes("Dolby Vision configuration")), Make(0x41E7, Encoding.ASCII.GetBytes(profile == 8 ? "dvvC" : "dvcC")), Make(0x41ED, conf));
            try
            {
                El e = Next(head, 0); if (e.Id != 0x1A45DFA3) return null;
                e = Next(head, e.End); if (e.Id != 0x18538067) return null;
                for (e = Next(head, e.Data); e.Id != 0x1654AE6B; e = Next(head, e.End)) { }
                El room = Next(head, e.End); if (room.Id != 0xEC) return null;
                List<byte[]> tracks = new List<byte[]>(); bool done = false;
                for (int p = e.Data; p < e.End; )
                {
                    El t = Next(head, p); p = t.End; if (t.Id == 0xBF) continue;   // a checksum would no longer match
                    bool video = false;
                    if (t.Id == 0xAE && !done) for (int q = t.Data; q < t.End; ) { El x = Next(head, q); q = x.End; if (x.Id == 0x83 && head[x.Data] == 1) video = true; if (x.Id == 0x41E4) return null; }
                    tracks.Add(video ? Make(0xAE, Cut(head, t.Data, t.End), mapping) : Cut(head, t.At, t.End)); done |= video;
                }
                byte[] all = Make(0x1654AE6B, tracks.ToArray()); int left = room.End - e.At - all.Length - 5;   // 5 = id and size of what remains of the empty element
                if (!done || left < 0) return null;
                return Cut(head, 0, e.At).Concat(all).Concat(Make(0xEC, new byte[left])).Concat(Cut(head, room.End, head.Length)).ToArray();
            }
            catch (Exception ex) { if (ex is IndexOutOfRangeException || ex is OverflowException || ex is InvalidDataException || ex is ArgumentException) return null; throw; }
        }
        // The same start with the audio tracks hidden, so that the player leaves the sound output to the MIX. null if it is not an MKV
        public static byte[] Silent(byte[] head)
        {
            head = (byte[])head.Clone();
            try
            {
                El e = Next(head, 0); if (e.Id != 0x1A45DFA3) return null;
                e = Next(head, e.End); if (e.Id != 0x18538067) return null;
                for (e = Next(head, e.Data); e.Id != 0x1654AE6B; e = Next(head, e.End)) { }
                for (int p = e.Data; p < e.End; )
                {
                    El t = Next(head, p); p = t.End; if (t.Id == 0xBF) head[t.At] = 0xEC;   // a checksum would no longer match
                    if (t.Id == 0xAE) for (int q = t.Data; q < t.End; ) { El x = Next(head, q); q = x.End; if (x.Id == 0x83 && x.Size == 1 && head[x.Data] == 2) head[x.Data] = 0x20; }   // a type that players skip
                }
                return head;
            }
            catch (Exception ex) { if (ex is IndexOutOfRangeException || ex is OverflowException || ex is InvalidDataException || ex is ArgumentException) return null; throw; }
        }
        static TcpListener server;
        // Address to open in the player, null if the file does not allow it. dv: what to declare, null = nothing. It works while this app is open
        public static string Serve(string path, string dv, bool silent)
        {
            byte[] head; using (FileStream s = Open(path)) { head = new byte[(int)Math.Min(s.Length, 1 << 20)]; int n = 0, k; while (n < head.Length && (k = s.Read(head, n, head.Length - n)) > 0) n += k; }
            if (dv != null) head = Declare(head, dv); if (silent && head != null) head = Silent(head); if (head == null) return null;
            if (server != null) server.Stop();
            TcpListener mine = server = new TcpListener(IPAddress.Loopback, 0); mine.Start();
            string page = "/" + Guid.NewGuid().ToString("N") + "/" + Uri.EscapeDataString(Path.GetFileName(path));   // other programs cannot guess it
            Run(() => { while (true) { TcpClient c; try { c = mine.AcceptTcpClient(); } catch (SocketException) { return; } catch (ObjectDisposedException) { return; } Run(() => { using (c) try { Answer(c.GetStream(), page, path, head); } catch (Exception) { } }); } });   // the player closes the connection at every jump
            return "http://127.0.0.1:" + ((IPEndPoint)mine.LocalEndpoint).Port + page;
        }
        static void Run(ThreadStart what) { new Thread(what) { IsBackground = true }.Start(); }
        static FileStream Open(string path) { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        static void Answer(NetworkStream net, string page, string path, byte[] head)
        {
            net.ReadTimeout = 10000; StringBuilder ask = new StringBuilder(); int c;
            while (!ask.ToString().EndsWith("\r\n\r\n")) { if (ask.Length > 8192 || (c = net.ReadByte()) < 0) return; ask.Append((char)c); }
            string q = ask.ToString(); bool get = q.StartsWith("GET " + page + " ");
            if (!get && !q.StartsWith("HEAD " + page + " ")) { Send(net, "404 Not Found", 0, ""); return; }
            using (FileStream s = Open(path))
            {
                Match r = Regex.Match(q, @"\r\nRange: *bytes=(\d{1,18})-(\d{0,18})", RegexOptions.IgnoreCase); long at = 0, last = s.Length - 1;
                if (r.Success) { at = long.Parse(r.Groups[1].Value); if (r.Groups[2].Value != "") last = Math.Min(last, long.Parse(r.Groups[2].Value)); }
                if (at > last) { Send(net, "416 Range Not Satisfiable", 0, "Content-Range: bytes */" + s.Length + "\r\n"); return; }
                Send(net, r.Success ? "206 Partial Content" : "200 OK", last - at + 1, r.Success ? "Content-Range: bytes " + at + "-" + last + "/" + s.Length + "\r\n" : "");
                if (!get) return;
                byte[] b = new byte[1 << 18];
                while (at <= last)
                {
                    int n = (int)Math.Min(b.Length, last - at + 1);
                    if (at < head.Length) { n = (int)Math.Min(n, head.Length - at); Buffer.BlockCopy(head, (int)at, b, 0, n); }
                    else { s.Position = at; n = s.Read(b, 0, n); if (n == 0) return; }
                    net.Write(b, 0, n); at += n;
                }
            }
        }
        static void Send(NetworkStream net, string status, long length, string more)
        {
            byte[] b = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: video/x-matroska\r\nAccept-Ranges: bytes\r\nConnection: close\r\nContent-Length: " + length + "\r\n" + more + "\r\n"); net.Write(b, 0, b.Length);
        }
    }
#endif

    public class Film
    {        public Film Copy() { return (Film)MemberwiseClone(); }
        public void Fill(Film k) { Tracks = k.Tracks; Video = k.Video; VideoEst = k.VideoEst; Hdr = k.Hdr; Dv = k.Dv; El = k.El; Nits = k.Nits; Gaps = k.Gaps; Scenes = k.Scenes; Seconds = k.Seconds; Shape = k.Shape; Real = k.Real; Mostly = k.Mostly; Dated = k.Dated; }
        public int Video; public bool VideoEst;   // video kbps; estimated = file total minus the audio
        public string VideoLabel { get { return Video == 0 ? "-" : (VideoEst ? "~ " : "") + (Video / 1000.0).ToString("0.0") + " Mbps"; } }
        // Hdr: HDR10+, HDR10, HLG, SDR, "" = no base layer for screens without Dolby Vision; null = not read yet. Dv: Dolby Vision profile, "" = none
        public string Hdr, Dv = "";
        // El: FEL or MEL in Dolby Vision 7, "" = unknown. Nits: "peak/average/master", "" = not stated, null = never read
        public string El = "", Nits;
        // Gaps: map of the file, null = never checked, "" = fine. Scenes: speaker test result, null = never analysed
        // Seconds: 0 = never read, -1 = the file does not state it
        public string Gaps, Scenes; public double Seconds;
        // Dated: year in the metadata of the file, "" = none, null = not read. "~" before it: a date that does not say of what. The date a file was made is not the one of the movie
        public string Dated;
        static readonly Regex YEAR = new Regex(@"(?<!\d)(19|20)\d\d(?!\d|[pi](?![a-z])|\s?x\s?\d)", RegexOptions.IgnoreCase);
        // Year in a name: the last one in brackets, or the last one. Not a future one (Blade Runner 2049), nor a number that opens the name, which is a title (1917)
        public static int YearIn(string name)
        {
            List<Match> l = YEAR.Matches(name ?? "").Cast<Match>().Where(m => int.Parse(m.Value) <= DateTime.Now.Year + 1).ToList();
            Match best = l.LastOrDefault(m => m.Index > 0 && "([".IndexOf(name[m.Index - 1]) >= 0) ?? l.LastOrDefault(m => m.Index > 0); return best == null ? 0 : int.Parse(best.Value);
        }
        // Stated by the file, then from its name, from its folder, or from any other date in the file. 0 = not known
        public int Year
        {
            get
            {
                int stated; int.TryParse((Dated ?? "").TrimStart('~'), out stated); if (stated > 0 && Dated[0] != '~') return stated;
                int n = YearIn(Name); if (n == 0 && !string.IsNullOrEmpty(FullPath)) n = YearIn(Path.GetFileName(Path.GetDirectoryName(FullPath) ?? "")); return n > 0 ? n : stated;
            }
        }
        // Shape: "width:height" of the picture as shown (DVD pixels are not square), "" = not stated, null = never read. Black bars inside the picture count as picture
        public string Shape;
        // Real: same, without the black bars recorded in the picture; "" = there are none, null = not checked. Pictures wider than 2:1 have none to look for
        public string Real;
        // Mostly: shape of most of the movie when some scenes are taller (IMAX), "" = always the same, null = not checked. The taller ones are Real, or Shape if they fill it
        public string Mostly;
        // 2.39 / 1.78, "" = always the same
        public string Changes { get { return string.IsNullOrEmpty(Mostly) ? "" : new Film { Shape = Mostly }.Ratio.ToString("0.00") + " / " + new Film { Shape = string.IsNullOrEmpty(Real) ? Shape : Real }.Ratio.ToString("0.00"); } }
        // Only what is certain. "IMAX Enhanced": the sound carries the DTS:X IMAX mark, which only that programme uses. "IMAX": the name says so and the picture confirms it,
        // with taller scenes or an IMAX ratio (1.90, 1.43) for the whole movie. The name alone, or taller scenes alone, prove nothing
        public string Imax
        {
            get
            {
                if (Tracks != null && Tracks.Any(t => t.DtsX && t.Profile.IndexOf("IMAX", StringComparison.OrdinalIgnoreCase) >= 0)) return "IMAX Enhanced";
                if (string.IsNullOrEmpty(Name) || !Regex.IsMatch(Name, "(?<![a-z])imax(?![a-z])", RegexOptions.IgnoreCase) || Mostly == null) return "";
                double r = new Film { Shape = string.IsNullOrEmpty(Real) ? Shape : Real }.Ratio; return Changes != "" || Math.Abs(r - 1.90) < 0.02 || Math.Abs(r - 1.43) < 0.02 ? "IMAX" : "";
            }
        }
        // The file already hides its bars, but the index still has them to hide (another copy of the app may have saved older data): the file is right. now: see Bars.Get. true = corrected
        public bool Cropped(int[] now)
        {
            if (string.IsNullOrEmpty(Real) || !Bars.Any(now)) return false;
            Shape = Bars.Rest(Shape, now, now[4], now[5]); Real = ""; return true;
        }
        public bool BarsUnknown { get { return Real == null && !IsAudio && Ratio > 0 && Ratio < 2; } }
        public bool BarsDue { get { return (BarsUnknown || Mostly == null && Ratio < 2) && CanLookForBars; } }   // up to 0.7.20 a changing format was not recorded
        // In a folder where movies are still arriving: only the basic data are read, the rest when the movie leaves it
        public bool Downloading { get { return Cache.Arriving(FullPath); } }
        public bool Incomplete { get { return Downloading || !string.IsNullOrEmpty(Gaps); } }   // its missing scenes could be the taller ones
        public bool CanLookForBars { get { return !IsAudio && !Incomplete && Err == null && Key != null && Seconds > 0 && Ratio > 0; } }
        public string ShapeHelp { get { string imax = Imax == "" ? "" : Imax == "IMAX" ? L.T("IMAX: the file name says so and the picture confirms it.", "IMAX: lo dice il nome del file e l'immagine lo conferma.") : L.T("IMAX Enhanced: the DTS:X track carries the IMAX mark.", "IMAX Enhanced: la traccia DTS:X contiene il segno IMAX."); return imax + (imax != "" && BarsHelp != "" ? "\n" : "") + BarsHelp; } }
        string BarsHelp
        {
            get
            {
                if (BarsUnknown && Incomplete) return L.T("Not checked for black bars, so this may not be the real ratio: the file is incomplete or damaged. It can be checked when it is complete.", "Bande nere non controllate, quindi questo potrebbe non essere il formato vero: il file \u00e8 incompleto o danneggiato. Si potr\u00e0 controllare quando sar\u00e0 completo.");
                if (BarsUnknown) return L.T("Not checked for black bars yet. Right-click on this column: \"Check the black bars now\".", "Bande nere non ancora controllate. Tasto destro su questa colonna: \"Controlla adesso le bande nere\".");
                if (Changes != "") return string.Format(L.T("The picture inside changes format: most of the movie is {0}, some scenes are taller, up to {1}.\nSo the black bars cannot be cut away: the taller scenes would lose a part.", "L'immagine all'interno cambia formato: quasi tutto il film \u00e8 {0}, alcune scene sono pi\u00f9 alte, fino a {1}.\nPer questo le bande nere non si possono tagliare: le scene pi\u00f9 alte perderebbero una parte."), Changes.Split(' ')[0], Changes.Split(' ').Last());
                return (string.IsNullOrEmpty(Real) ? "" : L.T("Black bars are recorded in the video: the real picture is ", "Nel video sono registrate delle bande nere: l'immagine vera \u00e8 ") + new Film { Shape = Real }.RatioLabel + ".\n"
                    + (FullPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? L.T("To hide them: right-click, \"Black bars...\"", "Per nasconderle: tasto destro, \"Bande nere...\"") : L.T("They can be hidden only in MKV files.", "Si possono nascondere solo nei file MKV.")));
            }
        }
        long[] Sides { get { return string.IsNullOrEmpty(Shape) ? null : Shape.Split(':').Select(long.Parse).ToArray(); } }
        public double Ratio { get { long[] s = Sides; return s == null ? 0 : (double)s[0] / s[1]; } }
        // 1.78 (16:9), 2.40 (12:5); without a simple fraction the size itself: 2.39 (1920:804)
        public string RatioLabel
        {
            get
            {
                long[] s = Sides; if (s == null) return "-";
                return Ratio.ToString("0.00") + " (" + (Simple(s[0], s[1]) ?? Shape) + ")";
            }
        }
        // 1920, 1080 -> 16:9; null if the numbers stay above 20
        public static string Simple(long w, long h)
        {
            long a = w, b = h; while (b != 0) { long c = a % b; a = b; b = c; }
            return Math.Max(w, h) / a <= 20 ? w / a + ":" + h / a : null;
        }
        static string FEL_HELP { get { return L.T("FEL: the second layer holds extra detail and brightness. Only a few\nplayers use it; the others show the main layer, which is still\nhigh quality.", "FEL: il secondo livello contiene dettagli e luminosit\u00e0 in pi\u00f9. Lo usano\nsolo pochi lettori; gli altri mostrano il livello principale, che resta\ndi alta qualit\u00e0."); } }
        static string MEL_HELP { get { return L.T("MEL: the second layer is almost empty. Even if the player ignores it\nnothing is lost.", "MEL: il secondo livello \u00e8 quasi vuoto. Anche se il lettore lo ignora\nnon si perde nulla."); } }
        public string ElHelp { get { return El == "FEL" ? FEL_HELP : El == "MEL" ? MEL_HELP : ""; } }
        int Nit(int i) { int n; string[] x = (Nits ?? "").Split('/'); return x.Length > i && int.TryParse(x[i], out n) ? n : 0; }
        public int PeakNits { get { return Nit(0); } }
        public string LightText
        {
            get
            {
                string[] names = { L.T("peak", "picco"), L.T("highest average", "media massima"), "master" };
                return string.Join(", ", names.Select((n, i) => Nit(i) > 0 ? n + " " + Nit(i) + " nit" : null).Where(x => x != null).ToArray());
            }
        }
        // Explanation for people who do not know the acronyms: only the lines about this movie
        public string HdrHelp
        {
            get
            {
                if (IsAudio || Err != null || Hdr == null) return "";
                List<string> l = new List<string>();
                if (Dv != "") l.Add(L.T("Dolby Vision: adjusts brightness and colours scene by scene.\nNeeds a compatible TV.", "Dolby Vision: regola luminosit\u00e0 e colori scena per scena.\nServe una TV compatibile."));
                if (Dv.StartsWith("5")) l.Add(L.T("Profile 5: Dolby Vision only. On incompatible TVs or players the colours\nare wrong.", "Profilo 5: solo Dolby Vision. Su TV o lettori non compatibili i colori\nsono sbagliati."));
                if (Dv.StartsWith("8")) l.Add(L.T("Profile 8: single layer Dolby Vision, the most compatible one.", "Profilo 8: Dolby Vision in un solo livello, il pi\u00f9 compatibile."));
                if (Dv.StartsWith("8.6")) l.Add(L.T("8.6 is an 8.1 with the wrong label, left over from converting a 4K Blu-ray.\nThe picture is the same, but some TVs and players may show it in HDR10.", "8.6: \u00e8 un 8.1 con l'etichetta sbagliata, rimasta dalla conversione di un\nBlu-ray 4K. L'immagine \u00e8 la stessa, ma alcune TV e alcuni lettori\npotrebbero mostrarlo in HDR10."));
                if (Dv.StartsWith("7")) l.Add(L.T("Profile 7: the one on 4K Blu-rays, with a second video layer besides\nthe main one.", "Profilo 7: quello dei Blu-ray 4K, con un secondo livello video oltre a\nquello principale."));
                if (ElHelp != "") l.Add(ElHelp);
                if (DvHelp != "") l.Add(DvHelp);
                if (Hdr == "HDR10+") l.Add(L.T("HDR10+: like Dolby Vision it adjusts brightness scene by scene,\nbut it is an open format.", "HDR10+: come il Dolby Vision regola la luminosit\u00e0 scena per scena,\nma \u00e8 un formato aperto."));
                if (Hdr == "HDR10") l.Add(L.T("HDR10: basic HDR, with a single setting for the whole movie.\nWorks on every HDR TV.", "HDR10: l'HDR di base, con una regolazione unica per tutto il film.\nFunziona su ogni TV HDR."));
                if (Hdr == "HLG") l.Add(L.T("HLG: the HDR of TV broadcasts.", "HLG: l'HDR delle trasmissioni TV."));
                if (Hdr == "SDR") l.Add(L.T("SDR: normal picture, no HDR.", "SDR: immagine normale, senza HDR."));
                if (PeakNits > 0) l.Add(string.Format(L.T("Stated peak: {0} nit (how bright the brightest point of the movie is).", "Picco dichiarato: {0} nit (quanto \u00e8 luminoso il punto pi\u00f9\nchiaro del film)."), PeakNits));
                return string.Join("\n", l.ToArray());
            }
        }
        // Profiles that the Kodi build with Dolby Vision output (test build 4) sends to the TV
        static readonly string[] KODI_DV = { "5", "7", "8.1", "8.4", "8.6" };
        public bool DvOnWindows { get { return KODI_DV.Contains(Dv) || (Dv == "10.1" || Dv == "10.4") && KodiTakes10(Cache.Kodi); } }
        // Test build 4 refuses profile 10 (AV1). A copy changed to accept it is recognised by the code of that check
        static string read10; static bool takes10;
        public static bool KodiTakes10(string exe)
        {
            if (exe == read10) return takes10;
            byte[] b = new byte[8];
            try { using (FileStream s = File.OpenRead(exe)) { s.Position = 0x1137b50; s.Read(b, 0, 8); } } catch { }   // no Kodi chosen, or not reachable
            takes10 = BitConverter.ToString(b) == "8D-41-F8-A9-FD-FF-FF-FF"; read10 = exe;
            return takes10;
        }
        // Kodi ignores a Dolby Vision that the file does not declare ("?"): in an MKV the app can declare it while the movie plays
        public bool DvAdded { get { return Dv.EndsWith(" ?") && KODI_DV.Contains(Dv.Replace(" ?", "")) && !IsDisc && (FullPath ?? "").EndsWith(".mkv", StringComparison.OrdinalIgnoreCase); } }
        public string DvMark { get { return !Os.Win || Dv == "" ? "" : DvOnWindows ? "\u2713 " : DvAdded ? "(\u2713) " : "\u2717 "; } }
        public string DvHelp
        {
            get
            {
                if (DvMark == "") return "";
                if (DvOnWindows) return DvMark + L.T("Works from Windows: with Kodi's Dolby Vision build, an NVIDIA card\nand a Dolby Vision TV on HDMI.", "Funziona da Windows: con la versione di Kodi per Dolby Vision, una\nscheda NVIDIA e una TV Dolby Vision collegata in HDMI.");
                if (DvAdded) return DvMark + L.T("From Windows only if opened here with Kodi: the file does not declare its\nDolby Vision, so the app tells Kodi while the movie plays. The file is not changed.", "Da Windows solo se aperto da qui con Kodi: il file non dichiara il Dolby\nVision, quindi l'app lo comunica a Kodi durante il film. Il file non viene modificato.");
                return DvMark + (Dv.EndsWith("?") ? L.T("Not from Windows: the file does not declare its Dolby Vision,\nso Kodi ignores it.", "Non da Windows: il file non dichiara il Dolby Vision,\nquindi Kodi lo ignora.") : L.T("Not from Windows: Kodi does not support this Dolby Vision version.", "Non da Windows: Kodi non supporta questa versione di Dolby Vision."))
                    + "\n" + (Hdr == "" ? L.T("The colours may be wrong.", "I colori possono essere sbagliati.") : L.T("It plays in ", "Si vede in ") + Hdr.TrimEnd('+') + ".");   // Windows players send HDR10+ as plain HDR10
            }
        }
        public string HdrLabel { get { return Hdr == null ? "..." : Dv == "" ? Hdr : ("DV " + Dv).Trim() + (El == "" ? "" : " " + El) + (Hdr == "" ? "" : " + " + Hdr); } }
        // Worst to best. 8.1 and 8.6 are the same picture (HDR10 plus Dolby Vision data), so there the bitrate decides; the HDR10+ in the same file does not count, Dolby Vision plays instead
        int DvRank { get { string p = Dv.Replace(" ?", ""); return p == "7" ? El == "FEL" ? 6 : 5 : p == "8.1" || p == "8.6" ? 4 : p == "5" ? 3 : p == "8.4" ? 2 : p.StartsWith("10") ? 1 : 0; } }
        // Where Dolby Vision does not work from Windows, the film is ranked by the format that is really seen; profile 10 stays with Dolby Vision, a changed Kodi plays it
        public int HdrRank { get { bool lost = DvMark.StartsWith("\u2717") && !Dv.StartsWith("10"); return Hdr == null ? -1 : Dv != "" && !lost ? 10 + DvRank : Array.IndexOf(new string[] { "", "SDR", "HLG", "HDR10", "HDR10+" }, lost ? Hdr.TrimEnd('+') : Hdr); } }
        public string HdrInfo
        {
            get
            {
                if (Dv == "") return Hdr == "SDR" ? L.T("SDR (no HDR)", "SDR (senza HDR)") : Hdr;
                return (L.T("Dolby Vision profile ", "Dolby Vision profilo ") + Dv).Replace(" ?", L.T(" (not declared by the file: TVs and players may ignore it)", " (non dichiarato dal file: TV e lettori potrebbero ignorarlo)")) + (Hdr == "" ? L.T(", with no HDR10 fallback: where Dolby Vision does not work the colours may be wrong", ", senza HDR10 di riserva: dove il Dolby Vision non funziona i colori possono essere sbagliati") : L.T("; without Dolby Vision it plays in ", "; senza Dolby Vision si vede in ") + Hdr);
            }
        }
        // Blu-ray folder or file; for files the source is guessed from the name only
        public string Kind
        {
            get
            {
                if (IsAudio) return "-";
                if (IsDisc) return Err == null ? "Blu-ray" : "-";
                if (Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) return "ISO";
                if (Regex.IsMatch(Name, "remux", RegexOptions.IgnoreCase)) return "Remux";
                if (Regex.IsMatch(Name, @"(?<![a-z])web(?![a-z])|web[-. ]?(dl|rip|mux)|(?<![a-z])(amzn|dsnp|nf|atvp|hmax)(?![a-z])", RegexOptions.IgnoreCase)) return "WEB";
                return Regex.IsMatch(Name, @"(bd|br|dvd|hd|uhd)[-. ]?(rip|mux)|blu-?ray|(?<![a-z])[xh][. ]?26[45]|hevc|av1|xvid|divx", RegexOptions.IgnoreCase) ? "Rip" : "File";
            }
        }
        public string FullPath, Name, Probe, Key; public bool IsDisc, IsAudio; public long Size; public string Err;
        public List<Track> Tracks = new List<Track>();

        public string Dir { get { return Path.GetDirectoryName(FullPath) ?? ""; } }
        IEnumerable<Track> Main { get { return Tracks.Where(t => !t.Extra); } }
        public Track Best(string lang) { return Main.Where(t => t.Lang == lang).OrderByDescending(t => t.Rank).FirstOrDefault(); }
        public bool AtmosIn(string lang) { return Main.Any(t => t.Lang == lang && t.Atmos); }
        public bool Atmos { get { return Main.Any(t => t.Atmos); } }
        public bool DtsX { get { return Main.Any(t => t.DtsX); } }
        public bool Flat { get { return Err == null && !Atmos && !DtsX; } }
        public int MaxCh { get { return Main.Select(t => t.Ch).DefaultIfEmpty(0).Max(); } }
        public int ItaCh { get { return Main.Where(t => t.Lang == "ita").Select(t => t.Ch).DefaultIfEmpty(0).Max(); } }

        static readonly string[] CSV_LANGS = { "ita", "eng", "rus" };
        // Other languages (those without a column): only the 3D tracks, or the best one if none of the column languages is there
        public List<Track> OthersBut(ICollection<string> shown)
        {
            List<Track> o = Main.Where(t => !shown.Contains(t.Lang)).OrderByDescending(t => t.Rank).ToList();
            List<Track> show = o.Where(t => t.Is3D).ToList();
            if (show.Count == 0 && !Main.Any(t => shown.Contains(t.Lang))) show = o.Take(1).ToList();
            return show;
        }
        public string Describe(List<Track> list) { return string.Join(", ", list.Select(t => (t.Lang == "" ? (IsAudio ? "" : L.T("language not stated: ", "lingua non indicata: ")) : t.Lang + ": ") + t.Label).ToArray()); }
        public bool Speaks(ICollection<string> langs) { return Main.Any(t => langs.Contains(t.Lang)); }
        public string Others { get { return Describe(OthersBut(CSV_LANGS)); } }
        public bool NameLies
        {
            get
            {
                if (Err != null) return false;
                string name = IsAudio ? Path.GetFileName(Dir) + " | " + Name : Name;   // for music the album name counts too
                return (Regex.IsMatch(name, @"atmos(?![a-z])", RegexOptions.IgnoreCase) && !Atmos)
                    || (Regex.IsMatch(name, @"dts[.\-: ]?x(?![a-z0-9])", RegexOptions.IgnoreCase) && !DtsX);
            }
        }
    }

    public class Group
    {
        public string Section, Name; public Func<Film, bool> Match;
        public static string AUDIO { get { return L.T("Music", "Musica"); } }
        public static string CHECK { get { return L.T("Movies to check", "Film da controllare"); } }
        static Group() { }   // not beforefieldinit: the names are built only when first used
        public Group(string s, string n, Func<Film, bool> m) { Section = s; Name = n; bool audio = s == AUDIO, any = audio || s == CHECK; Match = f => f.IsAudio == audio && (any || !IsDemo(f)) && m(f); }
        Group(string n) { Name = n; Match = f => true; }   // movies and audio together
        public bool ForAudio { get { return Section == AUDIO; } }
        // Trailers and test clips have a list of their own, so they do not fill those of the movies
        public static double DemoUnder = 900;   // seconds; the tests change it, their movies are short
        static bool IsDemo(Film f) { return !f.IsAudio && f.Seconds > 0 && f.Seconds < DemoUnder; }
        public static readonly Group Demos = new Group(L.T("Demos  (under 15 minutes)", "Demo  (meno di 15 minuti)")) { Match = IsDemo };
        public bool Files { get { return this == All[0] || this == Demos; } }   // called files, not movies
        public bool Warn { get { return Section == CHECK || Name == L.T("Music with a misleading name", "Musica con nome ingannevole") || Name == L.T("Unreadable music", "Musica non letta"); } }

        public static readonly Group[] All = {
            new Group(L.T("All files", "Tutti i file")),
            new Group(null, L.T("Movies", "Film"), f => true),
            new Group(L.T("Movies with 3D audio", "Film con audio 3D"), L.T("Atmos in Italian", "Atmos in italiano"), f => f.AtmosIn("ita")),
            new Group(L.T("Movies with 3D audio", "Film con audio 3D"), L.T("Atmos in English, not in Italian", "Atmos in inglese, non in italiano"), f => f.AtmosIn("eng") && !f.AtmosIn("ita")),
            new Group(L.T("Movies with 3D audio", "Film con audio 3D"), L.T("Atmos in Russian", "Atmos in russo"), f => f.AtmosIn("rus")),
            new Group(L.T("Movies with 3D audio", "Film con audio 3D"), L.T("Atmos in other or unknown language", "Atmos in altra lingua o non indicata"), f => f.Atmos && !f.AtmosIn("ita") && !f.AtmosIn("eng") && !f.AtmosIn("rus")),
            new Group(L.T("Movies with 3D audio", "Film con audio 3D"), "DTS:X", f => f.DtsX),
            new Group(L.T("Movies without 3D audio", "Film senza audio 3D"), L.T("7.1 in Italian", "7.1 in italiano"), f => f.Flat && f.ItaCh >= 7),
            new Group(L.T("Movies without 3D audio", "Film senza audio 3D"), L.T("7.1 only in another language", "7.1 solo in altra lingua"), f => f.Flat && f.MaxCh >= 7 && f.ItaCh < 7),
            new Group(L.T("Movies without 3D audio", "Film senza audio 3D"), L.T("5.1 in Italian", "5.1 in italiano"), f => f.Flat && f.MaxCh < 7 && f.ItaCh >= 5),
            new Group(L.T("Movies without 3D audio", "Film senza audio 3D"), L.T("5.1 only in another language", "5.1 solo in altra lingua"), f => f.Flat && f.MaxCh < 7 && f.MaxCh >= 5 && f.ItaCh < 5),
            new Group(L.T("Movies without 3D audio", "Film senza audio 3D"), L.T("Stereo or mono", "Stereo o mono"), f => f.Flat && f.MaxCh < 5),
            new Group(L.T("Movies by video format", "Film per formato video"), "Dolby Vision", f => f.Dv != ""),
            new Group(L.T("Movies by video format", "Film per formato video"), "HDR10+", f => f.Hdr == "HDR10+"),
            new Group(L.T("Movies by video format", "Film per formato video"), L.T("HDR10 only", "Solo HDR10"), f => f.Hdr == "HDR10" && f.Dv == ""),
            new Group(L.T("Movies by video format", "Film per formato video"), "HLG", f => f.Hdr == "HLG"),
            new Group(L.T("Movies by video format", "Film per formato video"), L.T("SDR (no HDR)", "SDR (senza HDR)"), f => f.Hdr == "SDR" && f.Dv == ""),
            new Group(L.T("Movies by video format", "Film per formato video"), "IMAX", f => f.Imax != ""),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("Blu-ray folders (BDMV)", "Cartelle Blu-ray (BDMV)"), f => f.Kind == "Blu-ray"),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("Single files (all)", "File singoli (tutti)"), f => !f.IsDisc && f.Kind != "ISO"),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("Files: remux, same as the disc", "File: remux, come il disco"), f => f.Kind == "Remux"),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("Files: compressed rips", "File: rip compressi"), f => f.Kind == "Rip"),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("Files: from streaming (WEB)", "File: da streaming (WEB)"), f => f.Kind == "WEB"),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("Files: source not stated", "File: origine non indicata"), f => f.Kind == "File"),
            new Group(L.T("Movies by type", "Film per tipo"), L.T("ISO images", "Immagini ISO"), f => f.Kind == "ISO"),
            new Group(L.T("Speaker test", "Prova impianto"), L.T("With scenes to test the speakers", "Con scene per provare l'impianto"), f => !string.IsNullOrEmpty(f.Scenes)),
            new Group(CHECK, L.T("Atmos or DTS:X only in the name", "Il nome dice Atmos o DTS:X, ma non c'\u00e8"), f => f.NameLies),
            new Group(CHECK, L.T("Unreadable", "Non letti"), f => f.Err != null),
            new Group(CHECK, L.T("Incomplete or damaged", "Incompleti o danneggiati"), f => f.Incomplete),
            Demos,
            new Group(AUDIO, L.T("Music in Atmos", "Musica in Atmos"), f => f.Atmos),
            new Group(AUDIO, L.T("Music in DTS:X", "Musica in DTS:X"), f => f.DtsX),
            new Group(AUDIO, L.T("Music without 3D audio", "Musica senza audio 3D"), f => f.Flat),
            new Group(AUDIO, L.T("Music with a misleading name", "Musica con nome ingannevole"), f => f.NameLies),
            new Group(AUDIO, L.T("Unreadable music", "Musica non letta"), f => f.Err != null)
        };
        // Headers are clickable: they show the movies of all their lists, each one once
        public static readonly Dictionary<string, Group> Sections = All.Where(g => g.Section != null).GroupBy(g => g.Section)
            .ToDictionary(s => s.Key, s => new Group(s.Key, s.Key, f => s.Any(g => g.Match(f))));
    }

    // Tracks already read, in %LOCALAPPDATA%\MovieQualityChecker\cache.xml. The key is file name+size+date:
    // a moved movie stays valid, a changed one is read again. Errors are not saved, so they are retried.
    public static class Cache
    {
        public static readonly string FILE = Environment.GetEnvironmentVariable("MQC_CACHE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MovieQualityChecker", "cache.xml");
        static readonly Dictionary<string, Film> map = new Dictionary<string, Film>();   // Tracks and Video only; Video = -1: read without bitrate, to be read again
        public static string LastRoot = "";
        public static void RememberAll() { LastRoot = Roots.Count > 0 ? STORED_ALL : ""; }
        public static string ALL { get { return L.T("Whole index", "Tutto l'indice"); } }
        const string STORED_ALL = "Tutto l'indice";   // value written in cache.xml, whatever the language (legacy Italian text)
        public static string Lang = "";   // "en", "it", "" = follow the system
        public static bool Advice = true;   // suggest a player for Atmos and DTS:X
        public static bool FindBars = true;   // look for black bars in the whole list
        public static volatile string Kodi = "";   // kodi.exe of the build with Dolby Vision output, chosen by the user
        public static volatile int KodiDelay;   // the same as MixDelay, when Kodi plays the video
        public static volatile int MixDelay;   // milliseconds the sound of the Atmos MIX is played after the video
        public static volatile bool FidelityFirst;   // audio order: lossless surround before lossy 3D
        public static volatile bool Has3D = true;   // false: the system has no Atmos or DTS:X, only their plain 7.1 or 5.1 is heard
        public static int InfoHeight = 150;   // height of the details below the list
        public static readonly List<string> Roots = new List<string>();   // folders and single files in the index, never one inside another
        public static readonly HashSet<string> FileRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // which of these are single files

        public static string Norm(string p)
        {
            p = p.Trim().Trim('"');
            if (Regex.IsMatch(p, @"^[A-Za-z]:$")) p += Os.S;
            try { p = Path.GetFullPath(p); } catch { return p; }
            if (p.Length > Path.GetPathRoot(p).Length) p = p.TrimEnd(Os.Sep);   // "C:\" and "/" stay as they are
            return Path.GetFileName(p).Equals("BDMV", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(p) : p;   // Blu-ray: the movie folder is what counts
        }
        public static bool Under(string child, string parent) { return (child.TrimEnd(Os.Sep) + Os.S).StartsWith(parent.TrimEnd(Os.Sep) + Os.S, StringComparison.OrdinalIgnoreCase); }
        // Saved folder that is this one or contains it, otherwise null
        public static string Covering(string p) { return Roots.FirstOrDefault(r => Under(p, r)); }
        // Saves the folder; the ones already saved inside it are merged into it and returned
        public static List<string> AddRoot(string p, bool isFile = false)
        {
            if (Covering(p) != null) return new List<string>();
            List<string> merged = Roots.Where(r => Under(r, p)).ToList();
            foreach (string r in merged) Remove(r);
            Roots.Add(p); if (isFile) FileRoots.Add(p); Roots.Sort(StringComparer.CurrentCultureIgnoreCase);
            return merged;
        }
        public static void Remove(string r) { Roots.Remove(r); FileRoots.Remove(r); }
        // Subfolders left out of the index: always replaced as a whole, the scan thread reads it too
        public static string[] Excluded = new string[0], Downloads = new string[0];   // Downloads: folders with movies not complete yet
        public static bool Arriving(string p) { return p != null && Downloads.Any(x => Under(p, x)); }
        public static bool Hidden(string p) { return Excluded.Any(x => Under(p, x)); }
        // List columns: id (three letter code for languages) and width, in order. Always replaced as a whole
        public static readonly KeyValuePair<string, int>[] DefaultColumns = "film:245 anno:58 tipo:72 hdr:140 video:100 aspetto:115 ita:208 eng:208 rus:208 altre:100 tracce:95 durata:72 dim:82 cartella:200".Split(' ')
            .Select(c => new KeyValuePair<string, int>(c.Split(':')[0], int.Parse(c.Split(':')[1]))).ToArray();
        public static KeyValuePair<string, int>[] Columns = DefaultColumns;
        public static readonly string[] BASE = { "film", "anno", "tipo", "altre", "video", "hdr", "aspetto", "tracce", "durata", "dim", "cartella", "prova", "picco" };
        public static bool IsLang(string id) { return !BASE.Contains(id) && Regex.IsMatch(id, "^[a-z]{3}$"); }
        static void LoadColumns(XElement root)
        {
            List<KeyValuePair<string, int>> c = new List<KeyValuePair<string, int>>();
            foreach (XElement e in root.Elements("col"))
            {
                string n = (string)e.Attribute("n") ?? ""; if (IsLang(n)) n = Scanner.Norm(n);
                int w; if (!int.TryParse((string)e.Attribute("w"), out w) || w < 0) w = 100;
                if (n == "prova" && (w == 170 || w == 285 || w == 330)) w = 410;   // widths given before the rear height, the score and the movement were added
                if ((BASE.Contains(n) || IsLang(n)) && c.All(x => x.Key != n)) c.Add(new KeyValuePair<string, int>(n, w));
            }
            if (c.Count == 0) return;
            if (c.All(x => x.Key != "film")) c.Insert(0, DefaultColumns[0]);
            // Up to 0.6.7 the HDR and video columns came after the languages: moved once, unless the user has chosen another order. hdr="1": only HDR was moved
            int moved = (int?)root.Attribute("hdr") ?? 0; if (moved < 2 && string.Join(" ", c.Select(x => x.Key).Where(x => !IsLang(x) && x != "prova" && x != "picco").ToArray()) == (moved == 0 ? "film tipo altre video hdr dim cartella" : "film tipo hdr altre video dim cartella"))
            {
                foreach (string id in new string[] { "video", "hdr" }) { KeyValuePair<string, int> col = c.First(x => x.Key == id); c.Remove(col); c.Insert(c.FindIndex(x => x.Key == "tipo") + 1, col); }
            }
            if (moved < 3 && c.All(x => x.Key != "durata")) { int at = c.FindIndex(x => x.Key == "dim"); c.Insert(at < 0 ? c.Count : at, DefaultColumns.First(x => x.Key == "durata")); }   // up to 0.7.3 there was no duration: added once
            if (moved < 4 && c.All(x => x.Key != "tracce")) { int at = c.FindIndex(x => x.Key == "altre"); c.Insert(at < 0 ? c.Count : at + 1, DefaultColumns.First(x => x.Key == "tracce")); }   // up to 0.7.5 there was no number of tracks
            if (moved < 5 && c.All(x => x.Key != "aspetto")) { int at = c.FindIndex(x => x.Key == "video"); c.Insert(at < 0 ? c.Count : at + 1, DefaultColumns.First(x => x.Key == "aspetto")); }   // up to 0.7.8 there was no aspect ratio
            if (moved < 6 && c.Any(x => x.Key == "prova") && c.All(x => x.Key != "picco")) c.Insert(c.FindIndex(x => x.Key == "prova") + 1, new KeyValuePair<string, int>("picco", 165));   // up to 0.7.18 only the whole movie had a score
            if (moved < 7 && c.All(x => x.Key != "anno")) c.Insert(c.FindIndex(x => x.Key == "film") + 1, DefaultColumns.First(x => x.Key == "anno"));   // up to 0.7.25 there was no year
            Columns = c.ToArray();
        }
        // An index entry moved by the app stays in the index with its new path
        public static void Moved(string from, string to)
        {
            string r = Roots.FirstOrDefault(x => x.Equals(from, StringComparison.OrdinalIgnoreCase));
            if (r == null) return;
            bool file = FileRoots.Contains(r); Remove(r); AddRoot(to, file);
        }

        public static string KeyOf(FileInfo f) { return f.Name + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks; }
        // Same file with another name: same size and extension and same date (2 seconds of margin, some disks round it)
        public static bool SameFile(string a, string b)
        {
            string[] x = (a ?? "").Split('|'), y = (b ?? "").Split('|');
            return x.Length == 3 && y.Length == 3 && x[1] == y[1] && x[1] != "0" && Path.GetExtension(x[0]).Equals(Path.GetExtension(y[0]), StringComparison.OrdinalIgnoreCase)
                && Math.Abs(long.Parse(x[2]) - long.Parse(y[2])) <= 20000000;
        }
        public static ILookup<string, string> BySize() { lock (map) return map.Keys.ToList().ToLookup(k => k.Split('|').ElementAtOrDefault(1) ?? ""); }
        // Data of a renamed file; if the candidates do not all agree we do not guess, the file is read again
        public static Film Renamed(string key, ILookup<string, string> bySize)
        {
            List<Film> c = bySize[key.Split('|').ElementAtOrDefault(1) ?? ""].Where(k => SameFile(k, key)).Select(k => Get(k)).Where(f => f != null).ToList();
            return c.Select(f => f.Video + "/" + f.Hdr + "/" + f.Dv + "/" + string.Join(",", f.Tracks.Select(t => t.Lang + t.Label).ToArray())).Distinct().Count() == 1 ? c[0] : null;
        }

        // Files seen last time: shown immediately at startup, without waiting for slow disks
        public static List<Film> Seen = new List<Film>();
        public static List<Film> Known()
        {
            List<Film> r = new List<Film>();
            foreach (Film s in Seen) { Film k = Get(s.Key); if (k != null && Covering(s.FullPath) != null) { Film f = s.Copy(); f.Fill(k); r.Add(f); } }
            return r;
        }
        static readonly object saving = new object();

        public static Film Get(string key) { lock (map) { Film f; return map.TryGetValue(key, out f) ? f : null; } }
        public static void Put(string key, Film f)
        {
            lock (map)
            {
                Film old; string scenes = map.TryGetValue(key, out old) && old.Scenes != null ? old.Scenes : f.Scenes;   // an analysis can finish while a scan holds older data
                if (old != null && old.Tracks.Count == f.Tracks.Count)   // file read again: the languages chosen by the user stay, unless the file now states them
                    for (int i = 0; i < f.Tracks.Count; i++)
                        if (old.Tracks[i].Set && f.Tracks[i].Unstated) { f.Tracks[i].Lang = old.Tracks[i].Lang; f.Tracks[i].Guessed = false; f.Tracks[i].Set = true; }
                map[key] = new Film { Tracks = f.Tracks, Video = f.Video, VideoEst = f.VideoEst, Hdr = f.Hdr, Dv = f.Dv, El = f.El, Nits = f.Nits, Gaps = f.Gaps, Scenes = scenes, Seconds = f.Seconds, Shape = f.Shape, Real = f.Real ?? (old == null ? null : old.Real), Mostly = f.Mostly ?? (old == null ? null : old.Mostly), Dated = f.Dated ?? (old == null ? null : old.Dated) };
            }
        }
        // Language chosen by the user, "" = back to not stated. Only in the index: the file is never changed
        public static void SetLang(Film f, int track, string lang)
        {
            lock (map)
                foreach (Film x in new Film[] { f, f.Key == null ? null : Get(f.Key) })
                    if (x != null && track < x.Tracks.Count) { Track t = x.Tracks[track]; t.Lang = lang; t.Guessed = false; t.Set = lang != ""; }
        }
        public static void SetScenes(string key, string scenes) { lock (map) { Film f; if (map.TryGetValue(key, out f)) f.Scenes = scenes; } }
        public static bool AnyScenes() { lock (map) return map.Values.Any(f => f.Scenes != null); }
        // Folder of the index, where downloaded tools go too
        public static string Dir { get { return Path.GetDirectoryName(Path.GetFullPath(FILE)); } }

        public static void Load()
        {
            try
            {
                string before = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilmAudio", "cache.xml");   // index from when the app was called Film Audio
                if (Environment.GetEnvironmentVariable("MQC_CACHE") == null && !File.Exists(FILE) && File.Exists(before)) { Directory.CreateDirectory(Path.GetDirectoryName(FILE)); File.Copy(before, FILE); }
                if (!File.Exists(FILE)) return;
                XElement r = XDocument.Load(FILE).Root;
                Lang = (string)r.Attribute("lang") ?? ""; Advice = r.Attribute("noadvice") == null; FindBars = r.Attribute("nobars") == null; InfoHeight = (int?)r.Attribute("info") ?? 150; MixDelay = (int?)r.Attribute("mix") ?? 0; KodiDelay = (int?)r.Attribute("mixkodi") ?? 0; Kodi = (string)r.Attribute("kodi") ?? ""; FidelityFirst = (string)r.Attribute("order") == "fidelity"; Has3D = r.Attribute("no3d") == null;
                if (Lang != "en" && Lang != "it") Lang = "";
                L.It = L.Pick(Lang);
                LastRoot = (string)r.Attribute("last") ?? "";
                foreach (XElement e in r.Elements("root")) AddRoot(Norm((string)e.Attribute("p")), e.Attribute("file") != null);
                Excluded = r.Elements("no").Select(e => Norm((string)e.Attribute("p"))).ToArray(); Downloads = r.Elements("down").Select(e => Norm((string)e.Attribute("p"))).ToArray();
                LoadColumns(r);
                if (Roots.Count == 0 && LastRoot != "" && LastRoot != STORED_ALL) AddRoot(Norm(LastRoot));
                if ((string)r.Attribute("v") != "1") return;
                foreach (XElement e in r.Elements("i"))
                {
                    string p = (string)e.Attribute("p"); bool disc = e.Attribute("d") != null;
                    Seen.Add(new Film { FullPath = p, Name = Path.GetFileName(p), Key = (string)e.Attribute("k"), Size = (long)e.Attribute("s"), IsDisc = disc, IsAudio = !disc && !Scanner.IsVideo(p) });
                }
                foreach (XElement f in r.Elements("f"))
                    map[(string)f.Attribute("k")] = new Film { Video = (int?)f.Attribute("b") ?? -1, VideoEst = f.Attribute("e") != null, Hdr = (string)f.Attribute("d") == "?" || (string)f.Attribute("d") == "10" ? null : (string)f.Attribute("h") /* "?", "10": older versions could not tell the profile, read it again */, Dv = (string)f.Attribute("d") ?? "", El = (string)f.Attribute("l") ?? "", Nits = (string)f.Attribute("n"), Gaps = (string)f.Attribute("gap"), Scenes = (string)f.Attribute("sc"), Seconds = (double?)f.Attribute("s") ?? 0, Shape = (string)f.Attribute("a"), Real = (string)f.Attribute("r"), Mostly = (string)f.Attribute("m"), Dated = (string)f.Attribute("y"), Tracks = f.Elements("t").Select(t => new Track {
                        Lang = Scanner.Norm((string)t.Attribute("l")), Codec = (string)t.Attribute("c"), Profile = (string)t.Attribute("p"), Title = (string)t.Attribute("n"),
                        Ch = (int)t.Attribute("ch"), Guessed = (bool)t.Attribute("g"), Extra = (bool)t.Attribute("x"), Kbps = (int?)t.Attribute("b") ?? 0, Measured = t.Attribute("m") != null, Set = t.Attribute("u") != null }).ToList() };
            }
            catch { map.Clear(); Seen.Clear(); }   // broken cache: everything is read again
        }

        public static void Save()
        {
            lock (saving) try
            {
                XElement r;
                lock (map) r = new XElement("cache", new XAttribute("v", "1"), new XAttribute("hdr", 7), new XAttribute("last", LastRoot), Lang == "" ? null : new XAttribute("lang", Lang), Advice ? null : new XAttribute("noadvice", 1), FindBars ? null : new XAttribute("nobars", 1), InfoHeight == 150 ? null : new XAttribute("info", InfoHeight), MixDelay == 0 ? null : new XAttribute("mix", MixDelay), KodiDelay == 0 ? null : new XAttribute("mixkodi", KodiDelay), Kodi == "" ? null : new XAttribute("kodi", Kodi), FidelityFirst ? new XAttribute("order", "fidelity") : null, Has3D ? null : new XAttribute("no3d", 1), Seen.Select(f => new XElement("i", new XAttribute("p", f.FullPath), new XAttribute("k", f.Key), new XAttribute("s", f.Size), f.IsDisc ? new XAttribute("d", 1) : null)), Roots.Select(p => new XElement("root", new XAttribute("p", p), FileRoots.Contains(p) ? new XAttribute("file", "1") : null)), Excluded.Select(p => new XElement("no", new XAttribute("p", p))), Downloads.Select(p => new XElement("down", new XAttribute("p", p))), Columns.Select(c => new XElement("col", new XAttribute("n", c.Key), new XAttribute("w", c.Value))), map.Select(e => new XElement("f", new XAttribute("k", e.Key), e.Value.Video >= 0 ? new XAttribute("b", e.Value.Video) : null, e.Value.VideoEst ? new XAttribute("e", 1) : null, e.Value.Hdr != null ? new XAttribute("h", e.Value.Hdr) : null, e.Value.Dv != "" ? new XAttribute("d", e.Value.Dv) : null, e.Value.El != "" ? new XAttribute("l", e.Value.El) : null, e.Value.Nits != null ? new XAttribute("n", e.Value.Nits) : null, e.Value.Gaps != null ? new XAttribute("gap", e.Value.Gaps) : null, e.Value.Seconds != 0 ? new XAttribute("s", Math.Round(e.Value.Seconds, 2)) : null, e.Value.Shape != null ? new XAttribute("a", e.Value.Shape) : null, e.Value.Real != null ? new XAttribute("r", e.Value.Real) : null, e.Value.Mostly != null ? new XAttribute("m", e.Value.Mostly) : null, e.Value.Dated != null ? new XAttribute("y", e.Value.Dated) : null, e.Value.Scenes != null ? new XAttribute("sc", e.Value.Scenes) : null,
                    e.Value.Tracks.Select(t => new XElement("t", new XAttribute("l", t.Lang), new XAttribute("c", t.Codec), new XAttribute("p", t.Profile), new XAttribute("n", t.Title),
                        new XAttribute("ch", t.Ch), new XAttribute("g", t.Guessed), new XAttribute("x", t.Extra), new XAttribute("b", t.Kbps), t.Measured ? new XAttribute("m", 1) : null, t.Set ? new XAttribute("u", 1) : null)))));
                Directory.CreateDirectory(Path.GetDirectoryName(FILE));
                string tmp = FILE + "." + Process.GetCurrentProcess().Id + ".tmp";
                new XDocument(r).Save(tmp);
                File.Copy(tmp, FILE, true); File.Delete(tmp);
            }
            catch { }   // without cache the program still works, only slower
        }
    }

    public static class Scanner
    {
        public static volatile bool Cancel; public static volatile string Current = "";
        public static int Done, Total, Fresh;
        public static readonly HashSet<string> Headers = new HashSet<string>();   // keys of the movies whose hidden bars were already checked
        public static string Player = "mpc-be64";   // files are not checked while it plays; the tests change it
        // ponytail: an idle MPC-BE is recognised by its bare window title; if it is set never to show the file name there, it always looks idle
        public static bool Playing { get { return Process.GetProcessesByName(Player).Any(p => { try { return !p.MainWindowTitle.StartsWith("MPC-BE"); } catch { return false; } }); } }
        static readonly HashSet<string> EXT = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".m4v", ".avi", ".m2ts", ".ts", ".mov", ".wmv", ".webm", ".mpg", ".iso" };
        // Only audio formats that can carry Atmos or DTS:X (no mp3, flac, ogg...)
        static readonly HashSet<string> AUDIO = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mka", ".m4a", ".eac3", ".ec3", ".ac3", ".ddp", ".thd", ".truehd", ".mlp", ".dts", ".dtshd", ".dtsma" };
        static readonly HashSet<string> SKIP = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$RECYCLE.BIN", "#recycle", "@eaDir", "System Volume Information" };

        public static string FindProbe(string scriptDir) { return Tools.Find("ffprobe", scriptDir); }

        public static bool IsVideo(string path) { return EXT.Contains(Path.GetExtension(path)); }

        public static readonly List<string> Missing = new List<string>();
        public static readonly List<string> Gone = new List<string>(), Later = new List<string>();   // Gone: index entries that are no longer there; Later: files still being written
        public static bool Skipped(string path) { return path.Split(Os.Sep).Any(x => SKIP.Contains(x)); }
        // The path is gone but its disk answers: moved or deleted, not a NAS that is off
        static bool IsGone(string p)
        {
            for (string d = Path.GetDirectoryName(p); d != null; d = Path.GetDirectoryName(d))
                if (Directory.Exists(d)) return !File.Exists(p) && !Directory.Exists(p);
            return false;
        }
        static bool Writing(string p)
        {
            try { using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)) return false; }
            catch (IOException) { return true; } catch { return false; }
        }
        public static bool IsMedia(string path) { return IsVideo(path) || AUDIO.Contains(Path.GetExtension(path)); }

        public static string Failed;   // last failed re-read, with the previous data still valid
        static int turn;   // changes at every scan: the previous one, if still running, notices and stops
        public static void Stop() { Interlocked.Increment(ref turn); }

        // listed gets the list as soon as the files are found, with what is already in memory, before reading the rest
        public static List<Film> Scan(string[] roots, string probe, int parallel = 6, Action<List<Film>> listed = null, bool force = false, bool delta = false)   // delta: only the places where something changed
        {
            int my = Interlocked.Increment(ref turn); Func<bool> stop = () => Cancel || my != turn;
            Done = 0; Total = 0; Fresh = 0; Failed = null; Cancel = false; Gone.Clear(); Later.Clear();
            if (delta) Missing.RemoveAll(m => roots.Any(r => Cache.Under(m, r))); else Missing.Clear();
            List<Film> films = new List<Film>();
            foreach (string r in roots)
            {
                if (stop()) break;
                try
                {
                    string root = Cache.Norm(r);
                    if (delta && Cache.Hidden(root)) continue;   // notification inside an excluded folder
                    if (File.Exists(root)) { AddFile(new FileInfo(root), films); continue; }
                    if ((delta || listed != null) && IsGone(root)) { if (my == turn) Gone.Add(r); if (Cache.FileRoots.Contains(r)) Follow(r, films); continue; }
                    if (!Directory.Exists(root)) throw new DirectoryNotFoundException(L.T("Folder not found: ", "Cartella non trovata: ") + root);
                    Directory.GetFileSystemEntries(root);   // if the folder cannot be read, fail right away
                    Collect(new DirectoryInfo(root), films, stop);
                }
                catch (Exception) { if (roots.Length == 1 && !delta) throw; if (my == turn) Missing.Add(r); }   // with more entries, go on with the others
            }
            // What is in memory shows at once, even if you cancel while bitrates are read again
            ILookup<string, string> bySize = Cache.BySize();
            foreach (Film f in films)
            {
                if (f.Key == null) continue;
                Film k = Cache.Get(f.Key);
                if (k == null && (k = Cache.Renamed(f.Key, bySize)) != null) { if (!f.IsAudio || k.Tracks.Any(t => t.Set)) Cache.Put(f.Key, k); else k = null; }   // for audio the name matters: it can tell the language, unless the user chose it
                if (k != null) f.Fill(k);
            }
            if (stop()) return films;
            if (delta) foreach (Film f in films.Where(f => f.Tracks.Count == 0 && f.Err == null && Writing(f.Probe)).ToList()) { Later.Add(f.FullPath); films.Remove(f); }
            Total = films.Count;
            if (listed != null) listed(films.Select(f => f.Copy()).ToList());
            Parallel.ForEach(films, new ParallelOptions { MaxDegreeOfParallelism = parallel }, (f, st) =>
            {
                if (stop()) { st.Stop(); return; }
                if (force || f.Tracks.Count == 0 || f.Video < 0 || (f.Hdr == null && !f.IsAudio))
                {
                    Current = f.Name;
                    f.Tracks = new List<Track>(); f.Video = 0; f.Hdr = null; f.Dv = ""; f.El = ""; f.Nits = null; f.Gaps = null; f.Seconds = 0; f.Shape = null;
                    try { Read(f, probe, force); } catch (Exception ex) { f.Err = ex.Message; }
                    if (f.Err == null && f.Seconds == 0) f.Seconds = -1;
                    if (f.Err == null && f.Key != null) Cache.Put(f.Key, f);
                    else { Film k = f.Key == null ? null : Cache.Get(f.Key); if (k != null) { if (my == turn) Failed = f.Name + ": " + f.Err; f.Fill(k); f.Err = null; f.Gaps = null; } }   // re-read failed: what was known stays, the file is checked again
                    if (my == turn && Interlocked.Increment(ref Fresh) % 10 == 0) Cache.Save();   // closing halfway does not restart from scratch
                }
                else if (f.Err == null && !f.Downloading && f.Nits == null && f.Hdr != null && f.Hdr.StartsWith("HDR10"))
                {
                    Current = f.Name;
                    try { ReadFrame(f, probe); if (f.Key != null) Cache.Put(f.Key, f); } catch { }   // the old data stays, retried next time
                }
                if (f.IsAudio) f.Shape = "";
                if ((f.Seconds == 0 || f.Shape == null) && f.Err == null && f.Probe != null && !stop())   // read by a version without the duration or the aspect ratio
                {
                    Current = f.Name; string err, xml = RunProbe(probe, "-select_streams v -show_entries format=duration:stream=" + SHAPE, f, out err);
                    if (xml != null) { try { XElement x = XDocument.Parse(xml).Root; if (f.Seconds == 0) f.Seconds = Length(x.Element("format")); XElement s = x.Descendants("stream").FirstOrDefault(Moving); if (s != null) f.Shape = ShapeOf(s); } catch { } if (f.Seconds == 0) f.Seconds = -1; if (f.Shape == null) f.Shape = ""; if (f.Key != null) Cache.Put(f.Key, f); }
                }
                if (f.Dated == null && f.Year == 0 && f.Err == null && f.Key != null && f.Probe != null && !stop()) try { f.Dated = DateIn(f.Probe, probe); if (f.Dated != null) Cache.Put(f.Key, f); } catch { }   // read by a version without the year
                // Hiding the bars changes neither date nor size, so the header is read: a few KB, once for each movie marked with bars
                bool look = false; if (!string.IsNullOrEmpty(f.Real) && !f.Downloading && f.Err == null && f.Key != null && f.Probe != null && f.Probe.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) && !stop()) lock (Headers) look = Headers.Add(f.Key);
                if (look) try { if (f.Cropped(Bars.Get(f.Probe))) Cache.Put(f.Key, f); } catch { }
                // Looks for holes and missing ends; not while a movie is playing, next time
                if (f.IsAudio) f.Gaps = "";
                else if (f.Gaps == null && !f.Downloading && f.Probe != null && !stop() && !Playing)
                {
                    Current = f.Name;
                    f.Gaps = Integrity.Check(f.Probe, stop);
                    if (f.Gaps != null && f.Err == null && f.Key != null) Cache.Put(f.Key, f);
                }
                if (my == turn) Interlocked.Increment(ref Done);
            });
            Cache.Save();
            return films;
        }
        // Single index file that is gone: if its folder has exactly one identical file, it was renamed
        static void Follow(string r, List<Film> films)
        {
            Film old = Cache.Seen.FirstOrDefault(f => f.FullPath.Equals(r, StringComparison.OrdinalIgnoreCase));
            if (old == null) return;
            try
            {
                List<FileInfo> same = new DirectoryInfo(Path.GetDirectoryName(r)).GetFiles().Where(f => f.Extension.Equals(Path.GetExtension(r), StringComparison.OrdinalIgnoreCase) && Cache.SameFile(old.Key, Cache.KeyOf(f)) && Cache.Covering(f.FullName) == null).ToList();
                if (same.Count == 1) AddFile(same[0], films);
            }
            catch { }
        }
        static void AddFile(FileInfo f, List<Film> films)
        {
            if (IsMedia(f.Name)) films.Add(new Film { IsAudio = !IsVideo(f.Name), FullPath = f.FullName, Name = f.Name, Probe = f.FullName, Size = f.Length, Key = Cache.KeyOf(f) });
        }

        static void Collect(DirectoryInfo d, List<Film> films, Func<bool> stop)
        {
            if (stop()) return;
            Current = d.FullName;
            try
            {
                DirectoryInfo stream = new DirectoryInfo(Path.Combine(d.FullName, "BDMV", "STREAM"));
                if (stream.Exists)
                {
                    FileInfo[] m = stream.GetFiles("*.m2ts");
                    Film b = new Film { FullPath = d.FullName, Name = d.Name, IsDisc = true, Size = m.Sum(x => x.Length) };
                    if (m.Length == 0) b.Err = L.T("Blu-ray with no video files", "Blu-ray senza file video"); else { FileInfo big = m.OrderByDescending(x => x.Length).First(); b.Probe = big.FullName; b.Key = Cache.KeyOf(big); }
                    films.Add(b);
                }
                foreach (FileInfo f in d.GetFiles()) AddFile(f, films);
                foreach (DirectoryInfo s in d.GetDirectories())
                    if (!s.Name.EndsWith(".mqc.part") && !s.Name.EndsWith(".mqc.old") && !SKIP.Contains(s.Name) && !Cache.Hidden(s.FullName) && !(stream.Exists && (s.Name.Equals("BDMV", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("CERTIFICATE", StringComparison.OrdinalIgnoreCase))) && (s.Attributes & FileAttributes.ReparsePoint) == 0) Collect(s, films, stop);
            }
            catch (Exception ex) { if (IsGone(d.FullName)) return; if (!stop()) Missing.Add(d.FullName); films.Add(new Film { FullPath = d.FullName, Name = d.Name, IsDisc = true, Err = L.T("Cannot read folder: ", "Cartella non leggibile: ") + ex.Message }); }
        }

        // File to decode: for a Blu-ray folder the main stream
        public static string Media(Film f)
        {
            if (f.Probe != null || !f.IsDisc) return f.Probe ?? f.FullPath;
            try { return new DirectoryInfo(Path.Combine(f.FullPath, "BDMV", "STREAM")).GetFiles("*.m2ts").OrderByDescending(x => x.Length).Select(x => x.FullName).FirstOrDefault() ?? f.FullPath; }
            catch { return f.FullPath; }
        }

        // Blu-ray with the movie in several streams: another one is at least a third of the largest
        public static bool Split(Film f)
        {
            try { long[] s = new DirectoryInfo(Path.Combine(f.FullPath, "BDMV", "STREAM")).GetFiles("*.m2ts").Select(x => x.Length).OrderByDescending(x => x).ToArray(); return s.Length > 1 && s[1] > s[0] / 3; }
            catch { return false; }
        }

        static double Length(XElement format) { double s; return format != null && double.TryParse((string)format.Attribute("duration"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out s) ? s : 0; }
        const string CROP = "crop_left,crop_top,crop_right,crop_bottom";
        // Each value is <side_datum key="..." value="..."/> (in old ffprobe versions an attribute of side_data)
        static string Datum(XElement s, string k) { return s.Descendants("side_datum").Where(d => (string)d.Attribute("key") == k).Select(d => (string)d.Attribute("value")).Concat(s.Descendants("side_data").Select(d => (string)d.Attribute(k))).FirstOrDefault(v => v != null); }
        const string SHAPE = "width,height,sample_aspect_ratio:stream_disposition=attached_pic:stream_side_data=" + CROP;
        static bool Moving(XElement s) { return !s.Elements("disposition").Any(d => (string)d.Attribute("attached_pic") == "1"); }   // not a cover
        static string ShapeOf(XElement s)
        {
            long w = (int?)s.Attribute("width") ?? 0, h = (int?)s.Attribute("height") ?? 0, a, b;
            // Bars hidden by the file (see Bars). Versions of ffprobe that do not list them put them in the shape of the pixels: same result
            int[] cut = CROP.Split(',').Select(k => { int v; return int.TryParse(Datum(s, k), out v) ? v : 0; }).ToArray(); w -= cut[0] + cut[2]; h -= cut[1] + cut[3]; if (w <= 0 || h <= 0) return "";
            string[] pixel = ((string)s.Attribute("sample_aspect_ratio") ?? "").Split(':');
            if (pixel.Length != 2 || !long.TryParse(pixel[0], out a) || !long.TryParse(pixel[1], out b) || a <= 0 || b <= 0 || a == b) return w + ":" + h;
            return Film.Simple(w * a, h * b) ?? Math.Max(1, (w * a + b / 2) / b) + ":" + h;
        }
        const string DATES = "DATE_RELEASED,DATE,YEAR";
        static string DateOf(XElement format)
        {
            if (format == null) return "";
            foreach (string k in DATES.Split(',')) foreach (XElement t in format.Descendants("tag").Where(t => k.Equals((string)t.Attribute("key"), StringComparison.OrdinalIgnoreCase))) { Match m = Regex.Match((string)t.Attribute("value") ?? "", @"(?<!\d)(18|19|20)\d\d(?!\d)"); if (m.Success) return (k == "DATE_RELEASED" ? "" : "~") + m.Value; }
            return "";
        }
        // Year in the metadata of a file, see Film.Dated; null = it cannot be read
        public static string DateIn(string path, string probe) { string err, xml = RunProbe(probe, "-show_entries format_tags=" + DATES, new Film { FullPath = path, Name = Path.GetFileName(path), Probe = path }, out err); return xml == null ? null : DateOf(XDocument.Parse(xml).Root.Element("format")); }
        public static void Read(Film f, string probe, bool measure)
        {
            if (f.Err != null) return;
            if (f.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) { f.Err = L.T("ISO disc image: mount it (double click) and scan the drive", "Immagine disco ISO: montala (doppio clic) e analizza l'unit\u00e0"); return; }
            string err, xml = RunProbe(probe, "-show_entries format=bit_rate,duration:format_tags=" + DATES + ":stream=index,id,codec_type,codec_name,profile,channels,bit_rate,color_transfer,pix_fmt,width,height,sample_aspect_ratio:stream_tags=language,title,BPS,BPS-eng:stream_disposition=comment,visual_impaired,attached_pic:stream_side_data=side_data_type,dv_profile,dv_bl_signal_compatibility_id," + CROP, f, out err);
            if (xml == null) { f.Err = err; return; }
            XElement top = XDocument.Parse(xml).Root, streams = top.Element("streams");
            int total = Kbps(top.Element("format")), video = 0, audios = 0;
            f.Seconds = Length(top.Element("format")); f.Dated = DateOf(top.Element("format"));
            Dictionary<int, string> discLang = f.IsDisc ? DiscLanguages(f.Probe) : null;
            HashSet<string> ids = new HashSet<string>(); Dictionary<string, Track> silent = new Dictionary<string, Track>();   // silent: tracks without a stated bitrate
            foreach (XElement s in streams == null ? Enumerable.Empty<XElement>() : streams.Elements("stream"))
            {
                int declared = Kbps(s), stat = 0;   // stream bitrate, and statistic written by mkvmerge
                foreach (XElement g in s.Descendants("tag")) if (((string)g.Attribute("key") ?? "").StartsWith("BPS")) { long v; if (long.TryParse((string)g.Attribute("value"), out v)) stat = (int)(v / 1000); }
                if (total > 0 && stat > total * 1.05) stat = 0;   // statistic left over from a previous file
                string type = (string)s.Attribute("codec_type");
                if (type == "video" && video == 0 && Moving(s))
                {
                    if (f.Shape == null) f.Shape = ShapeOf(s);
                    video = declared > 0 ? declared : stat;
                    if (f.Hdr == null) ReadHdr(f, probe, s, f.IsDisc && streams.Elements("stream").Any(x => (string)x.Attribute("id") == "0x1015"));
                }
                if (type != "audio") continue;
                int nth = audios++;
                Track t = new Track { Codec = (string)s.Attribute("codec_name") ?? "?", Profile = (string)s.Attribute("profile") ?? "", Ch = (int?)s.Attribute("channels") ?? 0, Stream = nth };
                t.Kbps = t.Lossless ? (stat > 0 ? stat : declared) : (declared > 0 ? declared : stat);
                string id = (string)s.Attribute("id");
                if (f.IsDisc && id != null && !ids.Add(id)) continue;   // AC3 core inside the same TrueHD track
                string lang = "";
                foreach (XElement g in s.Descendants("tag"))
                {
                    if ((string)g.Attribute("key") == "language") lang = (string)g.Attribute("value") ?? "";
                    if ((string)g.Attribute("key") == "title") t.Title = (string)g.Attribute("value") ?? "";
                }
                if (discLang != null && id != null && id.StartsWith("0x")) { string l; t.Pid = Convert.ToInt32(id, 16); if (discLang.TryGetValue(t.Pid, out l)) lang = l; }
                t.Lang = Norm(lang);
                if (t.Lang == "") { t.Lang = GuessLang(t.Title); t.Guessed = t.Lang != ""; }
                if (t.Lang == "" && f.IsAudio) { t.Lang = GuessName(f.Name); t.Guessed = t.Lang != ""; }   // Film.rus.eac3
                XElement disp = s.Element("disposition");
                t.Extra = (disp != null && disp.Attributes().Any(a => a.Value == "1"))
                    || Regex.IsMatch(t.Title, @"comment|audio ?descri|descriptive|\u043a\u043e\u043c\u043c\u0435\u043d\u0442\u0430\u0440", RegexOptions.IgnoreCase);
                f.Tracks.Add(t);
                if (t.Kbps == 0) silent[(string)s.Attribute("index") ?? ""] = t;
            }
            if (measure && silent.Count > 0) Measure(f, probe, silent, (string)top.Element("format").Attribute("duration"));
            if (f.Tracks.Count == 0) f.Err = L.T("No audio track found", "Nessuna traccia audio trovata");
            if (f.IsAudio) return;
            if (f.Hdr == null) f.Hdr = "";   // no video stream
            if (f.Shape == null) f.Shape = "";
            f.VideoEst = video == 0 && total > 0;
            f.Video = f.VideoEst ? Math.Max(0, total - f.Tracks.Sum(t => t.Kbps)) : video;
        }
        // Unstated bitrates: audio packets are weighed at 8 points of 2 seconds (files under a minute in full)
        static void Measure(Film f, string probe, Dictionary<string, Track> silent, string duration)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            double len; if (!double.TryParse(duration, System.Globalization.NumberStyles.Float, inv, out len)) len = 0;
            string points = len <= 0 ? "-read_intervals %+20 " : len < 60 ? "" : "-read_intervals " + string.Join(",", Enumerable.Range(0, 8).Select(i => (len * (i + 0.5) / 8).ToString("0.0", inv) + "%+2").ToArray()) + " ";
            string err, xml = RunProbe(probe, "-select_streams a " + points + "-show_entries packet=stream_index,pts_time,size", f, out err);
            if (xml == null) return;   // stays without bitrate
            Dictionary<string, double[]> sum = new Dictionary<string, double[]>();   // time and size of the previous packet, summed seconds and bytes
            foreach (XElement p in XDocument.Parse(xml).Descendants("packet"))
            {
                string i = (string)p.Attribute("stream_index") ?? ""; double at, size;
                if (!silent.ContainsKey(i) || !double.TryParse((string)p.Attribute("pts_time"), System.Globalization.NumberStyles.Float, inv, out at) || !double.TryParse((string)p.Attribute("size"), System.Globalization.NumberStyles.Float, inv, out size)) continue;
                double[] a; if (!sum.TryGetValue(i, out a)) sum[i] = a = new double[] { double.MaxValue, 0, 0, 0 };
                if (at >= a[0] && at - a[0] < 1) { a[2] += at - a[0]; a[3] += a[1]; }   // more than a second is a jump between two points
                a[0] = at; a[1] = size;
            }
            foreach (KeyValuePair<string, double[]> e in sum) if (e.Value[2] > 0.5) { silent[e.Key].Kbps = (int)Math.Round(e.Value[3] * 8 / e.Value[2] / 1000); silent[e.Key].Measured = true; }
        }

        public static string RunProbe(string probe, string args, Film f, out string err)
        {
            ProcessStartInfo si = new ProcessStartInfo(probe, "-v error " + args + " -of xml " + Os.Quote(f.Probe));
            si.UseShellExecute = false; si.CreateNoWindow = true; si.RedirectStandardOutput = true; si.RedirectStandardError = true;
            si.StandardOutputEncoding = Encoding.UTF8; si.StandardErrorEncoding = Encoding.UTF8;
            using (Process p = Process.Start(si))
            {
                Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(90000)) { try { p.Kill(); } catch { } err = L.T("Reading too slow (over 90 seconds)", "Lettura troppo lenta (oltre 90 secondi)"); return null; }
                string xml = o.Result; err = e.Result.Trim();
                if (p.ExitCode == 0) return xml;
                err = err == "" ? L.T("ffprobe: error ", "ffprobe: errore ") + p.ExitCode : err.Contains("Invalid data") ? L.T("Damaged or incomplete file", "File danneggiato o incompleto") : err.Split('\n').Last().Trim().Replace(f.Probe + ": ", "");
                return null;
            }
        }

        // discDv: on 4K Blu-rays Dolby Vision (profile 7) is a second video stream, number 0x1015
        static void ReadHdr(Film f, string probe, XElement s, bool discDv)
        {
            string tr = (string)s.Attribute("color_transfer") ?? "", dv = discDv ? "7" : "", compat = discDv ? "6" : "";
            Func<string, string> datum = k => Datum(s, k);
            string profile = datum("dv_profile");
            if (profile != null) { dv = profile; compat = datum("dv_bl_signal_compatibility_id") ?? ""; if (dv == "8" && compat != "" && compat != "0" || dv == "10" && compat != "") dv += "." + compat; }
            string hdr = tr == "smpte2084" ? "HDR10" : tr == "arib-std-b67" ? "HLG" : dv != "" && compat == "0" ? "" : dv == "7" || compat == "1" || compat == "6" ? "HDR10" : compat == "4" ? "HLG" : "SDR";
            f.Hdr = hdr; f.Dv = dv;
            // HDR10+ (and Dolby Vision not declared by the file) shows only in the first frame
            if (hdr == "HDR10" || (hdr == "SDR" && dv == "" && !tr.StartsWith("bt") && ((string)s.Attribute("pix_fmt") ?? "").Contains("10"))) ReadFrame(f, probe);
        }
        // First frame: HDR10+, undeclared Dolby Vision, brightness and FEL/MEL. If it cannot be read nothing changes
        static void ReadFrame(Film f, string probe)
        {
            string xml = Frame(f, probe, "v:0"), hdr = f.Hdr, dv = f.Dv;
            if (xml.Contains("color_transfer=\"smpte2084")) hdr = "HDR10"; else if (xml.Contains("color_transfer=\"arib-std-b67")) hdr = "HLG";   // sometimes the frame says it and the file does not
            if (f.Hdr == "HDR10+") hdr = "HDR10+";
            if (hdr == "HDR10" && xml.Contains("HDR10+")) hdr = "HDR10+";
            if (dv == "" && xml.Contains("Dolby Vision RPU")) { if (hdr == "SDR") hdr = ""; dv = Undeclared(xml, hdr); }
            // On Blu-rays Dolby Vision 7 is in the second video stream
            string second = f.IsDisc && dv == "7" ? Frame(f, probe, "i:0x1015") : null, light = Light(xml);
            f.El = dv.StartsWith("7") ? Layer(second ?? xml) : "";
            f.Nits = light == "" && second != null ? Light(second) : light;
            f.Hdr = hdr; f.Dv = dv;
        }
        // Dolby Vision profile worked out from the data in the pictures, when the file does not declare it: "8.1 ?", or "?" if unknown
        public static string Undeclared(string xml, string hdr)
        {
            string rpu = Data(xml, "vdr_rpu_profile").FirstOrDefault();
            if (rpu == "0") return Data(xml, "bl_video_full_range_flag").FirstOrDefault() == "1" ? "5 ?" : "?";
            if (rpu != "1") return "?";
            if (Data(xml, "nlq_method_idc").Any(v => v != "-1")) return "7 ?";   // it uses a second layer
            return (hdr == "HLG" ? "8.4" : hdr == "" ? "8" : "8.1") + " ?";
        }
        static string Frame(Film f, string probe, string stream)
        {
            string err, xml = RunProbe(probe, "-select_streams " + stream + " -read_intervals %+#1 -show_entries frame=color_transfer:frame_side_data", f, out err);
            if (xml == null) throw new IOException(err);
            return xml;
        }
        // A value is <side_datum key="..." value="..."/>, <component_entry .../> in Dolby Vision (or an attribute, in old ffprobe versions)
        static List<string> Data(string xml, string key)
        {
            return XDocument.Parse(xml).Descendants().SelectMany(e => new string[] { (string)e.Attribute("key") == key ? (string)e.Attribute("value") : null, (string)e.Attribute(key) })
                .Where(v => v != null).ToList();
        }
        // FEL or MEL: MEL if the second layer adds nothing in any component
        public static string Layer(string xml)
        {
            List<string> offset = Data(xml, "nlq_offset"), max = Data(xml, "vdr_in_max"), slope = Data(xml, "linear_deadzone_slope");
            if (offset.Count == 0 || max.Count == 0 || slope.Count == 0) return "";
            return offset.All(v => v == "0") && max.All(v => v == "8388608") && slope.All(v => v == "0") ? "MEL" : "FEL";
        }
        // "peak/highest average/master" in whole nits, "" if the file states nothing
        public static string Light(string xml)
        {
            Func<string, int> nits = key =>
            {
                string[] x = (Data(xml, key).FirstOrDefault() ?? "0").Split('/'); double a, b = 1;
                System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
                if (!double.TryParse(x[0], System.Globalization.NumberStyles.Float, inv, out a) || (x.Length > 1 && (!double.TryParse(x[1], System.Globalization.NumberStyles.Float, inv, out b) || b == 0))) return 0;
                return (int)Math.Round(a / b);
            };
            int peak = nits("max_content"), average = nits("max_average"), master = nits("max_luminance");
            return peak == 0 && average == 0 && master == 0 ? "" : peak + "/" + average + "/" + master;
        }
        static int Kbps(XElement e) { long v; return e != null && long.TryParse((string)e.Attribute("bit_rate"), out v) ? (int)(v / 1000) : 0; }

        static readonly Dictionary<string, string> TWIN = "fre:fra ger:deu cze:ces chi:zho dut:nld gre:ell rum:ron slo:slk per:fas alb:sqi arm:hye baq:eus geo:kat ice:isl mac:mkd may:msa wel:cym".Split(' ').ToDictionary(x => x.Split(':')[0], x => x.Split(':')[1]);
        public static string Norm(string l)
        {
            l = l.Trim().ToLowerInvariant().Split('-')[0]; string same;
            if (TWIN.TryGetValue(l, out same)) return same;
            switch (l) { case "it": return "ita"; case "en": return "eng"; case "ru": return "rus"; case "und": case "unk": case "mis": return ""; default: return l; }
        }
        static string GuessLang(string title)
        {
            if (Regex.IsMatch(title, @"\bita(l|\b)", RegexOptions.IgnoreCase)) return "ita";
            if (Regex.IsMatch(title, @"\brus(s|\b)|\u0440\u0443\u0441|\u0434\u0443\u0431\u043b", RegexOptions.IgnoreCase)) return "rus";
            if (Regex.IsMatch(title, @"\beng(l|\b)|\u0430\u043d\u0433\u043b", RegexOptions.IgnoreCase)) return "eng";
            return "";
        }

        static string GuessName(string name)
        {
            Match m = Regex.Match(name, @"(?<![a-z])(ita|eng|rus)(lian|liano|lish|sian)?(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);   // the last tag wins
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
        }

        // On Blu-rays the language is not in the .m2ts file but in the .clpi with the same number
        static Dictionary<int, string> DiscLanguages(string m2ts)
        {
            Dictionary<int, string> r = new Dictionary<int, string>();
            try
            {
                string bdmv = Path.GetDirectoryName(Path.GetDirectoryName(m2ts));
                byte[] b = File.ReadAllBytes(Path.Combine(bdmv, "CLIPINF", Path.GetFileNameWithoutExtension(m2ts) + ".clpi"));
                int p = (b[12] << 24) | (b[13] << 16) | (b[14] << 8) | b[15];
                int progs = b[p + 5]; p += 6;
                for (int k = 0; k < progs; k++)
                {
                    int n = b[p + 6]; p += 8;
                    for (int i = 0; i < n; i++)
                    {
                        int pid = (b[p] << 8) | b[p + 1], len = b[p + 2], type = b[p + 3];
                        if ((type >= 0x80 && type <= 0x86) || type == 0xA1 || type == 0xA2) r[pid] = Encoding.ASCII.GetString(b, p + 5, 3);
                        p += 3 + len;
                    }
                }
            }
            catch { }   // without a readable .clpi the language stays "not stated"
            return r;
        }

        // One value per column, so a spreadsheet can sort and filter. Excel would turn 16:9 into a time and 5.1 or 8.1, in some languages, into a date: hence 16x9, "5.1 ch", "DV 8.1"
        public static void WriteCsv(string file, IEnumerable<Film> films)
        {
            List<KeyValuePair<string, Func<Film, string>>> columns = new List<KeyValuePair<string, Func<Film, string>>>();
            Action<string, Func<Film, string>> add = (title, value) => columns.Add(new KeyValuePair<string, Func<Film, string>>(title, value));
            Action<string, Func<Film, string>> video = (title, value) => add(title, f => f.IsAudio || f.Err != null ? "" : value(f));
            Func<double, string> number = n => n > 0 ? n.ToString("0.00") : ""; Func<string, string> size = s => s == null ? "" : new Film { Shape = s }.RatioLabel.Split('(').Last().TrimEnd(')').Replace(':', 'x');
            Func<Film, string> real = f => f.BarsUnknown ? null : string.IsNullOrEmpty(f.Real) || f.Changes != "" ? f.Shape : f.Real;   // null: black bars not checked. A changing format cannot be cut: it stays as the file is
            add(L.T("Movie", "Film"), f => f.Name); add(L.T("Year", "Anno"), f => f.Year > 0 ? f.Year.ToString() : ""); add(L.T("Type", "Tipo"), f => f.Kind); add("GB", f => (f.Size / 1073741824.0).ToString("0.0"));
            add(L.T("Duration", "Durata"), f => f.Seconds > 0 ? TimeSpan.FromSeconds(f.Seconds).ToString(@"h\:mm\:ss") : "");
            video("Video Mbps", f => f.Video > 0 ? (f.Video / 1000.0).ToString("0.0") : ""); video("HDR", f => f.Hdr);
            video("Dolby Vision", f => f.Dv == "" ? "" : "DV " + f.Dv); video(L.T("Dolby Vision layer", "Livello Dolby Vision"), f => f.El); video(L.T("Peak nit", "Picco nit"), f => f.PeakNits > 0 ? f.PeakNits.ToString() : "");
            video("Aspect ratio", f => number(f.Ratio)); video(L.T("Format", "Formato"), f => f.Ratio > 0 ? size(f.Shape) : "");
            video(L.T("Black bars", "Bande nere"), f => f.BarsUnknown ? "?" : string.IsNullOrEmpty(f.Real) ? "no" : L.T("yes", "s\u00ec"));
            video(L.T("Real aspect ratio", "Aspect ratio vero"), f => number(new Film { Shape = real(f) }.Ratio)); video(L.T("Real format", "Formato vero"), f => f.Ratio > 0 ? size(real(f)) : ""); video(L.T("Variable aspect ratio", "Aspect ratio variabile"), f => f.Ratio == 0 ? "" : f.Mostly == null && f.Ratio < 2 ? "?" : string.IsNullOrEmpty(f.Mostly) ? "no" : f.Changes); video("IMAX", f => f.Imax);
            add(L.T("Audio tracks", "Tracce audio"), f => f.Tracks.Count == 0 ? "" : f.Tracks.Count.ToString());
            foreach (string[] l in new string[][] { new string[] { "ita", L.T("Italian", "Italiano") }, new string[] { "eng", L.T("English", "Inglese") }, new string[] { "rus", L.T("Russian", "Russo") } })
            {
                string code = l[0]; Action<string, Func<Track, string>> track = (title, value) => add(title, f => { Track t = f.Best(code); return t == null ? "" : value(t); });
                track(l[1], t => t.Format + (t.Guessed ? " ?" : "")); track(l[1] + L.T(", channels", ", canali"), t => t.Layout.Contains(".") ? t.Layout + " ch" : t.Layout);
                track(l[1] + ", kbps", t => t.Kbps > 0 ? t.Kbps.ToString() : ""); track(l[1] + L.T(", quality", ", qualit\u00e0"), t => t.Quality);
            }
            add(L.T("Other languages", "Altre lingue"), f => f.Others);
            add(L.T("Speaker test: score", "Prova impianto: punteggio"), f => string.IsNullOrEmpty(f.Scenes) ? "" : Speakers.Points(f.Scenes).ToString());
            add(L.T("Speaker test: best moment", "Prova impianto: momento migliore"), f => { Speakers.Scene p = Speakers.Peak(f.Scenes); return p == null ? "" : p.Percent.ToString(); });
            add(L.T("Speaker test: best moment, start", "Prova impianto: momento migliore, inizio"), f => { Speakers.Scene p = Speakers.Peak(f.Scenes); return p == null ? "" : TimeSpan.FromSeconds(p.Start).ToString(@"h\:mm\:ss"); });
            foreach (char z in "hbsrm") { char zone = z; add(L.T("Speaker test: ", "Prova impianto: ") + Speakers.ZoneName(zone).ToLower(), f => string.IsNullOrEmpty(f.Scenes) ? "" : Speakers.Rating(f.Scenes, zone)); }
            add(L.T("Lists", "Elenchi"), f => string.Join(" + ", Group.All.Where(g => (g.Section != null || g == Group.Demos) && g.Match(f)).Select(g => g.Name).ToArray()));
            add(L.T("Missing %", "Manca %"), f => string.IsNullOrEmpty(f.Gaps) ? "" : Integrity.Percent(f.Gaps).ToString()); add(L.T("Error", "Errore"), f => f.Err); add(L.T("Path", "Percorso"), f => f.FullPath);
            Func<IEnumerable<string>, string> line = values => string.Join(";", values.Select(s => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"").ToArray()) + "\r\n";
            File.WriteAllText(file, line(columns.Select(c => c.Key)) + string.Concat(films.Select(f => line(columns.Select(c => c.Value(f)))).ToArray()), new UTF8Encoding(true));
        }
    }

    public static class Integrity
    {
        const int BLOCK = 65536, SAMPLES = 64, CELLS = 50;
        public static int Percent(string map) { return map.Count(c => c != '#') * 100 / CELLS; }

        // Map of the file: '#' data, '.' zeros, 'x' missing at the end. "" = nothing wrong, null = not checked
        public static string Check(string path, Func<bool> stop, long smallest = 20L << 20)
        {
            try
            {
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BLOCK, FileOptions.RandomAccess))
                {
                    long len = f.Length;
                    if (len < smallest || len < BLOCK) return "";
                    byte[] buffer = new byte[BLOCK];
                    Func<long, bool> empty = at =>
                    {
                        if (at < 0 || at + BLOCK > len) return false;
                        f.Position = at; int n = 0, k;
                        while (n < BLOCK && (k = f.Read(buffer, n, BLOCK - n)) > 0) n += k;
                        if (n < BLOCK) throw new IOException();
                        return buffer.All(b => b == 0);
                    };
                    long[] where = Enumerable.Range(0, SAMPLES).Select(i => (len - BLOCK) * i / (SAMPLES - 1)).ToArray();
                    bool[] hole = new bool[SAMPLES];
                    for (int i = 0; i < SAMPLES; i++) { if (stop != null && stop()) return null; hole[i] = empty(where[i]); }
                    long declared = Declared(f, len, Path.GetExtension(path).ToLowerInvariant()), whole = Math.Max(len, declared);
                    char[] map = new string('#', CELLS).ToCharArray();
                    for (int i = 0; i < SAMPLES; i++)
                        // one stray block of zeros is not a hole
                        if (hole[i] && ((i > 0 && hole[i - 1]) || (i < SAMPLES - 1 && hole[i + 1]) || empty(where[i] - (1 << 20)) || empty(where[i] + (1 << 20))))
                            map[(where[i] + BLOCK / 2) * CELLS / whole] = '.';
                    if (declared > len)
                    {
                        for (int c = 0; c < CELLS; c++) if ((c * 2 + 1) * whole / (CELLS * 2) >= len) map[c] = 'x';
                        map[CELLS - 1] = 'x';
                    }
                    string result = new string(map);
                    return Percent(result) == 0 ? "" : result;
                }
            }
            catch { return null; }
        }

        // Length the container says the file has, 0 = unknown
        static long Declared(Stream f, long len, string ext)
        {
            try
            {
                f.Position = 0;
                if (ext == ".mkv" || ext == ".webm")
                {
                    for (int i = 0; i < 8; i++)
                    {
                        long id = Vint(f, true), size = Vint(f, false);
                        if (i == 0 && id != 0x1A45DFA3) return 0;
                        if (id == 0x18538067) return size < 0 ? 0 : f.Position + size;   // Segment
                        if (size < 0) return 0;
                        f.Position += size;
                    }
                }
                else if (ext == ".mp4" || ext == ".m4v" || ext == ".mov")
                {
                    byte[] h = new byte[8];
                    for (long pos = 0; pos + 8 <= len; )
                    {
                        f.Position = pos;
                        if (f.Read(h, 0, 8) != 8) return 0;
                        long size = Big(h, 0, 4);
                        // trailing garbage is not a box
                        if (!"ftyp moov mdat moof free skip wide meta mfra uuid styp sidx pdin udta junk pnot".Split(' ').Contains(Encoding.ASCII.GetString(h, 4, 4))) return 0;
                        if (size == 1) { if (f.Read(h, 0, 8) != 8) return 0; size = Big(h, 0, 8); }
                        if (size < 8) return 0;
                        if (pos + size > len) return pos + size;
                        pos += size;
                    }
                }
            }
            catch { }
            return 0;
        }
        static long Big(byte[] b, int at, int n) { long v = 0; for (int i = 0; i < n; i++) v = v << 8 | b[at + i]; return v; }
        // EBML variable length number; -1 = unknown size (all ones)
        static long Vint(Stream f, bool keepMarker)
        {
            int first = f.ReadByte(), n = 1, mask = 0x80;
            if (first <= 0) throw new IOException();
            while ((first & mask) == 0) { mask >>= 1; n++; }
            long v = keepMarker ? first : first & (mask - 1);
            bool ones = (first & (mask - 1)) == mask - 1;
            for (int i = 1; i < n; i++) { int b = f.ReadByte(); if (b < 0) throw new IOException(); v = v << 8 | (uint)b; ones &= b == 255; }
            return !keepMarker && ones ? -1 : v;
        }
    }

    public static class Tools
    {
        // Next to the program, in the index folder, in PATH
        public static string Find(string name, string near)
        {
            foreach (string d in new string[] { near, Cache.Dir }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)))
            {
                try { string p = Path.Combine(d.Trim().Trim('"'), Os.Win ? name + ".exe" : name); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }
        public static string MissingText(string tool, string what)
        {
            return string.Format(L.T("{0}, which {1}, is missing.\n\nInstall it from a terminal with:\n{2}\n\nor copy {3} into the Movie quality checker folder, then reopen the program.", "Manca {0}, che {1}.\n\nInstallalo da un terminale con:\n{2}\n\noppure copia {3} nella cartella di Movie quality checker, poi riapri il programma."),
                tool, what, Os.Win ? "winget install Gyan.FFmpeg" : "sudo apt install ffmpeg", Os.Win ? tool + ".exe" : tool);
        }
#if !LINUX
        const string TRUEHDD = "https://github.com/truehdd/truehdd/releases/download/0.8.0/truehdd-0.8.0-x86_64-pc-windows-msvc.zip";
        const string TRUEHDD_SHA256 = "07ff8107ea7c7ebada13665cd01f13a9ae163e8e57fc36be56c25bb52451b404";
        public static string DownloadTrueHdd()
        {
            string zip = Path.GetTempFileName();
            try
            {
                Updater.Download(TRUEHDD, zip);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (FileStream s = File.OpenRead(zip))
                    if (BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant() != TRUEHDD_SHA256) throw new IOException(L.T("the downloaded file is not the expected one", "il file scaricato non \u00e8 quello atteso"));
                Directory.CreateDirectory(Cache.Dir);
                using (ZipArchive z = ZipFile.OpenRead(zip))
                    foreach (string name in new string[] { "LICENSE", "NOTICE", "truehdd.exe" }) z.Entries.First(e => e.Name == name).ExtractToFile(Path.Combine(Cache.Dir, name), true);
                return Path.Combine(Cache.Dir, "truehdd.exe");
            }
            finally { File.Delete(zip); }
        }
#endif
    }

    // Finds the scenes of a movie that use the height, rear and side speakers
    public static class Speakers
    {
        // percent of the movie in which a zone is used, for ratings 2, 3, 4 and 5
        public static double[] THRESHOLDS = { 2, 8, 16, 30 };
        public static long MinFree = 10L << 30;   // free space needed to split a TrueHD track
        internal const string PREFIX = "MovieQualityChecker-";

        // Sound per second: energy of each zone; Up, Back (the part of Up behind the listener) Moved (sounds that travel around the listener) and All only when the height is known
        public class Sound { public double[] Front, Sides, Rear, Up, Back, All, Moved; public string Note = ""; }
        // The levels of every second are kept (about 150 KB for a movie), so that a new score does not need the movie again
        // ponytail: never deleted, clean them when a movie leaves the index if they take too much space
        static string Kept(string key, int stream)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create()) return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Cache.FILE)), "sound", BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key + "|" + stream))).Replace("-", "") + ".gz");
        }
        public static void Keep(string key, int stream, Sound s)
        {
            if (s.Note != "") return;   // something was not measured
            string file = Kept(key, stream); Directory.CreateDirectory(Path.GetDirectoryName(file));
            using (BinaryWriter w = new BinaryWriter(new System.IO.Compression.GZipStream(File.Create(file + ".part"), System.IO.Compression.CompressionMode.Compress)))
            {
                w.Write(1); w.Write(s.Front.Length);
                foreach (double[] a in new double[][] { s.Front, s.Sides, s.Rear, s.Up, s.Back, s.All, s.Moved }) { w.Write(a != null); if (a != null) foreach (double x in a) w.Write((float)x); }
            }
            File.Delete(file); File.Move(file + ".part", file);
        }
        public static Sound Reload(string key, int stream)
        {
            try
            {
                using (BinaryReader r = new BinaryReader(new System.IO.Compression.GZipStream(File.OpenRead(Kept(key, stream)), System.IO.Compression.CompressionMode.Decompress)))
                {
                    if (r.ReadInt32() != 1) return null;
                    int n = r.ReadInt32(); Func<double[]> next = () => { if (!r.ReadBoolean()) return null; double[] a = new double[n]; for (int i = 0; i < n; i++) a[i] = r.ReadSingle(); return a; };
                    return new Sound { Front = next(), Sides = next(), Rear = next(), Up = next(), Back = next(), All = next(), Moved = next() };
                }
            }
            catch { return null; }   // none, or damaged: measured again
        }
        public class Scene { public char Zone; public int Start, Percent, Length; public double Score; }

        public static Track Pick(IEnumerable<Track> tracks)
        {
            return tracks.Where(t => !t.Extra && t.Ch >= 6).OrderByDescending(t => t.Atmos && t.Codec == "truehd").ThenByDescending(t => t.Is3D).ThenByDescending(t => t.Ch).ThenByDescending(t => t.Lang == L.T("eng", "ita")).ThenByDescending(t => t.Rank).FirstOrDefault();
        }

        static double Db(double e) { return e > 0 ? 10 * Math.Log10(e) : -200; }

        // Result as "h4 b2 r3 s5|h1911:44 r2002:31": ratings, then zone, start second and percent of each scene. h height, b rear height, r rear, s sides, m movement. p735-310:200: best moments, with their length in seconds and a score instead of the percent
        public static string Rate(double[] front, double[] sides, double[] rear, double[] up, double[] back, double[] all, double[] moved = null)
        {
            int n = front.Length;
            double[] total = Enumerable.Range(0, n).Select(i => front[i] + (sides == null ? 0 : sides[i]) + (rear == null ? 0 : rear[i])).ToArray();
            var zones = new List<Tuple<char, double[], double[]>>();
            bool height = up != null && all.Any(a => a > 0);
            if (height) { zones.Add(Tuple.Create('h', up, all)); zones.Add(Tuple.Create('b', back, all)); }
            if (rear != null) zones.Add(Tuple.Create('r', rear, total));
            if (sides != null) zones.Add(Tuple.Create('s', sides, total));
            if (moved != null) zones.Add(Tuple.Create('m', moved, height ? all : total));
            double[] sum3 = new double[n + 1];   // running total of the strength of every second
            List<string> ratings = new List<string>(); List<Scene> found = new List<Scene>();
            foreach (var z in zones)
            {
                double[] e = z.Item2, of = z.Item3;
                int heard = 0, active = 0;
                for (int i = 0; i < n; i++)
                {
                    if (Db(total[i]) <= -60 || of[i] <= 0) continue;
                    heard++; if (e[i] / of[i] >= 0.10 && Db(e[i]) > -50) active++;
                }
                double pct = heard == 0 ? 0 : 100.0 * active / heard;
                ratings.Add(z.Item1.ToString() + (1 + THRESHOLDS.Count(x => pct >= x)));
                if (z.Item1 != 'b') for (int i = 0; i < n; i++) if (of[i] > 0) sum3[i + 1] += Weight(z.Item1) * Math.Min(1, e[i] / of[i]) * Math.Max(0, Math.Min(1, (Db(e[i]) + 55) / 25));
                for (int start = 0; start == 0 || start + 10 <= n; start += 5)
                {
                    double score = 0, zone = 0, sum = 0;
                    for (int i = start; i < Math.Min(n, start + 10); i++)
                    {
                        if (of[i] <= 0) continue;
                        score += e[i] / of[i] * Math.Max(0, Math.Min(1, (Db(e[i]) + 55) / 25));
                        zone += e[i]; sum += of[i];
                    }
                    if (score / 10 >= 0.05 && zone / sum >= 0.01) found.Add(new Scene { Zone = z.Item1, Start = start, Score = score / 10, Percent = (int)Math.Round(100 * zone / sum) });
                }
            }
            for (int i = 0; i < n; i++) sum3[i + 1] += sum3[i];
            // best moments: where a whole minute is well above the average of this movie (tried on Ready Player One: the opening and the race). Minutes that touch are one moment
            int len = Math.Min(n, 60); double[] minute = Enumerable.Range(0, (n - len) / 5 + 1).Select(i => (sum3[i * 5 + len] - sum3[i * 5]) / len).ToArray();
            double mean = sum3[n] / n, limit = Math.Min(minute.Max(), mean + Math.Sqrt(minute.Average(m => (m - mean) * (m - mean))));
            List<Scene> peaks = new List<Scene>();
            for (int i = 0; i < minute.Length; i++)
            {
                if (minute[i] < limit) continue;
                Scene last = peaks.LastOrDefault(); int start = i * 5;
                if (last == null || start > last.Start + last.Length) peaks.Add(last = new Scene { Zone = 'p', Start = start });
                last.Length = start + len - last.Start; last.Score = Math.Max(last.Score, minute[i]);
            }
            // how many scenes of each zone, and at least a minute between two of the same zone
            Dictionary<char, int> left = new Dictionary<char, int>();
            if (height) { left['h'] = left['b'] = 4; left['r'] = 3; left['s'] = rear != null ? 3 : 6; }
            else { left['r'] = 5; left['s'] = rear != null ? 5 : 10; }
            left['m'] = 4;
            List<Scene> chosen = new List<Scene>();
            foreach (Scene s in found.OrderByDescending(x => x.Score))
                if (left[s.Zone] > 0 && chosen.All(c => c.Zone != s.Zone || Math.Abs(c.Start - s.Start) >= 60)) { chosen.Add(s); left[s.Zone]--; }
            foreach (Scene p in peaks.OrderByDescending(p => p.Score).Take(10)) { p.Percent = (int)Math.Round(500 * p.Score); chosen.Add(p); }
            return string.Join(" ", ratings.ToArray()) + "|" + string.Join(" ", chosen.OrderBy(s => "hbrsmp".IndexOf(s.Zone)).ThenByDescending(s => s.Score).Select(s => s.Zone.ToString() + s.Start + (s.Length > 0 ? "-" + s.Length : "") + ":" + s.Percent).ToArray());
        }

        static IEnumerable<Match> Ratings(string result) { return Regex.Matches((result ?? "").Split('|')[0], @"\b([hbrsm])([1-5])\b").Cast<Match>(); }
        public static List<Scene> Scenes(string result)
        {
            return Regex.Matches((result ?? "").Split('|').Last(), @"([hbrsmp])(\d+)(?:-(\d+))?:(\d+)").Cast<Match>().Select(m => new Scene { Zone = m.Groups[1].Value[0], Start = int.Parse(m.Groups[2].Value), Length = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0, Percent = int.Parse(m.Groups[4].Value) }).ToList();
        }
        public static string ZoneName(char z) { return z == 'h' ? L.T("Height", "Alto") : z == 'b' ? L.T("Rear height", "Alto dietro") : z == 'r' ? L.T("Rear", "Dietro") : z == 'm' ? L.T("Movement", "Movimento") : z == 'p' ? L.T("Best moment", "Momento migliore") : L.T("Sides", "Lati"); }
        // false if something was not measured: results of older versions, or height skipped for a missing program or little space
        public static bool Complete(string result) { return !string.IsNullOrEmpty(result) && !Regex.IsMatch(result, @" n[td]\|") && (!result.StartsWith("h") || Rating(result, 'm') != null) && Peak(result) != null; }
        // The best moment to test the speakers, null if never looked for. Its Percent is the score of its best minute
        public static Scene Peak(string result) { return Scenes(result).FirstOrDefault(s => s.Zone == 'p'); }
        static int Weight(char zone) { return zone == 'h' || zone == 'm' ? 2 : 1; }
        public static string Rating(string result, char zone) { return Ratings(result).Where(m => m.Groups[1].Value[0] == zone).Select(m => m.Groups[2].Value).FirstOrDefault(); }
        public static string Summary(string result) { return string.Join("  ", Ratings(result).Select(m => ZoneName(m.Groups[1].Value[0]) + " " + m.Groups[2].Value).ToArray()); }
        // Score to sort by, no fixed maximum: for each zone, how much of the movie uses it (1 to 5) times the average percent of its three best scenes; height and movement count double.
        // Rear height is left out: it is already part of the height, and older results do not have it
        public static int Points(string result)
        {
            List<Scene> scenes = Scenes(result);
            return (int)Math.Round(Ratings(result).Where(m => m.Groups[1].Value != "b").Sum(m =>
            {
                char zone = m.Groups[1].Value[0];
                return Weight(zone) * int.Parse(m.Groups[2].Value) * scenes.Where(x => x.Zone == zone).Select(x => x.Percent).OrderByDescending(p => p).Take(3).Sum() / 3.0;
            }));
        }

        // ---- reading the sound with ffmpeg and truehdd
        public static volatile bool Paused;   // all the movies being measured
        // One movie being measured: each can be stopped on its own
        public sealed class Job
        {
            public volatile bool Cancel; readonly List<Process> children = new List<Process>();
            // Paused: nobody reads what ffmpeg writes, so it stops by itself within a few seconds of sound
            public void Hold() { while (Paused && !Cancel) Thread.Sleep(100); }
            public void Add(Process p) { lock (children) children.Add(p); }
            public void Remove(Process p) { lock (children) children.Remove(p); }
            public void Stop() { Cancel = true; lock (children) foreach (Process p in children) try { p.Kill(); } catch { } }
        }
        static int Run(Job job, string exe, string args, Action<string> line, out string error)
        {
            job.Hold(); if (job.Cancel) throw new OperationCanceledException();
            ProcessStartInfo si = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            string last = "";
            using (Process p = new Process { StartInfo = si })
            {
                p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) last = e.Data; };
                p.Start();
                job.Add(p);
                try
                {
                    try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    if (job.Cancel) try { p.Kill(); } catch { }
                    p.BeginErrorReadLine();
                    string l; while ((l = p.StandardOutput.ReadLine()) != null) { job.Hold(); if (line != null) line(l); }
                    p.WaitForExit();
                    if (job.Cancel) throw new OperationCanceledException();
                    error = last;
                    return p.ExitCode;
                }
                finally
                {
                    job.Remove(p);
                    try { if (!p.HasExited) p.Kill(); } catch { }
                }
            }
        }

        // Energy of every channel, one array for each second
        static List<double[]> Levels(Job job, string ffmpeg, string file, int stream, string more, Action<double> at)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            List<double[]> seconds = new List<double[]>(); List<double> now = new List<double>();
            Action flush = () => { if (now.Count > 0) seconds.Add(now.ToArray()); now.Clear(); };
            string error;
            int code = Run(job, ffmpeg, "-v error -nostdin -i " + Os.Quote(file) + " -map 0:a:" + stream + " -af aresample=48000,asetnsamples=48000,astats=metadata=1:reset=1:measure_overall=none:measure_perchannel=RMS_level,ametadata=print:file=- -f null -" + more, l =>
            {
                if (l.StartsWith("frame:"))
                {
                    flush();
                    int i = l.IndexOf("pts_time:"); double time;
                    if (at != null && i >= 0 && double.TryParse(l.Substring(i + 9).Trim(), System.Globalization.NumberStyles.Float, inv, out time)) at(time);
                }
                else if (l.StartsWith("lavfi.astats."))
                {
                    double db; bool ok = double.TryParse(l.Substring(l.IndexOf('=') + 1), System.Globalization.NumberStyles.Float, inv, out db);
                    now.Add(ok && !double.IsNaN(db) ? Math.Pow(10, db / 10) : 0);
                }
            }, out error);
            flush();
            // warnings on stderr alone are not a failure
            if (code != 0 || seconds.Count == 0) throw new IOException(code != 0 && error != "" ? error : L.T("no sound could be read", "non riesco a leggere l'audio"));
            return seconds;
        }

        // Movements of the objects: ID, then sample and position [x, y, z]. y goes from 1 (screen) to -1 (back wall), z from 0 (ears) to 1 (ceiling)
        public static SortedDictionary<int, List<KeyValuePair<long, double[]>>> Positions(IEnumerable<string> metadata)
        {
            var events = new SortedDictionary<int, List<KeyValuePair<long, double[]>>>();
            int id = -1; long at = 0;
            foreach (string raw in metadata)
            {
                string l = raw.Trim();
                if (l.StartsWith("- ID:")) { id = int.Parse(l.Substring(5)); if (!events.ContainsKey(id)) events[id] = new List<KeyValuePair<long, double[]>>(); }
                else if (l.StartsWith("samplePos:")) at = long.Parse(l.Substring(10));
                else if (l.StartsWith("pos:") && id >= 0)
                {
                    string[] x = l.Substring(4).Trim(' ', '[', ']').Split(',');
                    events[id].Add(new KeyValuePair<long, double[]>(at, x.Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray()));
                }
            }
            return events;
        }

        // Energy of the moving sound between two seconds: what leaves some speakers while it appears in others. A sound that only starts or stops does not count, nor one that stays in front.
        // A sound that goes from one speaker to the next within 4 seconds counts in full
        public static double Shift(double[] a, double[] b, int front)
        {
            double gain = 0, loss = 0, frontGain = 0, frontLoss = 0;
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                double d = b[i] - a[i];
                if (d > 0) { gain += d; if (i < front) frontGain += d; } else { loss -= d; if (i < front) frontLoss -= d; }
            }
            return gain <= 0 || loss <= 0 ? 0 : Math.Min(b.Sum(), 4 * Math.Min(gain, loss) * (1 - frontGain / gain * frontLoss / loss));
        }

        // Share of each speaker for a position: 2 in front, 2 at the sides, 2 behind, 4 above
        static double[] Spread(double[] p, double energy)
        {
            double right = Math.Max(0, Math.Min(1, (p[0] + 1) / 2)), y = Math.Max(-1, Math.Min(1, p[1])), z = Math.Max(0, Math.Min(1, p[2]));
            double[] r = { (1 - z) * Math.Max(0, y), (1 - z) * (1 - Math.Abs(y)), (1 - z) * Math.Max(0, -y), z * (1 + y) / 2, z * (1 - y) / 2 };
            return r.SelectMany(v => new double[] { v * (1 - right) * energy, v * right * energy }).ToArray();
        }

        // Height and movement of the objects: channel k of the decoded audio is the k-th object ID of the metadata
        public static void Heights(IEnumerable<string> metadata, List<double[]> channels, double offset, double[] up, double[] back, double[] all, double[] moved)
        {
            var events = Positions(metadata);
            int[] ids = events.Keys.ToArray(), next = new int[ids.Length];
            double[] y = new double[ids.Length], z = new double[ids.Length]; double[][] at = new double[ids.Length][];
            for (int t = 0; t < channels.Count; t++)
            {
                int second = (int)Math.Floor(offset + t + 0.5);
                if (second >= all.Length) break;
                for (int k = 0; k < ids.Length && k < channels[t].Length; k++)
                {
                    List<KeyValuePair<long, double[]>> e = events[ids[k]];
                    double[] before = at[k];
                    while (next[k] < e.Count && e[next[k]].Key < (t + 1) * 48000L) { double[] p = at[k] = e[next[k]++].Value; y[k] = p[1]; z[k] = p[2]; }
                    if (ids[k] == 3) continue;   // LFE
                    // Only what changes position. Sound passing between objects that stay in their place cannot be told from sounds that change volume on their own: tried on two movies.
                    // ponytail: one position per second, a full turn within a second is not seen
                    if (t > 0 && ids[k] >= 10 && before != null && before != at[k] && k < channels[t - 1].Length) { double both = Math.Min(channels[t - 1][k], channels[t][k]); moved[second] += Shift(Spread(before, both), Spread(at[k], both), 2); }
                    // 8 and 9 are the height beds, in the middle of the room; the other beds are on the floor
                    double weight = ids[k] == 8 || ids[k] == 9 ? 1 : ids[k] < 10 ? 0 : Math.Max(0, Math.Min(1, z[k]));
                    up[second] += channels[t][k] * weight; all[second] += channels[t][k];
                    back[second] += channels[t][k] * weight * Math.Max(0, Math.Min(1, -2 * y[k]));   // from the middle of the room, full from halfway to the back wall
                }
            }
        }

        static double Duration(string probe, string file)
        {
            string err, xml = Scanner.RunProbe(probe, "-show_entries format=duration", new Film { Probe = file }, out err);
            return double.Parse((string)XDocument.Parse(xml).Root.Element("format").Attribute("duration"), System.Globalization.CultureInfo.InvariantCulture);
        }

        // objects: the track is TrueHD Atmos, its height can be read with truehdd.
        // pictures: gets a file with about 80 pictures of the movie, one every few seconds, copied (not decoded) during the same read. It is deleted afterwards
        public static Sound Measure(Job job, string ffmpeg, string probe, string truehdd, string file, int stream, bool objects, double duration, Action<int> percent, Action<string> pictures = null)
        {
            Sound r = new Sound();
            bool height = objects && truehdd != null;
            if (objects && !height) r.Note = "nt";
            string temp = Path.GetTempPath(), dir = Path.Combine(temp, PREFIX + Guid.NewGuid().ToString("N"));
            try { foreach (string old in Directory.GetDirectories(temp, PREFIX + "*")) if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) try { Directory.Delete(old, true); } catch { } } catch { }
            if (height) try { if (new DriveInfo(Path.GetPathRoot(temp)).AvailableFreeSpace < MinFree) { height = false; r.Note = "nd"; } } catch { }
            try
            {
                Directory.CreateDirectory(dir);
                string split = height ? " -map 0:a:" + stream + " -c copy -f segment -segment_time 120 -segment_format truehd " + Os.Quote(Path.Combine(dir, "%04d.thd")) : "";
                string stills = Path.Combine(dir, "pictures.mkv");
                if (pictures != null)
                {
                    // without the logos at the start and the cards at the end, like the search for the black bars. ld and st: the time of the next picture
                    double first = duration > 1200 ? 90 : 0, last = duration > 1200 ? duration - 60 : duration; Func<double, string> n0 = v => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                    split += " -map 0:v:0 -c:v copy -bsf:v " + Os.Quote("noise=drop='if(key*gte(pts*tb\\,max(ld(0)\\," + n0(first) + "))*lt(pts*tb\\," + n0(last) + ")\\,st(0\\,pts*tb+" + n0((last - first) / 80) + ")*0\\,1)'") + " " + Os.Quote(stills);
                }
                double read = 0, done = 0; int share = height ? 50 : 100;
                Action show = () => { if (percent != null && duration > 0) percent((int)Math.Max(0, Math.Min(100, read + done))); };
                // the parts of the track are decoded while the movie is still being read. 86400: seconds in a day, longer than any movie
                double[] moved = new double[86400], up = new double[86400], back = new double[86400], all = new double[86400];
                bool failed = false; ManualResetEvent end = new ManualResetEvent(false);
                System.Threading.Tasks.Task objectsTask = !height ? null : System.Threading.Tasks.Task.Factory.StartNew(() =>
                {
                    double offset = 0; Func<int, string> name = k => Path.Combine(dir, k.ToString("0000") + ".thd");
                    for (int i = 0; ; i++)
                    {
                        while (!File.Exists(name(i + 1)) && !end.WaitOne(100)) { }   // a part is whole when the next one starts
                        if (job.Cancel) throw new OperationCanceledException();
                        string part = name(i), o = Path.Combine(dir, "o"), audio = o + ".atmos.audio", metadata = o + ".atmos.metadata", error;
                        if (failed || !File.Exists(part)) return;
                        double length = 120;   // used only if the part cannot be decoded
                        try
                        {
                            if (Run(job, truehdd, "decode " + Os.Quote(part) + " --output-path " + Os.Quote(o) + " --loglevel off", null, out error) != 0) throw new IOException(error);
                            length = Duration(probe, audio);
                            Heights(File.ReadLines(metadata), Levels(job, ffmpeg, audio, 0, "", null), offset, up, back, all, moved);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { }   // this part has no height
                        offset += length;
                        foreach (string x in new string[] { part, audio, metadata, o + ".atmos" }) try { File.Delete(x); } catch { }
                        done = Math.Min(50, offset * 50 / Math.Max(1, duration)); show();
                    }
                }, System.Threading.Tasks.TaskCreationOptions.LongRunning);
                List<double[]> bed;
                try { bed = Levels(job, ffmpeg, file, stream, split, at => { read = Math.Min(share, at * share / Math.Max(1, duration)); show(); }); }
                catch { failed = true; throw; }
                finally
                {
                    end.Set();
                    if (objectsTask != null) try { objectsTask.Wait(); } catch (AggregateException) { if (!job.Cancel) throw; }
                }
                if (job.Cancel) throw new OperationCanceledException();
                if (pictures != null) try { pictures(stills); } catch (OperationCanceledException) { throw; } catch { }   // the black bars stay unknown, the sound is still good
                int n = bed.Count, channels = bed.Max(c => c.Length);
                // FL FR FC LFE, then 8 channels: BL BR SL SR; 7: BC SL SR; 6: the two surrounds
                int[] sides = channels >= 8 ? new int[] { 6, 7 } : channels == 7 ? new int[] { 5, 6 } : new int[] { 4, 5 };
                int[] rear = channels >= 8 ? new int[] { 4, 5 } : channels == 7 ? new int[] { 4 } : null;
                Func<int[], double[]> zone = ids => ids == null ? null : bed.Select(c => ids.Where(i => i < c.Length).Sum(i => c[i])).ToArray();
                r.Front = zone(new int[] { 0, 1, 2 }); r.Sides = zone(sides); r.Rear = zone(rear);
                if (all.Any(a => a > 0)) { r.Up = up.Take(n).ToArray(); r.Back = back.Take(n).ToArray(); r.All = all.Take(n).ToArray(); r.Moved = moved.Take(n).ToArray(); }
                return r;
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
    // What is being done and what waits: the order can be changed and movies taken out, for the sound and for the black bars
    public sealed class QueueWindow : Form
    {
        public class Row { public string Key, Text; public bool Running; }
        readonly Func<List<Row>> rows; readonly Action<List<string>> order, remove; readonly Func<bool> paused; List<Row> shown = new List<Row>();
        public readonly ListBox List = new ListBox { Dock = DockStyle.Fill, SelectionMode = SelectionMode.MultiExtended, IntegralHeight = false, HorizontalScrollbar = true };
        readonly Button first, up, down, take, pause, stop; readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

        public QueueWindow(Form owner, string title, Func<List<Row>> rows, Action<List<string>> order, Action<List<string>> remove, Func<bool> paused, Action onPause, Action onStop)
        {
            this.rows = rows; this.order = order; this.remove = remove; this.paused = paused;
            Text = title; Font = new Font("Segoe UI", 9.5f); ClientSize = new Size(760, 340); MinimumSize = new Size(480, 300); ShowInTaskbar = false; MinimizeBox = false; KeyPreview = true; StartPosition = FormStartPosition.Manual;
            Location = new Point(owner.Left + Math.Max(0, owner.Width - Width) / 2, owner.Top + Math.Max(0, owner.Height - Height) / 2);
            FlowLayoutPanel side = new FlowLayoutPanel { Dock = DockStyle.Right, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            Func<string, Action, Button> add = (text, act) => { Button b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(140, 28), UseVisualStyleBackColor = true }; b.Click += (s, e) => { act(); Refill(); }; side.Controls.Add(b); return b; };
            first = add(L.T("First", "Per primo"), () => Shift(0)); up = add(L.T("Up", "Su"), () => Shift(-1)); down = add(L.T("Down", "Gi\u00f9"), () => Shift(1)); take = add(L.T("Remove", "Togli"), Take);
            pause = add("", onPause); pause.Margin = new Padding(3, 20, 3, 3); stop = add(L.T("Cancel all", "Annulla tutto"), onStop);
            Controls.Add(List); Controls.Add(side); Padding = new Padding(8);
            List.SelectedIndexChanged += (s, e) => Buttons();
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); else if (e.KeyCode == Keys.Delete) { Take(); Refill(); } };
            timer.Tick += (s, e) => Refill(); FormClosed += (s, e) => timer.Dispose(); timer.Start(); Refill();
        }
        List<string> Chosen(bool running) { return shown.Where((r, i) => List.GetSelected(i) && (running || !r.Running)).Select(r => r.Key).ToList(); }
        void Take() { List<string> keys = Chosen(true); if (keys.Count > 0) remove(keys); }
        void Shift(int by) { order(Moved(shown.Where(r => !r.Running).Select(r => r.Key).ToList(), Chosen(false), by)); }
        // by: -1 = one place up, 1 = one down, 0 = to the top
        public static List<string> Moved(List<string> keys, ICollection<string> chosen, int by)
        {
            if (by == 0) return keys.Where(k => chosen.Contains(k)).Concat(keys.Where(k => !chosen.Contains(k))).ToList();
            List<string> r = keys.ToList();
            for (int k = 1; k < r.Count; k++)
            {
                int i = by < 0 ? k : r.Count - 1 - k; string x = r[i];
                if (chosen.Contains(x) && !chosen.Contains(r[i + by])) { r[i] = r[i + by]; r[i + by] = x; }
            }
            return r;
        }
        void Refill()
        {
            List<Row> now = rows(); HashSet<string> chosen = new HashSet<string>(Chosen(true)); bool same = now.Select(r => r.Key).SequenceEqual(shown.Select(r => r.Key)); int top = List.TopIndex;
            if (!same) { List.BeginUpdate(); List.Items.Clear(); }
            shown = now;
            for (int i = 0; i < now.Count; i++)
            {
                string text = (now[i].Running ? "\u25b6  " : "      ") + now[i].Text; if (same && (string)List.Items[i] == text) continue;
                if (same) List.Items[i] = text; else List.Items.Add(text);
                List.SetSelected(i, chosen.Contains(now[i].Key));
            }
            if (!same) { if (now.Count > 0) List.TopIndex = Math.Max(0, Math.Min(top, now.Count - 1)); List.EndUpdate(); }
            Buttons();
        }
        void Buttons()
        {
            if (shown.Count != List.Items.Count) return;   // being filled
            first.Enabled = up.Enabled = down.Enabled = Chosen(false).Count > 0; take.Enabled = List.SelectedIndices.Count > 0; stop.Enabled = shown.Count > 0; pause.Enabled = shown.Count > 0 || paused();
            pause.Text = paused() ? L.T("Resume", "Riprendi") : L.T("Pause", "Pausa");
        }
    }

    public class MainForm : Form
    {
        static readonly string[] KINDS = { "-", "File", "WEB", "Rip", "Remux", "ISO", "Blu-ray" };   // from worst to best quality, in theory

        ComboBox txtPath = new ComboBox(); TextBox txtInfo = new TextBox(), txtFind = new TextBox();
        Button btnBrowse = new Button(), btnScan = new Button(), btnCancel = new Button(), btnMove = new Button(), btnCsv = new Button(), btnForget = new Button();
        Label lblStatus = new Label(), lblDir = new Label(), lblSel = new Label();
        class DirNode : TreeNode { public string Dir; public int N; }
        TreeView dirs = new TreeView(); SplitContainer right = new SplitContainer(); ContextMenuStrip dirMenu = new ContextMenuStrip();
        string folder = "", pending; bool filling, quiet, recheck; string lastTick;   // quiet: background check, the app stays usable; folder: folder chosen on the right, "" = all
        TreeView tree = new TreeView(); ListView lv = new ListView();
        SplitContainer split = new SplitContainer(); ProgressBar prog = new ProgressBar();
        ContextMenuStrip menu = new ContextMenuStrip();
        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        Thread worker; DateTime started; string probe, lastDest;
        List<Film> films = new List<Film>(); Group cur = Group.All[0];
        ToolTip tip = new ToolTip { AutoPopDelay = 20000 }; string tipShown = "";
        string sortCol = "film"; bool sortAsc = true, langCols = true, laying, dragOut; string dropNote;

        public MainForm(string probePath, string[] start)
        {
            probe = probePath;
            Text = "Movie quality checker (" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) + ")";
            try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }
            Width = Math.Min(1980, Screen.PrimaryScreen.WorkingArea.Width); Height = 820; StartPosition = FormStartPosition.CenterScreen;

            TableLayoutPanel top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 5, RowCount = 1, Padding = new Padding(4) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 4; i++) top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            txtPath.Dock = DockStyle.Fill; txtPath.Margin = new Padding(3, 5, 3, 3);
            btnBrowse.Text = L.T("Browse...", "Sfoglia..."); btnScan.Text = L.T("Scan", "Analizza"); btnCancel.Text = L.T("Cancel", "Annulla"); btnCancel.Enabled = false; btnForget.Text = L.T("Remove from list", "Togli dall'elenco");
            foreach (Button b in new Button[] { btnBrowse, btnScan, btnCancel, btnForget }) { b.AutoSize = true; b.MinimumSize = new Size(90, 0); }
            top.Controls.Add(txtPath, 0, 0); top.Controls.Add(btnBrowse, 1, 0); top.Controls.Add(btnScan, 2, 0); top.Controls.Add(btnCancel, 3, 0); top.Controls.Add(btnForget, 4, 0);
            // The box is also the list of saved folders: picking one opens it right away
            txtPath.MaxDropDownItems = 20;
            txtPath.SelectionChangeCommitted += (s, e) => { string p = txtPath.SelectedItem as string; if (p != null) BeginInvoke(new Action(() => { txtPath.Text = p; StartScan(); })); };
            txtPath.TextChanged += (s, e) => UpdateForget();
            btnForget.Click += (s, e) => Forget();
            AcceptButton = btnScan;

            Panel statusBar = new Panel { Dock = DockStyle.Bottom, Height = 26 };
            lblStatus.Dock = DockStyle.Fill; lblStatus.UseMnemonic = false; lblStatus.TextAlign = ContentAlignment.MiddleLeft; lblStatus.AutoEllipsis = true;
            lblStatus.Text = L.T("Drag folders or files here to add them to the index, or choose a folder and press Scan.", "Trascina qui cartelle o file per aggiungerli all'indice, oppure scegli una cartella e premi Analizza.");
            prog.Dock = DockStyle.Right; prog.Width = 220; prog.Visible = false;
            lblBars.Dock = DockStyle.Right; lblBars.AutoSize = true; lblBars.UseMnemonic = false; lblBars.Padding = new Padding(8, 5, 8, 0); lblBars.ForeColor = Color.Chocolate;
            statusBar.Controls.Add(lblStatus); statusBar.Controls.Add(lblBars); statusBar.Controls.Add(prog);

            tree.Dock = DockStyle.Fill; tree.Font = new Font("Segoe UI", 10f); tree.HideSelection = false; tree.ShowLines = false; tree.ShowRootLines = false; tree.ShowPlusMinus = false; tree.ItemHeight = 26;
            tree.BeforeCollapse += (s, e) => e.Cancel = true;
            tree.AfterSelect += (s, e) => { if (filling) return; cur = (Group)e.Node.Tag; CountDirs(); FillList(); };

            lv.Dock = DockStyle.Fill; lv.View = View.Details; lv.FullRowSelect = true; lv.MultiSelect = true; lv.HideSelection = false; lv.Font = new Font("Segoe UI", 9.5f);
            lv.AllowColumnReorder = true;
            lv.ColumnReordered += (s, e) => BeginInvoke(new Action(SaveOrder));
            lv.ColumnWidthChanged += (s, e) => { if (!laying) SaveWidth(lv.Columns[e.ColumnIndex]); };
            try { typeof(ListView).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(lv, true, null); } catch { }
            lv.ContextMenuStrip = menu;
            // Explains the acronyms when hovering the HDR column, and lossless or lossy on the audio ones
            lv.MouseMove += (s, e) =>
            {
                ListViewHitTestInfo h = lv.HitTest(e.Location); string text = "";
                if (h.Item != null && h.SubItem != null)
                {
                    int i = h.Item.SubItems.IndexOf(h.SubItem);
                    if (i >= 0 && i < lv.Columns.Count && lv.Columns[i].Name == "hdr") text = ((Film)h.Item.Tag).HdrHelp;
                    else if (i >= 0 && i < lv.Columns.Count && lv.Columns[i].Name == "aspetto") text = ((Film)h.Item.Tag).ShapeHelp;
                    else if (i >= 0 && i < lv.Columns.Count && Cache.IsLang(lv.Columns[i].Name)) { Track t = ((Film)h.Item.Tag).Best(lv.Columns[i].Name); if (t != null) text = t.QualityHelp; }
                }
                string cell = text == "" ? "" : h.Item.Index + "\n" + text;
                if (cell != tipShown) { tipShown = cell; tip.SetToolTip(lv, text); }   // only when the cell changes, otherwise it flickers
            };
            lv.SelectedIndexChanged += (s, e) => UpdateSel();
            lv.ColumnClick += (s, e) => { string id = lv.Columns[e.Column].Name; if (sortCol == id) sortAsc = !sortAsc; else { sortCol = id; sortAsc = id == "film" || id == "cartella"; } FillList(); };
            lv.MouseDoubleClick += (s, e) => OpenFilm();
            // Dragging to MPC-BE or other programs: never "Move", so a drop on File Explorer moves nothing
            lv.ItemDrag += (s, e) => { if (e.Button != MouseButtons.Left) return; dragOut = true; try { lv.DoDragDrop(DragData(), DragDropEffects.Copy | DragDropEffects.Link); } finally { dragOut = false; } };
            // Dropping onto the window: adds to the index, moves and copies nothing
            AllowDrop = true;
            DragEnter += (s, e) => e.Effect = !dragOut && !Busy && probe != null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy & e.AllowedEffect : DragDropEffects.None;
            DragDrop += (s, e) => { string[] d = e.Data.GetData(DataFormats.FileDrop) as string[]; if (d != null) BeginInvoke(new Action(() => AddToIndex(d))); };
            lv.KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.A) { SelectAll(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Enter) { OpenFilm(); e.Handled = true; }
                else if (e.KeyCode == Keys.F2) { RenameSelected(); e.Handled = true; }
            };

            menu.Items.Add(L.T("Open the movie  (double click, or drag it into MPC-BE)", "Apri il film  (doppio clic, o trascinalo in MPC-BE)"), null, (s, e) => OpenFilm());
            menu.Items.Add(Os.Win ? L.T("Show in File Explorer", "Mostra in Esplora file") : L.T("Show in folder", "Mostra nella cartella"), null, (s, e) => { Film f = Sel().FirstOrDefault(); if (f == null) return; if (Os.Win) Process.Start("explorer.exe", "/select,\"" + f.FullPath + "\""); else OpenDir(f.Dir); });
            menu.Items.Add(L.T("Copy path(s)", "Copia percorso/i"), null, (s, e) => CopyText(Sel().Select(f => f.FullPath)));
            menu.Items.Add(L.T("Copy name(s)", "Copia nome/i"), null, (s, e) => CopyText(Sel().Select(f => f.Name)));
            menu.Items.Add(new ToolStripSeparator());
            ToolStripItem rename = menu.Items.Add(L.T("Rename...  (F2)", "Rinomina...  (F2)"), null, (s, e) => RenameSelected());
            menu.Opening += (s, e) => rename.Enabled = !Busy && !moving && lv.SelectedItems.Count == 1;
            ToolStripItem trim = menu.Items.Add(L.T("Remove audio tracks...  (one or more MKV or Blu-ray)", "Togli tracce audio...  (uno o pi\u00f9 MKV o Blu-ray)"), null, (s, e) => RemoveTracks());
            ToolStripItem merge = menu.Items.Add(L.T("Merge two versions...  (select two MKV)", "Unisci due versioni...  (seleziona due MKV)"), null, (s, e) => MergeTracks());
            ToolStripItem bars = menu.Items.Add(L.T("Black bars...  (hide or show, one MKV)", "Bande nere...  (nascondi o mostra, un MKV)"), null, (s, e) => BlackBars());
            ToolStripItem year = menu.Items.Add(L.T("Year...  (written in the file, one MKV)", "Anno...  (scritto nel file, un MKV)"), null, (s, e) => AskYear());
            menu.Opening += (s, e) =>
            {
                List<Film> f = Sel(); bool free = !Busy && !moving && probe != null; year.Enabled = free && copying == null && f.Count == 1 && CanCrop(f[0]); trim.Enabled = free && f.Any(CanRemove); merge.Enabled = free && copying == null && f.Count == 2 && f.All(CanCopy); bars.Enabled = free && copying == null && f.Count == 1 && CanCrop(f[0]);
                bars.Text = f.Count == 1 && f[0].Incomplete ? L.T("Black bars...  (the file is incomplete)", "Bande nere...  (il file \u00e8 incompleto)") : L.T("Black bars...  (hide or show, one MKV)", "Bande nere...  (nascondi o mostra, un MKV)");
                trim.Text = copying == null ? L.T("Remove audio tracks...  (one or more MKV or Blu-ray)", "Togli tracce audio...  (uno o pi\u00f9 MKV o Blu-ray)") : L.T("Remove audio tracks...  (add to the queue)", "Togli tracce audio...  (metti in coda)");
            };
            menu.Items.Add(L.T("Move selected to...", "Sposta selezionati in..."), null, (s, e) => MoveSelected());
            ToolStripItem erase = menu.Items.Add(L.T("Delete...", "Elimina..."), null, (s, e) => DeleteSelected());
            menu.Opening += (s, e) => erase.Enabled = !Busy && !moving && lv.SelectedItems.Count > 0;
            menu.Items.Add(L.T("Select all  (Ctrl+A)", "Seleziona tutto  (Ctrl+A)"), null, (s, e) => SelectAll());
            ToolStripItem drop = menu.Items.Add(L.T("Remove from the index  (only files added one by one)", "Togli dall'indice  (solo file aggiunti singolarmente)"), null, (s, e) => ForgetFiles());
            ToolStripItem again = menu.Items.Add(L.T("Read the data again  (also missing audio bitrates and black bars)", "Rileggi i dati  (anche bitrate audio mancanti e bande nere)"), null, (s, e) => ReadAgain());
            menu.Items.Remove(again); menu.Items.Insert(2, again);
            ToolStripItem look = new ToolStripMenuItem(L.T("Check the black bars now", "Controlla adesso le bande nere"), null, (s, e) => AskBars()); menu.Items.Insert(0, look);
            menu.Opening += (s, e) => { look.Visible = Over("aspetto", lv.PointToClient(Cursor.Position).X); look.Enabled = probe != null && Sel().Any(f => f.CanLookForBars); };   // only with a right-click on that column
            ToolStripItem scenes = menu.Items.Add(L.T("Find scenes to test the speakers", "Trova le scene per provare l'impianto"), null, (s, e) => FindScenes());
            menu.Items.Remove(scenes); menu.Items.Insert(3, scenes);
            menu.Opening += (s, e) => { scenes.Enabled = !Busy && probe != null && Sel().Any(f => CanAnalyse(f) && !Queued(f)); scenes.Text = analysis == null ? L.T("Find scenes to test the speakers", "Trova le scene per provare l'impianto") : L.T("Find scenes to test the speakers  (add to the queue)", "Trova le scene per provare l'impianto  (metti in coda)"); };
            ToolStripMenuItem spoken = new ToolStripMenuItem(); menu.Items.Insert(4, spoken);
            menu.Opening += (s, e) => FillLanguageMenu(spoken);
            ToolStripItem both = new ToolStripMenuItem(L.T("Check everything: scenes and black bars  (read only once)", "Controlla tutto: scene e bande nere  (una sola lettura)"), null, (s, e) => CheckBoth()); menu.Items.Insert(4, both);
            menu.Opening += (s, e) => both.Enabled = !Busy && probe != null && Sel().Any(f => !Queued(f) && (CanAnalyse(f) || f.CanLookForBars));
#if !LINUX
            ToolStripMenuItem how = new ToolStripMenuItem(L.T("Choose how to open it", "Scegli come aprirlo")); menu.Items.Insert(1, how);
            menu.Opening += (s, e) => how.Enabled = FillOpenMenu(how.DropDownItems, -1);
#endif
            menu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem columns = new ToolStripMenuItem(L.T("Columns", "Colonne")); menu.Items.Add(columns);
            columns.DropDownItems.Add(L.T("Reset columns", "Ripristina le colonne"));   // there is always one item, so the submenu opens
            menu.Opening += (s, e) => FillColumnsMenu(columns);
            menu.Opening += (s, e) => { drop.Enabled = !Busy && Sel().Any(f => Cache.FileRoots.Contains(f.FullPath)); again.Enabled = !Busy && probe != null && lv.SelectedItems.Count > 0; };

            lblDir.Dock = DockStyle.Top; lblDir.Height = 26; lblDir.TextAlign = ContentAlignment.MiddleLeft; lblDir.AutoEllipsis = true;
            lblDir.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); lblDir.Padding = new Padding(4, 0, 0, 0);

            txtInfo.Dock = DockStyle.Bottom; txtInfo.Height = 150; txtInfo.Multiline = true; txtInfo.ReadOnly = true; txtInfo.ScrollBars = ScrollBars.Vertical; txtInfo.WordWrap = false;
            txtInfo.Font = new Font("Consolas", 9.5f); txtInfo.BackColor = SystemColors.Window; txtInfo.TabStop = false;

            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 36 };
            lblSel.Dock = DockStyle.Fill; lblSel.TextAlign = ContentAlignment.MiddleLeft; lblSel.AutoEllipsis = true; lblSel.Padding = new Padding(4, 0, 0, 0);
            btnMove.Dock = DockStyle.Right; btnMove.Width = 230; btnMove.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); btnMove.Click += (s, e) => MoveSelected();
            btnCsv.Dock = DockStyle.Right; btnCsv.Width = 150; btnCsv.Text = L.T("Export list...", "Esporta elenco..."); btnCsv.Click += (s, e) => ExportCsv();
            // Search by name, bottom left
            Label lblFind = new Label { Text = L.T("Search:", "Cerca:"), AutoSize = true };
            Panel find = new Panel { Dock = DockStyle.Left };
            txtFind.Width = 240; txtFind.Location = new Point(lblFind.PreferredWidth + 8, (bottom.Height - txtFind.PreferredHeight) / 2);
            lblFind.Location = new Point(4, (bottom.Height - lblFind.PreferredHeight) / 2);
            find.Width = txtFind.Right + 4; find.Controls.Add(lblFind); find.Controls.Add(txtFind);
            txtFind.TextChanged += (s, e) => { BuildTree(); CountDirs(); FillList(); };
            txtFind.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Escape && e.KeyCode != Keys.Enter) return;
                if (e.KeyCode == Keys.Escape) txtFind.Clear();
                e.SuppressKeyPress = true;
            };
            txtFind.Enter += (s, e) => AcceptButton = null;   // Enter in the box does not start a scan
            txtFind.Leave += (s, e) => AcceptButton = btnScan;
            bottom.Controls.Add(lblSel); bottom.Controls.Add(find); bottom.Controls.Add(btnCsv); bottom.Controls.Add(btnMove);

            split.Dock = DockStyle.Fill; split.FixedPanel = FixedPanel.Panel1;
            split.Panel1.Controls.Add(tree);
            // On the right the index split by file location: combines with the list chosen on the left
            dirs.Dock = DockStyle.Fill; dirs.Font = new Font("Segoe UI", 9.5f); dirs.HideSelection = false; dirs.ItemHeight = 24; dirs.ShowNodeToolTips = true;
            dirs.AfterSelect += (s, e) => { if (!filling) PickDir((DirNode)e.Node); };
            dirs.NodeMouseClick += (s, e) => { if (e.Button == MouseButtons.Right) dirs.SelectedNode = e.Node; };
            dirs.ContextMenuStrip = dirMenu;
            ToolStripItem openItem = dirMenu.Items.Add(Os.Win ? L.T("Open in File Explorer", "Apri in Esplora file") : L.T("Open the folder", "Apri la cartella"), null, (s, e) => { if (!Directory.Exists(folder)) return; if (Os.Win) Process.Start("explorer.exe", "\"" + folder + "\""); else OpenDir(folder); });
            ToolStripItem forget = dirMenu.Items.Add(L.T("Remove from the index  (files stay where they are)", "Togli dall'indice  (i file restano dove sono)"), null, (s, e) => ForgetRoot(folder));
            ToolStripItem skip = dirMenu.Items.Add(L.T("Exclude from the index  (files stay where they are)", "Escludi dall'indice  (i file restano dove sono)"), null, (s, e) => Exclude(folder));
            ToolStripMenuItem hidden = new ToolStripMenuItem(L.T("Excluded folders", "Cartelle escluse")); dirMenu.Items.Add(hidden);
            ToolStripMenuItem down = new ToolStripMenuItem(L.T("Downloads folder  (its movies are still incomplete)", "Cartella dei download  (i suoi film sono ancora incompleti)"), null, (s, e) => MarkDownloads(folder)); dirMenu.Items.Add(down);
            dirMenu.Opening += (s, e) =>
            {
                e.Cancel = Busy || (folder == "" && Cache.Excluded.Length == 0);
                if (e.Cancel) return;
                openItem.Enabled = folder != ""; forget.Enabled = Cache.Roots.Contains(folder);
                skip.Enabled = folder != "" && Cache.Covering(folder) != null && !Cache.Roots.Contains(folder);
                down.Checked = folder != "" && Cache.Arriving(folder); down.Enabled = folder != "" && (!down.Checked || Cache.Downloads.Contains(folder));   // inside a marked folder there is nothing to choose
                hidden.DropDownItems.Clear();
                foreach (string x in Cache.Excluded) { string p = x; hidden.DropDownItems.Add(p.Replace("&", "&&"), null, (s2, e2) => Include(p)); }
                hidden.Visible = Cache.Excluded.Length > 0;
            };
            Label lblDirs = new Label { Text = L.T("Folders", "Cartelle"), Dock = DockStyle.Top, Height = 26, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
            right.Dock = DockStyle.Fill; right.FixedPanel = FixedPanel.Panel2;
            Panel info = new Panel { Dock = DockStyle.Bottom, Height = Cache.InfoHeight };
            txtInfo.Dock = DockStyle.Fill;
            foreach (string c in new string[] { L.T("Time", "Minuto") + ":80", L.T("Where", "Dove") + ":135", L.T("Length", "Durata") + ":70", L.T("Score", "Punteggio") + ":90", L.T("% of sound", "% del suono") + ":100" }) sceneList.Columns.Add(c.Split(':')[0], int.Parse(c.Split(':')[1]));
            sceneList.Font = new Font("Segoe UI", 9.5f);
            sceneList.MouseDoubleClick += (s, e) => PlayScene();
            sceneList.ColumnClick += (s, e) => { if (sceneCol == e.Column) sceneAsc = !sceneAsc; else { sceneCol = e.Column; sceneAsc = e.Column < 2; } SortScenes(); };
            sceneList.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { PlayScene(); e.Handled = true; e.SuppressKeyPress = true; } };
            sceneList.Enter += (s, e) => AcceptButton = null;   // Enter plays the scene, it does not start a scan
            sceneList.Leave += (s, e) => AcceptButton = btnScan;
            tip.SetToolTip(sceneList, L.T("Double click or Enter: play from 5 seconds before", "Doppio clic o Invio: riproduci da 5 secondi prima") + (Os.Win ? L.T("\nRight click: choose how to open it", "\nTasto destro: scegli come aprirlo") : ""));
#if !LINUX
            ContextMenuStrip from = new ContextMenuStrip(); sceneList.ContextMenuStrip = from;
            from.Opening += (s, e) =>
            {
                e.Cancel = sceneList.SelectedItems.Count != 1 || Sel().Count != 1; if (e.Cancel) return;
                if (FillOpenMenu(from.Items, SceneStart())) from.Items.Insert(0, new ToolStripSeparator());
                from.Items.Insert(0, new ToolStripMenuItem((File.Exists(Players.MpcBe) ? "MPC-BE" : L.T("Default player", "Lettore predefinito")) + L.T("  (double click)", "  (doppio clic)"), null, (o, a) => PlayScene()));
            };
#endif
            scenePanel.Controls.Add(sceneList); scenePanel.Controls.Add(sceneHead);
            info.Controls.Add(txtInfo); info.Controls.Add(scenePanel);
            info.Resize += (s, e) => scenePanel.Width = info.Width / 2;
            Splitter grip = new Splitter { Dock = DockStyle.Bottom, Height = 6, MinSize = 80, MinExtra = 120, BackColor = Color.Gainsboro };
            grip.SplitterMoved += (s, e) => Cache.InfoHeight = info.Height;   // written when the app closes
            tip.SetToolTip(grip, L.T("Drag to change the height", "Trascina per cambiare l'altezza"));
            // a height chosen in a large window must not hide the list and the grip in a small one
            right.Panel1.Resize += (s, e) => info.Height = Math.Max(80, Math.Min(Cache.InfoHeight, right.Panel1.Height - 200));
            soundTimer.Tick += (s, e) => { if (!Analysing) return; btnCancel.Enabled = !soundStopped; ShowAnalysis(); };
            Action<Panel, Label, ProgressBar, Button[]> fill = (panel, text, bar0, buttons) =>
            {
                FlowLayoutPanel row = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false }; row.Controls.AddRange(buttons);
                panel.Controls.Add(text); panel.Controls.Add(row); panel.Controls.Add(bar0);
            };
            fill(soundPanel, soundText, soundProg, new Button[] { btnQueue, btnPause, btnStop }); fill(barsPanel, barsText, barsProg, new Button[] { btnBarsQueue, btnBarsPause, btnBarsStop });
            btnQueue.Text = btnBarsQueue.Text = L.T("Queue...", "Coda...");
            btnPause.Click += (s, e) => PauseSound(); btnQueue.Click += (s, e) => ShowSoundQueue();
            btnStop.Click += (s, e) => { StopAnalysis(); btnCancel.Enabled = btnPause.Enabled = btnStop.Enabled = false; };
            btnBarsPause.Click += (s, e) => PauseBars(); btnBarsQueue.Click += (s, e) => ShowBarsQueue(); btnBarsStop.Click += (s, e) => CancelBars();
            lblBars.Cursor = Cursors.Hand; lblBars.Click += (s, e) => ShowBarsQueue(); tip.SetToolTip(lblBars, L.T("Click to pause, cancel or change the order", "Clic per mettere in pausa, annullare o cambiare l'ordine"));
            right.Panel1.Controls.Add(lv); right.Panel1.Controls.Add(barsPanel); right.Panel1.Controls.Add(soundPanel); right.Panel1.Controls.Add(lblDir); right.Panel1.Controls.Add(grip); right.Panel1.Controls.Add(info); right.Panel1.Controls.Add(bottom);
            right.Panel2.Controls.Add(dirs); right.Panel2.Controls.Add(lblDirs);
            split.Panel2.Controls.Add(right);
            Controls.Add(split); Controls.Add(top); Controls.Add(statusBar);
            // added last, so it is docked first and sits above the path row
            MenuStrip bar = new MenuStrip { Dock = DockStyle.Top };
            ToolStripMenuItem options = new ToolStripMenuItem(L.T("Options", "Opzioni")), language = new ToolStripMenuItem(L.T("Language", "Lingua"));
            string[] codes = { "", "en", "it" }, names = { L.T("Automatic (system)", "Automatica (sistema)"), "English", "Italiano" };
            for (int i = 0; i < codes.Length; i++) { string code = codes[i]; language.DropDownItems.Add(new ToolStripMenuItem(names[i], null, (s, e) => ChangeLanguage(code)) { Checked = Cache.Lang == code }); }
            ToolStripMenuItem suggest = new ToolStripMenuItem(L.T("Suggest a player for Atmos and DTS:X", "Consiglia un lettore per Atmos e DTS:X")) { CheckOnClick = true };
            suggest.Click += (s, e) => { Cache.Advice = suggest.Checked; Cache.Save(); };
            ToolStripMenuItem findBars = new ToolStripMenuItem(L.T("Look for black bars by itself  (only on SSDs, not on hard disks and NAS)", "Cerca da sola le bande nere  (solo sugli SSD, non su HDD e NAS)")) { CheckOnClick = true };
            findBars.Click += (s, e) => { Cache.FindBars = findBars.Checked; Cache.Save(); if (!findBars.Checked) StopBars(); };
            ToolStripMenuItem shownColumns = new ToolStripMenuItem(L.T("Columns", "Colonne"));
            ToolStripMenuItem order = new ToolStripMenuItem(L.T("Order of the audio tracks", "Ordine delle tracce audio"));
            order.DropDownItems.Add(L.T("3D audio first", "Prima l'audio 3D"), null, (s, e) => { Cache.FidelityFirst = false; Cache.Save(); Rebuild(); });
            order.DropDownItems.Add(L.T("Fidelity first  (lossless 7.1 and 5.1 before Atmos in DD+)", "Prima la fedelt\u00e0  (7.1 e 5.1 senza perdita prima dell'Atmos DD+)"), null, (s, e) => { Cache.FidelityFirst = true; Cache.Save(); Rebuild(); });
            ToolStripMenuItem has3D = new ToolStripMenuItem(L.T("My system plays Atmos or DTS:X  (if not, they count as plain 7.1 and 5.1)", "Il mio impianto supporta Atmos o DTS:X  (se no, valgono come normali 7.1 e 5.1)"), null, (s, e) => { Cache.Has3D = !Cache.Has3D; Cache.Save(); Rebuild(); });
            options.DropDownItems.Add(has3D); options.DropDownItems.Add(order); options.DropDownItems.Add(language); if (Os.Win) options.DropDownItems.Add(suggest); options.DropDownItems.Add(findBars); options.DropDownItems.Add(shownColumns);
            options.DropDownItems.Add(new ToolStripSeparator());
            options.DropDownItems.Add(L.T("Check for updates", "Controlla aggiornamenti"), null, (s, e) => CheckUpdate(true));
            shownColumns.DropDownItems.Add(L.T("Reset columns", "Ripristina le colonne"));   // there is always one item, so the submenu opens
            options.DropDownOpening += (s, e) => { language.Enabled = !Busy && !moving; suggest.Checked = Cache.Advice; findBars.Checked = Cache.FindBars; has3D.Checked = order.Enabled = suggest.Enabled = Cache.Has3D; ((ToolStripMenuItem)order.DropDownItems[0]).Checked = !Cache.FidelityFirst; ((ToolStripMenuItem)order.DropDownItems[1]).Checked = Cache.FidelityFirst; FillColumnsMenu(shownColumns); };
            bar.Items.Add(options); Controls.Add(bar); MainMenuStrip = bar;

            btnBrowse.Click += (s, e) => { string d = PickFolder(L.T("Folder with the movies to scan", "Cartella dei film da analizzare"), txtPath.Text); if (d != null) txtPath.Text = d; };
            btnScan.Click += (s, e) => StartScan();
            btnCancel.Click += (s, e) =>
            {
                if (Analysing) { StopAnalysis(); btnCancel.Enabled = false; return; }
                btnCancel.Enabled = false;
                if (!quiet) { Scanner.Cancel = true; return; }
                StopQuiet(); foreach (Film f in films) { Film k = Cache.Get(f.Key ?? ""); if (k != null) f.Fill(k); }
                Rebuild(); lblStatus.Text = L.T("Check interrupted: this is last time's list.", "Controllo interrotto: vedi l'elenco dell'ultima volta.");
            };
            timer.Interval = 150;
            timer.Tick += (s, e) =>
            {
                int t = Scanner.Total, d = Scanner.Done;
                if (t > 0) { prog.Style = ProgressBarStyle.Continuous; prog.Maximum = t; prog.Value = Math.Min(d, t); }
                if (quiet && lblStatus.Text != lastTick) return;   // does not cover a message just written
                lblStatus.Text = lastTick = (quiet ? L.T("Checking for changes, you can already use the app.  ", "Controllo le novit\u00e0, puoi gi\u00e0 usare l'app.  ") : "") + (t == 0 ? L.T("Looking for movies...  ", "Cerco i film...  ") + Scanner.Current : string.Format(L.T("Reading audio: {0} of {1}  -  {2}", "Leggo l'audio: {0} di {1}  -  {2}"), d, t, Scanner.Current));
            };
            Shown += (s, e) =>
            {
                Action place = () => { split.SplitterDistance = 310; right.SplitterDistance = Math.Max(300, right.Width - 300); };
                if (WindowState != FormWindowState.Minimized) place();
                else   // started minimized: there is no room for the panes until the window opens
                {
                    EventHandler opened = null;
                    opened = (s2, e2) => { if (WindowState == FormWindowState.Minimized) return; Resize -= opened; BeginInvoke(place); };
                    Resize += opened;
                }
                CheckUpdate();
                if (probe == null) { btnScan.Enabled = false; MessageBox.Show(this, Tools.MissingText("ffprobe", L.T("reads the audio tracks", "legge le tracce audio")), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (start.Length > 1 || (start.Length == 1 && File.Exists(start[0]))) { AddToIndex(start); return; }
                string first = start.Length > 0 ? start[0] : Cache.Roots.Count > 0 ? Cache.ALL : "";   // without arguments opens the whole index
                if (first == Cache.ALL) StartQuiet();
                else if (first != "") { txtPath.Text = first; StartScan(true); }
            };
            watch.Tick += (s, e) => WatchTick(); watch.Start();
            FormClosing += (s, e) => { if (copying != null && !copying.MayClose(e.CloseReason == CloseReason.UserClosing)) { e.Cancel = true; return; }
                if (moves.Count > 0 && e.CloseReason == CloseReason.UserClosing && MessageBox.Show(this, L.T("Moves still in the queue: ", "Spostamenti ancora in coda: ") + moves.Count + L.T(".\n\nThey will not be done. Close anyway?", ".\n\nNon verranno fatti. Chiudo lo stesso?"), "Movie quality checker", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { e.Cancel = true; return; }
                moves.Clear(); removals.Clear(); watch.Stop(); StopBars(); Scanner.Cancel = true; Cache.Save(); };
#if !LINUX
            FormClosing += (s, e) => { if (!e.Cancel && mixing != null) mixing.Close(); };
#endif
            // the child processes end and the temporary folder is deleted before leaving
            FormClosed += (s, e) => { Thread a = analysis; if (a != null && a.IsAlive) { StopAnalysis(); a.Join(5000); } };
            FillRoots();
            BuildDirs(); BuildTree(); FillList();   // last: selecting a list fills the view, which must already have its columns
        }

        void BuildTree()
        {
            filling = true; tree.BeginUpdate(); tree.Nodes.Clear();   // emptying the tree moves the selection: that is not a user choice
            TreeNode sec = null, selected = null, film = null; List<Film> here = films.Where(InFolder).ToList();
            foreach (Group g in Group.All)
            {
                int n = here.Count(g.Match);
                TreeNode t = new TreeNode(g.Name + "  (" + n + ")") { Tag = g };
                if (n == 0) t.ForeColor = Color.Gray;
                if (g.Section == null) { tree.Nodes.Add(t); film = t; if (n > 0) t.ForeColor = Color.MidnightBlue; }
                else
                {
                    Group head = Group.Sections[g.Section];
                    if (sec == null || sec.Tag != head)
                    {
                        sec = new TreeNode(head.Name + "  (" + here.Count(head.Match) + ")") { Tag = head, ForeColor = g.ForAudio ? Color.MidnightBlue : Color.SteelBlue };
                        (g.ForAudio ? tree.Nodes : film.Nodes).Add(sec);
                        if (head == cur) selected = sec;
                    }
                    if (g.Warn && n > 0) t.ForeColor = Color.DarkRed;
                    sec.Nodes.Add(t);
                }
                if (g == cur) selected = t;
            }
            tree.ExpandAll(); tree.SelectedNode = selected; tree.EndUpdate(); filling = false;
            if (tree.Nodes.Count > 0) tree.Nodes[0].EnsureVisible();
        }

        bool InFolder(Film f) { return (folder == "" || Cache.Under(f.FullPath, folder)) && Found(f); }
        // All the searched words must be in the name, in any order
        bool Found(Film f) { return txtFind.Text.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).All(w => f.Name.IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0); }
        protected override bool ProcessCmdKey(ref Message m, Keys k)
        {
            if (k != (Keys.Control | Keys.F)) return base.ProcessCmdKey(ref m, k);
            txtFind.Focus(); txtFind.SelectAll(); return true;
        }

        void PickDir(DirNode n)
        {
            if (Busy) return;
            folder = n.Dir; SyncPath(); BuildTree(); FillList();
        }

        // One node for each index folder, with the subfolders that contain movies or audio inside.
        // Single files go under the folder they are in.
        void BuildDirs()
        {
            foreach (DirNode n in map.Values) if (n.Nodes.Count > 0) { if (n.IsExpanded) open.Add(n.Dir); else open.Remove(n.Dir); }
            leaf.Clear(); filling = true; dirs.BeginUpdate(); dirs.Nodes.Clear(); map.Clear();
            DirNode all = new DirNode { Dir = "" }; dirs.Nodes.Add(all);
            // If several index folders share a parent they go under it: short names and clear position
            HashSet<string> shared = new HashSet<string>(Cache.Roots.Select(r => Cache.FileRoots.Contains(r) ? Path.GetDirectoryName(r) : r).Distinct(StringComparer.OrdinalIgnoreCase)
                .GroupBy(d => Path.GetDirectoryName(d) ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Key != "" && g.Count() > 1).Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            Func<string, DirNode> topNode = d =>
            {
                string up = Path.GetDirectoryName(d) ?? "";
                return shared.Contains(up) ? Node(Node(all, up, up), d, Path.GetFileName(d)) : Node(all, d, d);
            };
            foreach (string r in Cache.Roots)
            {
                string dir = Cache.FileRoots.Contains(r) ? Path.GetDirectoryName(r) : r;
                DirNode n = topNode(dir);
                if (Scanner.Missing.Contains(r)) n.ToolTipText = L.T("Unreachable", "Non raggiungibile");
            }
            foreach (Film f in films.OrderBy(f => f.FullPath, StringComparer.CurrentCultureIgnoreCase))
            {
                string top = Cache.Covering(f.FullPath);
                if (top == null || Cache.FileRoots.Contains(top)) top = f.Dir;
                DirNode n = topNode(top);
                if (f.Dir.Length > top.Length && Cache.Under(f.Dir, top))
                    foreach (string part in f.Dir.Substring(top.TrimEnd(Os.Sep).Length + 1).Split(Os.Sep)) n = Node(n, n.Dir.TrimEnd(Os.Sep) + Os.S + part, part);
                leaf[f] = n;
            }
            all.Expand();
            foreach (DirNode n in all.Nodes) if (n.Nodes.Count > 0 && known.Add(n.Dir)) open.Add(n.Dir);   // main folders start expanded
            foreach (DirNode n in map.Values) if (open.Contains(n.Dir)) n.Expand();
            while (folder != "" && !map.ContainsKey(folder)) folder = Path.GetDirectoryName(folder) ?? "";   // emptied folder: go up
            DirNode sel = folder == "" ? all : map[folder];
            CountDirs(); dirs.SelectedNode = sel; dirs.EndUpdate(); sel.EnsureVisible(); filling = false;
        }
        readonly Dictionary<string, DirNode> map = new Dictionary<string, DirNode>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<Film, DirNode> leaf = new Dictionary<Film, DirNode>();
        readonly HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase), open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DirNode Node(DirNode parent, string path, string name)
        {
            DirNode n;
            if (!map.TryGetValue(path, out n)) { n = new DirNode { Dir = path, Name = name }; map[path] = n; parent.Nodes.Add(n); }
            return n;
        }

        // How many files of the list chosen on the left are in each folder, subfolders included
        void CountDirs()
        {
            if (dirs.Nodes.Count == 0) return;
            DirNode all = (DirNode)dirs.Nodes[0]; all.N = 0;
            foreach (DirNode n in map.Values) n.N = 0;
            foreach (Film f in films) { DirNode n; if (cur.Match(f) && Found(f) && leaf.TryGetValue(f, out n)) for (; n != null; n = (DirNode)n.Parent) n.N++; }
            dirs.BeginUpdate();
            foreach (DirNode n in map.Values)
            {
                n.Text = n.Name + (n.ToolTipText != "" ? L.T("  (unreachable)", "  (non raggiungibile)") : "  (" + n.N + ")");
                n.ForeColor = n.ToolTipText != "" ? Color.DarkRed : n.N == 0 ? Color.Gray : dirs.ForeColor;
            }
            all.Text = L.T("All folders  (", "Tutte le cartelle  (") + all.N + ")";
            dirs.EndUpdate();
        }

        string Rel(string dir)
        {
            string r = folder.TrimEnd(Os.Sep);
            if (r == "") return dir;   // whole index: full path
            if (dir.TrimEnd(Os.Sep).Equals(r, StringComparison.OrdinalIgnoreCase)) return L.T("(this folder)", "(questa cartella)");
            return dir.StartsWith(r + Os.S, StringComparison.OrdinalIgnoreCase) ? dir.Substring(r.Length + 1) : dir;
        }

        public static string Title(string id)
        {
            switch (id)
            {
                case "film": return L.T("Movie", "Film");
                case "anno": return L.T("Year", "Anno");
                case "tipo": return L.T("Type", "Tipo");
                case "altre": return L.T("Other languages (3D)", "Altre lingue (3D)");
                case "tracce": return L.T("Audio tracks", "Tracce audio");
                case "video": return "Video";
                case "hdr": return "HDR";
                case "aspetto": return "Aspect ratio";
                case "durata": return L.T("Duration", "Durata");
                case "dim": return L.T("Size", "Dimensione");
                case "cartella": return L.T("Folder", "Cartella");
                case "prova": return L.T("Speaker test", "Prova impianto");
                case "picco": return L.T("Best moments", "Momenti migliori");
                case "ita": return L.T("Italian", "Italiano");
                case "eng": return L.T("English", "Inglese");
                case "rus": return L.T("Russian", "Russo");
            }
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures).Where(x => x.ThreeLetterISOLanguageName == id).OrderBy(x => x.Name.Length).FirstOrDefault();
            return c == null ? id : CultureTitle(c);
        }
        static string CultureTitle(System.Globalization.CultureInfo c) { string name = L.It ? c.DisplayName : c.EnglishName; return char.ToUpper(name[0]) + name.Substring(1); }
        static HashSet<string> ShownLangs() { return new HashSet<string>(Cache.Columns.Select(c => c.Key).Where(Cache.IsLang)); }

        void FillList()
        {
            HashSet<string> shown = ShownLangs();
            IEnumerable<Film> q = films.Where(f => InFolder(f) && cur.Match(f)).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase);
            Func<Film, IComparable> key = f => SortKey(f, sortCol, shown);
            List<Film> rows = (sortAsc ? q.OrderBy(key) : q.OrderByDescending(key)).ToList();
            lv.BeginUpdate(); lv.Items.Clear();
            langCols = !cur.ForAudio || rows.Any(f => f.Speaks(shown));   // music: no language columns
            ShowColumns();
            foreach (Film f in rows)
                lv.Items.Add(new ListViewItem(lv.Columns.Cast<ColumnHeader>().Select(h => Cell(f, h.Name, shown)).ToArray(), -1) { Tag = f, UseItemStyleForSubItems = false });
            foreach (ColumnHeader h in lv.Columns)
                h.Text = (h.Name == "altre" && !langCols ? "Audio" : h.Name == "film" && cur.ForAudio ? L.T("Track", "Brano") : h.Name == "film" && cur.Files ? "File" : Title(h.Name)) + (h.Name == sortCol ? (sortAsc ? "  ^" : "  v") : "");
            lv.EndUpdate();
            lblDir.Text = cur.Name + "  -  " + Count(rows.Count) + ", " + Fmt(rows.Sum(f => f.Size)) + (folder == "" ? "" : "  -  in " + folder) + (txtFind.Text.Trim() == "" ? "" : L.T("  -  search \"", "  -  ricerca \"") + txtFind.Text.Trim() + "\"");
            UpdateSel();
        }

        IComparable SortKey(Film f, string id, HashSet<string> shown)
        {
            switch (id)
            {
                case "film": return f.Name.ToLowerInvariant();
                case "anno": return f.Year;
                case "altre": return f.OthersBut(shown).Select(t => t.Rank).DefaultIfEmpty(-1).Max();
                case "video": return f.Video;
                case "hdr": return f.HdrRank * 10000000L + f.Video;   // format and Dolby Vision profile first, then bitrate
                case "tracce": return f.Tracks.Count;
                case "durata": return f.Seconds;
                case "aspetto": return Math.Round(f.Ratio, 2) * 1000 + (f.Changes != "" ? 10 + Math.Round(new Film { Shape = f.Mostly }.Ratio, 2) : Math.Round(new Film { Shape = f.Real }.Ratio, 2));   // as shown: movies with bars next to each other, then those that change format, then by name
                case "dim": return f.Size;
                case "tipo": return Array.IndexOf(KINDS, f.Kind) * 10000000L + f.Video;   // best type first, then bitrate
                case "cartella": return f.Dir.ToLowerInvariant();
                case "prova": return string.IsNullOrEmpty(f.Scenes) ? -1 : Speakers.Points(f.Scenes);
                case "picco": Speakers.Scene peak = Speakers.Peak(f.Scenes); return peak != null ? peak.Percent : string.IsNullOrEmpty(f.Scenes) ? -2 : -1;
                default: Track best = f.Best(id); return best == null ? -1L : best.Rank;
            }
        }

        // Text, colour and bold of a cell
        ListViewItem.ListViewSubItem Cell(Film f, string id, HashSet<string> shown)
        {
            ListViewItem.ListViewSubItem c = new ListViewItem.ListViewSubItem { Font = lv.Font };   // stated: a cell replaced later would get the default font of Windows
            Color color = lv.ForeColor;
            switch (id)
            {
                case "film": c.Text = f.Name; if (f.NameLies || f.Incomplete) color = Color.DarkRed; break;
                case "prova": c.Text = string.IsNullOrEmpty(f.Scenes) ? "-" : Speakers.Points(f.Scenes) + (Speakers.Complete(f.Scenes) ? "" : " ?") + "   (" + Speakers.Summary(f.Scenes) + ")"; if (c.Text == "-") color = Color.Silver; break;
                case "picco":
                    Speakers.Scene top = Speakers.Peak(f.Scenes); c.Text = top != null ? top.Percent + L.T("   at ", "   a ") + TimeSpan.FromSeconds(top.Start).ToString(@"h\:mm\:ss") + "   (" + Speakers.Scenes(f.Scenes).Count(x => x.Zone == 'p') + ")" : string.IsNullOrEmpty(f.Scenes) ? "-" : "?"; if (top == null) color = Color.Silver; break;
                case "altre":
                    string others = f.Describe(f.OthersBut(shown));
                    c.Text = f.Err ?? others; if (f.Err != null) color = Color.DarkRed; else if (others.Contains("Atmos")) color = Color.RoyalBlue; break;
                case "video": c.Text = f.IsAudio || f.Err != null || f.Video < 0 ? "-" : f.VideoLabel; break;
                case "hdr":
                    c.Text = f.IsAudio || f.Err != null ? "-" : f.DvMark + f.HdrLabel;
                    color = f.IsAudio || f.Err != null || f.Dv == "" && f.HdrRank < 2 ? Color.Gray : f.Dv == "" ? Color.RoyalBlue : f.DvMark.StartsWith("\u2717") ? Color.Chocolate : Color.DarkViolet; break;
                case "anno": c.Text = f.Year > 0 ? f.Year.ToString() : "-"; if (f.Year == 0) color = Color.Silver; break;
                case "tracce": c.Text = f.Tracks.Count == 0 ? "-" : f.Tracks.Count.ToString(); break;   // all of them, commentary too: it takes space
                case "durata": c.Text = f.Seconds > 0 ? TimeSpan.FromSeconds(f.Seconds).ToString(@"h\:mm\:ss") : "-"; break;
                case "aspetto":
                    bool bars = !string.IsNullOrEmpty(f.Real) && f.Changes == ""; c.Text = f.RatioLabel + (f.FullPath == barsNow ? "  ..." : f.Changes != "" ? L.T("  variable ", "  variabile ") + f.Changes : bars ? "  \u2192  " + new Film { Shape = f.Real }.Ratio.ToString("0.00") : f.BarsUnknown ? "  ?" : ""); if (f.Imax != "") c.Text += (f.Changes != "" ? ", " : "  ") + f.Imax; if (bars) color = Color.Chocolate; break;
                case "dim": c.Text = Fmt(f.Size); break;
                case "cartella": c.Text = Rel(f.Dir); break;
                case "tipo": c.Text = f.Kind; color = f.Kind == "Blu-ray" ? Color.RoyalBlue : f.Kind == "Remux" ? Color.SeaGreen : f.Kind == "File" || f.Kind == "-" ? Color.Gray : lv.ForeColor; break;
                default:
                    Track t = f.Best(id);
                    c.Text = t == null ? "-" : t.Label;
                    color = t == null ? Color.Silver : t.Atmos ? Color.RoyalBlue : t.DtsX ? Color.DarkViolet : lv.ForeColor;
                    if (t != null && t.Is3D) c.Font = new Font(lv.Font, FontStyle.Bold);
                    break;
            }
            c.ForeColor = color;
            return c;
        }

        // Extra width on screen only, never saved: without language columns the others get wider
        int Extra(string id) { return (id == "altre" ? L.It ? 25 : 45 : id == "aspetto" ? 130 : 0) + (langCols ? 0 : id == "film" ? 140 : id == "altre" ? 60 : id == "cartella" ? 260 : 0); }   // the title of "altre" and the mark of the black bars are wider than the saved width

        // Columns to show now: the saved layout minus the ones this list does not need
        void ShowColumns()
        {
            var want = Cache.Columns.Where(c => !(cur.ForAudio && (c.Key == "video" || c.Key == "hdr" || c.Key == "aspetto" || c.Key == "tipo" || c.Key == "prova" || c.Key == "picco")) && (langCols || !Cache.IsLang(c.Key))).ToList();
            if (lv.Columns.Cast<ColumnHeader>().Select(h => h.Name + ":" + h.Width + ":" + h.DisplayIndex).SequenceEqual(want.Select((c, i) => c.Key + ":" + (c.Value + Extra(c.Key)) + ":" + i))) return;
            laying = true; lv.Columns.Clear();
            foreach (var c in want) lv.Columns.Add(Title(c.Key), c.Value + Extra(c.Key), c.Key == "video" || c.Key == "tracce" || c.Key == "durata" || c.Key == "dim" ? HorizontalAlignment.Right : HorizontalAlignment.Left).Name = c.Key;
            laying = false;
        }

        void SaveWidth(ColumnHeader h)
        {
            Cache.Columns = Cache.Columns.Select(c => c.Key == h.Name ? new KeyValuePair<string, int>(c.Key, Math.Max(0, h.Width - Extra(c.Key))) : c).ToArray();
        }

        // After a drag: columns not on screen keep their place
        void SaveOrder()
        {
            List<string> now = lv.Columns.Cast<ColumnHeader>().OrderBy(h => h.DisplayIndex).Select(h => h.Name).ToList();
            Queue<string> next = new Queue<string>(now);
            var byId = Cache.Columns.ToDictionary(c => c.Key);
            Cache.Columns = Cache.Columns.Select(c => now.Contains(c.Key) ? byId[next.Dequeue()] : c).ToArray();
            Cache.Save(); Rebuild();
        }

        void ToggleColumn(string id)
        {
            List<KeyValuePair<string, int>> c = Cache.Columns.ToList();
            if (c.RemoveAll(x => x.Key == id) > 0) { if (sortCol == id) { sortCol = "film"; sortAsc = true; } }
            else if (Cache.IsLang(id))
            {
                int at = c.FindLastIndex(x => Cache.IsLang(x.Key)); if (at < 0) at = c.FindIndex(x => x.Key == "film");
                c.Insert(at + 1, new KeyValuePair<string, int>(id, 208));
            }
            else c.Add(Cache.DefaultColumns.Where(x => x.Key == id).DefaultIfEmpty(new KeyValuePair<string, int>(id, 210)).First());
            Cache.Columns = c.ToArray(); Cache.Save(); Rebuild();
        }

        void ResetColumns() { Cache.Columns = Cache.DefaultColumns; Cache.Save(); Rebuild(); }

        List<string> KnownLangs() { return films.SelectMany(f => f.Tracks).Select(t => t.Lang).Concat(ShownLangs()).Where(Cache.IsLang).Distinct().OrderBy(Title, StringComparer.CurrentCultureIgnoreCase).ToList(); }

        // Tracks whose language the file does not state. One movie: each of them; more movies: only those with a single one, so nothing is set by mistake
        void FillLanguageMenu(ToolStripMenuItem item)
        {
            List<Film> sel = Sel(); bool blank = sel.Count > 1 && sel.Any(f => f.Tracks.Any(t => t.Lang == ""));
            List<KeyValuePair<Film, int>> open = new List<KeyValuePair<Film, int>>();
            foreach (Film f in sel)
            {
                List<int> n = Enumerable.Range(0, f.Tracks.Count).Where(i => blank ? f.Tracks[i].Lang == "" : f.Tracks[i].Unstated).ToList();
                if (n.Count == 1 || sel.Count == 1) open.AddRange(n.Select(i => new KeyValuePair<Film, int>(f, i)));
            }
            item.DropDownItems.Clear(); item.Enabled = !Busy && open.Count > 0;
            item.Text = L.T("Set the missing audio language", "Indica la lingua mancante dell'audio") + (sel.Count > 1 && open.Count > 0 ? "  (" + open.Count + " file" + (L.It || open.Count == 1 ? "" : "s") + ")" : "");
            if (sel.Count > 1 || open.Count == 1) { AddLanguages(item, open); return; }
            foreach (KeyValuePair<Film, int> x in open)
            {
                Track t = x.Key.Tracks[x.Value];
                ToolStripMenuItem one = new ToolStripMenuItem(((x.Value + 1) + ".  " + (t.Lang == "" ? "?" : t.Lang) + "  " + t.Label + "  " + t.Title).Replace("&", "&&"));
                AddLanguages(one, new List<KeyValuePair<Film, int>> { x }); item.DropDownItems.Add(one);
            }
        }
        void AddLanguages(ToolStripMenuItem item, List<KeyValuePair<Film, int>> to)
        {
            if (to.Count == 0) return;
            foreach (string code in KnownLangs())
            {
                string id = code;
                item.DropDownItems.Add(new ToolStripMenuItem(Title(id), null, (s, e) => SetLanguage(to, id)) { Checked = to.All(x => x.Key.Tracks[x.Value].Lang == id) });
            }
            item.DropDownItems.Add(new ToolStripSeparator());
            item.DropDownItems.Add(L.T("Another language...", "Altra lingua..."), null, (s, e) => { string id = AskLanguage(); if (id != "") SetLanguage(to, id); });
            if (to.Any(x => x.Key.Tracks[x.Value].Set)) item.DropDownItems.Add(L.T("Not stated", "Non indicata"), null, (s, e) => SetLanguage(to, ""));
        }
        void SetLanguage(List<KeyValuePair<Film, int>> to, string id)
        {
            foreach (KeyValuePair<Film, int> x in to) Cache.SetLang(x.Key, x.Value, id);
            Cache.Save(); Rebuild();
        }

        // Every language the system knows: name shown -> code
        static SortedDictionary<string, string> AllLanguages()
        {
            SortedDictionary<string, string> all = new SortedDictionary<string, string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var g in System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures).Where(c => c.Name != "" && Cache.IsLang(c.ThreeLetterISOLanguageName)).GroupBy(c => c.ThreeLetterISOLanguageName))
                all[CultureTitle(g.OrderBy(c => c.Name.Length).First())] = g.Key;
            return all;
        }
        // Code of a typed language: its name or its three letters; "" = not valid
        static string LangCode(string text, IDictionary<string, string> all)
        {
            string id; text = text.Trim();
            if (all.TryGetValue(text, out id)) return id;
            id = Scanner.Norm(text); return text.Length == 3 && Cache.IsLang(id) ? id : "";
        }
        string AskLanguage()
        {
            SortedDictionary<string, string> all = AllLanguages();
            using (Form d = new Form { Text = L.T("Audio language", "Lingua dell'audio"), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = new Font("Segoe UI", 9.5f) })
            {
                FlowLayoutPanel box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Padding = new Padding(12) };
                box.Controls.Add(new Label { AutoSize = true, Text = L.T("Choose a language, or type its name or its three-letter code:", "Scegli una lingua, oppure scrivi il nome o il codice di tre lettere:") });
                ComboBox list = new ComboBox { Width = 360, MaxDropDownItems = 16 }; list.Items.AddRange(all.Keys.ToArray());
                if (Os.Win) { list.AutoCompleteMode = AutoCompleteMode.SuggestAppend; list.AutoCompleteSource = AutoCompleteSource.ListItems; }
                Button ok = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = "OK", DialogResult = DialogResult.OK, Enabled = false }, no = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = L.T("Cancel", "Annulla"), DialogResult = DialogResult.Cancel };
                list.TextChanged += (s, e) => ok.Enabled = LangCode(list.Text, all) != "";
                FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink }; buttons.Controls.Add(ok); buttons.Controls.Add(no);
                box.Controls.Add(list); box.Controls.Add(buttons); d.Controls.Add(box); d.AcceptButton = ok; d.CancelButton = no;
                return d.ShowDialog(this) == DialogResult.OK ? LangCode(list.Text, all) : "";
            }
        }

        void FillColumnsMenu(ToolStripMenuItem menuItem)
        {
            menuItem.DropDownItems.Clear();
            Action<string> add = id =>
            {
                ToolStripMenuItem item = new ToolStripMenuItem(Title(id)) { Checked = Cache.Columns.Any(c => c.Key == id), Enabled = id != "film" };
                item.Click += (s, e) => ToggleColumn(id);
                menuItem.DropDownItems.Add(item);
            };
            foreach (string id in Cache.BASE) add(id);
            menuItem.DropDownItems.Add(new ToolStripSeparator());
            foreach (string id in KnownLangs()) add(id);
            menuItem.DropDownItems.Add(new ToolStripSeparator());
            menuItem.DropDownItems.Add(L.T("Reset columns", "Ripristina le colonne"), null, (s, e) => ResetColumns());
        }
        public static string Fmt(long b) { return b >= 1073741824L ? (b / 1073741824.0).ToString("N1") + " GB" : (b / 1048576.0).ToString("0") + " MB"; }
        string Noun(int n) { return cur.ForAudio ? (n == 1 ? L.T("track", "brano") : L.T("tracks", "brani")) : cur.Files ? (n == 1 ? "file" : L.T("files", "file")) : n == 1 ? L.T("movie", "film") : L.T("movies", "film"); }
        string Count(int n) { return n + " " + Noun(n); }
        List<Film> Sel() { return lv.SelectedItems.Cast<ListViewItem>().Select(i => (Film)i.Tag).ToList(); }
        DataObject DragData() { return new DataObject(DataFormats.FileDrop, Sel().Select(f => f.FullPath).ToArray()); }
        void SelectAll() { lv.BeginUpdate(); foreach (ListViewItem i in lv.Items) i.Selected = true; lv.EndUpdate(); }
        bool Busy { get { return worker != null && worker.IsAlive && !quiet; } }
        Thread analysis; volatile string preparing; DateTime analysisStart;   // preparing: shown instead of the movie, null = none
        // Movies waiting for the sound analysis, and those being analysed: one for each disk, because two reads on the same one slow each other down. Both are used locked on soundQueue
        readonly List<Film> soundQueue = new List<Film>(); readonly List<SoundJob> soundJobs = new List<SoundJob>();
        public sealed class SoundJob
        {
            public Film Film; public string Disk; public int Number; public volatile int Percent; public volatile bool Bars;   // Bars: the same read also gives the black bars
            public readonly Speakers.Job Work = new Speakers.Job(); public readonly Stopwatch Watch = new Stopwatch(); public int TimedAt; public double TimeLeft, TimeAt;
        }
        static readonly int Together = Math.Max(1, Math.Min(3, Environment.ProcessorCount / 8));   // movies at once: the decoding needs the processor too
        volatile string soundFailed; volatile int soundIndex, soundDone; volatile bool soundNoSpace, soundStopped;
        // visible progress of the sound analysis, above the list
        readonly Panel soundPanel = new Panel { Dock = DockStyle.Top, Height = 66, Visible = false, BackColor = Color.LightYellow, Padding = new Padding(8, 6, 8, 8) };
        readonly Label soundText = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false, ForeColor = Color.Black };
        readonly ProgressBar soundProg = new ProgressBar { Dock = DockStyle.Bottom, Height = 14 };
        readonly Button btnPause = Small(), btnStop = Small(), btnQueue = Small(), btnBarsPause = Small(), btnBarsStop = Small(), btnBarsQueue = Small(); static Button Small() { return new Button { AutoSize = true, UseVisualStyleBackColor = true }; }
        // the same for the black bars asked by the user
        readonly Panel barsPanel = new Panel { Dock = DockStyle.Top, Height = 66, Visible = false, BackColor = Color.AliceBlue, Padding = new Padding(8, 6, 8, 8) };
        readonly Label barsText = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false, ForeColor = Color.Black };
        readonly ProgressBar barsProg = new ProgressBar { Dock = DockStyle.Bottom, Height = 14 };
#if !LINUX
        bool askedTrueHdd; volatile bool fetchTrueHdd;
#endif
        bool Analysing { get { return analysis != null && analysis.IsAlive; } }
        readonly System.Windows.Forms.Timer soundTimer = new System.Windows.Forms.Timer { Interval = 300 };
        readonly Panel scenePanel = new Panel { Dock = DockStyle.Right, Visible = false };
        int sceneCol = -1; bool sceneAsc;   // -1 = as analysed: by speaker, best first
        readonly Label sceneHead = new Label { Dock = DockStyle.Top, Height = 50, AutoEllipsis = true };
        readonly ListView sceneList = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };

        static bool CanAnalyse(Film f) { return !f.Downloading && !f.IsAudio && f.Err == null && f.Key != null && Speakers.Pick(f.Tracks) != null; }

        bool Queued(Film f) { lock (soundQueue) return soundQueue.Any(q => q.Key == f.Key) || soundJobs.Any(j => j.Film.Key == f.Key); }

        // Starts the analysis of the selected movies, or adds them to the one already running
        void FindScenes()
        {
            List<Film> add = Sel().Where(f => CanAnalyse(f) && !Queued(f)).Select(f => f.Copy()).ToList();
            if (add.Any(f => !Speakers.Complete(f.Scenes))) add.RemoveAll(f => Speakers.Complete(f.Scenes));   // only what is missing; if nothing is, measure again
            AddSound(add);
        }
        // Scenes and black bars of the selected movies. When both are missing the movie is read once (see AnalyseOne); the black bars alone need only a few points
        void CheckBoth()
        {
            if (Busy || probe == null) return;
            List<Film> sel = Sel().Where(f => !f.IsAudio && !Queued(f)).ToList(); Func<Film, bool> sound = f => CanAnalyse(f) && !Speakers.Complete(f.Scenes);
            bool missing = sel.Any(f => sound(f) || f.BarsDue);   // if nothing is, everything again
            AddBars(sel.Where(f => f.CanLookForBars && (!missing || f.BarsDue)));   // those found together with the sound leave this queue by themselves
            List<Film> add = sel.Where(f => CanAnalyse(f) && (!missing || sound(f))).Select(f => f.Copy()).ToList(); if (!missing) foreach (Film f in add) f.Real = f.Mostly = null;
            AddSound(add);
        }
        void AddSound(List<Film> add)
        {
            if (Busy || probe == null || add.Count == 0) return;
            string here = AppDomain.CurrentDomain.BaseDirectory;
            if (Tools.Find("ffmpeg", here) == null) { MessageBox.Show(this, Tools.MissingText("ffmpeg", L.T("decodes the sound", "decodifica l'audio")), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
#if !LINUX
            if (!askedTrueHdd && Os.Win && Environment.Is64BitOperatingSystem && Tools.Find("truehdd", here) == null && add.Any(f => { Track t = Speakers.Pick(f.Tracks); return t.Atmos && t.Codec == "truehd"; }))
            {
                askedTrueHdd = true;
                fetchTrueHdd = MessageBox.Show(this, L.T("To rate the height channels the app needs truehdd, a small free program (1.4 MB) from github.com/truehdd. Download it?", "Per valutare i canali in alto serve truehdd, un piccolo programma gratuito (1,4 MB) da github.com/truehdd. Scaricarlo?"), "Movie quality checker", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
            }
#endif
            lock (soundQueue) soundQueue.AddRange(add);
            if (analysis != null) { ShowAnalysis(); return; }   // still set until AnalysisDone, which starts again if it finds something new
            soundIndex = 0; soundDone = 0; soundFailed = null; soundNoSpace = false; analysisStart = DateTime.Now;
            StartAnalysis();
        }

        void StartAnalysis(bool paused = false)
        {
            soundStopped = false; Speakers.Paused = paused; btnPause.Enabled = btnStop.Enabled = true; preparing = L.T("Preparing the sound analysis...", "Preparo l'analisi dell'audio...");
            analysis = new Thread(Analyse) { IsBackground = true };
            analysis.Start(); soundTimer.Start(); btnCancel.Enabled = true; ShowAnalysis(); soundPanel.Visible = true;
        }

        void StopAnalysis() { lock (soundQueue) { soundStopped = true; soundQueue.Clear(); foreach (SoundJob j in soundJobs) j.Work.Stop(); } }
        void PauseSound() { Speakers.Paused = !Speakers.Paused; ShowAnalysis(); }

        QueueWindow soundWindow, barsWindow;
        void ShowSoundQueue()
        {
            if (soundWindow != null) { soundWindow.Activate(); return; }
            soundWindow = new QueueWindow(this, L.T("Sound analysis queue", "Coda dell'analisi dell'audio"), SoundRows, OrderSound, TakeSound, () => Speakers.Paused, PauseSound, StopAnalysis);
            soundWindow.FormClosed += (s, e) => soundWindow = null; soundWindow.Show(this);
        }
        List<QueueWindow.Row> SoundRows()
        {
            lock (soundQueue) return soundJobs.Select(j => new QueueWindow.Row { Key = j.Film.FullPath, Text = j.Film.Name + "   " + j.Percent + "%", Running = true }).Concat(soundQueue.Select(f => new QueueWindow.Row { Key = f.FullPath, Text = f.Name })).ToList();
        }
        // Movies added meanwhile are not in the given order: they stay last
        static int Place(List<string> order, string path) { int i = order.IndexOf(path); return i < 0 ? int.MaxValue : i; }
        void OrderSound(List<string> paths) { lock (soundQueue) { List<Film> l = soundQueue.OrderBy(f => Place(paths, f.FullPath)).ToList(); soundQueue.Clear(); soundQueue.AddRange(l); } }
        // Also one being analysed: the next one takes its place
        void TakeSound(List<string> paths) { lock (soundQueue) { soundQueue.RemoveAll(f => paths.Contains(f.FullPath)); foreach (SoundJob j in soundJobs) if (paths.Contains(j.Film.FullPath)) j.Work.Stop(); } }

        // Background thread: gives each free disk the first movie in the queue that is on it
        void Analyse()
        {
            string here = AppDomain.CurrentDomain.BaseDirectory, ffmpeg = Tools.Find("ffmpeg", here);
#if !LINUX
            if (fetchTrueHdd) { fetchTrueHdd = false; preparing = L.T("Downloading truehdd...", "Scarico truehdd..."); try { Tools.DownloadTrueHdd(); } catch { } }   // without it the height is not rated
#endif
            string truehdd = Tools.Find("truehdd", here); preparing = null;
            while (true)
            {
                SoundJob job = null;
                lock (soundQueue)
                {
                    if (soundJobs.Count == 0 && soundQueue.Count == 0) break;
                    int k = Speakers.Paused || soundJobs.Count >= Together ? -1 : soundQueue.FindIndex(q => soundJobs.All(j => j.Disk != Os.Disk(q.FullPath)));
                    if (k >= 0) { soundJobs.Add(job = new SoundJob { Film = soundQueue[k], Disk = Os.Disk(soundQueue[k].FullPath), Number = ++soundIndex }); soundQueue.RemoveAt(k); }
                }
                if (job == null) { Thread.Sleep(100); continue; }
                new Thread(() => { try { AnalyseOne(job, ffmpeg, truehdd); } finally { lock (soundQueue) soundJobs.Remove(job); } }) { IsBackground = true }.Start();
            }
            try { BeginInvoke(new Action(AnalysisDone)); } catch { }
        }
        void AnalyseOne(SoundJob job, string ffmpeg, string truehdd)
        {
            Film q = job.Film;
            try
            {
                Film now = new Film { FullPath = q.FullPath, Name = q.Name, IsDisc = q.IsDisc, Probe = Scanner.Media(q) };
                Scanner.Read(now, probe, false);   // the stream numbers are not in the index
                Track t = Speakers.Pick(now.Tracks);
                if (now.Err != null || t == null) throw new IOException(now.Err ?? L.T("no track with 6 or more channels", "nessuna traccia con 6 o pi\u00f9 canali"));
                Speakers.Sound s = Speakers.Complete(q.Scenes) ? null : Speakers.Reload(q.Key, t.Stream); string real = null, mostly = null;
                if (s == null)
                {
                    // the whole movie is read anyway: the black bars, if not known, come from the same read
                    job.Bars = q.BarsDue; Action<string> pictures = file => { Film k = q.Copy(); string found = new TrackCopy(ffmpeg, probe) { Gentle = true }.Real(k, file); mostly = k.Mostly; real = found; };
                    while (s == null)
                        try { s = Speakers.Measure(job.Work, ffmpeg, probe, truehdd, now.Probe, t.Stream, t.Atmos && t.Codec == "truehd", now.Seconds, p => job.Percent = p, job.Bars ? pictures : null); }
                        catch (IOException) { if (!job.Bars || job.Work.Cancel) throw; job.Bars = false; }   // the pictures could not be copied: the sound alone
                    try { Speakers.Keep(q.Key, t.Stream, s); } catch { }
                }
                if (s.Note == "nd") soundNoSpace = true;
                string result = Speakers.Rate(s.Front, s.Sides, s.Rear, s.Up, s.Back, s.All, s.Moved).Replace("|", (s.Note == "" ? "" : " " + s.Note) + "|");
                bool first; lock (soundQueue) { first = !Cache.AnyScenes(); Cache.SetScenes(q.Key, result); soundDone++; }
                Cache.Save();
                try { BeginInvoke(new Action(() => { if (real != null) { SetReal(q.Key, real, mostly); barsAsked.Remove(q.FullPath); } Analysed(q.Key, result, first); })); } catch { }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { lock (soundQueue) soundFailed = (soundFailed == null ? "" : soundFailed + "; ") + q.Name + ": " + ex.Message; }
        }
        void Analysed(string key, string result, bool first)
        {
            foreach (Film f in films) if (f.Key == key) f.Scenes = result;
            if (first && Cache.Columns.All(c => c.Key != "prova"))
            {
                // next to the name, where it is seen without scrolling
                List<KeyValuePair<string, int>> cols = Cache.Columns.ToList(); cols.Insert(cols.FindIndex(c => c.Key == "film") + 1, new KeyValuePair<string, int>("prova", 410)); if (cols.All(c => c.Key != "picco")) cols.Insert(cols.FindIndex(c => c.Key == "prova") + 1, new KeyValuePair<string, int>("picco", 165));
                Cache.Columns = cols.ToArray();
            }
            Cache.Save(); Rebuild();
        }

        void AnalysisDone()
        {
            bool more; lock (soundQueue) more = soundQueue.Count > 0;
            if (more) { StartAnalysis(Speakers.Paused); return; }   // added while the last one was ending
            soundTimer.Stop(); soundPanel.Visible = false; analysis = null; btnCancel.Enabled = worker != null && worker.IsAlive;
            lblStatus.Text = (soundStopped ? L.T("Sound analysis stopped. ", "Analisi dell'audio interrotta. ") : "") + L.T("Movies analysed: ", "Film analizzati: ") + soundDone + "."
                + (soundNoSpace ? L.T("  Height skipped: less than 10 GB free on the temporary drive.", "  Alto non misurato: meno di 10 GB liberi sul disco temporaneo.") : "")
                + (soundFailed == null ? "" : L.T("  Not analysed: ", "  Non analizzato: ") + soundFailed);
        }

        // Time left for the movie being analysed, worked out at every new percent and then counted down; the pauses do not count
        static string SoundLeft(SoundJob j)
        {
            if (Speakers.Paused) j.Watch.Stop(); else j.Watch.Start();
            double gone = j.Watch.Elapsed.TotalSeconds; int p = j.Percent;
            if (p != j.TimedAt && gone > 5) { j.TimedAt = p; j.TimeAt = gone; j.TimeLeft = gone * (100 - p) / Math.Max(1, p); }
            return L.T("Time left: ", "Tempo rimanente: ") + (j.TimedAt == 0 ? L.T("working it out...", "lo sto calcolando...") : TrackWindow.TimeLeft(Math.Max(0, j.TimeLeft - gone + j.TimeAt)));
        }

        void ShowAnalysis()
        {
            string[] waiting; SoundJob[] now; lock (soundQueue) { waiting = soundQueue.Select(f => f.Name).ToArray(); now = soundJobs.ToArray(); }
            string text = preparing;
            if (text == null && now.Length == 1) text = string.Format(now[0].Bars ? L.T("Analysing the sound and the black bars {0} of {1}: {2}, {3}%", "Analisi dell'audio e delle bande nere {0} di {1}: {2}, {3}%") : L.T("Analysing the sound {0} of {1}: {2}, {3}%", "Analisi dell'audio {0} di {1}: {2}, {3}%"), now[0].Number, soundIndex + waiting.Length, now[0].Film.Name, now[0].Percent);
            if (text == null) text = now.Length == 0 ? L.T("Sound analysis", "Analisi dell'audio") : string.Format(L.T("Analysing {0} movies at once, on different disks", "Analisi di {0} film insieme, su dischi diversi"), now.Length);
            if (Speakers.Paused) text = L.T("Paused. ", "In pausa. ") + text;
            btnPause.Text = Speakers.Paused ? L.T("Resume", "Riprendi") : L.T("Pause", "Pausa"); btnStop.Text = waiting.Length > 0 || now.Length > 1 ? L.T("Cancel all", "Annulla tutto") : L.T("Cancel", "Annulla");
            if (!Busy) lblStatus.Text = text;
            soundText.Text = text + "   (" + (DateTime.Now - analysisStart).ToString(@"h\:mm\:ss") + ")\n"
                + (preparing != null || now.Length == 0 ? "" : now.Length == 1 ? SoundLeft(now[0]) + (waiting.Length > 0 ? L.T(" for this movie", " per questo film") : "") + "   " : string.Concat(now.Select(j => j.Film.Name + ", " + j.Percent + "%" + (j.Bars ? L.T(", with the black bars", ", con le bande nere") : "") + ".   " + SoundLeft(j) + "\n")))
                + (waiting.Length > 0 ? L.T("Queue: ", "In coda: ") + string.Join("; ", waiting) : L.T("The scenes will appear at the bottom right when the movie is done. Right-click other movies to add them to the queue.", "Le scene compaiono in basso a destra quando il film \u00e8 finito. Clic destro su altri film per metterli in coda."));
            int high = 66 + (now.Length > 1 ? now.Length * soundText.Font.Height : 0), percent = now.Length == 0 ? 0 : (int)now.Average(j => j.Percent); if (soundPanel.Height != high) soundPanel.Height = high;
            soundProg.Style = percent == 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous; soundProg.Value = Math.Max(0, Math.Min(100, percent));
        }
        // Which track the scenes were found in: the player often starts with another one, where they sound different
        static string RatedText(Film f)
        {
            Track t = Speakers.Pick(f.Tracks); if (t == null) return "";
            return "\n" + L.T("Rated track: ", "Traccia valutata: ") + (t.Lang == "" ? "?" : Title(t.Lang)) + ", " + t.Label + "." + (f.Tracks.Count < 2 ? "" : L.T(" Choose it in the player (A key in MPC-BE).", " Sceglila nel lettore (tasto A in MPC-BE)."));
        }
        void ShowScenes(Film f)
        {
            bool show = f != null && !string.IsNullOrEmpty(f.Scenes);
            scenePanel.Visible = show; txtInfo.WordWrap = show;
            string key = show ? f.FullPath + "|" + f.Scenes : "";
            if (key == (string)sceneList.Tag) return;
            sceneList.Tag = key; sceneList.Items.Clear();
            if (!show) return;
            sceneHead.Text = L.T("Score ", "Punteggio ") + Speakers.Points(f.Scenes) + ":  " + Speakers.Summary(f.Scenes) + L.T("  (1 to 5)\nHow much the movie uses those speakers, not how good yours are.", "  (da 1 a 5)\nQuanto il film usa quei diffusori, non quanto sono buoni i tuoi.") + RatedText(f);
            foreach (Speakers.Scene s in Speakers.Scenes(f.Scenes).OrderByDescending(x => x.Zone == 'p'))
                sceneList.Items.Add(new ListViewItem(new string[] { TimeSpan.FromSeconds(s.Start).ToString(@"h\:mm\:ss"), Speakers.ZoneName(s.Zone), s.Length > 0 ? TimeSpan.FromSeconds(s.Length).ToString(@"m\:ss") : "", s.Zone == 'p' ? s.Percent.ToString() : "", s.Zone == 'p' ? "" : s.Percent + "%" }) { Tag = s });
            SortScenes();
        }

        void SortScenes()
        {
            if (sceneCol < 0) return;
            Func<ListViewItem, IComparable> key = i => { Speakers.Scene s = (Speakers.Scene)i.Tag; return sceneCol == 0 ? s.Start : sceneCol == 1 ? (IComparable)i.SubItems[1].Text : sceneCol == 2 ? s.Length : (s.Zone == 'p') == (sceneCol == 3) ? s.Percent : -1; };   // 3: score of the best moments, 4: percent of the scenes
            List<ListViewItem> all = sceneList.Items.Cast<ListViewItem>().ToList(); ListViewItem chosen = all.FirstOrDefault(i => i.Selected);
            all = (sceneAsc ? all.OrderBy(key) : all.OrderByDescending(key)).ToList();
            sceneList.BeginUpdate(); sceneList.Items.Clear(); sceneList.Items.AddRange(all.ToArray());
            if (chosen != null) { chosen.Selected = true; chosen.Focused = true; chosen.EnsureVisible(); }
            for (int c = 0; c < sceneList.Columns.Count; c++) sceneList.Columns[c].Text = sceneList.Columns[c].Text.Split(new[] { "  " }, StringSplitOptions.None)[0] + (c != sceneCol ? "" : sceneAsc ? "  ^" : "  v");
            sceneList.EndUpdate();
        }

        void PlayScene()
        {
            List<Film> s = Sel(); if (s.Count != 1 || sceneList.SelectedItems.Count != 1) return;
            Play(s[0], SceneStart());
        }
        int SceneStart() { return Math.Max(0, ((Speakers.Scene)sceneList.SelectedItems[0].Tag).Start - 5); }

        void UpdateSel()
        {
            List<Film> s = Sel();
            ShowScenes(s.Count == 1 ? s[0] : null);
            btnMove.Enabled = s.Count > 0 && !Busy; btnCsv.Enabled = lv.Items.Count > 0;
            btnMove.Text = s.Count == 0 ? L.T("Move selected to...", "Sposta selezionati in...") : s.Count == 1 ? string.Format(L.T("Move this {0} to...", "Sposta il {0} in..."), Noun(1)) : string.Format(L.T("Move {0} to...", "Sposta {0} in..."), Count(s.Count));
            lblSel.Text = s.Count == 0 ? L.T("Select one or more rows (Ctrl or Shift + click).", "Seleziona una o pi\u00f9 righe (Ctrl o Maiusc + clic).") : s.Count + L.T(" selected, ", " selezionati, ") + Fmt(s.Sum(f => f.Size));
            if (s.Count != 1) { txtInfo.Text = L.T("Select a row to see all its audio tracks.", "Seleziona una riga per vedere tutte le sue tracce audio."); return; }
            StringBuilder sb = new StringBuilder(s[0].FullPath + "\r\n");
            if (s[0].Err != null) sb.AppendLine(L.T("Error: ", "Errore: ") + s[0].Err);
            if (s[0].Downloading) sb.AppendLine(L.T("In a downloads folder: still incomplete, so only the basic data are read. The app checks the rest when the movie leaves that folder.", "In una cartella dei download: \u00e8 ancora incompleto, quindi leggo solo i dati di base. L'app controlla il resto quando il film esce da quella cartella."));
            else if (!string.IsNullOrEmpty(s[0].Gaps))
                sb.AppendLine(string.Format(L.T("Incomplete: about {0}% of the file is missing or empty.  [{1}]\r\nThe download or the copy probably did not finish: get the file again.", "Incompleto: manca o \u00e8 vuoto circa il {0}% del file.  [{1}]\r\nProbabilmente il download o la copia non sono finiti: riprendi il file."), Integrity.Percent(s[0].Gaps), s[0].Gaps));
            Track tested = string.IsNullOrEmpty(s[0].Scenes) || s[0].Scenes.StartsWith("h") ? null : Speakers.Pick(s[0].Tracks);
            if (!string.IsNullOrEmpty(s[0].Scenes) && Speakers.Peak(s[0].Scenes) == null)
                sb.AppendLine(L.T("Best moments not looked for yet: find the scenes again to complete the test.", "Momenti migliori non ancora cercati: ripeti la ricerca delle scene per completare la prova."));
            if (tested != null && tested.Is3D)
                sb.AppendLine(s[0].Scenes.Contains(" nt|") ? L.T("Height and movement not rated: truehdd was missing.", "Alto e movimento non valutati: mancava truehdd.")
                    : tested.Atmos && tested.Codec == "truehd" ? L.T("Height could not be read from this file.", "Non \u00e8 stato possibile leggere l'alto da questo file.")
                    : L.T("Height and movement cannot be read for this audio format.", "Per questo formato audio l'alto e il movimento non si possono leggere."));
            if (s[0].Video > 0) sb.AppendLine("  Video: " + s[0].VideoLabel + (s[0].VideoEst ? L.T("   (estimated: the file does not state it)", "   (stimato: il file non lo dichiara)") : ""));
            if (!s[0].IsAudio && s[0].Err == null && !string.IsNullOrEmpty(s[0].HdrLabel)) sb.AppendLine(L.T("  Format: ", "  Formato: ") + (s[0].Hdr == null ? L.T("not read yet", "da leggere") : s[0].HdrInfo));
            if (s[0].Err == null && s[0].ElHelp != "") sb.AppendLine("  " + s[0].ElHelp.Replace("\n", "\r\n  "));
            if (s[0].Err == null && s[0].DvHelp != "") sb.AppendLine("  " + s[0].DvHelp.Replace("\n", " "));
            if (s[0].Err == null && s[0].LightText != "") sb.AppendLine(L.T("  Brightness: ", "  Luminosit\u00e0: ") + s[0].LightText);
            Track rated = string.IsNullOrEmpty(s[0].Scenes) ? null : Speakers.Pick(s[0].Tracks);
            foreach (Track t in s[0].Tracks)
                sb.AppendLine(string.Format("  {0,-5}{1,-32}{2,-15}{3}{4}", t.Lang == "" ? "?" : t.Lang, t.Label, t.Quality, t.Title, t.Extra ? L.T("   [commentary or audio description: not counted]", "   [commento o audiodescrizione: non conta]") : "") + (t.Set ? L.T("   [language set by you]", "   [lingua indicata da te]") : "") + (t == rated ? L.T("   [rated for the scenes]", "   [valutata per le scene]") : ""));
            if (s[0].Tracks.Any(t => t.Guessed)) sb.AppendLine(L.T("  ? = language not stated in the file, guessed from the track title or the file name", "  ? = lingua non dichiarata nel file, dedotta dal titolo della traccia o dal nome del file"));
            txtInfo.Text = sb.ToString();
        }

        void FillRoots()
        {
            string keep = txtPath.Text;
            txtPath.Items.Clear();
            if (Cache.Roots.Count > 0) txtPath.Items.Add(Cache.ALL);
            txtPath.Items.AddRange(Cache.Roots.Where(r => !Cache.FileRoots.Contains(r)).ToArray());
            txtPath.Text = keep; UpdateForget(); Watch();
        }

        // Watching: Windows or the NAS report changes in the index folders, and only that spot is checked
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Dictionary<string, FileSystemWatcher> eyes = new Dictionary<string, FileSystemWatcher>();
        readonly HashSet<string> lost = new HashSet<string>();
        readonly Dictionary<string, DateTime> dirty = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);   // changed place -> when to look at it
        volatile bool setting; bool moving; string[] delta; string missingBefore; DateTime lastWatch, lastFull = DateTime.UtcNow;

        // Each new notification on the same place delays the check: a copy in progress is read when it is finished
        void Note(string p, int seconds)
        {
            if (Scanner.Skipped(p)) return;
            int i = (p + Os.S).IndexOf(Os.S + "BDMV" + Os.S, StringComparison.OrdinalIgnoreCase); if (i > 0) p = Cache.Norm(p.Substring(0, i));   // inside a Blu-ray the disc is what counts
            lock (dirty) dirty[p] = DateTime.UtcNow.AddSeconds(seconds);
        }

        // Off the UI thread: a NAS that is off can take a long time
        void Watch()
        {
            if (setting) { lastWatch = DateTime.MinValue; return; }
            lastWatch = DateTime.UtcNow; setting = true;
            string[] want = Cache.Roots.ToArray(); HashSet<string> single = new HashSet<string>(Cache.FileRoots);
            ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    lock (eyes)
                    {
                        foreach (string r in eyes.Keys.Where(k => !want.Contains(k)).ToList()) { eyes[r].Dispose(); eyes.Remove(r); }
                        foreach (string r in want.Where(w => !eyes.ContainsKey(w)))
                            try { eyes[r] = Eye(r, single.Contains(r)); if (lost.Remove(r)) Note(r, 3); } catch { lost.Add(r); }   // retried every minute
                    }
                }
                finally { setting = false; }
            });
        }

        FileSystemWatcher Eye(string r, bool file)
        {
            FileSystemWatcher w = file ? new FileSystemWatcher(Path.GetDirectoryName(r), Path.GetFileName(r)) : new FileSystemWatcher(r) { IncludeSubdirectories = true };
            w.InternalBufferSize = 65536; w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
            w.Created += (s, e) => Note(e.FullPath, 3); w.Deleted += (s, e) => Note(e.FullPath, 3);
            w.Changed += (s, e) => { if (Scanner.IsMedia(e.FullPath)) Note(e.FullPath, 8); };
            w.Renamed += (s, e) =>
            {
                Note(e.OldFullPath, 3); Note(e.FullPath, 3);
                if (file && Scanner.IsMedia(e.FullPath)) try { BeginInvoke(new Action(() => { Cache.Moved(r, e.FullPath); FillRoots(); })); } catch { }
            };
            // Lost connection or too many notifications at once: check the whole entry again
            w.Error += (s, e) => { lock (eyes) { FileSystemWatcher old; if (eyes.TryGetValue(r, out old) && old == w) eyes.Remove(r); lost.Add(r); } w.Dispose(); Note(r, 3); };
            w.EnableRaisingEvents = true;
            return w;
        }

        void WatchTick()
        {
            TrackCopy looking = barsCopy; if (looking != null && SoundDisks().Contains(Os.Disk(barsNow))) looking.Stop();   // the sound reads that disk now: this goes back in line
            ShowBars();
            if (moves.Count > 0 && !relocating && !moving && !Busy) { Relocate(); return; }
            if (probe == null || worker != null || moving || dragOut || menu.Visible || dirMenu.Visible || (Visible && !CanFocus)) return;   // the list must not change under your hands
            DateTime now = DateTime.UtcNow; List<string> due;
            if ((now - lastWatch).TotalSeconds > 60) Watch();
            bool playing = Scanner.Playing;
            if ((now - lastFull).TotalMinutes > 10 && !playing) { lastFull = now; foreach (string r in Cache.Roots) Note(r, 0); }   // safety net: file listing only, a couple of seconds
            lock (dirty) { due = dirty.Where(d => d.Value <= now).Select(d => d.Key).ToList(); foreach (string p in due) dirty.Remove(p); }
            due = due.Where(p => Cache.Covering(p) != null || Cache.Roots.Any(r => Cache.Under(r, p)) || films.Any(f => Cache.Under(f.FullPath, p))).ToList();
            due = due.Where(p => !due.Any(o => o.Length < p.Length && Cache.Under(p, o))).ToList();
            if (due.Count == 0) { NextBars(playing); return; }
            delta = due.ToArray(); missingBefore = string.Join("|", Scanner.Missing.ToArray());
            quiet = true; started = DateTime.Now; Launch(delta, playing ? 1 : 3, null, false, true);
        }

        // What changed, in words; "" = nothing
        string Difference(List<Film> old)
        {
            Dictionary<string, Film> was = old.GroupBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            HashSet<string> now = new HashSet<string>(films.Select(f => f.FullPath), StringComparer.OrdinalIgnoreCase);
            List<Film> added = films.Where(f => !was.ContainsKey(f.FullPath)).ToList(), removed = was.Values.Where(f => !now.Contains(f.FullPath)).ToList();
            int changed = films.Count(f => was.ContainsKey(f.FullPath) && (was[f.FullPath].Key != f.Key || was[f.FullPath].Err != f.Err)), moved = 0;
            foreach (Film f in added.ToList()) { Film o = removed.FirstOrDefault(x => Cache.SameFile(x.Key, f.Key)); if (o != null) { removed.Remove(o); added.Remove(f); moved++; } }
            return string.Join(", ", new string[] { moved > 0 ? L.T("moved or renamed ", "spostati o rinominati ") + moved : null, added.Count > 0 ? L.T("added ", "aggiunti ") + added.Count : null, removed.Count > 0 ? L.T("removed ", "tolti ") + removed.Count : null, changed > 0 ? L.T("changed ", "cambiati ") + changed : null }.Where(x => x != null).ToArray());
        }
        string SavedRoot() { string p = Cache.Norm(txtPath.Text); return Cache.Roots.FirstOrDefault(r => r.Equals(p, StringComparison.OrdinalIgnoreCase)); }
        void UpdateForget() { btnForget.Enabled = !Busy && txtPath.Text != "" && SavedRoot() != null; }
        void Forget()
        {
            string r = SavedRoot(); if (r != null) ForgetRoot(r);
        }
        // The top box follows the folder chosen on the right: "Scan" updates only that one
        void SyncPath() { txtPath.Text = Cache.Roots.Count == 0 ? "" : folder != "" && Cache.Covering(folder) != null ? folder : Cache.ALL; }

        void ForgetRoot(string r)
        {
            if (Busy) return;
            StopQuiet(); Cache.Remove(r); films.RemoveAll(f => Cache.Under(f.FullPath, r));
            Cache.Excluded = Cache.Excluded.Where(x => !Cache.Under(x, r)).ToArray();
            if (Cache.Under(folder, r)) folder = "";
            Cache.RememberAll();
            Cache.Save(); FillRoots(); SyncPath(); BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = L.T("Removed from the index: ", "Tolta dall'indice: ") + r + L.T("  (the files were not touched)", "  (i file non sono stati toccati)");
        }
        // Folder that stays where it is but is no longer mapped
        void Exclude(string d)
        {
            if (Busy) return;
            StopQuiet(); Cache.Excluded = Cache.Excluded.Where(x => !Cache.Under(x, d)).Concat(new string[] { d }).ToArray();
            films.RemoveAll(f => Cache.Under(f.FullPath, d)); folder = Path.GetDirectoryName(d) ?? "";
            Cache.Save(); SyncPath(); BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = L.T("Excluded: ", "Esclusa: ") + d + L.T("  (the files were not touched)", "  (i file non sono stati toccati)");
        }
        // Marks a folder where movies are still arriving, or clears the mark: then they are checked like the others
        void MarkDownloads(string d)
        {
            if (Busy) return; bool on = !Cache.Downloads.Contains(d); StopQuiet();
            Cache.Downloads = Cache.Downloads.Where(x => !Cache.Under(x, d)).Concat(on ? new string[] { d } : new string[0]).ToArray();
            Cache.Save(); BuildTree(); FillList(); StartQuiet(false);
        }
        void Include(string d)
        {
            Cache.Excluded = Cache.Excluded.Where(x => x != d).ToArray(); Cache.Save();
            AddToIndex(new string[] { d });
        }
        void ForgetFiles()
        {
            StopQuiet(); List<Film> s = Sel().Where(f => Cache.FileRoots.Contains(f.FullPath)).ToList();
            foreach (Film f in s) { string r = Cache.Roots.First(x => x.Equals(f.FullPath, StringComparison.OrdinalIgnoreCase)); Cache.Remove(r); films.Remove(f); }
            Cache.Save(); FillRoots(); BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = L.T("Removed from the index: ", "Tolti dall'indice: ") + L.N(s.Count, "file", L.T("files", "file")) + L.T("  (the files were not touched)", "  (i file non sono stati toccati)");
        }

        // Right click: reads the chosen files again even if already in memory
        // Black bars of the selected movies, before all the others
        void AskBars()
        {
            AddBars(Sel().Where(f => !f.IsAudio));
        }
        void AddBars(IEnumerable<Film> add)
        {
            foreach (Film f in add) { barsFailed.Remove(f.Key ?? ""); if (!barsAsked.Contains(f.FullPath)) barsAsked.Add(f.FullPath); }
            TrackCopy other = barsCopy; if (other != null && barsAsked.Count > 0 && !barsAsked.Contains(barsNow)) other.Stop();   // it goes back in line
            ShowBars();
        }
        // Is this point of the list on that column, or on its header?
        bool Over(string column, int x)
        {
            if (lv.Items.Count == 0 || !lv.Columns.ContainsKey(column)) return false;
            ColumnHeader c = lv.Columns[column]; int left = lv.Items[0].Bounds.Left + lv.Columns.Cast<ColumnHeader>().Where(h => h.DisplayIndex < c.DisplayIndex).Sum(h => h.Width);   // Items[0]: how far the list is scrolled sideways
            return x >= left && x < left + c.Width;
        }
        void ReadAgain()
        {
            string[] p = Sel().Select(f => f.FullPath).Where(x => File.Exists(x) || Directory.Exists(x)).ToArray();
            if (p.Length > 0 && !Busy && probe != null) AskBars();
            if (p.Length > 0) AddToIndex(p, null, true); else lblStatus.Text = L.T("File not reachable: the previous data stays.", "File non raggiungibile: restano i dati di prima.");
        }

        // Folders and files dropped on the window, or the path to scan (show: selected at the end)
        void AddToIndex(string[] paths, string show = null, bool force = false)
        {
            if (Busy || probe == null) return;
            int added = 0, already = 0, ignored = 0; List<string> valid = new List<string>(), merged = new List<string>();
            foreach (string raw in paths)
            {
                string p = Cache.Norm(raw); bool dir = Directory.Exists(p);
                if (!dir && !(File.Exists(p) && Scanner.IsMedia(p))) ignored++;
                else
                {
                    valid.Add(p);
                    Cache.Excluded = Cache.Excluded.Where(x => !Cache.Under(p, x)).ToArray();   // asked by the user: back into the index
                    if (Cache.Covering(p) != null) already++; else { merged.AddRange(Cache.AddRoot(p, !dir)); added++; }
                }
            }
            string skipped = ignored == 0 ? "" : L.T("  Ignored ", "  Ignorati ") + ignored + L.T(" (not movies or audio that can contain 3D sound).", " (non sono film o audio che possono contenere il 3D).");
            if (added + already == 0) { lblStatus.Text = L.T("Nothing to add.", "Niente da aggiungere.") + skipped; return; }
            int joined = merged.Count(m => !paths.Any(x => Cache.Norm(x).Equals(m, StringComparison.OrdinalIgnoreCase)));
            dropNote = L.T("Added to the index: ", "Aggiunti all'indice: ") + added + (already > 0 ? L.T(", already there: ", ", gi\u00e0 presenti: ") + already : "") + (joined > 0 ? L.T(", merged: ", ", uniti: ") + joined : "") + "." + skipped;
            if (show != null) dropNote = added == 0 ? L.T("Updated: ", "Aggiornata: ") + show : L.T("Added to the index: ", "Aggiunta all'indice: ") + show + (merged.Count > 0 ? L.T("  (merged: ", "  (unite: ") + string.Join(", ", merged.ToArray()) + ")" : "");
            if (force) dropNote = L.T("Reading again: ", "Rilettura chiesta per ") + L.N(valid.Count, "file", L.T("files", "file")) + ".";
            // Reads only what was added: the rest of the index stays as is, without waiting for the other disks
            recheck = quiet; StopQuiet();
            if (films.Count == 0) films = Cache.Known();
            Cache.RememberAll(); Cache.Save(); FillRoots();
            pending = show; started = DateTime.Now; Scanner.Total = 0; Scanner.Done = 0; Rebuild();
            Working(); Launch(valid.ToArray(), !force ? 6 : Scanner.Playing ? 1 : 3, null, force);
        }

        void StartScan(bool auto = false)
        {
            if (Busy || probe == null) return;
            if (txtPath.Text.Trim() == "") return;
            if (txtPath.Text.Trim().Equals(Cache.ALL, StringComparison.OrdinalIgnoreCase))
            {
                if (Cache.Roots.Count == 0) { txtPath.Text = ""; lblStatus.Text = L.T("The index is empty: drag folders or files here.", "L'indice \u00e8 vuoto: trascina qui cartelle o file."); return; }
                StopQuiet(); folder = ""; StartQuiet(); return;
            }
            string path = Cache.Norm(txtPath.Text);
            if (Directory.Exists(path) || File.Exists(path)) { AddToIndex(new string[] { path }, path); return; }
            if (!auto) { MessageBox.Show(this, L.T("Folder not found:\n", "Cartella non trovata:\n") + path, "Movie quality checker"); return; }
            lblStatus.Text = L.T("Folder not found: ", "Cartella non trovata: ") + path;
            if (Cache.Roots.Count > 0) StartQuiet(true);
        }        void Working()
        {
            btnScan.Enabled = btnBrowse.Enabled = txtPath.Enabled = btnForget.Enabled = false; btnCancel.Enabled = true;
            prog.Style = ProgressBarStyle.Marquee; prog.Visible = true; timer.Start();
        }

        void Launch(string[] what, int parallel, Action<List<Film>> listed, bool force = false, bool delta = false)
        {
            Thread me = null;
            me = new Thread(() =>
            {
                List<Film> r = null; string err = null;
                try { r = Scanner.Scan(what, probe, parallel, listed == null ? (Action<List<Film>>)null : l => { try { BeginInvoke(new Action(() => { if (me == worker) listed(l); })); } catch { } }, force, delta); } catch (Exception ex) { err = ex.Message; }
                try { BeginInvoke(new Action(() => { if (me == worker) ScanDone(r, err, what); })); } catch { }
            });
            worker = me; me.IsBackground = true; me.Start();
        }

        // Startup: shows last time's list at once and meanwhile checks what changed
        void StartQuiet(bool keepMessage = false)
        {
            Cache.RememberAll(); if (films.Count == 0) films = Cache.Known();
            Rebuild(); SyncPath(); lastFull = DateTime.UtcNow;
            quiet = true; started = DateTime.Now; Scanner.Total = 0; Scanner.Done = 0; Scanner.Cancel = false;
            lastTick = keepMessage ? "" : lblStatus.Text; btnCancel.Enabled = true; prog.Style = ProgressBarStyle.Marquee; prog.Visible = true; timer.Start();
            bool playing = Scanner.Playing;   // with a movie open reads one file at a time, so it does not steal bandwidth
            Launch(Cache.Roots.ToArray(), playing ? 1 : 6, l => { if (films.Count == 0) { films = l.Where(f => f.Tracks.Count > 0).ToList(); Rebuild(); Remember(); } });
        }
        // Black bars recorded in the video: looked for once in each movie, one at a time, when nothing else is running. By itself only on SSDs, elsewhere on request
        public static bool CheckBars = true;   // the tests change it
        Thread barsThread; TrackCopy barsCopy; string barsTool; readonly HashSet<string> barsFailed = new HashSet<string>();   // tried again when the app is reopened
        bool barsPaused; List<string> barsOrder = new List<string>();   // barsOrder: order chosen for the movies checked by themselves
        HashSet<string> SoundDisks() { lock (soundQueue) return new HashSet<string>(Speakers.Paused ? new string[0] : soundJobs.Select(j => j.Disk)); }
        // Movies waiting for the black bars: those asked for, then those on SSDs. Not those waiting for the sound: they get both in one read
        List<Film> BarsLine()
        {
            if (!CheckBars || barsTool == "") return new List<Film>();
            return barsAsked.Select(p => films.FirstOrDefault(f => f.FullPath == p && f.CanLookForBars)).Where(f => f != null)
                .Concat(films.Where(f => Cache.FindBars && f.BarsDue && Os.OnSsd(f.FullPath) && !barsFailed.Contains(f.Key) && !barsAsked.Contains(f.FullPath)).OrderBy(f => Place(barsOrder, f.FullPath)))
                .Where(f => f.FullPath != barsNow && !Queued(f)).ToList();
        }
        void PauseBars() { barsPaused = !barsPaused; TrackCopy c = barsCopy; if (c != null) c.Paused = barsPaused; ShowBars(); }
        void CancelBars() { TakeBars(BarsRows().Select(r => r.Key).ToList()); barsPaused = false; ShowBars(); }
        // Left alone until the app is reopened, or until asked for
        void TakeBars(List<string> paths)
        {
            foreach (string p in paths) { barsAsked.Remove(p); Film f = films.FirstOrDefault(x => x.FullPath == p); if (f != null && f.Key != null) barsFailed.Add(f.Key); }
            TrackCopy c = barsCopy; if (c != null && paths.Contains(barsNow)) c.Stop();
            ShowBars();
        }
        // Up to the last one asked for they all count as asked for: a movie moved above it was chosen by the user
        void OrderBars(List<string> paths)
        {
            int n = paths.FindLastIndex(p => barsAsked.Contains(p)) + 1; List<string> asked = barsAsked.Where(p => !paths.Contains(p)).Concat(paths.Take(n)).ToList();
            barsAsked.Clear(); barsAsked.AddRange(asked); barsOrder = paths.Skip(n).ToList(); ShowBars();
        }
        List<QueueWindow.Row> BarsRows()
        {
            TrackCopy c = barsCopy; List<QueueWindow.Row> r = BarsLine().Select(f => new QueueWindow.Row { Key = f.FullPath, Text = f.Name }).ToList();
            if (c != null) r.Insert(0, new QueueWindow.Row { Key = barsNow, Text = Path.GetFileName(barsNow.TrimEnd('\\', '/')) + "   " + (int)Math.Max(0, c.Percent) + "%", Running = true }); return r;
        }
        void ShowBarsQueue()
        {
            if (barsWindow != null) { barsWindow.Activate(); return; }
            barsWindow = new QueueWindow(this, L.T("Black bars queue", "Coda delle bande nere"), BarsRows, OrderBars, TakeBars, () => barsPaused, PauseBars, CancelBars);
            barsWindow.FormClosed += (s, e) => barsWindow = null; barsWindow.Show(this);
        }
        void NextBars(bool playing)
        {
            if (!CheckBars || barsPaused || barsThread != null || copying != null) return;
            barsAsked.RemoveAll(p => !films.Any(x => x.FullPath == p && x.CanLookForBars)); bool alone = !playing && DateTime.UtcNow >= barsNext; HashSet<string> busy = SoundDisks();
            Film f = BarsLine().FirstOrDefault(x => (alone || barsAsked.Contains(x.FullPath)) && !busy.Contains(Os.Disk(x.FullPath))); if (f == null) return; bool asked = barsAsked.Contains(f.FullPath);
            if (barsTool == null) barsTool = Tools.Find("ffmpeg", AppDomain.CurrentDomain.BaseDirectory) ?? ""; if (barsTool == "") return;
            Film q = f.Copy(); TrackCopy copy = barsCopy = new TrackCopy(barsTool, probe) { Gentle = !asked || barsAsked.Count > 1 }; bool late = false; string real = null, why = null;
            barsNow = q.FullPath; ShowShape(q.FullPath);
            barsThread = new Thread(() =>
            {
                int left = 300;   // seconds, without the pauses
                try { using (new System.Threading.Timer(x => { if (!copy.Paused && --left == 0) { late = true; copy.Stop(); } }, null, 1000, 1000)) real = copy.Real(q); } catch (OperationCanceledException) { } catch (Exception ex) { late = true; why = ex.Message; }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        barsThread = null; barsCopy = null; barsNow = null; barsNext = DateTime.UtcNow.AddSeconds(15);
                        if (real != null) SetReal(q.Key, real, q.Mostly); else if (late) barsFailed.Add(q.Key);
                        ShowShape(q.FullPath); ShowBars(); if (real == null && !late) return;   // stopped: it stays in line
                        if (barsAsked.Remove(q.FullPath)) lblStatus.Text = q.Name + ": " + (real == null ? L.T("black bars not checked. ", "bande nere non controllate. ") + (why ?? L.T("Reading too slow", "Lettura troppo lenta")) : real == "" ? L.T("no black bars to hide", "nessuna banda nera da nascondere") : L.T("black bars, the real ratio is ", "bande nere, il formato vero \u00e8 ") + new Film { Shape = real }.RatioLabel) + (real == null || q.Mostly == "" ? "" : L.T(". The format changes: mostly ", ". Il formato cambia: quasi sempre ") + new Film { Shape = q.Mostly }.RatioLabel);
                        ShowBars();
                    }));
                }
                catch { }
            }) { IsBackground = true };
            barsThread.Start(); ShowBars();
        }
        // Before a file is moved, changed or deleted: ffmpeg would keep it in use
        void StopBars() { TrackCopy c = barsCopy; Thread t = barsThread; if (c == null) return; c.Stop(); if (t != null) t.Join(3000); }
        void SetReal(string key, string real, string mostly)
        {
            Film known = Cache.Get(key); if (known != null) { known.Real = real; known.Mostly = mostly; Cache.Put(key, known); if (++barsDone % 10 == 0) Cache.Save(); }
            foreach (Film f in films.Where(f => f.Key == key).ToList()) { f.Real = real; f.Mostly = mostly; ShowShape(f.FullPath); }
        }
        // Draws again one cell of the Aspect ratio column
        void ShowShape(string path)
        {
            int at = lv.Columns.ContainsKey("aspetto") ? lv.Columns["aspetto"].Index : -1; if (at < 0) return;
            HashSet<string> shown = ShownLangs(); foreach (ListViewItem i in lv.Items) { Film f = (Film)i.Tag; if (f.FullPath == path && at < i.SubItems.Count) i.SubItems[at] = Cell(f, "aspetto", shown); }
        }
        int barsDone; DateTime barsNext;   // a pause between two movies
        string barsNow; readonly List<string> barsAsked = new List<string>();   // paths: the movie being checked, and those asked with "Read the data again", which come first
        readonly Label lblBars = new Label();
        // Bottom right: what the check is doing and how much is left
        void ShowBars()
        {
            List<Film> line = BarsLine(); int left = line.Count, asked = line.Count(f => barsAsked.Contains(f.FullPath)); string path = barsNow; TrackCopy copy = barsCopy;
            string name = path == null ? "" : Path.GetFileName(path.TrimEnd('\\', '/')), hold = barsPaused ? L.T("Paused. ", "In pausa. ") : ""; int percent = copy == null ? 0 : (int)Math.Max(0, Math.Min(100, copy.Percent));
            // asked for: the panel above the list. By itself: only a line at the bottom right
            bool mine = asked > 0 || path != null && barsAsked.Contains(path); if (barsPanel.Visible != mine) barsPanel.Visible = mine;
            if (mine)
            {
                barsText.Text = hold + (copy != null ? L.T("Looking for black bars: ", "Cerco le bande nere: ") + name + ", " + percent + "%"
                    : barsPaused || !line.Any(f => SoundDisks().Contains(Os.Disk(f.FullPath))) ? L.T("Black bars: about to start", "Bande nere: sto per cominciare") : L.T("Black bars: waiting for the sound analysis, which is reading the same disk", "Bande nere: in attesa dell'analisi dell'audio, che sta leggendo lo stesso disco"))
                    + "\n" + (left > 0 ? L.T("Queue: ", "In coda: ") + string.Join("; ", line.Select(f => f.Name)) : "");
                barsProg.Value = percent; btnBarsPause.Text = barsPaused ? L.T("Resume", "Riprendi") : L.T("Pause", "Pausa"); btnBarsStop.Text = left > 0 ? L.T("Cancel all", "Annulla tutto") : L.T("Cancel", "Annulla");
            }
            if (name.Length > 40) name = name.Substring(0, 40) + "...";
            lblBars.Text = mine ? "" : hold + (copy != null ? L.T("Looking for black bars: ", "Cerco le bande nere: ") + name + "  " + percent + "%" + (left > 0 ? L.T("  (then ", "  (poi altri ") + left + L.T(" more)", ")") : "") : left > 0 ? L.T("Black bars: waiting, movies left: ", "Bande nere: in attesa, film rimasti: ") + left : "");
        }

        void StopQuiet()
        {
            StopBars();
            if (!quiet) return;
            if (delta != null) { foreach (string p in delta) Note(p, 3); delta = null; }   // resumed later
            quiet = false; worker = null; Scanner.Stop(); timer.Stop(); prog.Visible = false; btnCancel.Enabled = false;
        }

        // Redraws everything keeping selected rows and list position
        void Rebuild()
        {
            HashSet<string> sel = new HashSet<string>(Sel().Select(f => f.FullPath)); int first = lv.TopItem == null ? 0 : lv.TopItem.Index;
            BuildDirs(); BuildTree(); FillList();
            foreach (ListViewItem i in lv.Items) if (sel.Contains(((Film)i.Tag).FullPath)) i.Selected = true;
            if (first > 0 && first < lv.Items.Count) lv.TopItem = lv.Items[first];
        }

        // To show at once next time
        void Remember()
        {
            Cache.Seen = films.Where(f => f.Err == null && f.Key != null).Select(f => f.Copy()).ToList();
            Cache.Save();
        }

        void ScanDone(List<Film> r, string err, string[] what)
        {
            bool check = quiet, again = recheck, auto = delta != null; quiet = recheck = false; delta = null; List<Film> old = films;
            worker = null; timer.Stop(); prog.Visible = false; btnScan.Enabled = btnBrowse.Enabled = txtPath.Enabled = true; btnCancel.Enabled = false; UpdateForget();
            string note = dropNote ?? L.T("In the index: folders ", "Nell'indice: cartelle ") + (Cache.Roots.Count - Cache.FileRoots.Count) + L.T(", single files ", ", file singoli ") + Cache.FileRoots.Count + "."; dropNote = null;
            if (pending != null) { folder = pending; pending = null; }
            if (r == null && auto) return;
            foreach (string p in Scanner.Later) Note(p, 10);
            if (r == null) { Rebuild(); lblStatus.Text = L.T("Cannot update, this is last time's list.  ", "Non riesco ad aggiornare, vedi l'elenco dell'ultima volta.  ") + err; return; }
            bool stop = Scanner.Cancel;
            // Only what was scanned changes. Other folders, unreachable ones (NAS off) and,
            // if interrupted, the files not reached yet stay as they were
            HashSet<string> seen = new HashSet<string>(r.Where(f => f.Err != null || f.Tracks.Count > 0).Select(f => f.FullPath), StringComparer.OrdinalIgnoreCase);
            films = films.Where(f => !seen.Contains(f.FullPath) && (stop || !what.Any(w => Cache.Under(f.FullPath, w)) || Scanner.Missing.Concat(Scanner.Later).Any(m => Cache.Under(f.FullPath, m))))
                .Concat(r.Where(f => seen.Contains(f.FullPath))).ToList();
            foreach (Film f in films) { Film k = f.Key == null ? null : Cache.Get(f.Key); if (k != null && k.Scenes != null) f.Scenes = k.Scenes; }
            List<string> gone = Scanner.Gone.Where(g => Cache.Roots.Contains(g)).ToList();
            foreach (string g in gone.Where(Cache.FileRoots.Contains).ToList())   // renamed: the entry follows the file
            {
                Film o = old.FirstOrDefault(f => f.FullPath.Equals(g, StringComparison.OrdinalIgnoreCase)); if (o == null) continue;
                List<Film> n = r.Where(f => f.Dir.Equals(Path.GetDirectoryName(g), StringComparison.OrdinalIgnoreCase) && Cache.SameFile(o.Key, f.Key) && Cache.Covering(f.FullPath) == null).ToList();
                if (n.Count == 1) { gone.Remove(g); Cache.Moved(g, n[0].FullPath); FillRoots(); }
            }
            if (gone.Count > 0) { foreach (string g in gone) Cache.Remove(g); FillRoots(); note += L.T("  No longer there, removed from the index: ", "  Non ci sono pi\u00f9, tolti dall'indice: ") + string.Join(", ", gone.Select(g => Path.GetFileName(g)).ToArray()); }
            if (auto)
            {
                string diff = Difference(old);
                if (diff == "" && gone.Count == 0 && missingBefore == string.Join("|", Scanner.Missing.ToArray())) return;
                Rebuild(); Remember(); if (diff != "") lblStatus.Text = L.T("Index updated automatically at ", "Indice aggiornato da solo alle ") + DateTime.Now.ToString("HH:mm") + ": " + diff + ".";
                return;
            }
            if (Scanner.Failed != null) note += L.T("  NOT READ AGAIN, the previous data stays: ", "  NON RILETTO, restano i dati di prima: ") + Scanner.Failed;
            if (Scanner.Missing.Count > 0) note += L.T("  UNREACHABLE: ", "  NON RAGGIUNGIBILI: ") + string.Join(", ", Scanner.Missing.ToArray());
            Rebuild(); if (!check) SyncPath(); if (!stop) Remember();
            lblStatus.Text = string.Format(L.T("{0}{1} and {5} in {2:0.0} seconds ({3} read now, the others already in memory). {4}", "{0}{1} e {5} in {2:0.0} secondi ({3} letti ora, gli altri gi\u00e0 in memoria). {4}"), stop ? L.T("Interrupted: ", "Interrotto: ") : "", L.N(films.Count(f => !f.IsAudio), L.T("movie", "film"), L.T("movies", "film")), (DateTime.Now - started).TotalSeconds, Scanner.Fresh, note, L.N(films.Count(f => f.IsAudio), L.T("track", "brano"), L.T("tracks", "brani")));
            if (again) StartQuiet(true);   // resumes the check interrupted by the drop
        }

        void ChangeLanguage(string code)
        {
            if (code == Cache.Lang || Busy || moving) return;
            Cache.Lang = code; Cache.Save();
            if (Os.Win) Application.Restart();
            else MessageBox.Show(this, L.T("Reopen the app to change the language.", "Riapri l'app per cambiare lingua."), "Movie quality checker");
        }

        void OpenDir(string d)
        {
            try { Process.Start("xdg-open", Os.Quote(d)); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Movie quality checker"); }
        }

        // Update: without network nothing happens
        // asked: from the menu, so it always answers
        void CheckUpdate(bool asked = false)
        {
            ThreadPool.QueueUserWorkItem(x =>
            {
                string answer = null;
                try
                {
                    Version v = Updater.Newer();
                    if (v != null) BeginInvoke(new Action(() => AskUpdate(v)));
                    else answer = string.Format(L.T("You have the latest version ({0}).", "Hai gi\u00e0 l'ultima versione ({0})."), Updater.Current);
                }
                catch (Exception ex) { answer = L.T("Could not check for updates: ", "Non riesco a controllare gli aggiornamenti: ") + ex.Message; }
                if (asked && answer != null) try { BeginInvoke(new Action(() => MessageBox.Show(this, answer, "Movie quality checker"))); } catch { }   // window already closed
            });
        }

        void AskUpdate(Version v)
        {
            if (MessageBox.Show(this, string.Format(L.T("Version {0} is out (you have {1}). Update now?", "\u00c8 uscita la versione {0} (hai la {1}). Aggiorno adesso?"), v, Updater.Current), "Movie quality checker", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    try
                    {
                        Updater.Replace(v);
                        BeginInvoke(new Action(() => { if (Os.Win) Application.Restart(); else MessageBox.Show(this, L.T("Updated: reopen the app", "Aggiornata: riapri l'app"), "Movie quality checker"); }));
                    }
                    catch (Exception ex) { BeginInvoke(new Action(() => MessageBox.Show(this, L.T("Update failed: ", "Aggiornamento non riuscito: ") + ex.Message + L.T("\n\nYou can download the app by hand from:\n", "\n\nPuoi scaricare l'app a mano da:\n") + Updater.URL, "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning))); }
                }
                catch { }   // window already closed
            });
        }

        string PickFolder(string text, string start)
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog { Description = text, ShowNewFolderButton = true })
            {
                if (Directory.Exists(start)) d.SelectedPath = start;
                return d.ShowDialog(this) == DialogResult.OK ? d.SelectedPath : null;
            }
        }

        void OpenFilm() { List<Film> s = Sel(); if (s.Count == 1) Play(s[0], -1); }

        // For Blu-rays the disc index, which leads to the main movie
        static string Entry(Film f) { string bd = Path.Combine(f.FullPath, "BDMV", "index.bdmv"); return f.IsDisc && File.Exists(bd) ? bd : f.FullPath; }

        // at: second to start from, -1 = the beginning
        void Play(Film f, int at)
        {
            // MPC-BE if installed (sends original Atmos and DTS), otherwise the default program
            string mpc = Players.MpcBe;

            bool mpcBe = Os.Win && File.Exists(mpc);
            try
            {
                if (Os.Win && !Advised(f, mpcBe)) return;
                if (at >= 0)
                {
                    // seeking needs the stream itself, not the disc index
                    string media = Scanner.Media(f), exe = mpcBe ? mpc : Os.Win ? Players.DefaultExe(media) : "", args = Players.Args(exe, media, at);
                    if (args != null) Process.Start(exe, args); else Process.Start(f.FullPath);
                }
                else if (mpcBe) Process.Start(mpc, "\"" + Entry(f) + "\"");
                else Process.Start(f.FullPath);
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Movie quality checker"); }
        }
#if !LINUX
        // A Kodi that is already open takes no new movie: it is asked to close first, never forced
        // Path of Kodi, asked the first time; null if the user gives up. running: the open ones, to be closed
        string AskKodi(out Process[] running)
        {
            string name = "Movie quality checker", exe = Cache.Kodi; running = null;
            if (!File.Exists(exe))
            {
                DialogResult answer = MessageBox.Show(this, L.T("Real Dolby Vision from Windows needs an unofficial test build of Kodi, an NVIDIA card and a Dolby Vision TV on HDMI. The normal Kodi is not enough.\n\nYes: I have it, choose its kodi.exe\nNo: open its download page", "Il Dolby Vision vero da Windows richiede una versione di prova non ufficiale di Kodi, una scheda NVIDIA e una TV Dolby Vision collegata in HDMI. Il Kodi normale non basta.\n\nS\u00ec: ce l'ho, scelgo il suo kodi.exe\nNo: apri la pagina per scaricarlo"), name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
                if (answer == DialogResult.No) Process.Start(Players.KODI_URL);
                if (answer != DialogResult.Yes) return null;
                using (OpenFileDialog d = new OpenFileDialog { Filter = "Kodi|kodi.exe", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return null;
                    Cache.Kodi = exe = d.FileName; Cache.Save();
                }
            }
            running = Process.GetProcessesByName("kodi");
            if (running.Length > 0 && MessageBox.Show(this, L.T("Kodi is already open and cannot receive another movie. Close it and open this one?", "Kodi \u00e8 gi\u00e0 aperto e non pu\u00f2 ricevere un altro film. Chiuderlo e aprire questo?"), name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return null;
            return exe;
        }
        static void CloseAll(Process[] running)
        {
            foreach (Process p in running) using (p) { p.CloseMainWindow(); if (!p.WaitForExit(20000)) throw new Exception(L.T("Kodi did not close: close it yourself and try again.", "Kodi non si \u00e8 chiuso: chiudilo tu e riprova.")); }
        }
        void OpenKodi(Film f, Track track, int at)
        {
            string name = "Movie quality checker"; Process[] running; string exe = AskKodi(out running); if (exe == null) return;
            Cursor = Cursors.AppStarting;
            Task.Factory.StartNew(() =>
            {
                string what = f.DvAdded ? Declared.Serve(f.FullPath, f.Dv, false) : Entry(f);
                if (what == null) throw new Exception(L.T("This file has no room for the Dolby Vision declaration: it can only play in HDR10.", "In questo file non c'\u00e8 spazio per la dichiarazione Dolby Vision: si pu\u00f2 vedere solo in HDR10."));
                CloseAll(running); KodiDriver.Restore();
                Process.Start(new ProcessStartInfo(exe, Players.KodiArgs(exe, what)) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
            }).ContinueWith(t =>
            {
                if (IsDisposed) return; Cursor = Cursors.Default;
                if (t.IsFaulted) { MessageBox.Show(this, t.Exception.GetBaseException().Message, name); return; }
                if (track == null && at < 0) return;
                // No message box here: it would take the screen from the movie
                Task.Factory.StartNew(() => (track == null || KodiLink.SetAudio(KodiLink.PORT, f.Tracks, track, 120) ? "" : L.T("Kodi did not take the audio track: choose it in Kodi.  ", "Kodi non ha accettato la traccia audio: sceglila in Kodi.  ")) + (at < 0 || KodiDriver.Seek(KodiLink.PORT, at, 120) ? "" : string.Format(L.T("Kodi did not go to {0}.", "Kodi non \u00e8 andato a {0}."), TimeSpan.FromSeconds(at).ToString(@"h\:mm\:ss"))), TaskCreationOptions.LongRunning)
                    .ContinueWith(a => { if (!IsDisposed && a.Result != "") lblStatus.Text = a.Result; }, TaskScheduler.FromCurrentSynchronizationContext());
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        // Dolby Vision in Kodi with the best track of each language, then the Atmos MIX for the languages without their own 3D audio.
        // at: second to start from, -1 = the beginning. false = nothing to choose
        bool FillOpenMenu(ToolStripItemCollection to, int at)
        {
            List<Film> sel = Sel(); Film f = sel.Count == 1 && !sel[0].IsAudio && sel[0].Err == null ? sel[0] : null; to.Clear(); bool kodi = File.Exists(Cache.Kodi); if (f == null || f.Dv == "" && !kodi && Mix.Dubs(f.Tracks).Count == 0) return false;
            Func<string, string> spoken = l => l == "" ? L.T("language not stated", "lingua non indicata") : L.It ? Title(l).ToLower() : Title(l);
            Func<IEnumerable<Track>, IEnumerable<Track>> sorted = l => l.OrderByDescending(x => x.Lang == L.T("eng", "ita")).ThenByDescending(x => x.Lang == "eng").ThenByDescending(x => x.Is3D).ThenBy(x => Title(x.Lang), StringComparer.CurrentCultureIgnoreCase);
            if (f.Dv != "" && !f.DvOnWindows && !f.DvAdded) to.Add(L.T("Dolby Vision: this version does not work from Windows", "Dolby Vision: questa versione non funziona da Windows")).Enabled = false;
            else if (f.Dv != "")
            {
                foreach (Track t in sorted(f.Tracks.Where(x => !x.Extra).Select(x => x.Lang).Distinct().Select(f.Best))) { Track track = t; to.Add("Dolby Vision + " + spoken(t.Lang) + ": " + t.Label, null, (s, e) => OpenKodi(f, track, at)); }
                if (to.Count == 0) to.Add("Dolby Vision", null, (s, e) => OpenKodi(f, null, at));
                if (f.DvAdded) to.Add(L.T("(keep this app open while it plays)", "(tieni aperta questa app durante il film)")).Enabled = false;
            }
            if (kodi && !f.DvOnWindows && !f.DvAdded) to.Add("Kodi", null, (s, e) => OpenKodi(f, at < 0 ? null : Speakers.Pick(f.Tracks), at));   // a scene: with the track it was found in
            if (to.Count > 0 && Mix.Dubs(f.Tracks).Count > 0) to.Add(new ToolStripSeparator());
            foreach (Track t in sorted(Mix.Dubs(f.Tracks)))
            {
                string lang = t.Lang, mix = string.Format(L.T("Atmos MIX: {0} sound, placed like the {1} Atmos", "MIX Atmos: audio in {0}, disposto come l'Atmos in {1}"), spoken(lang), spoken(Mix.Objects(f.Tracks).Lang)); bool free = !Busy && probe != null && mixing == null;
                if ((f.DvOnWindows || f.DvAdded) && !f.IsDisc && f.FullPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)) to.Add("Dolby Vision + " + mix + L.T("  (experimental)", "  (sperimentale)"), null, (s, e) => OpenMix(f, lang, Math.Max(0, at), true)).Enabled = free;
                to.Add(mix + (f.Dv != "" ? L.T("  (no Dolby Vision)", "  (senza Dolby Vision)") : ""), null, (s, e) => OpenMix(f, lang, Math.Max(0, at), false)).Enabled = free;
            }
            return true;
        }
        MixWindow mixing;
        void OpenMix(Film f, string lang, double from, bool dv)
        {
            string here = AppDomain.CurrentDomain.BaseDirectory, ffmpeg = Tools.Find("ffmpeg", here), truehdd = Tools.Find("truehdd", here), name = "Movie quality checker";
            if (ffmpeg == null) { MessageBox.Show(this, Tools.MissingText("ffmpeg", L.T("decodes the sound", "decodifica l'audio")), name, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (!dv && !File.Exists(Players.MpcBe)) { if (MessageBox.Show(this, L.T("The MIX plays the video in MPC-BE, a free player. Open its download page?", "Il MIX riproduce il video in MPC-BE, un lettore gratuito. Aprire la pagina per scaricarlo?"), name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) Process.Start(Players.URL); return; }
            bool fetch = truehdd == null;
            if (fetch && MessageBox.Show(this, L.T("To read the Atmos objects the app needs truehdd, a small free program (1.4 MB) from github.com/truehdd. Download it?", "Per leggere gli oggetti Atmos serve truehdd, un piccolo programma gratuito (1,4 MB) da github.com/truehdd. Scaricarlo?"), name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (f.IsDisc && Scanner.Split(f)) { MessageBox.Show(this, L.T("This disc splits the movie into several files: the MIX cannot play it yet.", "Questo disco divide il film in pi\u00f9 file: il MIX non pu\u00f2 ancora riprodurlo."), name); return; }
            Process[] running = null; string player = Players.MpcBe, address = null; if (dv && (player = AskKodi(out running)) == null) return;
            Film now = new Film { FullPath = f.FullPath, Name = f.Name, IsDisc = f.IsDisc, Probe = Scanner.Media(f) }; Cursor = Cursors.AppStarting;
            Task.Factory.StartNew(() => { if (fetch) truehdd = Tools.DownloadTrueHdd(); Scanner.Read(now, probe, false); if (!dv) return; address = Declared.Serve(f.FullPath, f.DvAdded ? f.Dv : null, true); if (address == null) throw new Exception(L.T("This file cannot be sent to Kodi without its sound.", "Questo file non si pu\u00f2 passare a Kodi senza il suo audio.")); CloseAll(running); }).ContinueWith(t =>   // the stream numbers are not in the index
            {
                Cursor = Cursors.Default; if (IsDisposed || mixing != null) return;
                Track original = Mix.Objects(now.Tracks); int k = f.Tracks.IndexOf(Mix.Dubs(f.Tracks).First(d => d.Lang == lang));   // same order; the language may have been set by the user
                if (t.IsFaulted || now.Err != null || original == null || k >= now.Tracks.Count) { MessageBox.Show(this, t.IsFaulted ? t.Exception.GetBaseException().Message : now.Err ?? L.T("The movie has changed: read its data again.", "Il film \u00e8 cambiato: rileggi i dati."), name); return; }
                mixing = new MixWindow(address, ffmpeg, truehdd, player, now.Probe, f.Name, now.Tracks[k], original, Title(lang), Title(original.Lang), from);
                mixing.FormClosed += (s, e) => mixing = null; mixing.Show();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
#endif
        static bool advised;   // once per run
        // false = do not open the movie
        bool Advised(Film f, bool mpcBe)
        {
            if (advised || !Cache.Advice || !Cache.Has3D) return true;
            string exe = mpcBe || f.IsDisc ? "" : Players.DefaultExe(f.FullPath);
            if (!Players.Advise(f.Atmos || f.DtsX, mpcBe, exe, f.IsDisc)) return true;
            advised = true;
            CheckBox never;
            using (Form d = Players.Dialog(f.Atmos ? "Atmos" : "DTS:X", Players.NameOf(exe), out never))
            {
                DialogResult answer = d.ShowDialog(this);
                if (answer == DialogResult.Cancel) return false;
                if (never.Checked) { Cache.Advice = false; Cache.Save(); }
                if (answer == DialogResult.OK) return true;
                Process.Start(Players.URL); return false;
            }
        }
        void CopyText(IEnumerable<string> l) { string t = string.Join("\r\n", l.ToArray()); if (t != "") Clipboard.SetText(t); }

        void ExportCsv()
        {
            using (SaveFileDialog d = new SaveFileDialog { Filter = L.T("CSV sheet (Excel)|*.csv", "Foglio CSV (Excel)|*.csv"), FileName = "movie-quality-checker.csv" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { Scanner.WriteCsv(d.FileName, lv.Items.Cast<ListViewItem>().Select(i => (Film)i.Tag)); lblStatus.Text = L.T("List saved to ", "Elenco salvato in ") + d.FileName; }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Movie quality checker"); }
            }
        }

        TrackWindow copying;
        static bool CanCopy(Film f) { return !f.Downloading && !f.IsAudio && !f.IsDisc && f.Err == null && f.Key != null && f.FullPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase); }
        // Fresh data of the selected movies, read in the background; then what the index knows more than the files is added
        void ReadTracks(List<Film> s, Action<Film[], int[], int[], List<string>> done)
        {
            int n = s.Count; Film[] now = new Film[n]; int[] width = new int[n], height = new int[n]; List<string> failed = new List<string>(); lblStatus.Text = L.T("Reading the tracks...", "Leggo le tracce..."); Cursor = Cursors.AppStarting;
            Task.Factory.StartNew(() => { for (int i = 0; i < n; i++) try { now[i] = TrackCopy.Read(s[i].FullPath, probe, out width[i], out height[i]); now[i].Key = s[i].Key; } catch (Exception ex) { failed.Add(s[i].Name + ": " + ex.Message); } }).ContinueWith(x =>
            {
                Cursor = Cursors.Default; lblStatus.Text = ""; if (IsDisposed) return;
                for (int i = 0; i < n; i++) if (now[i] != null && s[i].Tracks.Count == now[i].Tracks.Count) for (int k = 0; k < now[i].Tracks.Count; k++) { Track known = s[i].Tracks[k], t = now[i].Tracks[k]; if (known.Set) t.Lang = known.Lang; if (t.Kbps == 0) t.Kbps = known.Kbps; }
                done(now, width, height, failed);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        string CopyTool()
        {
            string ffmpeg = Tools.Find("ffmpeg", AppDomain.CurrentDomain.BaseDirectory); if (ffmpeg == null) MessageBox.Show(this, Tools.MissingText("ffmpeg", L.T("copies the tracks", "copia le tracce")), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return ffmpeg;
        }
        TrackWindow Copying(TrackCopy copy, string title)
        {
            copying = new TrackWindow(copy, title) { Waiting = () => removals.Count }; copying.FormClosed += (x, e) => { copying = null; if (!IsDisposed && !Disposing) BeginInvoke(new Action(NextRemoval)); }; copying.Show(); return copying;
        }
        // A third file with the best video and the sound of both
        void MergeTracks()
        {
            List<Film> s = Sel(); if (s.Count != 2 || Busy || moving || probe == null || copying != null || !s.All(CanCopy)) return; string ffmpeg = CopyTool(); if (ffmpeg == null) return;
            ReadTracks(s, (now, width, height, failed) =>
            {
                if (failed.Count > 0) { MessageBox.Show(this, string.Join("\n\n", failed.ToArray()), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (copying != null || Busy || moving) return;
                using (TrackChoice d = new TrackChoice(now, width, height, ShownLangs()) { Pick = x => PickFolder(L.T("Where should I save the new file? On another disk, such as an SSD, it takes less time.", "Dove salvo il nuovo file? Su un altro disco, per esempio un SSD, ci vuole meno tempo."), x) })
                {
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    int v = d.Video; string main = now[v].FullPath, other = now[1 - v].FullPath, target = TrackChoice.NewName(main, L.T("merged", "unito"), d.Folder); int[] keep = d.Kept(v), keepOther = d.Kept(1 - v); bool subtitles = d.Subtitles.Checked; double shift = 0;
                    TrackCopy copy = new TrackCopy(ffmpeg, probe); Copying(copy, Path.GetFileName(target)).Work(() => { string part = copy.Merge(main, keep, other, keepOther, subtitles, target, out shift); File.Move(part, target); }, false, error => Merged(error, target, shift));
                }
            });
        }

        bool CanCrop(Film f) { return CanCopy(f) && !f.Incomplete && !Trimming(f) && !leaving.Contains(f.FullPath); }
        // Hides the black bars recorded in the picture, or shows them again: only the header of the file changes
        void BlackBars()
        {
            List<Film> s = Sel(); if (s.Count != 1 || Busy || moving || probe == null || copying != null || !CanCrop(s[0])) return; string ffmpeg = CopyTool(); if (ffmpeg == null) return;
            string path = s[0].FullPath, name = s[0].Name, key = s[0].Key, whole = s[0].Shape, shape = null; double seconds = s[0].Seconds; TrackCopy copy = new TrackCopy(ffmpeg, probe) { Gentle = true }; int[] now = null, cut = null; int points = 0;
            TrackWindow window = Copying(copy, name); window.Quick = true;
            window.Work(() => { now = Bars.Get(path); if (!Bars.Any(now)) cut = copy.Measure(path, now[4], now[5], seconds, out points); }, false, error =>
            {
                Func<int, int, string> size = (w, h) => w + " x " + h + ",  " + new Film { Shape = w + ":" + h }.RatioLabel; string text;
                if (error != null) { window.Close(); if (!(error is OperationCanceledException)) MessageBox.Show(this, name + "\n\n" + error.Message, "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (cut == null) { foreach (Film f in films.Where(f => f.Key == key)) if (f.Cropped(now)) Cache.Put(key, f); FillList(); }
                if (cut != null) SetReal(key, Bars.Rest(whole, cut, now[4], now[5]), copy.Mostly(whole, now[4], now[5]));
                if (cut != null && !Bars.Any(cut)) { window.Close(); MessageBox.Show(this, name + "\n\n" + string.Format(L.T("No black bars to hide. I checked {0} points of the movie: in at least one the picture fills the whole frame ({1}).", "Nessuna banda nera da nascondere. Ho controllato {0} punti del film: in almeno uno l'immagine riempie tutto il fotogramma ({1})."), points, size(now[4], now[5])) + (copy.Mostly(whole, now[4], now[5]) == "" ? "" : "\n\n" + string.Format(L.T("This movie changes format: most of it is {0}, but some scenes are taller (IMAX).", "Questo film cambia formato: quasi tutto \u00e8 {0}, ma alcune scene sono pi\u00f9 alte (IMAX)."), new Film { Shape = copy.Mostly(whole, now[4], now[5]) }.Ratio.ToString("0.00"))), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                if (cut == null) text = string.Format(L.T("The black bars of this movie are hidden: {0}.\n\nShow them again, as in the original file ({1})?", "Le bande nere di questo film sono nascoste: {0}.\n\nLe mostro di nuovo, come nel file originale ({1})?"), size(now[4] - now[0] - now[2], now[5] - now[1] - now[3]), size(now[4], now[5]));
                else text = string.Format(L.T("Now: {0}\nWithout the black bars: {1}\nBlack lines: {2} above, {3} below, {4} on the left, {5} on the right (same in the {6} points checked)\n\nHide them? The file gets a note that tells the player not to show them: picture and sound do not change, and you can undo it from the same menu entry.\n\n- MPC-BE follows the note. VLC ignores it and still shows the bars.\n- If you are still sharing this file with a torrent program, it will no longer match the original.{7}",
                    "Adesso: {0}\nSenza le bande nere: {1}\nRighe nere: {2} sopra, {3} sotto, {4} a sinistra, {5} a destra (uguali nei {6} punti controllati)\n\nLe nascondo? Nel file scrivo un'indicazione che dice al lettore di non mostrarle: immagine e audio non cambiano, e puoi annullare dalla stessa voce del menu.\n\n- MPC-BE segue l'indicazione. VLC la ignora e mostra ancora le bande.\n- Se stai ancora condividendo il file con un programma torrent, non corrisponder\u00e0 pi\u00f9 all'originale.{7}"), size(now[4], now[5]), size(now[4] - cut[0] - cut[2], now[5] - cut[1] - cut[3]), cut[1], cut[3], cut[0], cut[2], points,
                    copy.Main == null ? "" : "\n\n" + string.Format(L.T("THIS MOVIE CHANGES FORMAT: most of it is {0}, but some scenes are taller (IMAX). I hide only what is black in the tallest scenes too, so nothing is lost: in the others thinner bars remain.", "QUESTO FILM CAMBIA FORMATO: quasi tutto \u00e8 {0}, ma alcune scene sono pi\u00f9 alte (IMAX). Nascondo solo ci\u00f2 che \u00e8 nero anche nelle scene pi\u00f9 alte, quindi non si perde nulla: nelle altre restano bande pi\u00f9 sottili."),
                        new Film { Shape = Bars.Rest(whole, copy.Main, now[4], now[5]) }.Ratio.ToString("0.00")));
                if (MessageBox.Show(this, name + "\n\n" + text, L.T("Black bars", "Bande nere"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) { window.Close(); return; }
                if (Busy || moving) { window.Close(); lblStatus.Text = L.T("Not done: another operation has started. Try again when it ends.", "Non fatto: \u00e8 partita un'altra operazione. Riprova quando finisce."); return; }
                StopQuiet(); moving = true; copy.Step = L.T("Writing the note in the file", "Scrivo l'indicazione nel file"); copy.Percent = -1;
                window.Work(() => { Bars.Set(path, cut ?? new int[4]); int w, h; shape = TrackCopy.Read(path, probe, out w, out h).Shape; }, true, failed =>
                {
                    moving = false; window.Close(); if (failed != null) { MessageBox.Show(this, name + "\n\n" + failed.Message, "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                    foreach (Film f in films.Where(f => f.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase))) { f.Shape = shape; f.Real = cut == null ? Bars.Rest(shape, now, now[4], now[5]) : ""; if (f.Key != null) Cache.Put(f.Key, f); }
                    Cache.Save(); FillList(); lblStatus.Text = (cut == null ? L.T("Black bars shown again: ", "Bande nere di nuovo visibili: ") : L.T("Black bars hidden: ", "Bande nere nascoste: ")) + name;
                });
            });
        }

        // Movies waiting for a new file with fewer audio tracks, made one after the other
        sealed class Removal { public Film Film; public int[] Keep; public bool Replace, Forever; public long Written; public string Ffmpeg; }
        readonly Queue<Removal> removals = new Queue<Removal>(); readonly List<string> removed = new List<string>(), notRemoved = new List<string>(); string removing = "";
        bool Trimming(Film f) { return f.FullPath.Equals(removing, StringComparison.OrdinalIgnoreCase) || removals.Any(r => r.Film.FullPath.Equals(f.FullPath, StringComparison.OrdinalIgnoreCase)); }
        // A disc in a folder; one that is a whole drive has no place for the new one
        static bool CanThin(Film f) { return !f.Downloading && f.IsDisc && f.Err == null && f.Key != null && f.Dir != ""; }
        static long Written(Film f) { return File.GetLastWriteTimeUtc(Scanner.Media(f)).Ticks; }
        bool CanRemove(Film f) { return (CanCopy(f) || CanThin(f)) && f.Tracks.Count > 1 && !Trimming(f) && !leaving.Contains(f.FullPath); }
        void RemoveTracks()
        {
            List<Film> s = Sel().Where(CanRemove).ToList(); if (s.Count == 0 || Busy || moving || probe == null) return; string ffmpeg = CopyTool(); if (ffmpeg == null) return;
            ReadTracks(s, (now, width, height, failed) =>
            {
                notRemoved.AddRange(failed);
                for (int i = 0; i < now.Length; i++)
                {
                    if (now[i] == null || now[i].Tracks.Count < 2 || !CanRemove(now[i])) continue;
                    using (TrackChoice d = new TrackChoice(new Film[] { now[i] }, new int[] { width[i] }, new int[] { height[i] }, ShownLangs(), now.Length == 1 ? null : (i + 1) + "/" + now.Length))
                        if (d.ShowDialog(this) == DialogResult.OK) removals.Enqueue(new Removal { Film = now[i], Keep = d.Kept(0), Replace = d.Replace.Checked, Forever = d.Forever, Written = Written(now[i]), Ffmpeg = ffmpeg });
                    NextRemoval();   // the first one starts while the others are chosen
                }
                NextRemoval();
            });
        }
        void NextRemoval()
        {
            if (copying != null || IsDisposed) return; removing = "";
            if (removals.Count == 0)
            {
                if (removed.Count + notRemoved.Count == 0 || OwnedForms.Any(f => f is TrackChoice)) return;
                string text = string.Join("\n\n", removed.ToArray()) + (notRemoved.Count == 0 ? "" : (removed.Count == 0 ? "" : "\n\n") + L.T("Not done:", "Non fatti:") + "\n" + string.Join("\n\n", notRemoved.ToArray())); bool bad = notRemoved.Count > 0;
                removed.Clear(); notRemoved.Clear(); MessageBox.Show(this, text, "Movie quality checker", MessageBoxButtons.OK, bad ? MessageBoxIcon.Warning : MessageBoxIcon.Information); return;
            }
            Removal r = removals.Dequeue(); removing = r.Film.FullPath; TrackCopy copy = new TrackCopy(r.Ffmpeg, probe); string part = null, target = TrackChoice.NewName(r.Film.FullPath, L.T("fewer tracks", "meno tracce"), null, r.Film.IsDisc);
            Copying(copy, r.Film.Name).Work(() =>
            {
                if (!Same(r)) throw new IOException(L.T("The file has changed in the meantime.", "Nel frattempo il file \u00e8 cambiato."));
                part = r.Film.IsDisc ? copy.Trim(r.Film, r.Keep, target) : copy.Trim(r.Film.FullPath, r.Keep, target); if (!r.Replace) Mover.Shift(part, target);
            }, false, error => Removed(error, r, copy, part, target));
        }
        static bool Same(Removal r) { Film f = r.Film; return (f.IsDisc ? Directory.Exists(f.FullPath) : File.Exists(f.FullPath)) && Disc.Size(f.FullPath) == f.Size && Written(f) == r.Written; }
        // The copy has ended: closes its window, and shows the error unless the user stopped it
        bool Failed(Exception error)
        {
            if (error == null) return false;
            copying.Close(); if (error is OperationCanceledException) lblStatus.Text = L.T("Copy stopped, nothing has changed.", "Copia interrotta, non \u00e8 cambiato niente.");
            else MessageBox.Show(this, error.Message, "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return true;
        }
        void Merged(Exception error, string target, double shift)
        {
            if (Failed(error)) return; copying.Close(); lblStatus.Text = L.T("Created ", "Creato ") + target;
            MessageBox.Show(this, string.Format(L.T("The new file is ready and checked ({0}):\n\n{1}\n\nThe two original files are still there.", "Il nuovo file \u00e8 pronto e controllato ({0}):\n\n{1}\n\nI due file originali sono ancora al loro posto."), Fmt(new FileInfo(target).Length), target)
                + (Math.Abs(shift) < 0.02 ? "" : string.Format(L.T("\n\nThe sound of the other file was moved by {0:0.00} seconds to stay in sync.", "\n\nL'audio dell'altro file \u00e8 stato spostato di {0:0.00} secondi per restare in sincrono."), shift))
                + (Cache.Covering(target) != null ? "" : L.T("\n\nThat folder is not in the index: drag the file into the app to see it in the list.", "\n\nQuella cartella non \u00e8 nell'indice: trascina il file nell'app per vederlo nell'elenco.")), "Movie quality checker");
        }
        void Removed(Exception error, Removal r, TrackCopy copy, string part, string target)
        {
            Film old = r.Film;
            if (error is OperationCanceledException) { removals.Clear(); copying.Close(); lblStatus.Text = L.T("Copy stopped, nothing has changed for this movie.", "Copia interrotta, per questo film non \u00e8 cambiato niente."); return; }
            if (error != null) { notRemoved.Add(old.Name + "\n" + error.Message); copying.Close(); return; }
            if (!r.Replace) { removed.Add(string.Format(L.T("{0}\nThe new file is ready and checked, {1} less. The original is still there.", "{0}\nIl nuovo file \u00e8 pronto e controllato, {1} in meno. L'originale \u00e8 ancora al suo posto."), Path.GetFileName(target), Fmt(old.Size - Disc.Size(target)))); copying.Close(); return; }
            if (Busy || moving)   // a scan or a move is running: waits, Cancel keeps both files
            {
                copying.Work(() => { while ((Busy || moving) && !copy.Cancel) Thread.Sleep(300); }, false, x => { if (copy.Cancel) Kept(old, part, target); else Removed(null, r, copy, part, target); }); return;
            }
            if (!Same(r)) { Kept(old, part, target); return; }
            long size = Disc.Size(part); StopQuiet(); moving = true; string key = old.IsDisc ? Cache.KeyOf(new FileInfo(Scanner.Media(new Film { IsDisc = true, FullPath = part }))) : old.Name + "|" + size + "|" + File.GetLastWriteTimeUtc(part).Ticks;
            copying.Work(() => Mover.Swap(old.FullPath, part, x => !r.Forever || Mover.HasBin(x)), true, failed =>   // deleted for good only if the window said so
            {
                moving = false; if (failed != null && (File.Exists(part) || Directory.Exists(part))) { Kept(old, part, target); return; } if (failed != null) { notRemoved.Add(old.Name + "\n" + failed.Message); copying.Close(); return; }
                foreach (Film f in films.Where(x => x.FullPath.Equals(old.FullPath, StringComparison.OrdinalIgnoreCase)))   // the data already read stay
                {
                    if (f.Tracks.Count == old.Tracks.Count)
                    {
                        Track heard = Speakers.Pick(f.Tracks); List<Track> kept = f.Tracks.Where((t, i) => r.Keep.Contains(old.Tracks[i].Stream)).ToList();
                        if (!kept.Contains(heard)) f.Scenes = null; f.Tracks = kept; f.Gaps = ""; f.Key = key; Cache.Put(key, f);
                    }
                    f.Size = size;
                }
                Cache.Save(); BuildDirs(); BuildTree(); FillList(); Remember(); removed.Add(string.Format(L.T("{0}\nReplaced, {1} less.", "{0}\nSostituito, {1} in meno."), old.Name, Fmt(old.Size - size))); copying.Close();
            });
        }
        // The original could not be replaced: both files stay
        void Kept(Film old, string part, string target)
        {
            try { Mover.Shift(part, target); part = target; } catch { }
            notRemoved.Add(old.Name + "\n" + L.T("The original was not replaced. The new file is here: ", "L'originale non \u00e8 stato sostituito. Il nuovo file \u00e8 qui: ") + part); copying.Close();
        }
        void DeleteSelected()
        {
            List<Film> s = Sel(); if (s.Count == 0 || Busy || moving) return;
            StopQuiet();
            Dictionary<Film, List<string>> plan = new Dictionary<Film, List<string>>();
            foreach (Film f in s) try { plan[f] = Mover.Side(f, s); } catch { plan[f] = new List<string>(); }   // folder not reachable: Delete reports it
            int side = plan.Values.SelectMany(x => x).Distinct().Count(), forever = s.Count(f => !Mover.HasBin(f.FullPath));
            string names = string.Join("\n", s.Take(12).Select(f => "- " + f.Name).ToArray()) + (s.Count > 12 ? L.T("\n... and others: ", "\n... e altri ") + (s.Count - 12) : "");
            string text = string.Format(L.T("Delete {0} ({1})?\n\n{2}", "Elimino {0} ({1})?\n\n{2}"), Count(s.Count), Fmt(s.Sum(f => f.Size)), names)
                + (side > 0 ? string.Format(L.T("\n\nFiles with the same name, such as subtitles, that go too: {0}", "\n\nFile con lo stesso nome, per esempio sottotitoli, eliminati insieme: {0}"), side) : "")
                + (forever < s.Count ? "\n\n" + L.T("To the Recycle Bin: ", "Nel Cestino: ") + (s.Count - forever) : "")
                + (forever > 0 ? "\n\n" + L.T("DELETED FOR GOOD, no Recycle Bin on that drive or too large for it: ", "ELIMINATI PER SEMPRE, su quel disco non c'\u00e8 il Cestino o sono troppo grandi per starci: ") + forever : "");
            if (MessageBox.Show(this, text, L.T("Confirm deletion", "Conferma eliminazione"), MessageBoxButtons.OKCancel, forever > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            List<string> errors, gone;
            moving = true; try { gone = Mover.Delete(plan, Mover.HasBin, out errors); } finally { moving = false; }
            HashSet<string> away = new HashSet<string>(gone, StringComparer.OrdinalIgnoreCase);
            films.RemoveAll(f => away.Contains(f.FullPath));
            foreach (string r in Cache.Roots.Where(away.Contains).ToList()) { Cache.Remove(r); if (Cache.Under(folder, r)) folder = ""; }
            Cache.Save(); FillRoots(); SyncPath(); BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = string.Format(L.T("Deleted {0} of {1}", "Eliminati {0} su {1}"), Count(s.Count(f => away.Contains(f.FullPath))), s.Count);
            if (errors.Count > 0) MessageBox.Show(this, L.T("Not deleted:\n\n", "Non eliminati:\n\n") + string.Join("\n\n", errors.ToArray()), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void RenameSelected()
        {
            List<Film> s = Sel(); if (s.Count != 1 || Busy || moving) return;
            Film f = s[0]; string name = f.IsDisc ? f.Name : Path.GetFileNameWithoutExtension(f.FullPath);
            while ((name = AskName(f, name)) != null)
            {
                StopQuiet();   // the running check must not change the list meanwhile
                List<string> errors; string[] before = films.Select(x => x.FullPath).ToArray(); bool again = false;
                moving = true;
                try { Mover.Rename(f, films, name, out errors); }
                catch (Exception ex) { errors = new List<string> { ex.Message }; again = true; }
                finally { moving = false; }
                for (int i = 0; i < before.Length; i++) if (before[i] != films[i].FullPath) Cache.Moved(before[i], films[i].FullPath);
                if (!again)
                {
                    Cache.Save(); FillRoots(); BuildDirs(); BuildTree(); FillList(); Remember();
                    foreach (ListViewItem i in lv.Items) if (i.Tag == f) { i.Selected = i.Focused = true; i.EnsureVisible(); }
                    lblStatus.Text = L.T("Renamed to ", "Rinominato in ") + f.Name;
                }
                if (errors.Count > 0) MessageBox.Show(this, L.T("Not renamed:\n\n", "Non rinominato:\n\n") + string.Join("\n\n", errors.ToArray()), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                if (!again) return;
            }
        }
        // Year of the movie, written in the file. Empty = takes away the one written here
        void AskYear()
        {
            List<Film> s = Sel(); if (s.Count != 1 || Busy || moving || probe == null || copying != null || !CanCrop(s[0])) return; Film f = s[0]; string text = f.Year > 0 ? f.Year.ToString() : ""; int year;
            do
            {
                year = 0; text = AskText(L.T("Year", "Anno"), f.Name + "\n\n" + L.T("Year of the movie. It is written in the file, where other programs can read it too: size, date, picture and sound stay the same. Leave it empty to take away a year written here.\n\nIf you are still sharing this file with a torrent program, it will no longer match the original.", "Anno del film. Viene scritto nel file, dove lo leggono anche altri programmi: dimensione, data, immagine e audio non cambiano. Lascialo vuoto per togliere un anno scritto da qui.\n\nSe stai ancora condividendo il file con un programma torrent, non corrisponder\u00e0 pi\u00f9 all'originale."), text, L.T("Write", "Scrivi"));
                if (text == null) return; text = text.Trim();
            } while (text != "" && !(int.TryParse(text, out year) && year >= 1880 && year <= DateTime.Now.Year + 5));
            WriteYear(f, year);
        }
        void WriteYear(Film film, int year)
        {
            StopQuiet(); moving = true; string path = film.FullPath, name = film.Name, found = null; Cursor = Cursors.AppStarting;
            Task.Factory.StartNew(() => { Bars.Year(path, year, () => year == 0 || Scanner.DateIn(path, probe) == year.ToString()); found = Scanner.DateIn(path, probe); }).ContinueWith(t =>
            {
                moving = false; Cursor = Cursors.Default; if (IsDisposed) return;
                if (t.IsFaulted) { MessageBox.Show(this, name + "\n\n" + t.Exception.GetBaseException().Message, "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                foreach (Film f in films.Where(f => f.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase))) { f.Dated = found ?? ""; if (f.Key != null) Cache.Put(f.Key, f); }
                Cache.Save(); FillList(); lblStatus.Text = (year > 0 ? L.T("Year written: ", "Anno scritto: ") + year : L.T("Year taken away", "Anno tolto")) + "  -  " + name;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        // New name without the extension, null = cancelled
        string AskName(Film f, string name) { return AskText(L.T("Rename", "Rinomina"), f.IsDisc ? L.T("New name of the folder:", "Nuovo nome della cartella:") : string.Format(L.T("New name ({0} stays). Subtitles and audio tracks with the same name are renamed too.", "Nuovo nome ({0} resta). Vengono rinominati anche i sottotitoli e le tracce audio con lo stesso nome."), Path.GetExtension(f.FullPath)), name, L.T("Rename", "Rinomina")); }
        string AskText(string title, string question, string value, string yes)
        {
            using (Form d = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = new Font("Segoe UI", 9.5f) })
            {
                FlowLayoutPanel box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Padding = new Padding(12) };
                box.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(620, 0), UseMnemonic = false, Text = question });
                TextBox text = new TextBox { Width = 620, Text = value };
                Button ok = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = yes, DialogResult = DialogResult.OK }, no = new Button { AutoSize = true, MinimumSize = new Size(110, 28), Text = L.T("Cancel", "Annulla"), DialogResult = DialogResult.Cancel };
                FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink }; buttons.Controls.Add(ok); buttons.Controls.Add(no);
                box.Controls.Add(text); box.Controls.Add(buttons); d.Controls.Add(box); d.AcceptButton = ok; d.CancelButton = no;
                d.Shown += (s, e) => { text.Focus(); text.SelectAll(); };
                return d.ShowDialog(this) == DialogResult.OK ? text.Text : null;
            }
        }

        // Moves run one at a time: the window stays usable during a move, and two together would only slow each other down
        sealed class Relocation { public string[] Paths; public string Dest; }
        readonly Queue<Relocation> moves = new Queue<Relocation>(); readonly HashSet<string> leaving = new HashSet<string>(StringComparer.OrdinalIgnoreCase); bool relocating;
        void MoveSelected()
        {
            if (Busy) return; List<Film> s = Sel(), free = s.Where(f => !leaving.Contains(f.FullPath) && !Trimming(f)).ToList(); if (s.Count > free.Count) lblStatus.Text = L.T("Left out, already in a queue: ", "Esclusi, gi\u00e0 in una coda: ") + Count(s.Count - free.Count);
            s = free; if (s.Count == 0) return;
            StopQuiet();   // the running check must not change the list during the move
            string dest = PickFolder(string.Format(L.T("Where should I move the selected {0}? You can also create a new folder.", "Dove sposto {0} selezionati? Puoi anche creare una cartella nuova."), Count(s.Count)), lastDest ?? folder);
            if (dest == null) return;
            string names = string.Join("\n", s.Take(12).Select(f => "- " + f.Name).ToArray()) + (s.Count > 12 ? L.T("\n... and others: ", "\n... e altri ") + (s.Count - 12) : "");
            if (MessageBox.Show(this, string.Format(L.T("Move {0} to\n{1}\n\n{2}", "Sposto {0} in\n{1}\n\n{2}"), Count(s.Count), dest, names) + (moving ? L.T("\n\nIt starts when the operation in progress ends.", "\n\nParte quando finisce l'operazione in corso.") : ""), L.T("Confirm move", "Conferma spostamento"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            lastDest = dest; QueueMove(s.Select(f => f.FullPath).ToArray(), dest);
        }
        void QueueMove(string[] paths, string dest)
        {
            moves.Enqueue(new Relocation { Paths = paths, Dest = dest }); leaving.UnionWith(paths);
            if (relocating || moving) lblStatus.Text = L.T("Moves in the queue: ", "Spostamenti in coda: ") + moves.Count; else Relocate();   // otherwise the running loop or WatchTick starts it
        }
        void Relocate()
        {
            List<string> errors = new List<string>(); relocating = true;
            try
            {
                while (moves.Count > 0 && !Busy && !moving && !IsDisposed)
                {
                    StopQuiet(); Relocation r = moves.Dequeue(); List<Film> s = films.Where(f => r.Paths.Contains(f.FullPath, StringComparer.OrdinalIgnoreCase)).ToList(); List<string> bad;
                    errors.AddRange(r.Paths.Where(p => !s.Any(f => f.FullPath.Equals(p, StringComparison.OrdinalIgnoreCase))).Select(p => Path.GetFileName(p) + L.T(": no longer there", ": non c'\u00e8 pi\u00f9")));
                    lblStatus.Text = string.Format(L.T("Moving {0} to {1}", "Sposto {0} in {1}"), Count(s.Count), r.Dest);
                    List<Film> all = films; string[] before = all.Select(f => f.FullPath).ToArray();
                    int ok; moving = true; try { ok = Mover.Move(s, all, r.Dest, out bad); } finally { moving = false; leaving.ExceptWith(r.Paths); }
                    for (int i = 0; i < before.Length; i++) if (before[i] != all[i].FullPath) Cache.Moved(before[i], all[i].FullPath);
                    Cache.Save(); errors.AddRange(bad); if (IsDisposed) return;
                    FillRoots(); BuildDirs(); BuildTree(); FillList();
                    Remember(); lblStatus.Text = string.Format(L.T("Moved {0} of {1} to {2}", "Spostati {0} su {1} in {2}"), Count(ok), r.Paths.Length, r.Dest);
                }
            }
            finally { relocating = false; }
            if (errors.Count > 0) MessageBox.Show(this, L.T("Not moved:\n\n", "Non spostati:\n\n") + string.Join("\n\n", errors.ToArray()), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public static class Mover
    {
        // Files that go with the movie: subtitles and audio tracks with its name (Film.ita.srt, Film.rus.mka).
        // Not the ones of another movie in the same folder (Film.mp4, Film.Extended.mkv), unless that one goes too
        public static List<string> Side(Film f, List<Film> going)
        {
            if (f.IsAudio || f.IsDisc) return new List<string>();
            string[] files = Directory.GetFiles(f.Dir);
            Func<string, string, bool> named = (x, movie) => Path.GetFileName(x).StartsWith(Path.GetFileNameWithoutExtension(movie) + ".", StringComparison.OrdinalIgnoreCase);
            int length = Path.GetFileNameWithoutExtension(f.FullPath).Length;
            List<string> others = files.Where(x => Scanner.IsVideo(x) && Path.GetFileNameWithoutExtension(x).Length >= length && going.All(g => !g.FullPath.Equals(x, StringComparison.OrdinalIgnoreCase))).ToList();
            return files.Where(x => named(x, f.FullPath) && !Scanner.IsVideo(x) && !others.Any(o => named(x, o))).ToList();
        }

        static bool There(string path) { return File.Exists(path) || Directory.Exists(path); }
        static long Total(string path) { return Directory.Exists(path) ? new DirectoryInfo(path).GetFiles("*", SearchOption.AllDirectories).Sum(x => x.Length) : new FileInfo(path).Length; }
        public static void Shift(string from, string to) { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); }
        // Only fixed disks of this PC have a Recycle Bin: network and removable drives delete for good. So does Windows with a file larger than the whole bin
        public static bool HasBin(string path)
        {
            try { return Os.Win && !path.StartsWith(@"\\") && new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Fixed && (!There(path) || Total(path) <= BinSize(Path.GetPathRoot(path))); } catch { return false; }
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder name, int length);
        // Largest size the user has set for the bin of a drive, 0 = turned off
        public static long BinSize(string root)
        {
            StringBuilder id = new StringBuilder(60); if (!GetVolumeNameForVolumeMountPoint(root, id, id.Capacity)) return long.MaxValue;
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + Regex.Match(id.ToString(), @"\{.+\}").Value))
            {
                if (k == null) return long.MaxValue;   // never used: Windows asks by itself if a file is too big
                return 1.Equals(k.GetValue("NukeOnDelete")) ? 0 : k.GetValue("MaxCapacity") is int ? (long)(int)k.GetValue("MaxCapacity") << 20 : long.MaxValue;
            }
        }

        // Deletes the movies and exactly the side files listed for each; returns the paths that are really gone
        public static List<string> Delete(Dictionary<Film, List<string>> plan, Func<string, bool> bin, out List<string> errors)
        {
            List<string> gone = new List<string>(); errors = new List<string>();
            foreach (Film f in plan.Keys)
            {
                List<string> paths = new List<string> { f.FullPath }; paths.AddRange(plan[f]);
                try
                {
                    if (!(f.IsDisc ? Directory.Exists(f.FullPath) : File.Exists(f.FullPath))) throw new IOException(L.T("not reachable", "non raggiungibile"));
                    if (f.IsDisc)
                    {
                        string inside = Path.Combine(f.FullPath, "BDMV");
                        if (f.Dir == "") throw new IOException(L.T("the disc is the whole drive", "il disco \u00e8 l'intera unit\u00e0"));
                        if (Directory.EnumerateFiles(f.FullPath, "*", SearchOption.AllDirectories).Any(x => Scanner.IsMedia(x) && !Cache.Under(x, inside))) throw new IOException(L.T("its folder also contains other movies or audio files: delete it by hand", "la sua cartella contiene anche altri film o file audio: eliminala a mano"));
                    }
                    if (bin(f.FullPath)) { Recycle(paths); if (File.Exists(f.FullPath) || Directory.Exists(f.FullPath)) throw new IOException(L.T("not deleted (cancelled, in use or path too long)", "non eliminato (annullato, in uso o percorso troppo lungo)")); }
                    else
                    {
                        if (f.IsDisc) Directory.Delete(f.FullPath, true); else File.Delete(f.FullPath);
                        foreach (string x in plan[f]) try { File.Delete(x); } catch (Exception ex) { errors.Add(Path.GetFileName(x) + ": " + ex.Message); }
                    }
                }
                catch (Exception ex) { errors.Add(f.Name + ": " + ex.Message); continue; }
                gone.AddRange(paths.Where(x => !File.Exists(x) && !Directory.Exists(x)));
            }
            return gone;
        }

        // Puts the new file in the place of the original. At every failure a complete original or the new file is left
        public static void Swap(string original, string part, Func<string, bool> bin)
        {
            if (!There(part) || !There(original)) throw new IOException(L.T("File not found: ", "File non trovato: ") + (There(part) ? original : part));
            string old = original + ".mqc.old"; bool recycle = bin(original);
            try
            {
                if (recycle) { Recycle(new List<string> { original }); if (There(original)) throw new IOException(L.T("the original is in use or was not moved to the Recycle Bin", "l'originale \u00e8 in uso o non \u00e8 stato messo nel Cestino")); }
                else Shift(original, old);
                try { Shift(part, original); } catch { if (!recycle) Shift(old, original); throw; }
            }
            catch (Exception ex) { throw new IOException(L.T("The original was not replaced: ", "L'originale non \u00e8 stato sostituito: ") + ex.Message + L.T("\n\nThe new file is here:\n", "\n\nIl nuovo file \u00e8 qui:\n") + part); }
            if (!recycle) try { if (Directory.Exists(old)) Directory.Delete(old, true); else File.Delete(old); } catch (Exception ex) { throw new IOException(L.T("The new file is in place, but the old one could not be deleted: ", "Il nuovo file \u00e8 al suo posto, ma non sono riuscito a eliminare quello vecchio: ") + ex.Message + "\n\n" + old); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FileOp { public IntPtr Window; public uint Func; public string From, To; public ushort Flags; public int Aborted; public IntPtr Names; public string Title; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHFileOperation(ref FileOp op);
        // To the Recycle Bin; Windows still asks if an item is too big for it. The caller looks at the disk to know what happened
        static void Recycle(List<string> paths)
        {
            FileOp op = new FileOp { Func = 3, From = string.Join("\0", paths.ToArray()) + "\0\0", Flags = 0x40 | 0x10 | 0x4000 };   // delete; allow undo, no confirmation, warn before deleting for good
            SHFileOperation(ref op);
        }

        // Renames the movie, extension kept, and the files that go with it. On a clash nothing is touched
        public static void Rename(Film f, List<Film> all, string name, out List<string> errors)
        {
            errors = new List<string>(); name = (name ?? "").Trim();
            if (name == "" || name.EndsWith(".") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException(L.T("This name is not valid: it cannot be empty, end with a dot or contain \\ / : * ? \" < > |", "Questo nome non \u00e8 valido: non pu\u00f2 essere vuoto, finire con un punto o contenere \\ / : * ? \" < > |"));
            if (f.Dir == "") throw new IOException(L.T("the disc is the whole drive", "il disco \u00e8 l'intera unit\u00e0"));
            string from = f.FullPath, stem = f.IsDisc ? "" : Path.GetFileNameWithoutExtension(from), to = Path.Combine(f.Dir, name + (f.IsDisc ? "" : Path.GetExtension(from)));
            if (to == from) return;
            List<KeyValuePair<string, string>> side = Side(f, new List<Film> { f }).Select(x => new KeyValuePair<string, string>(x, Path.Combine(f.Dir, name + Path.GetFileName(x).Substring(stem.Length)))).ToList();
            foreach (KeyValuePair<string, string> x in side.Concat(new[] { new KeyValuePair<string, string>(from, to) }))
                if (!(Os.Win && x.Key.Equals(x.Value, StringComparison.OrdinalIgnoreCase)) && (File.Exists(x.Value) || Directory.Exists(x.Value))) throw new IOException(L.T("This name already exists in the folder: ", "Nella cartella esiste gi\u00e0 questo nome: ") + Path.GetFileName(x.Value));
            if (f.IsDisc) Directory.Move(from, to); else File.Move(from, to);
            Named(f, to);
            if (f.IsDisc) foreach (Film a in all.Where(a => a != f && Cache.Under(a.FullPath, from))) { a.FullPath = to + a.FullPath.Substring(from.Length); a.Probe = null; }
            foreach (KeyValuePair<string, string> x in side)
                try { File.Move(x.Key, x.Value); foreach (Film a in all.Where(a => a.FullPath.Equals(x.Key, StringComparison.OrdinalIgnoreCase))) Named(a, x.Value); }
                catch (Exception ex) { errors.Add(Path.GetFileName(x.Key) + ": " + ex.Message); }
        }
        // The data already read follow the new name; for audio the name can tell the language, so it is read again unless the user chose it
        static void Named(Film f, string to)
        {
            f.FullPath = to; f.Name = Path.GetFileName(to); f.Probe = null;
            if (f.IsDisc || f.Key == null) return;   // the key of a disc is its main file
            Film known = Cache.Get(f.Key); f.Key = f.Name + f.Key.Substring(f.Key.IndexOf('|'));
            if (known != null && (!f.IsAudio || known.Tracks.Any(t => t.Set))) Cache.Put(f.Key, known);
        }

        // Never overwrites: if the destination already has that name, the movie stays where it is
        public static int Move(List<Film> films, List<Film> all, string dest, out List<string> errors)
        {
            int ok = 0; errors = new List<string>();
            foreach (Film f in films)
            {
                string to = Path.Combine(dest, Path.GetFileName(f.FullPath.TrimEnd(Os.Sep)));
                try
                {
                    if (string.Equals(f.Dir.TrimEnd(Os.Sep), dest.TrimEnd(Os.Sep), StringComparison.OrdinalIgnoreCase)) throw new IOException(L.T("already in this folder", "\u00e8 gi\u00e0 in questa cartella"));
                    if (File.Exists(to) || Directory.Exists(to)) throw new IOException(L.T("an item with this name already exists at the destination", "a destinazione esiste gi\u00e0 un elemento con questo nome"));
                    if (f.IsDisc)
                    {
                        if (f.Dir == "" || (dest.TrimEnd(Os.Sep) + Os.S).StartsWith(f.FullPath.TrimEnd(Os.Sep) + Os.S, StringComparison.OrdinalIgnoreCase)) throw new IOException(L.T("invalid destination for this folder", "destinazione non valida per questa cartella"));
                        // ponytail: on Linux no progress window, and a folder does not change disk
                        if (Os.Win) WinMoveDir(f.FullPath, to); else Directory.Move(f.FullPath, to);
                    }
                    else
                    {
                        List<string> side = Side(f, films);
                        if (Os.Win) WinMoveFile(f.FullPath, to); else File.Move(f.FullPath, to);
                        foreach (string x in side)
                        {
                            string t2 = Path.Combine(dest, Path.GetFileName(x));
                            try { if (File.Exists(t2)) throw new IOException(L.T("already exists", "esiste gi\u00e0")); File.Move(x, t2); foreach (Film a in all.Where(a => a.FullPath.Equals(x, StringComparison.OrdinalIgnoreCase))) a.FullPath = t2; }
                            catch (Exception ex) { errors.Add(Path.GetFileName(x) + ": " + ex.Message); }
                        }
                    }
                    f.FullPath = to; ok++;
                }
                catch (OperationCanceledException) { errors.Add(f.Name + L.T(": cancelled", ": annullato")); break; }
                catch (Exception ex) { errors.Add(f.Name + ": " + ex.Message); }
            }
            return ok;
        }

        // Separate methods: so Mono does not load Microsoft.VisualBasic
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void WinMoveDir(string from, string to)
        {
#if LINUX
            Directory.Move(from, to);   // Mono on Linux has no Microsoft.VisualBasic
#else
            VB.FileSystem.MoveDirectory(from, to, VB.UIOption.AllDialogs, VB.UICancelOption.ThrowException);
#endif
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void WinMoveFile(string from, string to)
        {
#if LINUX
            File.Move(from, to);
#else
            VB.FileSystem.MoveFile(from, to, VB.UIOption.AllDialogs, VB.UICancelOption.ThrowException);
#endif
        }
    }

    // Update from the latest GitHub release
    public static class Updater
    {
        public const string URL = "https://github.com/viktorteren/movie-quality-checker/releases/latest";

        public static Version Current { get { return Three(Assembly.GetExecutingAssembly().GetName().Version); } }
        static Version Three(Version v) { return new Version(v.Major, v.Minor, v.Build); }
        static void Tls() { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; }

        // The published version if newer than this one, otherwise null
        public static Version Newer()
        {
            Tls();
            try { File.Delete(Assembly.GetExecutingAssembly().Location + ".old"); } catch { }
            HttpWebRequest q = (HttpWebRequest)WebRequest.Create(URL);
            q.AllowAutoRedirect = false; q.UserAgent = "MovieQualityChecker"; q.Timeout = 10000;
            using (WebResponse r = q.GetResponse())
            {
                Match m = Regex.Match(r.Headers["Location"] ?? "", @"/tag/v?(\d+\.\d+\.\d+)$");
                Version v;
                return m.Success && Version.TryParse(m.Groups[1].Value, out v) && v > Current ? v : null;
            }
        }

        public static void Download(string url, string file)
        {
            Tls();
            using (WebClient w = new WebClient()) { w.Headers["User-Agent"] = "MovieQualityChecker"; w.DownloadFile(url, file); }
        }
        // The file of that very version: "latest" can already be a newer one, just after a release
        public static string Package(Version v) { return URL.Replace("/latest", "/download/v" + v + "/MovieQualityChecker.exe"); }
        public static void Replace(Version v)
        {
            string exe = Assembly.GetExecutingAssembly().Location, fresh = exe + ".new", old = exe + ".old";
            Tls();
            try
            {
                Download(Package(v), fresh);
                AssemblyName n = AssemblyName.GetAssemblyName(fresh);
                if (n.Name != "MovieQualityChecker" || Three(n.Version) != v) throw new IOException(L.T("the downloaded file is not the expected one", "il file scaricato non \u00e8 quello atteso"));
            }
            catch { try { File.Delete(fresh); } catch { } throw; }
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(fresh, exe); } catch { File.Move(old, exe); throw; }
        }
    }

    public static class App
    {
        [STAThread]
        public static int Main(string[] args)
        {
            Cache.Load();
            string probe = Scanner.FindProbe(AppDomain.CurrentDomain.BaseDirectory);
            int i = Array.FindIndex(args, a => a.Equals("-csv", StringComparison.OrdinalIgnoreCase) || a.Equals("--csv", StringComparison.OrdinalIgnoreCase));
            if (i < 0 || i + 1 >= args.Length) { Run(probe, args); return 0; }
            try
            {
                if (probe == null) throw new IOException(L.T("ffprobe not found", "ffprobe non trovato"));
                string[] paths = args.Where((a, k) => k != i && k != i + 1).ToArray();
                Scanner.WriteCsv(args[i + 1], Scanner.Scan(paths, probe, 6, null, false, false));
                if (Scanner.Missing.Count == 0) return 0;
                Console.Error.WriteLine(L.T("Unreachable: ", "Non raggiungibili: ") + string.Join(", ", Scanner.Missing.ToArray()));
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            return 1;
        }

        public static void Run(string probe, string[] start)
        {
            Application.EnableVisualStyles();
            Application.Run(new MainForm(probe, start ?? new string[0]));
        }
    }
}
