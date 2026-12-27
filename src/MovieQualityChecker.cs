// Movie quality checker: elenca i film (e i file audio separati) di una cartella divisi per audio reale: Atmos per lingua, DTS:X, 7.1, 5.1...
// Legge soltanto: i file si spostano solo con "Sposta selezionati". Richiede ffprobe (nel PATH o accanto all'eseguibile).
// Si compila con build.ps1 (Windows, csc) oppure con mcs -define:LINUX (Linux, Mono).
// Senza finestra: MovieQualityChecker.exe "D:\Film" -csv elenco.csv
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
#if !LINUX
using VB = Microsoft.VisualBasic.FileIO;
#endif

[assembly: AssemblyTitle("Movie quality checker")]
[assembly: AssemblyProduct("Movie quality checker")]
[assembly: AssemblyVersion("0.5.0.0")]

namespace MovieQualityChecker
{
    public static class Os
    {
        public static readonly bool Win = Path.DirectorySeparatorChar == '\\';
        public static readonly char Sep = Path.DirectorySeparatorChar;
        public static readonly string S = Sep.ToString();
        // Argomento tra virgolette per Process.Start: su Linux i nomi possono contenere " e \
        public static string Quote(string a) { return "\"" + (Win ? a : a.Replace("\\", "\\\\").Replace("\"", "\\\"")) + "\""; }
    }

    public class Track
    {
        public string Lang = ""; public bool Guessed; public bool Extra;   // Extra = commento o audiodescrizione
        public string Codec = "", Profile = "", Title = ""; public int Ch, Kbps; public bool Measured;   // Kbps = 0: non dichiarato nel file; Measured: misurato da noi su alcuni punti

        public bool Atmos { get { return Profile.IndexOf("Atmos", StringComparison.OrdinalIgnoreCase) >= 0; } }
        public bool DtsX { get { return Profile.IndexOf("DTS:X", StringComparison.OrdinalIgnoreCase) >= 0; } }
        public bool Is3D { get { return Atmos || DtsX; } }

