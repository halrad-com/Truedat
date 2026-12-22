using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Truedat
{
    /// <summary>What is found in a file's comments and lyrics, for the store (tag_found). The text itself is never kept: a
    /// comment gives a row per thing a pattern below finds in it, and lyrics give their counts and a hash. Lyrics can also sit
    /// beside the audio file, as a file of the same name with an extension --lyrics-files names (.lrc by default). Nothing here judges what it finds.</summary>
    internal static class TagMining
    {
        internal const string Comment = "comment", Lyrics = "lyrics", LyricsFile = "lyrics-file";
        internal const long FileLimit = 1024 * 1024;   // a larger file beside the audio is recorded by its size alone

        /// <summary>The extensions of a lyrics file beside the audio file. .lrc alone by default; --lyrics-files (also a config key)
        /// adds others, such as .txt, without a new build (operator 2026-12-06: .txt parked until it is known to be needed).</summary>
        internal static string[] LyricsFileExtensions = { ".lrc" };

        /// <summary>Sets <see cref="LyricsFileExtensions"/> from a comma-separated list ("lrc,.txt"). A list that is empty or names
        /// an extension holding anything but letters and digits is refused and changes nothing.</summary>
        internal static bool TrySetLyricsFiles(string list, out string? error)
        {
            if (!TryParseLyricsFiles(list, out var exts, out error)) return false;
            LyricsFileExtensions = exts.ToArray();
            return true;
        }

        internal static bool TryParseLyricsFiles(string list, out List<string> exts, out string? error)
        {
            exts = new List<string>();
            foreach (var raw in (list ?? "").Split(','))
            {
                string e = raw.Trim().TrimStart('.').ToLowerInvariant();
                if (e.Length == 0) continue;
                if (e.Length > 16 || !e.All(char.IsLetterOrDigit)) { error = $"--lyrics-files: '{raw.Trim()}' is not a file extension"; return false; }
                if (!exts.Contains("." + e)) exts.Add("." + e);
            }
            if (exts.Count == 0) { error = "--lyrics-files: give at least one extension, such as lrc or lrc,txt"; return false; }
            error = null;
            return true;
        }

        internal sealed class Found
        {
            public string Source = "";   // comment | lyrics | lyrics-file
            public string Name = "";
            public string Value = "";
            public string Origin = "";   // the tag item ("ID3v2.3 COMM") or the file's name
        }

        const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>What a comment is searched for. Each match of a pattern is a row under its name; the value is the pattern's
        /// first group, or the whole match when it has none. Adding a pattern is adding a row here.</summary>
        static readonly (string Name, Regex Rx)[] Patterns =
        {
            ("url",            new Regex(@"https?://[^\s<>""']+", Opt)),
            ("youtube_id",     new Regex(@"(?:youtube\.com/(?:watch\?(?:[^\s#]*&)?v=|shorts/|embed/)|youtu\.be/)([A-Za-z0-9_-]{11})", Opt)),
            ("amazon_song_id", new Regex(@"Amazon\.com Song ID\s*:\s*(\d+)", Opt)),
            ("asin",           new Regex(@"\bASIN\b[\s:=]*([A-Z0-9]{10})\b", Opt)),
            ("ripped_by",      new Regex(@"\b(?:ripped|rip)\s+by\b\s*:?\s*([^\r\n]+)|\bripper\s*[:=]\s*([^\r\n]+)", Opt)),
            ("encoded_by",     new Regex(@"\bencoded\s+by\b\s*:?\s*([^\r\n]+)", Opt)),
            ("uploaded_by",    new Regex(@"\buploaded\s+by\b\s*:?\s*([^\r\n]+)", Opt)),
        };

        /// <summary>The stores and services a comment can name. A comment that holds one of these gives a `store_named` row
        /// with the name as spelled here.</summary>
        static readonly (string Name, Regex Rx)[] Stores =
        {
            ("Amazon", new Regex(@"\bamazon\b", Opt)), ("YouTube", new Regex(@"\byoutube\b|\byoutu\.be\b", Opt)), ("Zune", new Regex(@"\bzune\b", Opt)),
            ("CD Baby", new Regex(@"\bcd\s?baby\b", Opt)), ("Bandcamp", new Regex(@"\bbandcamp\b", Opt)), ("Spotify", new Regex(@"\bspotify\b", Opt)),
            ("eMusic", new Regex(@"\bemusic\b", Opt)), ("iTunes", new Regex(@"\bitunes\b", Opt)), ("Apple Music", new Regex(@"\bapple\s+music\b", Opt)),
            ("SoundCloud", new Regex(@"\bsoundcloud\b", Opt)), ("Walmart", new Regex(@"\bwalmart\b", Opt)), ("Google Play", new Regex(@"\bgoogle\s+play\b", Opt)),
            ("Rhapsody", new Regex(@"\brhapsody\b", Opt)), ("Qobuz", new Regex(@"\bqobuz\b", Opt)), ("Tidal", new Regex(@"\btidal\b", Opt)),
            ("Deezer", new Regex(@"\bdeezer\b", Opt)), ("7digital", new Regex(@"\b7digital\b", Opt)), ("Beatport", new Regex(@"\bbeatport\b", Opt)),
            ("HDtracks", new Regex(@"\bhdtracks\b", Opt)), ("Napster", new Regex(@"\bnapster\b", Opt)),
        };

        static readonly Regex Timed = new Regex(@"^\s*\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\]", RegexOptions.CultureInvariant);
        static readonly Regex Lang = new Regex(@"\[([A-Za-z]{3})\]\s*$", RegexOptions.CultureInvariant);
        static readonly char[] Trail = { ' ', '\t', '.', ',', ';', '!', '*', '-', '=', '~', '|', ')', ']', '>', '"', '\'' };

        /// <summary>Everything found for one file: in its tag items, and in a lyrics file beside <paramref name="audioPath"/>
        /// (null = no file to look beside).</summary>
        internal static List<Found> Read(IEnumerable<FileInspect.Item> items, string? audioPath)
        {
            var found = FromItems(items);
            if (audioPath != null) found.AddRange(FromLyricsFiles(audioPath));
            if (found.Count > 0)
                Truedat.Store.StoreLog.Trace($"found in comments and lyrics: {found.Count} rows ({string.Join(", ", found.GroupBy(f => f.Source).Select(g => g.Key + " " + g.Count()))}) for {audioPath ?? "(no path)"}");
            return found;
        }

        internal static List<Found> FromItems(IEnumerable<FileInspect.Item> items)
        {
            var found = new List<Found>();
            foreach (var it in items)
            {
                if (it.Value == null) continue;
                string origin = it.Block + " " + it.Id;
                if (it.Kind == "lyrics")
                {
                    var m = it.Block.StartsWith("ID3v2", StringComparison.Ordinal) ? Lang.Match(it.Detail ?? "") : Match.Empty;
                    if (m.Success) found.Add(new Found { Source = Lyrics, Name = "language", Value = m.Groups[1].Value.ToLowerInvariant(), Origin = origin });
                    TextFacts(found, Lyrics, origin, it.Value, allTimed: it.Id == "SYLT");
                    found.Add(new Found { Source = Lyrics, Name = "sha256", Value = Hash(Encoding.UTF8.GetBytes(it.Value)), Origin = origin });
                }
                else if (TagFacts.IsFreeText(it)) MineComment(found, origin, it.Value);
            }
            return found;
        }

        static void MineComment(List<Found> found, string origin, string text)
        {
            void Add(string name, string value)
            {
                if (value.Length == 0) return;
                foreach (var f in found) if (f.Source == Comment && f.Origin == origin && f.Name == name && f.Value == value) return;
                found.Add(new Found { Source = Comment, Name = name, Value = value, Origin = origin });
            }
            foreach (var (name, rx) in Patterns)
                foreach (Match m in rx.Matches(text))
                {
                    string v = m.Value;
                    for (int g = 1; g < m.Groups.Count; g++) if (m.Groups[g].Success) { v = m.Groups[g].Value; break; }
                    Add(name, v.Trim().TrimEnd(Trail));
                }
            foreach (var (name, rx) in Stores) if (rx.IsMatch(text)) Add("store_named", name);
        }

        /// <summary>The counts of a lyrics text: its lines that hold something, its characters, and how many lines begin with a
        /// time stamp ([mm:ss.xx]).</summary>
        static void TextFacts(List<Found> found, string source, string origin, string text, bool allTimed)
        {
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
            int timed = allTimed ? lines.Count : lines.Count(l => Timed.IsMatch(l));
            found.Add(new Found { Source = source, Name = "lines", Value = lines.Count.ToString(), Origin = origin });
            found.Add(new Found { Source = source, Name = "chars", Value = text.Length.ToString(), Origin = origin });
            found.Add(new Found { Source = source, Name = "timed_lines", Value = timed.ToString(), Origin = origin });
        }

        /// <summary>A file beside the audio file with the audio file's own name and an extension in <see cref="LyricsFileExtensions"/>. Its size, counts and hash; a file over
        /// <see cref="FileLimit"/> gives its size alone, and one that cannot be read gives nothing.</summary>
        internal static List<Found> FromLyricsFiles(string audioPath)
        {
            var found = new List<Found>();
            foreach (var ext in LyricsFileExtensions)
            {
                try
                {
                    string p = Path.ChangeExtension(audioPath, ext);
                    var fi = new FileInfo(p);
                    if (!fi.Exists) continue;
                    string origin = fi.Name;
                    found.Add(new Found { Source = LyricsFile, Name = "bytes", Value = fi.Length.ToString(), Origin = origin });
                    if (fi.Length > FileLimit)
                    {
                        Truedat.Store.StoreLog.Debug($"lyrics file {p}: {fi.Length} bytes, over {FileLimit}; its size alone is kept");
                        continue;
                    }
                    Truedat.Store.StoreLog.Trace($"lyrics file {p}: {fi.Length} bytes");
                    byte[] data = File.ReadAllBytes(p);
                    string text;
                    using (var r = new StreamReader(new MemoryStream(data), Encoding.UTF8, detectEncodingFromByteOrderMarks: true)) text = r.ReadToEnd();
                    TextFacts(found, LyricsFile, origin, text, allTimed: false);
                    found.Add(new Found { Source = LyricsFile, Name = "sha256", Value = Hash(data), Origin = origin });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
                {
                    Truedat.Store.StoreLog.Warn($"lyrics file beside {audioPath} ({ext}) could not be read: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return found;
        }

        static string Hash(byte[] data)
        {
            using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
        }
    }
}
