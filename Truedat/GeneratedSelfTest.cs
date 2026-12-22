using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Truedat
{
    /// <summary>Checks over generated cases. Each case comes from a numbered seed, so a failure names the seed that makes it again
    /// and the case that failed. An ordinary run uses a fixed set. The environment variable
    /// <c>TRUEDAT_SELFTEST_SEED</c> starts from another seed and <c>TRUEDAT_SELFTEST_ROUNDS</c> multiplies the number of cases.
    /// <list type="bullet">
    /// <item>The copy recommended in a duplicate group does not depend on the order the copies arrive in.</item>
    /// <item>A catalog written, read and written again is the same catalog; so is one put into a store and read back.</item>
    /// <item>A file's audio hash stays the same when its tags are edited, and differs for other audio.</item>
    /// </list></summary>
    internal static class GeneratedSelfTest
    {
        static int _seed = 1, _rounds = 1;

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Generated cases: the duplicate keeper, a catalog read back, the audio hash under tag edits");
            _seed = EnvInt("TRUEDAT_SELFTEST_SEED", 1);
            _rounds = Math.Max(1, EnvInt("TRUEDAT_SELFTEST_ROUNDS", 1));
            var dir = Path.Combine(SelfTestTemp.Root, "generated-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Guard(assert, "keeper", () => Keeper(assert));
                Guard(assert, "duplicate groups", () => Groups(assert));
                Guard(assert, "catalog", () => Catalog(assert, dir));
                Guard(assert, "audio hash", () => AudioHash(assert, dir));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void Guard(Action<bool, string> assert, string what, Action run)
        {
            try { run(); }
            catch (Exception ex) { assert(false, $"generated {what}: threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static int EnvInt(string name, int otherwise)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : otherwise;

        static T Pick<T>(Random r, params T[] from) => from[r.Next(from.Length)];

        static List<T> Shuffled<T>(IEnumerable<T> items, Random r)
        {
            var list = items.ToList();
            for (int i = list.Count - 1; i > 0; i--) { int j = r.Next(i + 1); (list[i], list[j]) = (list[j], list[i]); }
            return list;
        }

        // ---- The duplicate keeper ----

        static readonly string[] CopyNames =
        {
            @"D:\m\a\01 Song.flac", @"D:\m\a\1-01 Song.flac", @"D:\m\a\Song.mp3", @"D:\m\a\01 Song (1).flac", @"D:\m\b\01 Song.flac",
            @"D:\m\b\1-01 Song.m4a", @"D:\m\b\Song.ogg", @"D:\m\c\x\2-07 Song.wv", @"D:\m\c\07 Song.ape", @"D:\m\c\Song copy.mp3",
        };

        /// <summary>One copy, with each ranked fact drawn from a few values so that ties at every step are common.</summary>
        static TrackEntry? Copy(Random r)
        {
            if (r.Next(12) == 0) return null;
            var e = new TrackEntry { Features = new TrackFeatures(), LastModified = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
            if (r.Next(10) != 0)
                e.FingerprintV1 = new Program.FingerprintV1
                {
                    Codec = Pick(r, "flac", "flac", "mp3", "mp3", "aac", "ape", "alac", "wav", "vorbis", "other"),
                    Bitrate = Pick(r, 0, 128, 256, 320, 900),
                    BitDepth = Pick(r, 0, 16, 24),
                    SampleRate = Pick(r, 0, 44100, 48000, 96000),
                    FileSize = Pick(r, 0L, 1000L, 2000L),
                };
            if (r.Next(3) == 0) e.Features.HfEnergyRatio = Pick(r, 0.0, 1e-7, 0.01);
            if (r.Next(3) == 0) e.Features.BitUsage = new BitUsageSummary { LowestNonZeroBit = Pick(r, 8, 13, 14, 16) };
            if (r.Next(3) == 0) e.Features.SmfmScores = new[] { 1, 2, 3 };
            return e;
        }

        static string? KeeperFault(List<string> paths, Dictionary<string, TrackEntry?> copies, int style, Random r)
        {
            TrackEntry? Lookup(string p) => copies[p];
            string keeper = Program.PickKeeper(paths, Lookup, style);
            for (int i = 0; i < 6; i++)
            {
                var order = Shuffled(paths, r);
                string again = Program.PickKeeper(order, Lookup, style);
                if (again != keeper) return $"the keeper is {keeper} in one order and {again} in the order {string.Join(" | ", order)}";
            }
            foreach (var p in paths)
            {
                if (p == keeper) continue;
                int up = DuplicateRanking.Compare(p, keeper, Lookup, style).Order, down = DuplicateRanking.Compare(keeper, p, Lookup, style).Order;
                if (up >= 0) return $"{p} is not ranked below the keeper {keeper}";
                if (Math.Sign(up) != -Math.Sign(down)) return $"{p} against {keeper} gives {up} one way and {down} the other";
            }

            // The decision made from what was found on disk: the keeper is the best of the copies that matched, or none.
            var states = paths.ToDictionary(p => p, p => Pick(r, QuickVerify.Matched, QuickVerify.Matched, QuickVerify.Unknown), StringComparer.Ordinal);
            var matched = paths.Where(p => states[p] == QuickVerify.Matched).ToList();
            string want = matched.Count == 0 ? "" : Program.PickKeeper(matched, Lookup, style);
            (string Keeper, string Ranks) Decide(List<string> order)
            {
                var result = DuplicateRanking.Evaluate(order, Lookup, states, style, provisional: true);
                return (result.Keeper, string.Join(",", paths.Select(p => result.Decisions[p].ProvisionalRank)));
            }
            var first = Decide(paths);
            if (first.Keeper != want) return $"with {matched.Count} matched copies the decision keeps '{first.Keeper}', and the best matched copy is '{want}'";
            var ranks = first.Ranks.Split(',').OrderBy(x => int.Parse(x)).ToArray();
            if (!ranks.SequenceEqual(Enumerable.Range(1, paths.Count).Select(i => i.ToString()))) return $"the ranks are not 1 to {paths.Count}: {first.Ranks}";
            var second = Decide(Shuffled(paths, r));
            if (second != first) return $"the decision changes with the order of the copies: keeper '{first.Keeper}' ranks {first.Ranks}, then keeper '{second.Keeper}' ranks {second.Ranks}";
            return null;
        }

        static string Describe(string path, TrackEntry? e)
        {
            var fp = e?.FingerprintV1;
            return path + (e == null ? " (no entry)" : fp == null ? " (no fingerprint)" : $" ({fp.Codec} {fp.Bitrate}k {fp.BitDepth}/{fp.SampleRate} size {fp.FileSize})")
                + (e?.Features?.HfEnergyRatio is double hf ? " hf " + hf.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "")
                + (e?.Features?.BitUsage is BitUsageSummary bu ? " lowestBit " + bu.LowestNonZeroBit : "") + (e?.Features?.HasSmfm == true ? " smfm" : "");
        }

        static void Keeper(Action<bool, string> assert)
        {
            int cases = 400 * _rounds; string? fault = null;
            for (int c = 0; c < cases && fault == null; c++)
            {
                int seed = _seed + c;
                var r = new Random(seed);
                var paths = Shuffled(CopyNames, r).Take(2 + r.Next(6)).ToList();
                var copies = paths.ToDictionary(p => p, p => Copy(r), StringComparer.Ordinal);
                int style = r.Next(3) - 1;
                string? Fault(List<string> ps) => KeeperFault(ps, copies, style, new Random(seed));
                string? found = Fault(paths);
                if (found == null) continue;
                // The smallest group that still fails: take copies away while it does.
                for (bool smaller = true; smaller && paths.Count > 2;)
                {
                    smaller = false;
                    foreach (var p in paths.ToList())
                    {
                        var without = paths.Where(x => x != p).ToList();
                        if (Fault(without) is string still) { paths = without; found = still; smaller = true; break; }
                    }
                }
                fault = $": seed {seed}, numbering {style}: {found}. The copies: " + string.Join("; ", paths.Select(p => Describe(p, copies[p])));
            }
            assert(fault == null, $"generated keeper: in {cases} groups the recommended copy is the same in every order, is ranked above every other copy, and is the best of the copies that matched{fault}");
        }

        // ---- Duplicate groups ----

        static string GroupsText(IDictionary<string, TrackEntry> tracks)
        {
            var (groups, noHash, noFeatures) = Program.BuildDuplicateGroups(tracks);
            return $"noHash {noHash} noFeatures {noFeatures}\n" + string.Join("\n", groups.Select(g =>
                $"{g.Id} {g.Tier} {g.Scope} {g.Key} votes {g.NumberingVotes?.Track},{g.NumberingVotes?.Disc} style {g.NamingStyle}: {string.Join(" | ", g.Paths)}"));
        }

        static void Groups(Action<bool, string> assert)
        {
            int cases = 60 * _rounds; string? fault = null;
            for (int c = 0; c < cases && fault == null; c++)
            {
                int seed = _seed + c;
                var r = new Random(seed);
                var entries = new List<KeyValuePair<string, TrackEntry>>();
                int count = 6 + r.Next(30);
                for (int i = 0; i < count; i++)
                {
                    string folder = Pick(r, "a", "b", "c"), name = Pick(r, $"{i % 9 + 1:00} Song {i % 5}", $"1-{i % 9 + 1:00} Song {i % 5}", $"Song {i}");
                    var e = new TrackEntry
                    {
                        Features = new TrackFeatures
                        {
                            Bpm = Pick(r, 0, 100, 120), Key = Pick(r, "", "C", "G"), Mode = Pick(r, "major", "minor"),
                            Mfcc = r.Next(5) == 0 ? null : Enumerable.Range(0, 13).Select(k => (double)Pick(r, 0, 100)).ToArray(),
                        },
                        AudioStreamSha256 = r.Next(4) == 0 ? null : Pick(r, 1, 2, 3, 4, 5, 6, 7, 8).ToString("x64"),
                        FingerprintV1 = r.Next(6) == 0 ? null : new Program.FingerprintV1 { DurationMs = Pick(r, 0, 180000, 200000) },
                    };
                    entries.Add(new KeyValuePair<string, TrackEntry>($@"D:\m\{folder}\{name} {i}.flac", e));
                }
                IDictionary<string, TrackEntry> In(IEnumerable<KeyValuePair<string, TrackEntry>> order)
                {
                    var d = new Dictionary<string, TrackEntry>(StringComparer.Ordinal);
                    foreach (var kv in order) d[kv.Key] = kv.Value;
                    return d;
                }
                string first = GroupsText(In(entries));
                for (int k = 0; k < 3 && fault == null; k++)
                {
                    string again = GroupsText(In(Shuffled(entries, r)));
                    if (again != first) fault = $": seed {seed}: the groups differ when the same {count} entries are loaded in another order. One order:\n{first}\nAnother:\n{again}";
                }
            }
            assert(fault == null, $"generated duplicate groups: in {cases} catalogs the groups, their order, their numbers and their folder votes are the same whatever order the entries were loaded in{fault}");
        }

        // ---- A catalog read back ----

        static readonly string[] Words = { "", "a", "Song", "Ärtist", "t\"q", "back\\slash", "✓", "𝄞 clef", "tab\there", "line\nbreak", "x y  z", "ＦＵＬＬ", "e\u0301" };
        static readonly Dictionary<string, int> Lengths = new Dictionary<string, int>
        {
            ["Mfcc"] = 13, ["MfccStdev"] = 13, ["Hpcp12"] = 12, ["Thpcp12"] = 12, ["ChordsHistogram"] = 24, ["Gfcc"] = 13,
        };
        static readonly Dictionary<string, string[]> Named = new Dictionary<string, string[]>
        {
            ["Key"] = new[] { "C", "F#", "Bb", "" }, ["Mode"] = new[] { "major", "minor", "" }, ["Scale"] = new[] { "major", "minor" },
            ["Codec"] = new[] { "flac", "mp3", "aac", "alac", "wav", "vorbis", "opus", "other" },
            ["AudioHead64kMd5Source"] = new[] { "invariant", "whole-file-start" },
            // A fingerprint with no head hash is not read as one.
            ["AudioHead64kMd5"] = new[] { "0123456789abcdef0123456789abcdef", "ffffffffffffffffffffffffffffffff" },
            // An empty channel name reads as none, so the generator gives a name.
            ["SmfmChannelName"] = new[] { "slot-1", "slot-9" },
        };

        /// <summary>A number of the sizes saved values have. None is larger than a store column holds.</summary>
        static double Number(Random r)
        {
            switch (r.Next(9))
            {
                case 0: return 0;
                case 1: return r.Next(1, 300);
                case 2: return -r.NextDouble() * 60;
                case 3: return r.NextDouble() * 1e-7;
                case 4: return r.NextDouble() * 9000;
                case 5: return Math.Round(r.NextDouble(), 4) + 0.00005;
                case 6: return r.NextDouble() * 5000;
                default: return r.NextDouble();
            }
        }

        static object? Value(Type t, string name, Random r, int depth)
        {
            var inner = Nullable.GetUnderlyingType(t);
            if (inner != null) return r.Next(3) == 0 ? null : Value(inner, name, r, depth);
            if (t == typeof(double)) return Number(r);
            if (t == typeof(int)) return r.Next(4) == 0 ? 0 : r.Next(1, 200000);
            if (t == typeof(long)) return (long)r.Next(0, int.MaxValue) * 7;
            if (t == typeof(byte)) return (byte)r.Next(256);
            if (t == typeof(bool)) return r.Next(2) == 0;
            if (t == typeof(string)) return Named.TryGetValue(name, out var set) ? Pick(r, set) : Pick(r, Words) + (r.Next(2) == 0 ? "" : " " + Pick(r, Words));
            if (t == typeof(double[])) return Enumerable.Range(0, Lengths.TryGetValue(name, out int n) ? n : 1 + r.Next(8)).Select(_ => Number(r)).ToArray();
            if (t == typeof(int[])) return Enumerable.Range(0, 12).Select(_ => r.Next(256)).ToArray();
            if (t.IsClass && t.Assembly == typeof(Program).Assembly && depth < 3 && t.GetConstructor(Type.EmptyTypes) != null)
            {
                var o = Activator.CreateInstance(t)!;
                Fill(o, r, depth + 1);
                return o;
            }
            return null;
        }

        /// <summary>Gives every settable member a value, or leaves it empty where the member allows that.</summary>
        static void Fill(object o, Random r, int depth)
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
            foreach (var p in o.GetType().GetProperties(all).Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
            {
                bool canBeEmpty = !p.PropertyType.IsValueType || Nullable.GetUnderlyingType(p.PropertyType) != null;
                if (canBeEmpty && p.PropertyType != typeof(string) && r.Next(4) == 0) { p.SetValue(o, null); continue; }
                var v = Value(p.PropertyType, p.Name, r, depth);
                if (v != null) p.SetValue(o, v);
            }
            foreach (var f in o.GetType().GetFields(all).Where(f => !f.IsInitOnly && !f.IsLiteral))
            {
                var v = Value(f.FieldType, f.Name, r, depth);
                if (v != null) f.SetValue(o, v);
            }
        }

        static TrackEntry Entry(Random r, int index)
        {
            var e = new TrackEntry { Features = new TrackFeatures() };
            Fill(e.Features, r, 0);
            e.LastModified = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(r.Next(0, 800000000));
            e.AnalysisDurationSecs = r.Next(3) == 0 ? (double?)null : Number(r);
            e.FileMd5 = r.Next(3) == 0 ? null : index.ToString("x32");
            e.AudioStreamSha256 = (index + 1).ToString("x64");
            e.AudioStreamSha256Source = Pick(r, null, "whole-file", "flac-frames");
            if (r.Next(5) != 0) { e.FingerprintV1 = new Program.FingerprintV1(); Fill(e.FingerprintV1, r, 0); }
            return e;
        }

        static string WithoutRunTime(string json) => Regex.Replace(json, "(\"generatedAt\"\\s*:\\s*)\"[^\"]*\"", "$1\"\"");

        /// <summary>Each entry's text by path, and the catalog's other root values as one text.</summary>
        static Dictionary<string, string> Entries(string catalogPath, out string rest)
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            var other = new StringBuilder();
            using var doc = JsonDocument.Parse(WithoutRunTime(File.ReadAllText(catalogPath)), new JsonDocumentOptions { AllowTrailingCommas = true });
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name == "tracks") foreach (var t in p.Value.EnumerateObject()) entries[t.Name] = t.Value.GetRawText();
                else other.Append(p.Name).Append('=').Append(p.Value.GetRawText()).Append(';');
            rest = other.ToString();
            return entries;
        }

        /// <summary>The names of the values two renderings of one entry disagree on.</summary>
        static string DifferentFields(string a, string b)
        {
            using var da = JsonDocument.Parse(a); using var db = JsonDocument.Parse(b);
            var names = new List<string>();
            void Walk(JsonElement x, JsonElement y, string at)
            {
                if (x.ValueKind == JsonValueKind.Object && y.ValueKind == JsonValueKind.Object)
                {
                    var xs = x.EnumerateObject().ToDictionary(p => p.Name, p => p.Value); var ys = y.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                    foreach (var n in xs.Keys.Union(ys.Keys))
                        if (!xs.ContainsKey(n)) names.Add(at + n + " (only in the second: " + ys[n].GetRawText() + ")");
                        else if (!ys.ContainsKey(n)) names.Add(at + n + " (only in the first: " + xs[n].GetRawText() + ")");
                        else Walk(xs[n], ys[n], at + n + ".");
                    return;
                }
                if (x.GetRawText() != y.GetRawText()) names.Add(at.TrimEnd('.') + " (" + Short(x.GetRawText()) + " then " + Short(y.GetRawText()) + ")");
            }
            Walk(da.RootElement, db.RootElement, "");
            return names.Count == 0 ? "the order of the values" : string.Join("; ", names.Take(6));
        }

        static string Short(string s) => s.Length <= 80 ? s : s.Substring(0, 80) + "...";

        static void Catalog(Action<bool, string> assert, string dir)
        {
            int cases = 12 * _rounds, perCase = 25, entriesChecked = 0, stored = 0; var faults = new List<string>(); var storeFaults = new List<string>();
            for (int c = 0; c < cases; c++)
            {
                int seed = _seed + c; string? fault = null;
                var r = new Random(seed);
                var tracks = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                for (int i = 0; i < perCase; i++)
                    tracks[$@"D:\Music\{Pick(r, "Ärtist", "B", "c d", "✓")} {i % 4}\{i:00} {Pick(r, "Song", "Tráck", "x'y", "a & b")}.{Pick(r, "flac", "mp3", "m4a")}"]
                        = Store.TrackEntryMapper.AtStorePrecision(Entry(r, seed * 1000 + i));   // each number as a scan saves it: at its field's decimal places
                var caseDir = Path.Combine(dir, "catalog-" + seed);
                Directory.CreateDirectory(caseDir);
                string first = Path.Combine(caseDir, "first.json"), second = Path.Combine(caseDir, "second.json");
                Program.SaveResultsForStore(first, tracks);
                var read = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                int loaded = Program.LoadExistingMoodsForStore(first, read);
                // A number can come back from the catalog one unit in its last place off, and is then written with 17 digits.
                // So what was read is taken to each field's decimal places before it is written again.
                foreach (var path in read.Keys.ToList()) read[path] = Store.TrackEntryMapper.AtStorePrecision(read[path]);
                Program.SaveResultsForStore(second, read);
                var a = Entries(first, out string restA); var b = Entries(second, out string restB);
                if (loaded != perCase || a.Count != perCase || b.Count != perCase) fault = $": seed {seed}: {perCase} entries were written, {a.Count} are in the file, {loaded} were read and {b.Count} written again";
                else if (restA != restB) fault = $": seed {seed}: the values outside the entries differ: {restA} then {restB}";
                else
                    foreach (var path in a.Keys)
                    {
                        if (!b.TryGetValue(path, out var again)) { fault = $": seed {seed}: {path} is not in the catalog written from what was read"; break; }
                        if (again != a[path]) { fault = $": seed {seed}: {path} is written differently after being read: {DifferentFields(a[path], again)}"; break; }
                    }
                entriesChecked += perCase;
                if (fault != null) faults.Add(fault);

                // The same catalog put into a store: every entry comes back as the catalog had it.
                stored += perCase;
                string store = Path.Combine(caseDir, "truedat.db");
                using (Store.StoreLog.Quiet())
                {
                    var import = Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = store, CatalogPath = first, LibraryRoot = @"D:\Music" });
                    var report = Store.ExportCommand.Roundtrip(store, first, null);
                    if (report.Different != 0 || report.OnlyInCatalog != 0 || report.OnlyInStore != 0 || report.CatalogEntries != perCase)
                        storeFaults.Add($": seed {seed}: of {report.CatalogEntries} catalog entries the store gives back {report.Same} the same, {report.SamePrecision} the same at the stored precision, " +
                                     $"{report.Different} different, {report.OnlyInCatalog} missing and {report.OnlyInStore} extra. The import: {import.Buckets}. First difference: {report.FirstDifferentPath}");
                }
            }
            assert(faults.Count == 0, $"generated catalog: {entriesChecked} entries with every field set or empty hold the same values, at each field's decimal places, when written again after being read{string.Join(" //", faults.Take(4))}");
            assert(stored > 0 && storeFaults.Count == 0, $"generated catalog: put into a store, each of {stored} entries comes back as the catalog had it{string.Join(" //", storeFaults.Take(4))}");
        }

        // ---- The audio hash under tag edits ----

        /// <summary>The files made for the check: the name, ffmpeg's encoder arguments, and whether tags may grow large.
        /// Ogg and Opus tags stay small here: a comment that fills more pages of the file changes the hash. WMA tags stay small
        /// too: a text of more than 65,535 bytes makes a file whose tags cannot be read again, and such a file gets no hash.</summary>
        static readonly (string File, string Encode, bool LargeTags)[] Formats =
        {
            ("tone.flac", "-c:a flac", true), ("tone.mp3", "-c:a libmp3lame -b:a 128k", true), ("tone.m4a", "-c:a aac -b:a 128k", true),
            ("lossless.m4a", "-c:a alac", true), ("tone.ogg", "-c:a libvorbis", false), ("tone.opus", "-c:a libopus -ar 48000", false),
            ("tone.wav", "-c:a pcm_s16le", true), ("tone.aiff", "-c:a pcm_s16be", true), ("tone.wma", "-c:a wmav2", false), ("tone.wv", "-c:a wavpack", true),
        };

        /// <summary>The tag kinds some programs add to a file besides its own, where a decoder still reads the same sound.</summary>
        static readonly Dictionary<string, TagLib.TagTypes[]> OtherTags = new Dictionary<string, TagLib.TagTypes[]>(StringComparer.OrdinalIgnoreCase)
        {
            [".mp3"] = new[] { TagLib.TagTypes.Id3v1, TagLib.TagTypes.Id3v2 },
            [".flac"] = new[] { TagLib.TagTypes.Id3v1, TagLib.TagTypes.Id3v2 },
            [".wv"] = new[] { TagLib.TagTypes.Id3v1, TagLib.TagTypes.Ape },
        };

        static string Text(Random r, int length)
        {
            var sb = new StringBuilder(length);
            while (sb.Length < length) sb.Append(Pick(r, "word ", "Ärtist ", "✓ ", "lorem ipsum ", "0123456789 "));
            return sb.ToString(0, length);
        }

        /// <summary>One edit of the file's tags, as a tag editor would make it. Returns what was done, or null when this kind of
        /// file does not take that edit.</summary>
        static string? Edit(string path, Random r, bool largeTags)
        {
            int kind = r.Next(largeTags ? 6 : 3);
            try
            {
                using var f = TagLib.File.Create(path);
                string did;
                switch (kind)
                {
                    case 0:
                        f.Tag.Title = Text(r, 1 + r.Next(40)); f.Tag.Performers = new[] { Text(r, 1 + r.Next(30)) }; f.Tag.Album = Text(r, 1 + r.Next(30));
                        did = "a title, an artist and an album"; break;
                    case 1:
                        int n = 200 + r.Next(1800); f.Tag.Comment = Text(r, n);
                        did = $"a comment of {n} characters"; break;
                    case 2:
                        f.RemoveTags(TagLib.TagTypes.AllTags);
                        did = "every tag removed"; break;
                    case 3:
                        int big = 20000 + r.Next(80000); f.Tag.Comment = Text(r, big);
                        did = $"a comment of {big} characters"; break;
                    case 4:
                        var art = new byte[30000 + r.Next(120000)]; r.NextBytes(art);
                        f.Tag.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(art)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" } };
                        did = $"cover art of {art.Length} bytes"; break;
                    default:
                        if (!OtherTags.TryGetValue(Path.GetExtension(path), out var kinds)) return null;
                        var type = Pick(r, kinds);
                        var tag = f.GetTag(type, true);
                        if (tag == null) return null;
                        tag.Title = Text(r, 1 + r.Next(25));
                        did = "a title in a tag of the kind " + type; break;
                }
                f.Save();
                return did;
            }
            catch (Exception ex) when (ex is NotImplementedException || ex is NotSupportedException || ex is TagLib.UnsupportedFormatException || ex is ArgumentException)
            {
                return null;
            }
        }

        static void AudioHash(Action<bool, string> assert, string dir)
        {
            string ffmpeg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  generated audio hash: needs ffmpeg.exe beside the test binary to make the files"); return; }
            var music = Path.Combine(dir, "music");
            Directory.CreateDirectory(music);
            string Make(string name, string encode, int hz)
            {
                ListRecordSelfTest.RunChild(ffmpeg, music, $"-v error -f lavfi -i sine=frequency={hz}:duration=2 -ac 2 -ar 44100 {encode} -y \"{name}\"", out _);
                return Path.Combine(music, name);
            }
            string Sound(string path)
            {
                var m = Regex.Match(ListRecordSelfTest.RunChild(ffmpeg, music, $"-v error -i \"{path}\" -map 0:a:0 -f md5 -", out _), "MD5=([0-9a-f]{32})");
                return m.Success ? m.Groups[1].Value : "";
            }
            (string? Sha, string Source) Hash(string path)
            {
                var (_, sha, source) = Program.ComputeFileMd5AndAudioSha(path, new FileInfo(path).Length, false, out var error, out _, out _);
                return (sha, sha == null ? "no hash: " + error : source);
            }

            int edits = 0, files = 0; var faults = new List<string>(); var sources = new List<string>();
            for (int round = 0; round < _rounds; round++)
            foreach (var (name, encode, largeTags) in Formats)
            {
                int seed = _seed + round * 100 + Array.IndexOf(Formats.Select(x => x.File).ToArray(), name);
                var r = new Random(seed);
                string path = Make(name, encode, 440);
                if (!File.Exists(path) || new FileInfo(path).Length == 0) { faults.Add($"{name}: ffmpeg did not make the file"); continue; }
                files++;
                var plain = Hash(path); string sound = Sound(path);
                if (round == 0) sources.Add(Path.GetExtension(name).TrimStart('.') + (name.StartsWith("lossless") ? " (alac)" : "") + "=" + plain.Source);
                if (plain.Sha == null || sound.Length == 0) { faults.Add($"{name}: no hash ({plain.Sha}) or no decoded sound ({sound}) for the file as made"); continue; }
                var done = new List<string>();
                for (int step = 0; step < 6; step++)
                {
                    string? did = Edit(path, r, largeTags);
                    if (did == null) continue;
                    done.Add(did); edits++;
                    string soundNow = Sound(path); var now = Hash(path);
                    if (soundNow != sound) { faults.Add($"{name}, seed {seed}: the edit changed the decoded sound, so the case proves nothing. Edits: {string.Join(", then ", done)}"); break; }
                    // A hash over the whole file says so in its source, and moves with any edit: nothing to hold it to.
                    if (plain.Source == "whole-file") continue;
                    if (now.Sha != plain.Sha || now.Source != plain.Source)
                    {
                        faults.Add($"{name}, seed {seed}: the hash was {plain.Sha.Substring(0, 12)} ({plain.Source}) and is {now.Sha?.Substring(0, 12)} ({now.Source}) with the sound unchanged. Edits: {string.Join(", then ", done)}");
                        break;
                    }
                }
                var other = Hash(Make("other-" + name, encode, 880));
                if (other.Sha == null || other.Sha == plain.Sha) faults.Add($"{name}: a file with other sound in it has the hash {other.Sha?.Substring(0, 12)}, and the first file has {plain.Sha.Substring(0, 12)}");
            }
            assert(faults.Count == 0, $"generated audio hash: over {edits} tag edits of {files} files the audio hash stays as it was while the decoded sound does, and other sound gives another hash" +
                                      (faults.Count == 0 ? "" : ": " + string.Join(" // ", faults)));
            const string wanted = "flac=flac-frames, mp3=invariant, m4a=invariant, m4a (alac)=invariant, ogg=invariant, opus=invariant, wav=invariant, aiff=whole-file, wma=invariant, wv=invariant";
            string got = string.Join(", ", sources);
            assert(got == wanted, $"generated audio hash: each kind of file, as made with no tags, is hashed over the part of it recorded here ({got})");
        }
    }
}