        public string Layout
        {
            get
            {
                switch (Ch) { case 8: return "7.1"; case 7: return "6.1"; case 6: return "5.1"; case 2: return "2.0"; case 1: return "1.0"; default: return Ch + " can."; }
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
        public string Label
        {
            get
            {
                string s = (Atmos ? "Atmos " + CodecName : DtsX ? "DTS:X" : CodecName) + " " + Layout + (Kbps > 0 ? " (" + (Measured ? "~ " : "") + Kbps + " kbps)" : "");
                return Guessed ? s + " ?" : s;
            }
        }
        public bool Lossless { get { return Codec == "truehd" || Codec == "flac" || Codec.StartsWith("pcm") || (Codec == "dts" && Profile.Contains("MA")); } }
        public long Rank { get { return Score * 1000000L + Kbps; } }   // ordine: prima il tipo, poi il bitrate
        public int Score
        {
            get
            {
                int c;   // a parita' di canali conta il formato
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
                return (Atmos ? 2000 : DtsX ? 1000 : 0) + Ch * 10 + c;
            }
        }
    }

    public class Film
    {
        public Film Copy() { return (Film)MemberwiseClone(); }
        public void Fill(Film k) { Tracks = k.Tracks; Video = k.Video; VideoEst = k.VideoEst; Hdr = k.Hdr; Dv = k.Dv; El = k.El; Nits = k.Nits; }
        public int Video; public bool VideoEst;   // kbps del video; stimato = totale del file meno l'audio
        public string VideoLabel { get { return Video == 0 ? "-" : (VideoEst ? "~ " : "") + (Video / 1000.0).ToString("0.0") + " Mbps"; } }
        // Hdr: HDR10+, HDR10, HLG, SDR, "" = nessuna base per schermi senza Dolby Vision; null = non ancora letto. Dv: profilo Dolby Vision, "" = assente
        public string Hdr, Dv = "";
        // El: FEL o MEL nel Dolby Vision 7, "" = non si sa. Nits: "picco/media/master", "" = non dichiarato, null = mai letto
        public string El = "", Nits;
        const string FEL_HELP = "FEL: il secondo livello contiene dettagli e luminosit\u00e0 in pi\u00f9. Lo usano\nsolo pochi lettori; gli altri mostrano il livello principale, che resta\ndi alta qualit\u00e0.";
        const string MEL_HELP = "MEL: il secondo livello \u00e8 quasi vuoto. Anche se il lettore lo ignora\nnon si perde nulla.";
        public string ElHelp { get { return El == "FEL" ? FEL_HELP : El == "MEL" ? MEL_HELP : ""; } }
        int Nit(int i) { int n; string[] x = (Nits ?? "").Split('/'); return x.Length > i && int.TryParse(x[i], out n) ? n : 0; }
        public int PeakNits { get { return Nit(0); } }
        public string LightText
        {
            get
            {
                string[] names = { "picco", "media massima", "master" };
                return string.Join(", ", names.Select((n, i) => Nit(i) > 0 ? n + " " + Nit(i) + " nit" : null).Where(x => x != null).ToArray());
            }
        }
        // Spiegazione per chi non conosce le sigle: solo le righe che riguardano questo film
        public string HdrHelp
        {
            get
            {
                if (IsAudio || Err != null || Hdr == null) return "";
                List<string> l = new List<string>();
                if (Dv != "") l.Add("Dolby Vision: regola luminosit\u00e0 e colori scena per scena.\nServe una TV compatibile.");
                if (Dv == "5") l.Add("Profilo 5: solo Dolby Vision. Su TV o lettori non compatibili i colori\nsono sbagliati.");
                if (Dv.StartsWith("8")) l.Add("Profilo 8: Dolby Vision in un solo livello, il pi\u00f9 compatibile.");
                if (Dv == "7") l.Add("Profilo 7: quello dei Blu-ray 4K, con un secondo livello video oltre a\nquello principale.");
                if (ElHelp != "") l.Add(ElHelp);
                if (Hdr == "HDR10+") l.Add("HDR10+: come il Dolby Vision regola la luminosit\u00e0 scena per scena,\nma \u00e8 un formato aperto.");
                if (Hdr == "HDR10") l.Add("HDR10: l'HDR di base, con una regolazione unica per tutto il film.\nFunziona su ogni TV HDR.");
                if (Hdr == "HLG") l.Add("HLG: l'HDR delle trasmissioni TV.");
                if (Hdr == "SDR") l.Add("SDR: immagine normale, senza HDR.");
                if (PeakNits > 0) l.Add("Picco dichiarato: " + PeakNits + " nit (quanto \u00e8 luminoso il punto pi\u00f9\nchiaro del film).");
                return string.Join("\n", l.ToArray());
            }
        }
        public string HdrLabel { get { return Hdr == null ? "..." : Dv == "" ? Hdr : ("DV " + Dv).Trim() + (El == "" ? "" : " " + El) + (Hdr == "" ? "" : " + " + Hdr); } }
        public int HdrRank { get { return Hdr == null ? -1 : (Dv != "" ? 10 : 0) + Array.IndexOf(new string[] { "", "SDR", "HLG", "HDR10", "HDR10+" }, Hdr); } }
        public string HdrInfo
        {
            get
            {
                if (Dv == "") return Hdr == "SDR" ? "SDR (senza HDR)" : Hdr;
                return ("Dolby Vision profilo " + Dv).Replace(" ?", " non indicato") + (Hdr == "" ? ", senza HDR10 di riserva: dove il Dolby Vision non funziona i colori possono essere sbagliati" : "; senza Dolby Vision si vede in " + Hdr);
            }
        }
        // Cartella Blu-ray o file; per i file l'origine si ricava solo dal nome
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
        // Altre lingue (quelle senza colonna): solo le tracce 3D, oppure la migliore se non c'e' nessuna delle lingue in colonna
        public List<Track> OthersBut(ICollection<string> shown)
        {
            List<Track> o = Main.Where(t => !shown.Contains(t.Lang)).OrderByDescending(t => t.Rank).ToList();
            List<Track> show = o.Where(t => t.Is3D).ToList();
            if (show.Count == 0 && !Main.Any(t => shown.Contains(t.Lang))) show = o.Take(1).ToList();
            return show;
        }
        public string Describe(List<Track> list) { return string.Join(", ", list.Select(t => (t.Lang == "" ? (IsAudio ? "" : "lingua non indicata: ") : t.Lang + ": ") + t.Label).ToArray()); }
        public bool Speaks(ICollection<string> langs) { return Main.Any(t => langs.Contains(t.Lang)); }
        public string Others { get { return Describe(OthersBut(CSV_LANGS)); } }
        public bool NameLies
        {
            get
            {
                if (Err != null) return false;
                string name = IsAudio ? Path.GetFileName(Dir) + " | " + Name : Name;   // per la musica conta anche il nome dell'album
                return (Regex.IsMatch(name, @"atmos(?![a-z])", RegexOptions.IgnoreCase) && !Atmos)
                    || (Regex.IsMatch(name, @"dts[.\-: ]?x(?![a-z0-9])", RegexOptions.IgnoreCase) && !DtsX);
            }
        }
    }

    public class Group
    {
        public string Section, Name; public Func<Film, bool> Match;
        public const string AUDIO = "Musica", CHECK = "Film da controllare";
        public Group(string s, string n, Func<Film, bool> m) { Section = s; Name = n; bool audio = s == AUDIO; Match = f => f.IsAudio == audio && m(f); }
        Group(string n) { Name = n; Match = f => true; }   // film e audio insieme
        public bool ForAudio { get { return Section == AUDIO; } }
        public bool Warn { get { return Section == CHECK || Name == "Musica con nome ingannevole" || Name == "Musica non letta"; } }

        public static readonly Group[] All = {
            new Group("Tutti i file"),
            new Group(null, "Film", f => true),
            new Group("Film con audio 3D", "Atmos in italiano", f => f.AtmosIn("ita")),
            new Group("Film con audio 3D", "Atmos in inglese, non in italiano", f => f.AtmosIn("eng") && !f.AtmosIn("ita")),
            new Group("Film con audio 3D", "Atmos in russo", f => f.AtmosIn("rus")),
            new Group("Film con audio 3D", "Atmos in altra lingua o non indicata", f => f.Atmos && !f.AtmosIn("ita") && !f.AtmosIn("eng") && !f.AtmosIn("rus")),
            new Group("Film con audio 3D", "DTS:X", f => f.DtsX),
            new Group("Film senza audio 3D", "7.1 in italiano", f => f.Flat && f.ItaCh >= 7),
            new Group("Film senza audio 3D", "7.1 solo in altra lingua", f => f.Flat && f.MaxCh >= 7 && f.ItaCh < 7),
            new Group("Film senza audio 3D", "5.1 in italiano", f => f.Flat && f.MaxCh < 7 && f.ItaCh >= 5),
            new Group("Film senza audio 3D", "5.1 solo in altra lingua", f => f.Flat && f.MaxCh < 7 && f.MaxCh >= 5 && f.ItaCh < 5),
            new Group("Film senza audio 3D", "Stereo o mono", f => f.Flat && f.MaxCh < 5),
            new Group("Film per formato video", "Dolby Vision", f => f.Dv != ""),
            new Group("Film per formato video", "HDR10+", f => f.Hdr == "HDR10+"),
            new Group("Film per formato video", "Solo HDR10", f => f.Hdr == "HDR10" && f.Dv == ""),
            new Group("Film per formato video", "HLG", f => f.Hdr == "HLG"),
            new Group("Film per formato video", "SDR (senza HDR)", f => f.Hdr == "SDR" && f.Dv == ""),
            new Group("Film per tipo", "Cartelle Blu-ray (BDMV)", f => f.Kind == "Blu-ray"),
            new Group("Film per tipo", "File singoli (tutti)", f => !f.IsDisc && f.Kind != "ISO"),
            new Group("Film per tipo", "File: remux, come il disco", f => f.Kind == "Remux"),
            new Group("Film per tipo", "File: rip compressi", f => f.Kind == "Rip"),
            new Group("Film per tipo", "File: da streaming (WEB)", f => f.Kind == "WEB"),
            new Group("Film per tipo", "File: origine non indicata", f => f.Kind == "File"),
            new Group("Film per tipo", "Immagini ISO", f => f.Kind == "ISO"),
            new Group(CHECK, "Il nome dice Atmos o DTS:X, ma non c'\u00e8", f => f.NameLies),
            new Group(CHECK, "Non letti", f => f.Err != null),
            new Group(AUDIO, "Musica in Atmos", f => f.Atmos),
            new Group(AUDIO, "Musica in DTS:X", f => f.DtsX),
            new Group(AUDIO, "Musica senza audio 3D", f => f.Flat),
            new Group(AUDIO, "Musica con nome ingannevole", f => f.NameLies),
            new Group(AUDIO, "Musica non letta", f => f.Err != null)
        };
        // Le intestazioni si possono cliccare: mostrano i film di tutti i loro elenchi, ognuno una volta sola
        public static readonly Dictionary<string, Group> Sections = All.Where(g => g.Section != null).GroupBy(g => g.Section)
            .ToDictionary(s => s.Key, s => new Group(s.Key, s.Key, f => s.Any(g => g.Match(f))));
    }

    // Tracce gia' lette, in %LOCALAPPDATA%\MovieQualityChecker\cache.xml. La chiave e' nome+dimensione+data del file:
    // un film spostato resta valido, uno modificato viene riletto. Gli errori non si salvano, cosi' si riprova.
    public static class Cache
    {
        static readonly string FILE = Environment.GetEnvironmentVariable("MQC_CACHE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MovieQualityChecker", "cache.xml");
        static readonly Dictionary<string, Film> map = new Dictionary<string, Film>();   // solo Tracks e Video; Video = -1: letta senza bitrate, da rileggere
        public static string LastRoot = "";
        public const string ALL = "Tutto l'indice";
        public static readonly List<string> Roots = new List<string>();   // cartelle e file singoli nell'indice, mai uno dentro l'altro
        public static readonly HashSet<string> FileRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // quali di questi sono file singoli

        public static string Norm(string p)
        {
            p = p.Trim().Trim('"');
            if (Regex.IsMatch(p, @"^[A-Za-z]:$")) p += Os.S;
            try { p = Path.GetFullPath(p); } catch { return p; }
            if (p.Length > Path.GetPathRoot(p).Length) p = p.TrimEnd(Os.Sep);   // "C:\" e "/" restano come sono
            return Path.GetFileName(p).Equals("BDMV", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(p) : p;   // Blu-ray: vale la cartella del film
        }
        public static bool Under(string child, string parent) { return (child.TrimEnd(Os.Sep) + Os.S).StartsWith(parent.TrimEnd(Os.Sep) + Os.S, StringComparison.OrdinalIgnoreCase); }
        // Cartella salvata che e' questa o la contiene, altrimenti null
        public static string Covering(string p) { return Roots.FirstOrDefault(r => Under(p, r)); }
        // Salva la cartella; quelle gia' salvate al suo interno vengono unite a lei e restituite
        public static List<string> AddRoot(string p, bool isFile = false)
        {
            if (Covering(p) != null) return new List<string>();
            List<string> merged = Roots.Where(r => Under(r, p)).ToList();
            foreach (string r in merged) Remove(r);
            Roots.Add(p); if (isFile) FileRoots.Add(p); Roots.Sort(StringComparer.CurrentCultureIgnoreCase);
            return merged;
        }
        public static void Remove(string r) { Roots.Remove(r); FileRoots.Remove(r); }
        // Sottocartelle da non mappare: sostituito sempre per intero, lo legge anche il thread di analisi
        public static string[] Excluded = new string[0];
        public static bool Hidden(string p) { return Excluded.Any(x => Under(p, x)); }
        // Colonne dell'elenco: identificatore (per le lingue il codice a tre lettere) e larghezza, in ordine. Sostituito sempre per intero
        public static readonly KeyValuePair<string, int>[] DefaultColumns = "film:245 tipo:72 ita:208 eng:208 rus:208 altre:100 video:100 hdr:125 dim:82 cartella:200".Split(' ')
            .Select(c => new KeyValuePair<string, int>(c.Split(':')[0], int.Parse(c.Split(':')[1]))).ToArray();
        public static KeyValuePair<string, int>[] Columns = DefaultColumns;
        public static readonly string[] BASE = { "film", "tipo", "altre", "video", "hdr", "dim", "cartella" };
        public static bool IsLang(string id) { return !BASE.Contains(id) && Regex.IsMatch(id, "^[a-z]{3}$"); }
        static void LoadColumns(XElement root)
        {
            List<KeyValuePair<string, int>> c = new List<KeyValuePair<string, int>>();
            foreach (XElement e in root.Elements("col"))
            {
                string n = (string)e.Attribute("n") ?? ""; if (IsLang(n)) n = Scanner.Norm(n);
                int w; if (!int.TryParse((string)e.Attribute("w"), out w) || w < 0) w = 100;
                if ((BASE.Contains(n) || IsLang(n)) && c.All(x => x.Key != n)) c.Add(new KeyValuePair<string, int>(n, w));
            }
            if (c.Count == 0) return;
            if (c.All(x => x.Key != "film")) c.Insert(0, DefaultColumns[0]);
            Columns = c.ToArray();
        }
        // Un elemento dell'indice spostato dall'app resta nell'indice con il nuovo percorso
        public static void Moved(string from, string to)
        {
            string r = Roots.FirstOrDefault(x => x.Equals(from, StringComparison.OrdinalIgnoreCase));
            if (r == null) return;
            bool file = FileRoots.Contains(r); Remove(r); AddRoot(to, file);
        }

        public static string KeyOf(FileInfo f) { return f.Name + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks; }
        // Stesso file con un altro nome: dimensione ed estensione uguali e stessa data (2 secondi di margine, alcuni dischi la arrotondano)
        public static bool SameFile(string a, string b)
        {
            string[] x = (a ?? "").Split('|'), y = (b ?? "").Split('|');
            return x.Length == 3 && y.Length == 3 && x[1] == y[1] && x[1] != "0" && Path.GetExtension(x[0]).Equals(Path.GetExtension(y[0]), StringComparison.OrdinalIgnoreCase)
                && Math.Abs(long.Parse(x[2]) - long.Parse(y[2])) <= 20000000;
        }
        public static ILookup<string, string> BySize() { lock (map) return map.Keys.ToList().ToLookup(k => k.Split('|').ElementAtOrDefault(1) ?? ""); }
        // Dati di un file rinominato; se i candidati non dicono tutti la stessa cosa non si indovina, si rilegge
        public static Film Renamed(string key, ILookup<string, string> bySize)
        {
            List<Film> c = bySize[key.Split('|').ElementAtOrDefault(1) ?? ""].Where(k => SameFile(k, key)).Select(k => Get(k)).Where(f => f != null).ToList();
            return c.Select(f => f.Video + "/" + f.Hdr + "/" + f.Dv + "/" + string.Join(",", f.Tracks.Select(t => t.Lang + t.Label).ToArray())).Distinct().Count() == 1 ? c[0] : null;
        }

        // I file visti l'ultima volta: all'avvio si mostrano subito, senza aspettare dischi lenti
        public static List<Film> Seen = new List<Film>();
        public static List<Film> Known()
        {
            List<Film> r = new List<Film>();
            foreach (Film s in Seen) { Film k = Get(s.Key); if (k != null && Covering(s.FullPath) != null) { Film f = s.Copy(); f.Fill(k); r.Add(f); } }
            return r;
        }
        static readonly object saving = new object();

        public static Film Get(string key) { lock (map) { Film f; return map.TryGetValue(key, out f) ? f : null; } }
        public static void Put(string key, Film f) { lock (map) map[key] = new Film { Tracks = f.Tracks, Video = f.Video, VideoEst = f.VideoEst, Hdr = f.Hdr, Dv = f.Dv, El = f.El, Nits = f.Nits }; }

        public static void Load()
        {
            try
            {
                string before = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FilmAudio", "cache.xml");   // indice di quando l'app si chiamava Film Audio
                if (Environment.GetEnvironmentVariable("MQC_CACHE") == null && !File.Exists(FILE) && File.Exists(before)) { Directory.CreateDirectory(Path.GetDirectoryName(FILE)); File.Copy(before, FILE); }
                if (!File.Exists(FILE)) return;
                XElement r = XDocument.Load(FILE).Root;
                LastRoot = (string)r.Attribute("last") ?? "";
                foreach (XElement e in r.Elements("root")) AddRoot(Norm((string)e.Attribute("p")), e.Attribute("file") != null);
                Excluded = r.Elements("no").Select(e => Norm((string)e.Attribute("p"))).ToArray();
                LoadColumns(r);
                if (Roots.Count == 0 && LastRoot != "" && LastRoot != ALL) AddRoot(Norm(LastRoot));
                if ((string)r.Attribute("v") != "1") return;
                foreach (XElement e in r.Elements("i"))
                {
                    string p = (string)e.Attribute("p"); bool disc = e.Attribute("d") != null;
                    Seen.Add(new Film { FullPath = p, Name = Path.GetFileName(p), Key = (string)e.Attribute("k"), Size = (long)e.Attribute("s"), IsDisc = disc, IsAudio = !disc && !Scanner.IsVideo(p) });
                }
                foreach (XElement f in r.Elements("f"))
                    map[(string)f.Attribute("k")] = new Film { Video = (int?)f.Attribute("b") ?? -1, VideoEst = f.Attribute("e") != null, Hdr = (string)f.Attribute("h"), Dv = (string)f.Attribute("d") ?? "", El = (string)f.Attribute("l") ?? "", Nits = (string)f.Attribute("n"), Tracks = f.Elements("t").Select(t => new Track {
                        Lang = Scanner.Norm((string)t.Attribute("l")), Codec = (string)t.Attribute("c"), Profile = (string)t.Attribute("p"), Title = (string)t.Attribute("n"),
                        Ch = (int)t.Attribute("ch"), Guessed = (bool)t.Attribute("g"), Extra = (bool)t.Attribute("x"), Kbps = (int?)t.Attribute("b") ?? 0, Measured = t.Attribute("m") != null }).ToList() };
            }
            catch { map.Clear(); Seen.Clear(); }   // cache rovinata: si rilegge tutto
        }

        public static void Save()
        {
            lock (saving) try
            {
                XElement r;
                lock (map) r = new XElement("cache", new XAttribute("v", "1"), new XAttribute("last", LastRoot), Seen.Select(f => new XElement("i", new XAttribute("p", f.FullPath), new XAttribute("k", f.Key), new XAttribute("s", f.Size), f.IsDisc ? new XAttribute("d", 1) : null)), Roots.Select(p => new XElement("root", new XAttribute("p", p), FileRoots.Contains(p) ? new XAttribute("file", "1") : null)), Excluded.Select(p => new XElement("no", new XAttribute("p", p))), Columns.Select(c => new XElement("col", new XAttribute("n", c.Key), new XAttribute("w", c.Value))), map.Select(e => new XElement("f", new XAttribute("k", e.Key), e.Value.Video >= 0 ? new XAttribute("b", e.Value.Video) : null, e.Value.VideoEst ? new XAttribute("e", 1) : null, e.Value.Hdr != null ? new XAttribute("h", e.Value.Hdr) : null, e.Value.Dv != "" ? new XAttribute("d", e.Value.Dv) : null, e.Value.El != "" ? new XAttribute("l", e.Value.El) : null, e.Value.Nits != null ? new XAttribute("n", e.Value.Nits) : null,
                    e.Value.Tracks.Select(t => new XElement("t", new XAttribute("l", t.Lang), new XAttribute("c", t.Codec), new XAttribute("p", t.Profile), new XAttribute("n", t.Title),
                        new XAttribute("ch", t.Ch), new XAttribute("g", t.Guessed), new XAttribute("x", t.Extra), new XAttribute("b", t.Kbps), t.Measured ? new XAttribute("m", 1) : null)))));
                Directory.CreateDirectory(Path.GetDirectoryName(FILE));
                string tmp = FILE + "." + Process.GetCurrentProcess().Id + ".tmp";
                new XDocument(r).Save(tmp);
                File.Copy(tmp, FILE, true); File.Delete(tmp);
            }
            catch { }   // senza cache il programma funziona lo stesso, solo piu' lento
        }
    }

    public static class Scanner
    {
        public static volatile bool Cancel; public static volatile string Current = "";
        public static int Done, Total, Fresh;
        static readonly HashSet<string> EXT = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".m4v", ".avi", ".m2ts", ".ts", ".mov", ".wmv", ".webm", ".mpg", ".iso" };
        // Solo formati audio che possono contenere Atmos o DTS:X (niente mp3, flac, ogg...)
        static readonly HashSet<string> AUDIO = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mka", ".m4a", ".eac3", ".ec3", ".ac3", ".ddp", ".thd", ".truehd", ".mlp", ".dts", ".dtshd", ".dtsma" };
        static readonly HashSet<string> SKIP = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$RECYCLE.BIN", "#recycle", "@eaDir", "System Volume Information" };

        public static string FindProbe(string scriptDir)
        {
            foreach (string d in new string[] { scriptDir }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)))
            {
                try { string p = Path.Combine(d.Trim().Trim('"'), Os.Win ? "ffprobe.exe" : "ffprobe"); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }

        public static bool IsVideo(string path) { return EXT.Contains(Path.GetExtension(path)); }

        public static readonly List<string> Missing = new List<string>();
        public static readonly List<string> Gone = new List<string>(), Later = new List<string>();   // Gone: voci dell'indice che non ci sono piu'; Later: file ancora in scrittura
        public static bool Skipped(string path) { return path.Split(Os.Sep).Any(x => SKIP.Contains(x)); }
        // Il percorso non c'e' piu' ma il suo disco risponde: spostato o cancellato, non un NAS spento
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

        public static string Failed;   // ultima rilettura non riuscita, con i dati di prima ancora validi
        static int turn;   // cambia a ogni analisi: quella precedente, se ancora in corso, si accorge e smette
        public static void Stop() { Interlocked.Increment(ref turn); }

        // listed riceve l'elenco appena trovati i file, con cio' che e' gia' in memoria, prima di leggere il resto
        public static List<Film> Scan(string[] roots, string probe, int parallel = 6, Action<List<Film>> listed = null, bool force = false, bool delta = false)   // delta: solo i punti in cui e' cambiato qualcosa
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
                    if (delta && Cache.Hidden(root)) continue;   // avviso dentro una cartella esclusa
                    if (File.Exists(root)) { AddFile(new FileInfo(root), films); continue; }
                    if ((delta || listed != null) && IsGone(root)) { if (my == turn) Gone.Add(r); if (Cache.FileRoots.Contains(r)) Follow(r, films); continue; }
                    if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Cartella non trovata: " + root);
                    Directory.GetFileSystemEntries(root);   // se la cartella non e' leggibile, errore subito
                    Collect(new DirectoryInfo(root), films, stop);
                }
                catch (Exception) { if (roots.Length == 1 && !delta) throw; if (my == turn) Missing.Add(r); }   // con piu' voci si va avanti con le altre
            }
            // Cio' che e' in memoria si vede subito, anche se si annulla mentre si rileggono i bitrate
            ILookup<string, string> bySize = Cache.BySize();
            foreach (Film f in films)
            {
                if (f.Key == null) continue;
                Film k = Cache.Get(f.Key);
                if (k == null && !f.IsAudio && (k = Cache.Renamed(f.Key, bySize)) != null) Cache.Put(f.Key, k);   // per l'audio il nome conta: puo' dire la lingua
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
                    f.Tracks = new List<Track>(); f.Video = 0; f.Hdr = null; f.Dv = ""; f.El = ""; f.Nits = null;
                    try { Read(f, probe, force); } catch (Exception ex) { f.Err = ex.Message; }
                    if (f.Err == null && f.Key != null) Cache.Put(f.Key, f);
                    else { Film k = f.Key == null ? null : Cache.Get(f.Key); if (k != null) { if (my == turn) Failed = f.Name + ": " + f.Err; f.Fill(k); f.Err = null; } }   // rilettura non riuscita: resta cio' che si sapeva
                    if (my == turn && Interlocked.Increment(ref Fresh) % 10 == 0) Cache.Save();   // chiudendo a meta' non si ricomincia da capo
                }
                else if (f.Err == null && f.Nits == null && f.Hdr != null && f.Hdr.StartsWith("HDR10"))
                {
                    Current = f.Name;
                    try { ReadFrame(f, probe); if (f.Key != null) Cache.Put(f.Key, f); } catch { }   // restano i dati di prima, si riprova la volta dopo
                }
                if (my == turn) Interlocked.Increment(ref Done);
            });
            Cache.Save();
            return films;
        }
        // File singolo dell'indice che non c'e' piu': se nella sua cartella ce n'e' uno solo identico, e' stato rinominato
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
                    if (m.Length == 0) b.Err = "Blu-ray senza file video"; else { FileInfo big = m.OrderByDescending(x => x.Length).First(); b.Probe = big.FullName; b.Key = Cache.KeyOf(big); }
                    films.Add(b);
                }
                foreach (FileInfo f in d.GetFiles()) AddFile(f, films);
                foreach (DirectoryInfo s in d.GetDirectories())
                    if (!SKIP.Contains(s.Name) && !Cache.Hidden(s.FullName) && !(stream.Exists && (s.Name.Equals("BDMV", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("CERTIFICATE", StringComparison.OrdinalIgnoreCase))) && (s.Attributes & FileAttributes.ReparsePoint) == 0) Collect(s, films, stop);
            }
            catch (Exception ex) { if (IsGone(d.FullName)) return; if (!stop()) Missing.Add(d.FullName); films.Add(new Film { FullPath = d.FullName, Name = d.Name, IsDisc = true, Err = "Cartella non leggibile: " + ex.Message }); }
        }

        static void Read(Film f, string probe, bool measure)
        {
            if (f.Err != null) return;
            if (f.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) { f.Err = "Immagine disco ISO: montala (doppio clic) e analizza l'unit\u00e0"; return; }
            string err, xml = RunProbe(probe, "-show_entries format=bit_rate,duration:stream=index,id,codec_type,codec_name,profile,channels,bit_rate,color_transfer,pix_fmt:stream_tags=language,title,BPS,BPS-eng:stream_disposition=comment,visual_impaired,attached_pic:stream_side_data=side_data_type,dv_profile,dv_bl_signal_compatibility_id", f, out err);
            if (xml == null) { f.Err = err; return; }
            XElement top = XDocument.Parse(xml).Root, streams = top.Element("streams");
            int total = Kbps(top.Element("format")), video = 0;
            Dictionary<int, string> discLang = f.IsDisc ? DiscLanguages(f.Probe) : null;
            HashSet<string> ids = new HashSet<string>(); Dictionary<string, Track> silent = new Dictionary<string, Track>();   // silent: tracce senza bitrate dichiarato
            foreach (XElement s in streams == null ? Enumerable.Empty<XElement>() : streams.Elements("stream"))
            {
                int declared = Kbps(s), stat = 0;   // bitrate del flusso, e statistica scritta da mkvmerge
                foreach (XElement g in s.Descendants("tag")) if (((string)g.Attribute("key") ?? "").StartsWith("BPS")) { long v; if (long.TryParse((string)g.Attribute("value"), out v)) stat = (int)(v / 1000); }
                if (total > 0 && stat > total * 1.05) stat = 0;   // statistica rimasta da un file precedente
                string type = (string)s.Attribute("codec_type");
                if (type == "video" && video == 0 && !s.Elements("disposition").Any(d => (string)d.Attribute("attached_pic") == "1"))
                {
                    video = declared > 0 ? declared : stat;
                    if (f.Hdr == null) ReadHdr(f, probe, s, f.IsDisc && streams.Elements("stream").Any(x => (string)x.Attribute("id") == "0x1015"));
                }
                if (type != "audio") continue;
                Track t = new Track { Codec = (string)s.Attribute("codec_name") ?? "?", Profile = (string)s.Attribute("profile") ?? "", Ch = (int?)s.Attribute("channels") ?? 0 };
                t.Kbps = t.Lossless ? (stat > 0 ? stat : declared) : (declared > 0 ? declared : stat);
                string id = (string)s.Attribute("id");
                if (f.IsDisc && id != null && !ids.Add(id)) continue;   // nucleo AC3 dentro la stessa traccia TrueHD
                string lang = "";
                foreach (XElement g in s.Descendants("tag"))
                {
                    if ((string)g.Attribute("key") == "language") lang = (string)g.Attribute("value") ?? "";
                    if ((string)g.Attribute("key") == "title") t.Title = (string)g.Attribute("value") ?? "";
                }
                if (discLang != null && id != null && id.StartsWith("0x")) { string l; if (discLang.TryGetValue(Convert.ToInt32(id, 16), out l)) lang = l; }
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
            if (f.Tracks.Count == 0) f.Err = "Nessuna traccia audio trovata";
            if (f.IsAudio) return;
            if (f.Hdr == null) f.Hdr = "";   // nessun flusso video
            f.VideoEst = video == 0 && total > 0;
            f.Video = f.VideoEst ? Math.Max(0, total - f.Tracks.Sum(t => t.Kbps)) : video;
        }
        // Bitrate non dichiarati: si pesano i pacchetti audio in 8 punti da 2 secondi (i file sotto il minuto per intero)
        static void Measure(Film f, string probe, Dictionary<string, Track> silent, string duration)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            double len; if (!double.TryParse(duration, System.Globalization.NumberStyles.Float, inv, out len)) len = 0;
            string points = len <= 0 ? "-read_intervals %+20 " : len < 60 ? "" : "-read_intervals " + string.Join(",", Enumerable.Range(0, 8).Select(i => (len * (i + 0.5) / 8).ToString("0.0", inv) + "%+2").ToArray()) + " ";
            string err, xml = RunProbe(probe, "-select_streams a " + points + "-show_entries packet=stream_index,pts_time,size", f, out err);
            if (xml == null) return;   // resta senza bitrate
            Dictionary<string, double[]> sum = new Dictionary<string, double[]>();   // istante e peso del pacchetto precedente, secondi e byte sommati
            foreach (XElement p in XDocument.Parse(xml).Descendants("packet"))
            {
                string i = (string)p.Attribute("stream_index") ?? ""; double at, size;
                if (!silent.ContainsKey(i) || !double.TryParse((string)p.Attribute("pts_time"), System.Globalization.NumberStyles.Float, inv, out at) || !double.TryParse((string)p.Attribute("size"), System.Globalization.NumberStyles.Float, inv, out size)) continue;
                double[] a; if (!sum.TryGetValue(i, out a)) sum[i] = a = new double[] { double.MaxValue, 0, 0, 0 };
                if (at >= a[0] && at - a[0] < 1) { a[2] += at - a[0]; a[3] += a[1]; }   // oltre un secondo e' un salto tra due punti
                a[0] = at; a[1] = size;
            }
            foreach (KeyValuePair<string, double[]> e in sum) if (e.Value[2] > 0.5) { silent[e.Key].Kbps = (int)Math.Round(e.Value[3] * 8 / e.Value[2] / 1000); silent[e.Key].Measured = true; }
        }

        static string RunProbe(string probe, string args, Film f, out string err)
        {
            ProcessStartInfo si = new ProcessStartInfo(probe, "-v error " + args + " -of xml " + Os.Quote(f.Probe));
            si.UseShellExecute = false; si.CreateNoWindow = true; si.RedirectStandardOutput = true; si.RedirectStandardError = true;
            si.StandardOutputEncoding = Encoding.UTF8; si.StandardErrorEncoding = Encoding.UTF8;
            using (Process p = Process.Start(si))
            {
                Task<string> o = p.StandardOutput.ReadToEndAsync(), e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(90000)) { try { p.Kill(); } catch { } err = "Lettura troppo lenta (oltre 90 secondi)"; return null; }
                string xml = o.Result; err = e.Result.Trim();
                if (p.ExitCode == 0) return xml;
                err = err == "" ? "ffprobe: errore " + p.ExitCode : err.Contains("Invalid data") ? "File danneggiato o incompleto" : err.Split('\n').Last().Trim().Replace(f.Probe + ": ", "");
                return null;
            }
        }

        // discDv: nei Blu-ray 4K il Dolby Vision (profilo 7) e' un secondo flusso video, con numero 0x1015
        static void ReadHdr(Film f, string probe, XElement s, bool discDv)
        {
            string tr = (string)s.Attribute("color_transfer") ?? "", dv = discDv ? "7" : "", compat = discDv ? "6" : "";
            // Ogni dato e' <side_datum key="..." value="..."/> (nelle versioni vecchie di ffprobe un attributo di side_data)
            Func<string, string> datum = k => s.Descendants("side_datum").Where(d => (string)d.Attribute("key") == k).Select(d => (string)d.Attribute("value"))
                .Concat(s.Descendants("side_data").Select(d => (string)d.Attribute(k))).FirstOrDefault(v => v != null);
            string profile = datum("dv_profile");
            if (profile != null) { dv = profile; compat = datum("dv_bl_signal_compatibility_id") ?? ""; if (dv == "8" && compat != "" && compat != "0") dv += "." + compat; }
            string hdr = tr == "smpte2084" ? "HDR10" : tr == "arib-std-b67" ? "HLG" : dv != "" && compat == "0" ? "" : dv == "7" || compat == "1" || compat == "6" ? "HDR10" : compat == "4" ? "HLG" : "SDR";
            f.Hdr = hdr; f.Dv = dv;
            // HDR10+ (e il Dolby Vision non dichiarato dal file) si vede solo nel primo fotogramma
            if (hdr == "HDR10" || (hdr == "SDR" && dv == "" && !tr.StartsWith("bt") && ((string)s.Attribute("pix_fmt") ?? "").Contains("10"))) ReadFrame(f, probe);
        }
        // Il primo fotogramma: HDR10+, Dolby Vision non dichiarato, luminosita' e FEL/MEL. Se non si legge non cambia nulla
        static void ReadFrame(Film f, string probe)
        {
            string xml = Frame(f, probe, "v:0"), hdr = f.Hdr, dv = f.Dv;
            if (xml.Contains("color_transfer=\"smpte2084")) hdr = "HDR10"; else if (xml.Contains("color_transfer=\"arib-std-b67")) hdr = "HLG";   // a volte lo dice il fotogramma e non il file
            if (f.Hdr == "HDR10+") hdr = "HDR10+";
            if (hdr == "HDR10" && xml.Contains("HDR10+")) hdr = "HDR10+";
            if (dv == "" && xml.Contains("Dolby Vision RPU")) { dv = "?"; if (hdr == "SDR") hdr = ""; }
            // Nei Blu-ray il Dolby Vision 7 sta nel secondo flusso video
            string second = f.IsDisc && dv == "7" ? Frame(f, probe, "i:0x1015") : null, light = Light(xml);
            f.El = dv == "7" ? Layer(second ?? xml) : "";
            f.Nits = light == "" && second != null ? Light(second) : light;
            f.Hdr = hdr; f.Dv = dv;
        }
        static string Frame(Film f, string probe, string stream)
        {
            string err, xml = RunProbe(probe, "-select_streams " + stream + " -read_intervals %+#1 -show_entries frame=color_transfer:frame_side_data", f, out err);
            if (xml == null) throw new IOException(err);
            return xml;
        }
        // Un dato e' <side_datum key="..." value="..."/>, <component_entry .../> nel Dolby Vision (o un attributo, nelle versioni vecchie di ffprobe)
        static List<string> Data(string xml, string key)
        {
            return XDocument.Parse(xml).Descendants().SelectMany(e => new string[] { (string)e.Attribute("key") == key ? (string)e.Attribute("value") : null, (string)e.Attribute(key) })
                .Where(v => v != null).ToList();
        }
        // FEL o MEL: MEL se il secondo livello non aggiunge nulla in nessuna componente
        public static string Layer(string xml)
        {
            List<string> offset = Data(xml, "nlq_offset"), max = Data(xml, "vdr_in_max"), slope = Data(xml, "linear_deadzone_slope");
            if (offset.Count == 0 || max.Count == 0 || slope.Count == 0) return "";
            return offset.All(v => v == "0") && max.All(v => v == "8388608") && slope.All(v => v == "0") ? "MEL" : "FEL";
        }
        // "picco/media massima/master" in nit interi, "" se il file non dichiara nulla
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
            Match m = Regex.Match(name, @"(?<![a-z])(ita|eng|rus)(lian|liano|lish|sian)?(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);   // vale l'ultima sigla
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
        }

        // Nei Blu-ray la lingua non e' nel file .m2ts ma nel .clpi con lo stesso numero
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
            catch { }   // senza .clpi leggibile la lingua resta "non indicata"
            return r;
        }

        public static void WriteCsv(string file, IEnumerable<Film> films)
        {
            Func<string, string> q = s => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
            Func<Track, string> l = t => t == null ? "" : t.Label;
            StringBuilder sb = new StringBuilder("Elenchi;Film;Tipo;Italiano;Inglese;Russo;Altre lingue;Video Mbps;HDR;GB;Percorso;Errore;Picco nit\r\n");
            foreach (Film f in films)
                sb.AppendLine(string.Join(";", new string[] {
                    string.Join(" + ", Group.All.Where(g => g.Section != null && g.Match(f)).Select(g => g.Name).ToArray()), f.Name, f.Kind,
                    l(f.Best("ita")), l(f.Best("eng")), l(f.Best("rus")), f.Others, f.Video > 0 ? (f.Video / 1000.0).ToString("0.0") : "", f.IsAudio || f.Err != null ? "" : f.HdrLabel, (f.Size / 1073741824.0).ToString("0.0"), f.FullPath, f.Err, f.PeakNits > 0 ? f.PeakNits.ToString() : "" }.Select(q).ToArray()));
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
        }
    }

    public class MainForm : Form
    {
        static readonly string[] KINDS = { "-", "File", "WEB", "Rip", "Remux", "ISO", "Blu-ray" };   // dalla qualita' peggiore alla migliore, in teoria

        ComboBox txtPath = new ComboBox(); TextBox txtInfo = new TextBox(), txtFind = new TextBox();
        Button btnBrowse = new Button(), btnScan = new Button(), btnCancel = new Button(), btnMove = new Button(), btnCsv = new Button(), btnForget = new Button();
        Label lblStatus = new Label(), lblDir = new Label(), lblSel = new Label();
        class DirNode : TreeNode { public string Dir; public int N; }
        TreeView dirs = new TreeView(); SplitContainer right = new SplitContainer(); ContextMenuStrip dirMenu = new ContextMenuStrip();
        string folder = "", pending; bool filling, quiet, recheck; string lastTick;   // quiet: controllo in secondo piano, l'app resta usabile; folder: cartella scelta a destra, "" = tutte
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
            btnBrowse.Text = "Sfoglia..."; btnScan.Text = "Analizza"; btnCancel.Text = "Annulla"; btnCancel.Enabled = false; btnForget.Text = "Togli dall'elenco";
            foreach (Button b in new Button[] { btnBrowse, btnScan, btnCancel, btnForget }) { b.AutoSize = true; b.MinimumSize = new Size(90, 0); }
            top.Controls.Add(txtPath, 0, 0); top.Controls.Add(btnBrowse, 1, 0); top.Controls.Add(btnScan, 2, 0); top.Controls.Add(btnCancel, 3, 0); top.Controls.Add(btnForget, 4, 0);
            // La casella e' anche l'elenco delle cartelle salvate: sceglierne una la apre subito
            txtPath.MaxDropDownItems = 20;
            txtPath.SelectionChangeCommitted += (s, e) => { string p = txtPath.SelectedItem as string; if (p != null) BeginInvoke(new Action(() => { txtPath.Text = p; StartScan(); })); };
            txtPath.TextChanged += (s, e) => UpdateForget();
            btnForget.Click += (s, e) => Forget();
            AcceptButton = btnScan;

            Panel statusBar = new Panel { Dock = DockStyle.Bottom, Height = 26 };
            lblStatus.Dock = DockStyle.Fill; lblStatus.TextAlign = ContentAlignment.MiddleLeft; lblStatus.AutoEllipsis = true;
            lblStatus.Text = "Trascina qui cartelle o file per aggiungerli all'indice, oppure scegli una cartella e premi Analizza.";
            prog.Dock = DockStyle.Right; prog.Width = 220; prog.Visible = false;
            statusBar.Controls.Add(lblStatus); statusBar.Controls.Add(prog);

            tree.Dock = DockStyle.Fill; tree.Font = new Font("Segoe UI", 10f); tree.HideSelection = false; tree.ShowLines = false; tree.ShowRootLines = false; tree.ShowPlusMinus = false; tree.ItemHeight = 26;
            tree.BeforeCollapse += (s, e) => e.Cancel = true;
            tree.AfterSelect += (s, e) => { if (filling) return; cur = (Group)e.Node.Tag; CountDirs(); FillList(); };

            lv.Dock = DockStyle.Fill; lv.View = View.Details; lv.FullRowSelect = true; lv.MultiSelect = true; lv.HideSelection = false; lv.Font = new Font("Segoe UI", 9.5f);
            lv.AllowColumnReorder = true;
            lv.ColumnReordered += (s, e) => BeginInvoke(new Action(SaveOrder));
            lv.ColumnWidthChanged += (s, e) => { if (!laying) SaveWidth(lv.Columns[e.ColumnIndex]); };
            try { typeof(ListView).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(lv, true, null); } catch { }
            lv.ContextMenuStrip = menu;
            // Spiegazione delle sigle passando sulla colonna HDR
            lv.MouseMove += (s, e) =>
            {
                ListViewHitTestInfo h = lv.HitTest(e.Location); string text = "";
                if (h.Item != null && h.SubItem != null)
                {
                    int i = h.Item.SubItems.IndexOf(h.SubItem);
                    if (i >= 0 && i < lv.Columns.Count && lv.Columns[i].Name == "hdr") text = ((Film)h.Item.Tag).HdrHelp;
                }
                string cell = text == "" ? "" : h.Item.Index + "\n" + text;
                if (cell != tipShown) { tipShown = cell; tip.SetToolTip(lv, text); }   // solo quando cambia cella, se no sfarfalla
            };
            lv.SelectedIndexChanged += (s, e) => UpdateSel();
            lv.ColumnClick += (s, e) => { string id = lv.Columns[e.Column].Name; if (sortCol == id) sortAsc = !sortAsc; else { sortCol = id; sortAsc = id == "film" || id == "cartella"; } FillList(); };
            lv.MouseDoubleClick += (s, e) => OpenFilm();
            // Trascinamento verso MPC-BE o altri programmi: mai "Move", cosi' un rilascio in Esplora file non sposta nulla
            lv.ItemDrag += (s, e) => { if (e.Button != MouseButtons.Left) return; dragOut = true; try { lv.DoDragDrop(DragData(), DragDropEffects.Copy | DragDropEffects.Link); } finally { dragOut = false; } };
            // Trascinamento in entrata, su tutta la finestra: aggiunge all'indice, non sposta e non copia nulla
            AllowDrop = true;
            DragEnter += (s, e) => e.Effect = !dragOut && !Busy && probe != null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy & e.AllowedEffect : DragDropEffects.None;
            DragDrop += (s, e) => { string[] d = e.Data.GetData(DataFormats.FileDrop) as string[]; if (d != null) BeginInvoke(new Action(() => AddToIndex(d))); };
            lv.KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.A) { SelectAll(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Enter) { OpenFilm(); e.Handled = true; }
            };

            menu.Items.Add("Apri il film  (doppio clic, o trascinalo in MPC-BE)", null, (s, e) => OpenFilm());
            menu.Items.Add(Os.Win ? "Mostra in Esplora file" : "Mostra nella cartella", null, (s, e) => { Film f = Sel().FirstOrDefault(); if (f == null) return; if (Os.Win) Process.Start("explorer.exe", "/select,\"" + f.FullPath + "\""); else OpenDir(f.Dir); });
            menu.Items.Add("Copia percorso/i", null, (s, e) => CopyText(Sel().Select(f => f.FullPath)));
            menu.Items.Add("Copia nome/i", null, (s, e) => CopyText(Sel().Select(f => f.Name)));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sposta selezionati in...", null, (s, e) => MoveSelected());
            menu.Items.Add("Seleziona tutto  (Ctrl+A)", null, (s, e) => SelectAll());
            ToolStripItem drop = menu.Items.Add("Togli dall'indice  (solo file aggiunti singolarmente)", null, (s, e) => ForgetFiles());
            ToolStripItem again = menu.Items.Add("Rileggi i dati  (misura i bitrate audio mancanti)", null, (s, e) => ReadAgain());
            menu.Items.Remove(again); menu.Items.Insert(2, again);
            menu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem columns = new ToolStripMenuItem("Colonne"); menu.Items.Add(columns);
            columns.DropDownItems.Add("Ripristina le colonne");   // c'e' sempre una voce, cosi' il sottomenu si apre
            menu.Opening += (s, e) => FillColumnsMenu(columns);
            menu.Opening += (s, e) => { drop.Enabled = !Busy && Sel().Any(f => Cache.FileRoots.Contains(f.FullPath)); again.Enabled = !Busy && probe != null && lv.SelectedItems.Count > 0; };

            lblDir.Dock = DockStyle.Top; lblDir.Height = 26; lblDir.TextAlign = ContentAlignment.MiddleLeft; lblDir.AutoEllipsis = true;
            lblDir.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); lblDir.Padding = new Padding(4, 0, 0, 0);

            txtInfo.Dock = DockStyle.Bottom; txtInfo.Height = 150; txtInfo.Multiline = true; txtInfo.ReadOnly = true; txtInfo.ScrollBars = ScrollBars.Vertical; txtInfo.WordWrap = false;
            txtInfo.Font = new Font("Consolas", 9.5f); txtInfo.BackColor = SystemColors.Window; txtInfo.TabStop = false;

            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 36 };
            lblSel.Dock = DockStyle.Fill; lblSel.TextAlign = ContentAlignment.MiddleLeft; lblSel.AutoEllipsis = true; lblSel.Padding = new Padding(4, 0, 0, 0);
            btnMove.Dock = DockStyle.Right; btnMove.Width = 230; btnMove.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold); btnMove.Click += (s, e) => MoveSelected();
            btnCsv.Dock = DockStyle.Right; btnCsv.Width = 150; btnCsv.Text = "Esporta elenco..."; btnCsv.Click += (s, e) => ExportCsv();
            // Ricerca per nome, in basso a sinistra
            Label lblFind = new Label { Text = "Cerca:", AutoSize = true };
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
            txtFind.Enter += (s, e) => AcceptButton = null;   // Invio nella casella non avvia l'analisi
            txtFind.Leave += (s, e) => AcceptButton = btnScan;
            bottom.Controls.Add(lblSel); bottom.Controls.Add(find); bottom.Controls.Add(btnCsv); bottom.Controls.Add(btnMove);

            split.Dock = DockStyle.Fill; split.FixedPanel = FixedPanel.Panel1;
            split.Panel1.Controls.Add(tree);
            // A destra l'indice diviso per posizione dei file: si combina con l'elenco scelto a sinistra
            dirs.Dock = DockStyle.Fill; dirs.Font = new Font("Segoe UI", 9.5f); dirs.HideSelection = false; dirs.ItemHeight = 24; dirs.ShowNodeToolTips = true;
            dirs.AfterSelect += (s, e) => { if (!filling) PickDir((DirNode)e.Node); };
            dirs.NodeMouseClick += (s, e) => { if (e.Button == MouseButtons.Right) dirs.SelectedNode = e.Node; };
            dirs.ContextMenuStrip = dirMenu;
            ToolStripItem openItem = dirMenu.Items.Add(Os.Win ? "Apri in Esplora file" : "Apri la cartella", null, (s, e) => { if (!Directory.Exists(folder)) return; if (Os.Win) Process.Start("explorer.exe", "\"" + folder + "\""); else OpenDir(folder); });
            ToolStripItem forget = dirMenu.Items.Add("Togli dall'indice  (i file restano dove sono)", null, (s, e) => ForgetRoot(folder));
            ToolStripItem skip = dirMenu.Items.Add("Escludi dall'indice  (i file restano dove sono)", null, (s, e) => Exclude(folder));
            ToolStripMenuItem hidden = new ToolStripMenuItem("Cartelle escluse"); dirMenu.Items.Add(hidden);
            dirMenu.Opening += (s, e) =>
            {
                e.Cancel = Busy || (folder == "" && Cache.Excluded.Length == 0);
                if (e.Cancel) return;
                openItem.Enabled = folder != ""; forget.Enabled = Cache.Roots.Contains(folder);
                skip.Enabled = folder != "" && Cache.Covering(folder) != null && !Cache.Roots.Contains(folder);
                hidden.DropDownItems.Clear();
                foreach (string x in Cache.Excluded) { string p = x; hidden.DropDownItems.Add(p.Replace("&", "&&"), null, (s2, e2) => Include(p)); }
                hidden.Visible = Cache.Excluded.Length > 0;
            };
            Label lblDirs = new Label { Text = "Cartelle", Dock = DockStyle.Top, Height = 26, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
            right.Dock = DockStyle.Fill; right.FixedPanel = FixedPanel.Panel2;
            right.Panel1.Controls.Add(lv); right.Panel1.Controls.Add(lblDir); right.Panel1.Controls.Add(txtInfo); right.Panel1.Controls.Add(bottom);
            right.Panel2.Controls.Add(dirs); right.Panel2.Controls.Add(lblDirs);
            split.Panel2.Controls.Add(right);
            Controls.Add(split); Controls.Add(top); Controls.Add(statusBar);

            btnBrowse.Click += (s, e) => { string d = PickFolder("Cartella dei film da analizzare", txtPath.Text); if (d != null) txtPath.Text = d; };
            btnScan.Click += (s, e) => StartScan();
            btnCancel.Click += (s, e) =>
            {
                btnCancel.Enabled = false;
                if (!quiet) { Scanner.Cancel = true; return; }
                StopQuiet(); foreach (Film f in films) { Film k = Cache.Get(f.Key ?? ""); if (k != null) f.Fill(k); }
                Rebuild(); lblStatus.Text = "Controllo interrotto: vedi l'elenco dell'ultima volta.";
            };
            timer.Interval = 150;
            timer.Tick += (s, e) =>
            {
                int t = Scanner.Total, d = Scanner.Done;
                if (t > 0) { prog.Style = ProgressBarStyle.Continuous; prog.Maximum = t; prog.Value = Math.Min(d, t); }
                if (quiet && lblStatus.Text != lastTick) return;   // non copre un messaggio appena scritto
                lblStatus.Text = lastTick = (quiet ? "Controllo le novit\u00e0, puoi gi\u00e0 usare l'app.  " : "") + (t == 0 ? "Cerco i film...  " + Scanner.Current : string.Format("Leggo l'audio: {0} di {1}  -  {2}", d, t, Scanner.Current));
            };
            Shown += (s, e) =>
            {
                split.SplitterDistance = 310; right.SplitterDistance = Math.Max(300, right.Width - 300);
                CheckUpdate();
                if (probe == null) { btnScan.Enabled = false; MessageBox.Show(this, "Manca ffprobe, che legge le tracce audio.\n\nInstallalo da un terminale con:\n" + (Os.Win ? "winget install Gyan.FFmpeg\n\noppure copia ffprobe.exe" : "sudo apt install ffmpeg\n\noppure copia ffprobe") + " nella cartella di Movie quality checker, poi riapri il programma.", "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (start.Length > 1 || (start.Length == 1 && File.Exists(start[0]))) { AddToIndex(start); return; }
                string first = start.Length > 0 ? start[0] : Cache.Roots.Count > 0 ? Cache.ALL : "";   // senza argomenti apre tutto l'indice
                if (first == Cache.ALL) StartQuiet();
                else if (first != "") { txtPath.Text = first; StartScan(true); }
            };
            watch.Tick += (s, e) => WatchTick(); watch.Start();
            FormClosing += (s, e) => { watch.Stop(); Scanner.Cancel = true; Cache.Save(); };
            FillRoots();
            BuildDirs(); BuildTree(); FillList();   // per ultimi: selezionare un elenco riempie la lista, che deve gia' avere le colonne
        }

        void BuildTree()
        {
            filling = true; tree.BeginUpdate(); tree.Nodes.Clear();   // svuotando l'albero la selezione si sposta: non e' una scelta dell'utente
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
        // Tutte le parole cercate devono comparire nel nome, in qualsiasi ordine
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

        // Una voce per ogni cartella dell'indice, con dentro le sottocartelle che contengono film o audio.
        // I file aggiunti singolarmente stanno sotto la cartella in cui si trovano.
        void BuildDirs()
        {
            foreach (DirNode n in map.Values) if (n.Nodes.Count > 0) { if (n.IsExpanded) open.Add(n.Dir); else open.Remove(n.Dir); }
            leaf.Clear(); filling = true; dirs.BeginUpdate(); dirs.Nodes.Clear(); map.Clear();
            DirNode all = new DirNode { Dir = "" }; dirs.Nodes.Add(all);
            // Se piu' cartelle dell'indice stanno nella stessa cartella, vanno sotto quella: nomi corti e posizione chiara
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
                if (Scanner.Missing.Contains(r)) n.ToolTipText = "Non raggiungibile";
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
            foreach (DirNode n in all.Nodes) if (n.Nodes.Count > 0 && known.Add(n.Dir)) open.Add(n.Dir);   // le cartelle principali nascono aperte
            foreach (DirNode n in map.Values) if (open.Contains(n.Dir)) n.Expand();
            while (folder != "" && !map.ContainsKey(folder)) folder = Path.GetDirectoryName(folder) ?? "";   // cartella svuotata: si sale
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

        // Quanti file dell'elenco scelto a sinistra ci sono in ogni cartella, sottocartelle comprese
        void CountDirs()
        {
            if (dirs.Nodes.Count == 0) return;
            DirNode all = (DirNode)dirs.Nodes[0]; all.N = 0;
            foreach (DirNode n in map.Values) n.N = 0;
            foreach (Film f in films) { DirNode n; if (cur.Match(f) && Found(f) && leaf.TryGetValue(f, out n)) for (; n != null; n = (DirNode)n.Parent) n.N++; }
            dirs.BeginUpdate();
            foreach (DirNode n in map.Values)
            {
                n.Text = n.Name + (n.ToolTipText != "" ? "  (non raggiungibile)" : "  (" + n.N + ")");
                n.ForeColor = n.ToolTipText != "" ? Color.DarkRed : n.N == 0 ? Color.Gray : dirs.ForeColor;
            }
            all.Text = "Tutte le cartelle  (" + all.N + ")";
            dirs.EndUpdate();
        }

        string Rel(string dir)
        {
            string r = folder.TrimEnd(Os.Sep);
            if (r == "") return dir;   // tutto l'indice: percorso completo
            if (dir.TrimEnd(Os.Sep).Equals(r, StringComparison.OrdinalIgnoreCase)) return "(questa cartella)";
            return dir.StartsWith(r + Os.S, StringComparison.OrdinalIgnoreCase) ? dir.Substring(r.Length + 1) : dir;
        }

        static readonly Dictionary<string, string> TITLES = new Dictionary<string, string> { { "film", "Film" }, { "tipo", "Tipo" }, { "altre", "Altre lingue" }, { "video", "Video" }, { "hdr", "HDR" }, { "dim", "Dimensione" }, { "cartella", "Cartella" }, { "ita", "Italiano" }, { "eng", "Inglese" }, { "rus", "Russo" } };
        static string Title(string id)
        {
            string name;
            if (TITLES.TryGetValue(id, out name)) return name;
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures).Where(x => x.ThreeLetterISOLanguageName == id).OrderBy(x => x.Name.Length).FirstOrDefault();
            return c == null ? id : char.ToUpper(c.DisplayName[0]) + c.DisplayName.Substring(1);
        }
        static HashSet<string> ShownLangs() { return new HashSet<string>(Cache.Columns.Select(c => c.Key).Where(Cache.IsLang)); }

        void FillList()
        {
            HashSet<string> shown = ShownLangs();
            IEnumerable<Film> q = films.Where(f => InFolder(f) && cur.Match(f)).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase);
            Func<Film, IComparable> key = f => SortKey(f, sortCol, shown);
            List<Film> rows = (sortAsc ? q.OrderBy(key) : q.OrderByDescending(key)).ToList();
            lv.BeginUpdate(); lv.Items.Clear();
            langCols = !cur.ForAudio || rows.Any(f => f.Speaks(shown));   // musica: niente colonne delle lingue
            ShowColumns();
            foreach (Film f in rows)
                lv.Items.Add(new ListViewItem(lv.Columns.Cast<ColumnHeader>().Select(h => Cell(f, h.Name, shown)).ToArray(), -1) { Tag = f, UseItemStyleForSubItems = false });
            foreach (ColumnHeader h in lv.Columns)
                h.Text = (h.Name == "altre" && !langCols ? "Audio" : h.Name == "film" && cur.ForAudio ? "Brano" : h.Name == "film" && cur == Group.All[0] ? "File" : Title(h.Name)) + (h.Name == sortCol ? (sortAsc ? "  ^" : "  v") : "");
            lv.EndUpdate();
            lblDir.Text = cur.Name + "  -  " + rows.Count + " " + Noun + ", " + Fmt(rows.Sum(f => f.Size)) + (folder == "" ? "" : "  -  in " + folder) + (txtFind.Text.Trim() == "" ? "" : "  -  ricerca \"" + txtFind.Text.Trim() + "\"");
            UpdateSel();
        }

        IComparable SortKey(Film f, string id, HashSet<string> shown)
        {
            switch (id)
            {
                case "film": return f.Name.ToLowerInvariant();
                case "altre": return f.OthersBut(shown).Select(t => t.Rank).DefaultIfEmpty(-1).Max();
                case "video": return f.Video;
                case "hdr": return f.HdrRank * 10000000L + f.Video;   // prima il formato, poi il bitrate
                case "dim": return f.Size;
                case "tipo": return Array.IndexOf(KINDS, f.Kind) * 10000000L + f.Video;   // prima il tipo migliore, poi il bitrate
                case "cartella": return f.Dir.ToLowerInvariant();
                default: Track best = f.Best(id); return best == null ? -1L : best.Rank;
            }
        }

        // Testo, colore e grassetto di una cella
        ListViewItem.ListViewSubItem Cell(Film f, string id, HashSet<string> shown)
        {
            ListViewItem.ListViewSubItem c = new ListViewItem.ListViewSubItem();
            Color color = lv.ForeColor;
            switch (id)
            {
                case "film": c.Text = f.Name; if (f.NameLies) color = Color.DarkRed; break;
                case "altre":
                    string others = f.Describe(f.OthersBut(shown));
                    c.Text = f.Err ?? others; if (f.Err != null) color = Color.DarkRed; else if (others.Contains("Atmos")) color = Color.RoyalBlue; break;
                case "video": c.Text = f.IsAudio || f.Err != null || f.Video < 0 ? "-" : f.VideoLabel; break;
                case "hdr":
                    c.Text = f.IsAudio || f.Err != null ? "-" : f.HdrLabel;
                    color = f.IsAudio || f.Err != null || f.HdrRank < 2 ? Color.Gray : f.Dv != "" ? Color.DarkViolet : Color.RoyalBlue; break;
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

        // Senza colonne delle lingue, le altre si allargano (solo a schermo)
        int Extra(string id) { return langCols ? 0 : id == "film" ? 140 : id == "altre" ? 60 : id == "cartella" ? 260 : 0; }

        // Le colonne da vedere adesso: la disposizione salvata meno quelle che in questo elenco non servono
        void ShowColumns()
        {
            var want = Cache.Columns.Where(c => !(cur.ForAudio && (c.Key == "video" || c.Key == "hdr" || c.Key == "tipo")) && (langCols || !Cache.IsLang(c.Key))).ToList();
            if (lv.Columns.Cast<ColumnHeader>().Select(h => h.Name + ":" + h.Width + ":" + h.DisplayIndex).SequenceEqual(want.Select((c, i) => c.Key + ":" + (c.Value + Extra(c.Key)) + ":" + i))) return;
            laying = true; lv.Columns.Clear();
            foreach (var c in want) lv.Columns.Add(Title(c.Key), c.Value + Extra(c.Key), c.Key == "video" || c.Key == "dim" ? HorizontalAlignment.Right : HorizontalAlignment.Left).Name = c.Key;
            laying = false;
        }

        void SaveWidth(ColumnHeader h)
        {
            Cache.Columns = Cache.Columns.Select(c => c.Key == h.Name ? new KeyValuePair<string, int>(c.Key, Math.Max(0, h.Width - Extra(c.Key))) : c).ToArray();
        }

        // Dopo un trascinamento: le colonne non a schermo restano al loro posto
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
            else c.Add(Cache.DefaultColumns.First(x => x.Key == id));
            Cache.Columns = c.ToArray(); Cache.Save(); Rebuild();
        }

        void ResetColumns() { Cache.Columns = Cache.DefaultColumns; Cache.Save(); Rebuild(); }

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
            foreach (string id in films.SelectMany(f => f.Tracks).Select(t => t.Lang).Concat(ShownLangs()).Where(Cache.IsLang).Distinct().OrderBy(Title, StringComparer.CurrentCultureIgnoreCase).ToList()) add(id);
            menuItem.DropDownItems.Add(new ToolStripSeparator());
            menuItem.DropDownItems.Add("Ripristina le colonne", null, (s, e) => ResetColumns());
        }
        static string Fmt(long b) { return b >= 1073741824L ? (b / 1073741824.0).ToString("N1") + " GB" : (b / 1048576.0).ToString("0") + " MB"; }
        string Noun { get { return cur.ForAudio ? "brani" : cur == Group.All[0] ? "file" : "film"; } }
        List<Film> Sel() { return lv.SelectedItems.Cast<ListViewItem>().Select(i => (Film)i.Tag).ToList(); }
        DataObject DragData() { return new DataObject(DataFormats.FileDrop, Sel().Select(f => f.FullPath).ToArray()); }
        void SelectAll() { lv.BeginUpdate(); foreach (ListViewItem i in lv.Items) i.Selected = true; lv.EndUpdate(); }
        bool Busy { get { return worker != null && worker.IsAlive && !quiet; } }

        void UpdateSel()
        {
            List<Film> s = Sel();
            btnMove.Enabled = s.Count > 0 && !Busy; btnCsv.Enabled = lv.Items.Count > 0;
            btnMove.Text = s.Count == 0 ? "Sposta selezionati in..." : s.Count == 1 ? "Sposta il " + (Noun == "brani" ? "brano" : Noun) + " in..." : "Sposta " + s.Count + " " + Noun + " in...";
            lblSel.Text = s.Count == 0 ? "Seleziona una o pi\u00f9 righe (Ctrl o Maiusc + clic)." : s.Count + " selezionati, " + Fmt(s.Sum(f => f.Size));
            if (s.Count != 1) { txtInfo.Text = "Seleziona una riga per vedere tutte le sue tracce audio."; return; }
            StringBuilder sb = new StringBuilder(s[0].FullPath + "\r\n");
            if (s[0].Err != null) sb.AppendLine("Errore: " + s[0].Err);
            if (s[0].Video > 0) sb.AppendLine("  Video: " + s[0].VideoLabel + (s[0].VideoEst ? "   (stimato: il file non lo dichiara)" : ""));
            if (!s[0].IsAudio && s[0].Err == null && !string.IsNullOrEmpty(s[0].HdrLabel)) sb.AppendLine("  Formato: " + (s[0].Hdr == null ? "da leggere" : s[0].HdrInfo));
            if (s[0].Err == null && s[0].ElHelp != "") sb.AppendLine("  " + s[0].ElHelp.Replace("\n", "\r\n  "));
            if (s[0].Err == null && s[0].LightText != "") sb.AppendLine("  Luminosit\u00e0: " + s[0].LightText);
            foreach (Track t in s[0].Tracks)
                sb.AppendLine(string.Format("  {0,-5}{1,-32}{2}{3}", t.Lang == "" ? "?" : t.Lang, t.Label, t.Title, t.Extra ? "   [commento o audiodescrizione: non conta]" : ""));
            if (s[0].Tracks.Any(t => t.Guessed)) sb.AppendLine("  ? = lingua non dichiarata nel file, dedotta dal titolo della traccia o dal nome del file");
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

        // Sorveglianza: Windows o il NAS avvisano quando cambia qualcosa nelle cartelle dell'indice, e si ricontrolla solo quel punto
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Dictionary<string, FileSystemWatcher> eyes = new Dictionary<string, FileSystemWatcher>();
        readonly HashSet<string> lost = new HashSet<string>();
        readonly Dictionary<string, DateTime> dirty = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);   // punto cambiato -> quando guardarlo
        volatile bool setting; bool moving; string[] delta; string missingBefore; DateTime lastWatch, lastFull = DateTime.UtcNow;

        // Ogni nuovo avviso sullo stesso punto rimanda il controllo: una copia in corso si guarda quando e' finita
        void Note(string p, int seconds)
        {
            if (Scanner.Skipped(p)) return;
            int i = (p + Os.S).IndexOf(Os.S + "BDMV" + Os.S, StringComparison.OrdinalIgnoreCase); if (i > 0) p = Cache.Norm(p.Substring(0, i));   // dentro un Blu-ray conta il disco
            lock (dirty) dirty[p] = DateTime.UtcNow.AddSeconds(seconds);
        }

        // Fuori dalla finestra: un NAS spento puo' far aspettare parecchio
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
                            try { eyes[r] = Eye(r, single.Contains(r)); if (lost.Remove(r)) Note(r, 3); } catch { lost.Add(r); }   // si riprova ogni minuto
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
            // Collegamento caduto o troppi avvisi insieme: si ricontrolla tutta la voce
            w.Error += (s, e) => { lock (eyes) { FileSystemWatcher old; if (eyes.TryGetValue(r, out old) && old == w) eyes.Remove(r); lost.Add(r); } w.Dispose(); Note(r, 3); };
            w.EnableRaisingEvents = true;
            return w;
        }

        void WatchTick()
        {
            if (probe == null || worker != null || moving || dragOut || menu.Visible || dirMenu.Visible || (Visible && !CanFocus)) return;   // l'elenco non deve cambiare sotto le mani
            DateTime now = DateTime.UtcNow; List<string> due;
            if ((now - lastWatch).TotalSeconds > 60) Watch();
            bool playing = Process.GetProcessesByName("mpc-be64").Length > 0;
            if ((now - lastFull).TotalMinutes > 10 && !playing) { lastFull = now; foreach (string r in Cache.Roots) Note(r, 0); }   // rete di sicurezza: solo l'elenco dei file, un paio di secondi
            lock (dirty) { due = dirty.Where(d => d.Value <= now).Select(d => d.Key).ToList(); foreach (string p in due) dirty.Remove(p); }
            due = due.Where(p => Cache.Covering(p) != null || Cache.Roots.Any(r => Cache.Under(r, p)) || films.Any(f => Cache.Under(f.FullPath, p))).ToList();
            due = due.Where(p => !due.Any(o => o.Length < p.Length && Cache.Under(p, o))).ToList();
            if (due.Count == 0) return;
            delta = due.ToArray(); missingBefore = string.Join("|", Scanner.Missing.ToArray());
            quiet = true; started = DateTime.Now; Launch(delta, playing ? 1 : 3, null, false, true);
        }

        // Che cosa e' cambiato, in parole; "" = niente
        string Difference(List<Film> old)
        {
            Dictionary<string, Film> was = old.GroupBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            HashSet<string> now = new HashSet<string>(films.Select(f => f.FullPath), StringComparer.OrdinalIgnoreCase);
            List<Film> added = films.Where(f => !was.ContainsKey(f.FullPath)).ToList(), removed = was.Values.Where(f => !now.Contains(f.FullPath)).ToList();
            int changed = films.Count(f => was.ContainsKey(f.FullPath) && (was[f.FullPath].Key != f.Key || was[f.FullPath].Err != f.Err)), moved = 0;
            foreach (Film f in added.ToList()) { Film o = removed.FirstOrDefault(x => Cache.SameFile(x.Key, f.Key)); if (o != null) { removed.Remove(o); added.Remove(f); moved++; } }
            return string.Join(", ", new string[] { moved > 0 ? "spostati o rinominati " + moved : null, added.Count > 0 ? "aggiunti " + added.Count : null, removed.Count > 0 ? "tolti " + removed.Count : null, changed > 0 ? "cambiati " + changed : null }.Where(x => x != null).ToArray());
        }
        string SavedRoot() { string p = Cache.Norm(txtPath.Text); return Cache.Roots.FirstOrDefault(r => r.Equals(p, StringComparison.OrdinalIgnoreCase)); }
        void UpdateForget() { btnForget.Enabled = !Busy && txtPath.Text != "" && SavedRoot() != null; }
        void Forget()
        {
            string r = SavedRoot(); if (r != null) ForgetRoot(r);
        }
        // La casella in alto segue la cartella scelta a destra: "Analizza" aggiorna solo quella
        void SyncPath() { txtPath.Text = Cache.Roots.Count == 0 ? "" : folder != "" && Cache.Covering(folder) != null ? folder : Cache.ALL; }

        void ForgetRoot(string r)
        {
            if (Busy) return;
            StopQuiet(); Cache.Remove(r); films.RemoveAll(f => Cache.Under(f.FullPath, r));
            Cache.Excluded = Cache.Excluded.Where(x => !Cache.Under(x, r)).ToArray();
            if (Cache.Under(folder, r)) folder = "";
            Cache.LastRoot = Cache.Roots.Count > 0 ? Cache.ALL : "";
            Cache.Save(); FillRoots(); SyncPath(); BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = "Tolta dall'indice: " + r + "  (i file non sono stati toccati)";
        }
        // Cartella che resta dov'e' ma non si mappa piu'
        void Exclude(string d)
        {
            if (Busy) return;
            StopQuiet(); Cache.Excluded = Cache.Excluded.Where(x => !Cache.Under(x, d)).Concat(new string[] { d }).ToArray();
            films.RemoveAll(f => Cache.Under(f.FullPath, d)); folder = Path.GetDirectoryName(d) ?? "";
            Cache.Save(); SyncPath(); BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = "Esclusa: " + d + "  (i file non sono stati toccati)";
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
            Remember(); lblStatus.Text = "Tolti dall'indice: " + s.Count + " file  (i file non sono stati toccati)";
        }

        // Tasto destro: rilegge i file scelti anche se sono gia' in memoria
        void ReadAgain()
        {
            string[] p = Sel().Select(f => f.FullPath).Where(x => File.Exists(x) || Directory.Exists(x)).ToArray();
            if (p.Length > 0) AddToIndex(p, null, true); else lblStatus.Text = "File non raggiungibile: restano i dati di prima.";
        }

        // Cartelle e file trascinati nella finestra o sul .bat, oppure il percorso da analizzare (show: alla fine lo seleziona)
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
                    Cache.Excluded = Cache.Excluded.Where(x => !Cache.Under(p, x)).ToArray();   // chiesta dall'utente: torna nell'indice
                    if (Cache.Covering(p) != null) already++; else { merged.AddRange(Cache.AddRoot(p, !dir)); added++; }
                }
            }
            string skipped = ignored == 0 ? "" : "  Ignorati " + ignored + " (non sono film o audio che possono contenere il 3D).";
            if (added + already == 0) { lblStatus.Text = "Niente da aggiungere." + skipped; return; }
            int joined = merged.Count(m => !paths.Any(x => Cache.Norm(x).Equals(m, StringComparison.OrdinalIgnoreCase)));
            dropNote = "Aggiunti all'indice: " + added + (already > 0 ? ", gi\u00e0 presenti: " + already : "") + (joined > 0 ? ", uniti: " + joined : "") + "." + skipped;
            if (show != null) dropNote = added == 0 ? "Aggiornata: " + show : "Aggiunta all'indice: " + show + (merged.Count > 0 ? "  (unite: " + string.Join(", ", merged.ToArray()) + ")" : "");
            if (force) dropNote = "Rilettura chiesta per " + valid.Count + " file.";
            // Legge solo cio' che e' stato aggiunto: il resto dell'indice resta com'e', senza aspettare gli altri dischi
            recheck = quiet; StopQuiet();
            if (films.Count == 0) films = Cache.Known();
            Cache.LastRoot = Cache.ALL; Cache.Save(); FillRoots();
            pending = show; started = DateTime.Now; Scanner.Total = 0; Scanner.Done = 0; Rebuild();
            Working(); Launch(valid.ToArray(), !force ? 6 : Process.GetProcessesByName("mpc-be64").Length > 0 ? 1 : 3, null, force);
        }

        void StartScan(bool auto = false)
        {
            if (Busy || probe == null) return;
            if (txtPath.Text.Trim() == "") return;
            if (txtPath.Text.Trim().Equals(Cache.ALL, StringComparison.OrdinalIgnoreCase))
            {
                if (Cache.Roots.Count == 0) { txtPath.Text = ""; lblStatus.Text = "L'indice \u00e8 vuoto: trascina qui cartelle o file."; return; }
                StopQuiet(); folder = ""; StartQuiet(); return;
            }
            string path = Cache.Norm(txtPath.Text);
            if (Directory.Exists(path) || File.Exists(path)) { AddToIndex(new string[] { path }, path); return; }
            if (!auto) { MessageBox.Show(this, "Cartella non trovata:\n" + path, "Movie quality checker"); return; }
            lblStatus.Text = "Cartella non trovata: " + path;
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

        // Avvio: mostra subito l'elenco dell'ultima volta e intanto controlla che cosa e' cambiato
        void StartQuiet(bool keepMessage = false)
        {
            Cache.LastRoot = Cache.ALL; if (films.Count == 0) films = Cache.Known();
            Rebuild(); SyncPath(); lastFull = DateTime.UtcNow;
            quiet = true; started = DateTime.Now; Scanner.Total = 0; Scanner.Done = 0; Scanner.Cancel = false;
            lastTick = keepMessage ? "" : lblStatus.Text; btnCancel.Enabled = true; prog.Style = ProgressBarStyle.Marquee; prog.Visible = true; timer.Start();
            bool playing = Process.GetProcessesByName("mpc-be64").Length > 0;   // con un film aperto legge un file alla volta, per non rubargli banda
            Launch(Cache.Roots.ToArray(), playing ? 1 : 6, l => { if (films.Count == 0) { films = l.Where(f => f.Tracks.Count > 0).ToList(); Rebuild(); Remember(); } });
        }
        void StopQuiet()
        {
            if (!quiet) return;
            if (delta != null) { foreach (string p in delta) Note(p, 3); delta = null; }   // si riprende dopo
            quiet = false; worker = null; Scanner.Stop(); timer.Stop(); prog.Visible = false; btnCancel.Enabled = false;
        }

        // Ridisegna tutto tenendo le righe selezionate e la posizione nell'elenco
        void Rebuild()
        {
            HashSet<string> sel = new HashSet<string>(Sel().Select(f => f.FullPath)); int first = lv.TopItem == null ? 0 : lv.TopItem.Index;
            BuildDirs(); BuildTree(); FillList();
            foreach (ListViewItem i in lv.Items) if (sel.Contains(((Film)i.Tag).FullPath)) i.Selected = true;
            if (first > 0 && first < lv.Items.Count) lv.TopItem = lv.Items[first];
        }

        // Da mostrare subito al prossimo avvio
        void Remember()
        {
            Cache.Seen = films.Where(f => f.Err == null && f.Key != null).Select(f => f.Copy()).ToList();
            Cache.Save();
        }

        void ScanDone(List<Film> r, string err, string[] what)
        {
            bool check = quiet, again = recheck, auto = delta != null; quiet = recheck = false; delta = null; List<Film> old = films;
            worker = null; timer.Stop(); prog.Visible = false; btnScan.Enabled = btnBrowse.Enabled = txtPath.Enabled = true; btnCancel.Enabled = false; UpdateForget();
            string note = dropNote ?? "Nell'indice: cartelle " + (Cache.Roots.Count - Cache.FileRoots.Count) + ", file singoli " + Cache.FileRoots.Count + "."; dropNote = null;
            if (pending != null) { folder = pending; pending = null; }
            if (r == null && auto) return;
            foreach (string p in Scanner.Later) Note(p, 10);
            if (r == null) { Rebuild(); lblStatus.Text = "Non riesco ad aggiornare, vedi l'elenco dell'ultima volta.  " + err; return; }
            bool stop = Scanner.Cancel;
            // Cambia solo cio' che e' stato analizzato. Restano com'erano le altre cartelle, quelle irraggiungibili (NAS spento)
            // e, se si interrompe, i file a cui non si era ancora arrivati
            HashSet<string> seen = new HashSet<string>(r.Where(f => f.Err != null || f.Tracks.Count > 0).Select(f => f.FullPath), StringComparer.OrdinalIgnoreCase);
            films = films.Where(f => !seen.Contains(f.FullPath) && (stop || !what.Any(w => Cache.Under(f.FullPath, w)) || Scanner.Missing.Concat(Scanner.Later).Any(m => Cache.Under(f.FullPath, m))))
                .Concat(r.Where(f => seen.Contains(f.FullPath))).ToList();
            List<string> gone = Scanner.Gone.Where(g => Cache.Roots.Contains(g)).ToList();
            foreach (string g in gone.Where(Cache.FileRoots.Contains).ToList())   // rinominato: la voce segue il file
            {
                Film o = old.FirstOrDefault(f => f.FullPath.Equals(g, StringComparison.OrdinalIgnoreCase)); if (o == null) continue;
                List<Film> n = r.Where(f => f.Dir.Equals(Path.GetDirectoryName(g), StringComparison.OrdinalIgnoreCase) && Cache.SameFile(o.Key, f.Key) && Cache.Covering(f.FullPath) == null).ToList();
                if (n.Count == 1) { gone.Remove(g); Cache.Moved(g, n[0].FullPath); FillRoots(); }
            }
            if (gone.Count > 0) { foreach (string g in gone) Cache.Remove(g); FillRoots(); note += "  Non ci sono pi\u00f9, tolti dall'indice: " + string.Join(", ", gone.Select(g => Path.GetFileName(g)).ToArray()); }
            if (auto)
            {
                string diff = Difference(old);
                if (diff == "" && gone.Count == 0 && missingBefore == string.Join("|", Scanner.Missing.ToArray())) return;
                Rebuild(); Remember(); if (diff != "") lblStatus.Text = "Indice aggiornato da solo alle " + DateTime.Now.ToString("HH:mm") + ": " + diff + ".";
                return;
            }
            if (Scanner.Failed != null) note += "  NON RILETTO, restano i dati di prima: " + Scanner.Failed;
            if (Scanner.Missing.Count > 0) note += "  NON RAGGIUNGIBILI: " + string.Join(", ", Scanner.Missing.ToArray());
            Rebuild(); if (!check) SyncPath(); if (!stop) Remember();
            lblStatus.Text = string.Format("{0}{1} film e {5} brani in {2:0.0} secondi ({3} letti ora, gli altri gi\u00e0 in memoria). {4}", stop ? "Interrotto: " : "", films.Count(f => !f.IsAudio), (DateTime.Now - started).TotalSeconds, Scanner.Fresh, note, films.Count(f => f.IsAudio));
            if (again) StartQuiet(true);   // riprende il controllo interrotto dal trascinamento
        }

        void OpenDir(string d)
        {
            try { Process.Start("xdg-open", Os.Quote(d)); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Movie quality checker"); }
        }

        // Aggiornamento: senza rete non succede nulla
        void CheckUpdate()
        {
            ThreadPool.QueueUserWorkItem(x =>
            {
                try { Version v = Updater.Newer(); if (v != null) BeginInvoke(new Action(() => AskUpdate(v))); } catch { }
            });
        }

        void AskUpdate(Version v)
        {
            if (MessageBox.Show(this, "\u00c8 uscita la versione " + v + " (hai la " + Updater.Current + "). Aggiorno adesso?", "Movie quality checker", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            ThreadPool.QueueUserWorkItem(x =>
            {
                try
                {
                    try
                    {
                        Updater.Replace(v);
                        BeginInvoke(new Action(() => { if (Os.Win) Application.Restart(); else MessageBox.Show(this, "Aggiornata: riapri l'app", "Movie quality checker"); }));
                    }
                    catch (Exception ex) { BeginInvoke(new Action(() => MessageBox.Show(this, "Aggiornamento non riuscito: " + ex.Message + "\n\nPuoi scaricare l'app a mano da:\n" + Updater.URL, "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning))); }
                }
                catch { }   // finestra gia' chiusa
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

        void OpenFilm()
        {
            List<Film> s = Sel(); if (s.Count != 1) return;
            // MPC-BE se installato (manda Atmos e DTS originali), altrimenti il programma predefinito
            string mpc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"MPC-BE\mpc-be64.exe");
            string bd = Path.Combine(s[0].FullPath, "BDMV", "index.bdmv");   // nei Blu-ray si apre l'indice, che porta al film principale
            try { if (Os.Win && File.Exists(mpc)) Process.Start(mpc, "\"" + (s[0].IsDisc && File.Exists(bd) ? bd : s[0].FullPath) + "\""); else Process.Start(s[0].FullPath); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Movie quality checker"); }
        }
        void CopyText(IEnumerable<string> l) { string t = string.Join("\r\n", l.ToArray()); if (t != "") Clipboard.SetText(t); }

        void ExportCsv()
        {
            using (SaveFileDialog d = new SaveFileDialog { Filter = "Foglio CSV (Excel)|*.csv", FileName = "movie-quality-checker.csv" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { Scanner.WriteCsv(d.FileName, lv.Items.Cast<ListViewItem>().Select(i => (Film)i.Tag)); lblStatus.Text = "Elenco salvato in " + d.FileName; }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Movie quality checker"); }
            }
        }

        void MoveSelected()
        {
            List<Film> s = Sel(); if (s.Count == 0 || Busy) return;
            StopQuiet();   // il controllo in corso non deve cambiare l'elenco durante lo spostamento
            string dest = PickFolder("Dove sposto i " + s.Count + " " + Noun + " selezionati? Puoi anche creare una cartella nuova.", lastDest ?? folder);
            if (dest == null) return;
            string names = string.Join("\n", s.Take(12).Select(f => "- " + f.Name).ToArray()) + (s.Count > 12 ? "\n... e altri " + (s.Count - 12) : "");
            if (MessageBox.Show(this, "Sposto " + s.Count + " " + Noun + " in\n" + dest + "\n\n" + names, "Conferma spostamento", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            lastDest = dest;
            List<string> errors;
            string[] before = films.Select(f => f.FullPath).ToArray();
            int ok; moving = true; try { ok = Mover.Move(s, films, dest, out errors); } finally { moving = false; }
            for (int i = 0; i < before.Length; i++) if (before[i] != films[i].FullPath) Cache.Moved(before[i], films[i].FullPath);
            Cache.Save(); FillRoots();
            BuildDirs(); BuildTree(); FillList();
            Remember(); lblStatus.Text = "Spostati " + ok + " " + Noun + " su " + s.Count + " in " + dest;
            if (errors.Count > 0) MessageBox.Show(this, "Non spostati:\n\n" + string.Join("\n\n", errors.ToArray()), "Movie quality checker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public static class Mover
    {
        // Non sovrascrive mai: se a destinazione c'e' gia' lo stesso nome, il film resta dov'e'
        public static int Move(List<Film> films, List<Film> all, string dest, out List<string> errors)
        {
            int ok = 0; errors = new List<string>();
            foreach (Film f in films)
            {
                string to = Path.Combine(dest, Path.GetFileName(f.FullPath.TrimEnd(Os.Sep)));
                try
                {
                    if (string.Equals(f.Dir.TrimEnd(Os.Sep), dest.TrimEnd(Os.Sep), StringComparison.OrdinalIgnoreCase)) throw new IOException("\u00e8 gi\u00e0 in questa cartella");
                    if (File.Exists(to) || Directory.Exists(to)) throw new IOException("a destinazione esiste gi\u00e0 un elemento con questo nome");
                    if (f.IsDisc)
                    {
                        if (f.Dir == "" || (dest.TrimEnd(Os.Sep) + Os.S).StartsWith(f.FullPath.TrimEnd(Os.Sep) + Os.S, StringComparison.OrdinalIgnoreCase)) throw new IOException("destinazione non valida per questa cartella");
                        // ponytail: su Linux senza finestra di avanzamento, e una cartella non cambia disco
                        if (Os.Win) WinMoveDir(f.FullPath, to); else Directory.Move(f.FullPath, to);
                    }
                    else
                    {
                        // sottotitoli e tracce audio con lo stesso nome del film (Film.ita.srt, Film.rus.mka) lo seguono
                        string stem = Path.GetFileNameWithoutExtension(f.FullPath) + ".";
                        List<string> side = f.IsAudio ? new List<string>() : Directory.GetFiles(f.Dir).Where(x => Path.GetFileName(x).StartsWith(stem, StringComparison.OrdinalIgnoreCase) && !Scanner.IsVideo(x)).ToList();
                        if (Os.Win) WinMoveFile(f.FullPath, to); else File.Move(f.FullPath, to);
                        foreach (string x in side)
                        {
                            string t2 = Path.Combine(dest, Path.GetFileName(x));
                            try { if (File.Exists(t2)) throw new IOException("esiste gi\u00e0"); File.Move(x, t2); foreach (Film a in all.Where(a => a.FullPath.Equals(x, StringComparison.OrdinalIgnoreCase))) a.FullPath = t2; }
                            catch (Exception ex) { errors.Add(Path.GetFileName(x) + ": " + ex.Message); }
                        }
                    }
                    f.FullPath = to; ok++;
                }
                catch (OperationCanceledException) { errors.Add(f.Name + ": annullato"); break; }
                catch (Exception ex) { errors.Add(f.Name + ": " + ex.Message); }
            }
            return ok;
        }

        // Metodi a parte: cosi' Mono non carica Microsoft.VisualBasic
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void WinMoveDir(string from, string to)
        {
#if LINUX
            Directory.Move(from, to);   // Mono su Linux non ha Microsoft.VisualBasic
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

    // Aggiornamento dall'ultima release su GitHub
    public static class Updater
    {
        public const string URL = "https://github.com/viktorteren/movie-quality-checker/releases/latest";

        public static Version Current { get { return Three(Assembly.GetExecutingAssembly().GetName().Version); } }
        static Version Three(Version v) { return new Version(v.Major, v.Minor, v.Build); }
        static void Tls() { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; }

        // La versione pubblicata se e' maggiore di questa, altrimenti null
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

        public static void Replace(Version v)
        {
            string exe = Assembly.GetExecutingAssembly().Location, fresh = exe + ".new", old = exe + ".old";
            Tls();
            try
            {
                using (WebClient w = new WebClient()) { w.Headers["User-Agent"] = "MovieQualityChecker"; w.DownloadFile(URL + "/download/MovieQualityChecker.exe", fresh); }
                AssemblyName n = AssemblyName.GetAssemblyName(fresh);
                if (n.Name != "MovieQualityChecker" || Three(n.Version) != v) throw new IOException("il file scaricato non \u00e8 quello atteso");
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
                if (probe == null) throw new IOException("ffprobe non trovato");
                string[] paths = args.Where((a, k) => k != i && k != i + 1).ToArray();
                Scanner.WriteCsv(args[i + 1], Scanner.Scan(paths, probe, 6, null, false, false));
                if (Scanner.Missing.Count == 0) return 0;
                Console.Error.WriteLine("Non raggiungibili: " + string.Join(", ", Scanner.Missing.ToArray()));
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
