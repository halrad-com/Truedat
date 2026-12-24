using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    /// <summary>Merges over generated sources, through the real command line. Each case comes from a numbered seed, as in
    /// <see cref="GeneratedSelfTest"/>, and the same two environment variables move the seed and multiply the cases.
    /// What a merge should leave is worked out here from the rule alone, with no call into the merge:
    /// <list type="bullet">
    /// <item>The result holds the tracks its sources hold, and no others.</item>
    /// <item>With a store, the last source that has a track wins it, and only with the values it carries. A value it leaves
    /// out or has as null leaves the library's own value alone. A zero or an empty text that is written out replaces it.</item>
    /// <item>With no store, each track is the entry of the last source that has it.</item>
    /// </list></summary>
    internal static class GeneratedMergeSelfTest
    {
        enum Cell { Absent, Null, Empty, Value }

        /// <summary>A value a source may carry for one track: its name in the catalog and the values it is drawn from.
        /// Kind is s for text, n for a number, a for a list of numbers.</summary>
        static readonly (string Name, char Kind, string[] Values)[] Fields =
        {
            ("title", 's', new[] { "\"Song\"", "\"Other title\"", "\"\u00c4 third\"" }),
            ("artist", 's', new[] { "\"Artist\"", "\"Someone else\"" }),
            ("genre", 's', new[] { "\"Rock\"", "\"Jazz\"" }),
            ("bpm", 'n', new[] { "87.3", "100.5", "120", "174" }),
            ("key", 's', new[] { "\"C\"", "\"F#\"", "\"Bb\"" }),
            ("mode", 's', new[] { "\"major\"", "\"minor\"" }),
            ("mfcc", 'a', new[] { "[1.5,-2.25,0,3,4,5,6,7,8,9,10,11,12]", "[0.25,3,1,1,1,1,1,1,1,1,1,1,-1]" }),
        };

        const string Root = @"D:\music";
        static readonly string Modified = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToString("o");

        static string PathOf(int track) => $@"{Root}\t{track}.flac";
        static string ShaOf(int track) => (track + 1).ToString("x64");

        /// <summary>One source: which tracks it has, and for each track and field what it carries.</summary>
        sealed class Source
        {
            public bool IsStore;
            public string File = "";
            public Dictionary<int, (Cell Cell, string Text)[]> Tracks = new Dictionary<int, (Cell, string)[]>();
        }

        static string Empty(char kind) => kind == 'n' ? "0" : "\"\"";

        static (Cell, string)[] Cells(Random r)
        {
            var cells = new (Cell, string)[Fields.Length];
            for (int f = 0; f < Fields.Length; f++)
            {
                var (_, kind, values) = Fields[f];
                // A list of numbers has no empty form here: it is carried or it is not.
                var cell = (Cell)Math.Min(r.Next(6), (int)Cell.Value);
                if (kind == 'a' && cell == Cell.Empty) cell = Cell.Value;
                cells[f] = (cell, cell == Cell.Value ? values[r.Next(values.Length)] : cell == Cell.Empty ? Empty(kind) : "");
            }
            return cells;
        }

        static Source Make(Random r, int tracks, bool mayBeEmpty, bool asStore = false)
        {
            var s = new Source { IsStore = asStore };
            for (int t = 0; t < tracks; t++)
                if (r.Next(3) != 0) s.Tracks[t] = Cells(r);
            if (s.Tracks.Count == 0 && !mayBeEmpty) s.Tracks[r.Next(tracks)] = Cells(r);
            return s;
        }

        /// <summary>The source written as a catalog: an absent value is left out, a null is written as null.</summary>
        static string CatalogText(Source s)
        {
            var sb = new StringBuilder("{\"tracks\":{");
            bool first = true;
            foreach (var kv in s.Tracks.OrderBy(k => k.Key))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonSerializer.Serialize(PathOf(kv.Key))).Append(":{\"audioStreamSha256\":\"").Append(ShaOf(kv.Key))
                  .Append("\",\"audioStreamSha256Source\":\"flac-frames\",\"lastModified\":\"").Append(Modified).Append('"');
                for (int f = 0; f < Fields.Length; f++)
                {
                    var (cell, text) = kv.Value[f];
                    if (cell == Cell.Absent) continue;
                    sb.Append(",\"").Append(Fields[f].Name).Append("\":").Append(cell == Cell.Null ? "null" : text);
                }
                sb.Append('}');
            }
            return sb.Append("}}").ToString();
        }

        static void Write(Source s, string dir, string name)
        {
            string catalog = Path.Combine(dir, name + ".json");
            File.WriteAllText(catalog, CatalogText(s));
            s.File = catalog;
            if (!s.IsStore) return;
            s.File = Path.Combine(dir, name + ".db");
            using (Store.StoreLog.Quiet())
                Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = s.File, CatalogPath = catalog, LibraryRoot = Root, MachineAdopt = true });
        }

        /// <summary>What reads back for a value nothing carried: a number as 0, a text as empty, a list as none.</summary>
        static string Shown(int field, string? text)
        {
            if (text != null) return Fields[field].Kind == 's' ? "\"" + JsonSerializer.Deserialize<string>(text) + "\"" : text;
            return Fields[field].Kind == 'n' ? "0" : Fields[field].Kind == 's' ? "\"\"" : "none";
        }

        static string Read(int field, TrackFeatures f)
        {
            string Text(string? s) => "\"" + s + "\"";
            switch (Fields[field].Name)
            {
                case "title": return Text(f.Title);
                case "artist": return Text(f.Artist);
                case "genre": return Text(f.Genre);
                case "key": return Text(f.Key);
                case "mode": return Text(f.Mode);
                case "bpm": return f.Bpm.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                default: return f.Mfcc == null ? "none" : "[" + string.Join(",", f.Mfcc.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture))) + "]";
            }
        }

        static string Q(string s) => "\"" + s + "\"";

        static string Says(Source s, int track, int field)
        {
            if (!s.Tracks.TryGetValue(track, out var cells)) return "does not have the track";
            var (cell, text) = cells[field];
            return cell == Cell.Absent ? "leaves it out" : cell == Cell.Null ? "has null" : "has " + text;
        }

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Generated cases: merges");
            int seed0 = int.TryParse(Environment.GetEnvironmentVariable("TRUEDAT_SELFTEST_SEED"), out int sv) ? sv : 1;
            int rounds = Math.Max(1, int.TryParse(Environment.GetEnvironmentVariable("TRUEDAT_SELFTEST_ROUNDS"), out int rv) ? rv : 1);
            var dir = Path.Combine(SelfTestTemp.Root, "generated-merge-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                try { WithStore(assert, dir, seed0, 30 * rounds); }
                catch (Exception ex) { assert(false, $"generated merge: threw {ex.GetType().Name}: {ex.Message}"); }
                try { WithoutStore(assert, dir, seed0, 12 * rounds); }
                catch (Exception ex) { assert(false, $"generated merge, no store: threw {ex.GetType().Name}: {ex.Message}"); }
                try { FromAMergedStore(assert, dir); }
                catch (Exception ex) { assert(false, $"generated merge, from a merged store: threw {ex.GetType().Name}: {ex.Message}"); }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void WithStore(Action<bool, string> assert, string dir, int seed0, int cases)
        {
            string exe = typeof(Program).Assembly.Location;
            var faults = new List<string>(); int values = 0, merges = 0;
            for (int c = 0; c < cases; c++)
            {
                int seed = seed0 + c;
                var r = new Random(seed);
                var caseDir = Path.Combine(dir, "store-" + seed);
                Directory.CreateDirectory(caseDir);
                int tracks = 2 + r.Next(4);
                string store = Path.Combine(caseDir, "truedat.db"), catalog = Path.Combine(caseDir, "mbxmoods.json");

                // What the library's own store holds before the merge. It may hold nothing, and then there is no store yet.
                var there = Make(r, tracks, mayBeEmpty: true);
                if (r.Next(5) == 0) there.Tracks.Clear();
                if (there.Tracks.Count > 0)
                {
                    string seedCatalog = Path.Combine(caseDir, "there.json");
                    File.WriteAllText(seedCatalog, CatalogText(there));
                    using (Store.StoreLog.Quiet())
                    {
                        Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = store, CatalogPath = seedCatalog, LibraryRoot = Root, MachineAdopt = true });
                        Store.ExportCommand.Execute(new Store.ExportOptions { StorePath = store, OutPath = catalog }, new Store.ExportReport());
                    }
                }
                // The library's own catalog is listed as a source, or it is not.
                bool listed = there.Tracks.Count > 0 && r.Next(3) != 0;
                var sources = new List<Source>();
                int count = (listed ? 1 : 2) + r.Next(2);
                for (int i = 0; i < count; i++)
                {
                    var s = Make(r, tracks, mayBeEmpty: false, asStore: r.Next(2) == 0);
                    Write(s, caseDir, "source" + (i + 1));
                    sources.Add(s);
                }

                string args = "--no-config --store " + Q(store) + " --merge-moods" + (listed ? " --merge-source " + Q(catalog) : "")
                    + string.Concat(sources.Select(s => " --merge-source " + Q(s.File))) + " --merge-output " + Q(catalog);
                string output = ListRecordSelfTest.RunChild(exe, caseDir, args, out int exit);
                merges++;
                string shape = $"seed {seed}: " + (there.Tracks.Count == 0 ? "a new library" : listed ? "the library's catalog listed first" : "the library's catalog not listed")
                    + ", then " + string.Join(", ", sources.Select(s => s.IsStore ? "a store" : "a catalog"));
                if (exit != 0) { faults.Add($"{shape}: the merge ended with exit {exit}: {Last(output)}"); continue; }

                // The tracks the result should hold: those of the sources, the library's own among them only when it was listed.
                var wanted = new SortedSet<int>(sources.SelectMany(s => s.Tracks.Keys));
                if (listed) wanted.UnionWith(there.Tracks.Keys);
                Dictionary<string, TrackEntry> got;
                using (Store.StoreLog.Quiet()) got = Store.StoreTransfer.ReadEntries(store);
                var gotPaths = new SortedSet<string>(got.Keys, StringComparer.OrdinalIgnoreCase);
                var wantPaths = new SortedSet<string>(wanted.Select(PathOf), StringComparer.OrdinalIgnoreCase);
                if (!gotPaths.SetEquals(wantPaths))
                {
                    faults.Add($"{shape}: the store should hold {string.Join(" ", wanted.Select(t => "t" + t))} and holds {string.Join(" ", gotPaths.Select(Path.GetFileNameWithoutExtension))}");
                    continue;
                }
                var published = PublishedTracks(catalog);
                if (!new SortedSet<string>(published.Keys, StringComparer.OrdinalIgnoreCase).SetEquals(wantPaths))
                {
                    faults.Add($"{shape}: the published catalog should hold {string.Join(" ", wanted.Select(t => "t" + t))} and holds {string.Join(" ", published.Keys.Select(Path.GetFileNameWithoutExtension))}");
                    continue;
                }

                string? fault = null;
                foreach (int t in wanted)
                {
                    var entry = got.First(kv => string.Equals(kv.Key, PathOf(t), StringComparison.OrdinalIgnoreCase)).Value;
                    for (int f = 0; f < Fields.Length && fault == null; f++)
                    {
                        // The rule: the last source with the track, where it wrote the value out. Else what the library held.
                        string? want = null;
                        var winner = sources.LastOrDefault(s => s.Tracks.ContainsKey(t));
                        foreach (var s in new[] { there, winner })
                            if (s != null && s.Tracks.TryGetValue(t, out var cells) && (cells[f].Cell == Cell.Empty || cells[f].Cell == Cell.Value)) want = cells[f].Text;
                        values++;
                        string have = Read(f, entry.Features);
                        if (have == Shown(f, want)) continue;
                        fault = $"{shape}: {Fields[f].Name} of t{t} should be {Shown(f, want)} and the store has {have}. The library's store {Says(there, t, f)}"
                            + string.Concat(sources.Select((s, i) => $"; source {i + 1} ({(s.IsStore ? "store" : "catalog")}) {Says(s, t, f)}"));
                    }
                    if (fault != null) break;
                }
                if (fault != null) faults.Add(fault);
            }
            assert(faults.Count == 0, $"generated merge: over {merges} merges into a store and {values} values, the store holds the tracks of the sources, " +
                $"and each value is the one the last source with the track wrote out, or else the one the library held{(faults.Count == 0 ? "" : $" ({faults.Count} of {merges} merges differ): " + string.Join(" // ", faults.Take(4)))}");
        }

        /// <summary>A store that a merge filled is itself a source. What its own sources left out it does not hold, so it clears
        /// nothing in the library it is merged into.</summary>
        static void FromAMergedStore(Action<bool, string> assert, string dir)
        {
            string exe = typeof(Program).Assembly.Location, caseDir = Path.Combine(dir, "chain"), partDir = Path.Combine(caseDir, "part");
            Directory.CreateDirectory(partDir);
            (Cell, string)[] All(Cell cell) => Fields.Select(f => (cell, cell == Cell.Value ? f.Values[0] : "")).ToArray();
            (Cell, string)[] TitleOnly()
            {
                var cells = All(Cell.Absent);
                cells[0] = (Cell.Value, Fields[0].Values[1]);
                return cells;
            }
            void Import(Source s, string into, string name, string store, string published)
            {
                string text = Path.Combine(into, name);
                File.WriteAllText(text, CatalogText(s));
                using (Store.StoreLog.Quiet())
                {
                    Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = store, CatalogPath = text, LibraryRoot = Root, MachineAdopt = true });
                    Store.ExportCommand.Execute(new Store.ExportOptions { StorePath = store, OutPath = published }, new Store.ExportReport());
                }
            }
            string Merge(string into, string store, string catalog, string source, out int exit)
                => ListRecordSelfTest.RunChild(exe, into, "--no-config --store " + Q(store) + " --merge-moods --merge-source " + Q(catalog)
                    + " --merge-source " + Q(source) + " --merge-output " + Q(catalog), out exit);

            // The part: a store that has t1 and holds nothing for it, then a merge that brings t0 and t1 with a title and nothing else.
            string partStore = Path.Combine(partDir, "truedat.db"), partCatalog = Path.Combine(partDir, "mbxmoods.json");
            var bare = new Source(); bare.Tracks[1] = All(Cell.Absent);
            Import(bare, partDir, "bare.json", partStore, partCatalog);
            var titles = new Source(); titles.Tracks[0] = TitleOnly(); titles.Tracks[1] = TitleOnly();
            Write(titles, partDir, "titles");
            string output = Merge(partDir, partStore, partCatalog, titles.File, out int exit);
            assert(exit == 0, $"generated merge: a store is filled by a merge (exit {exit}){(exit == 0 ? "" : ": " + Last(output))}");

            // The library, which holds every value of both tracks.
            string store = Path.Combine(caseDir, "truedat.db"), catalog = Path.Combine(caseDir, "mbxmoods.json");
            var library = new Source(); library.Tracks[0] = All(Cell.Value); library.Tracks[1] = All(Cell.Value);
            Import(library, caseDir, "library.json", store, catalog);
            output = Merge(caseDir, store, catalog, partStore, out exit);
            assert(exit == 0, $"generated merge: that store is merged into a library (exit {exit}){(exit == 0 ? "" : ": " + Last(output))}");
            Dictionary<string, TrackEntry> got;
            using (Store.StoreLog.Quiet()) got = Store.StoreTransfer.ReadEntries(store);
            foreach (var (t, what) in new[] { (0, "a track the first merge added"), (1, "a track the first merge changed") })
            {
                var faults = new List<string>();
                for (int f = 0; f < Fields.Length; f++)
                {
                    string want = Shown(f, Fields[f].Values[f == 0 ? 1 : 0]);
                    string have = got.TryGetValue(PathOf(t), out var e) ? Read(f, e.Features) : "no track";
                    if (have != want) faults.Add($"{Fields[f].Name} should be {want} and is {have}");
                }
                assert(faults.Count == 0, $"generated merge: {what} keeps the library's values where the merged store holds none{(faults.Count == 0 ? "" : ": " + string.Join(", ", faults))}");
            }
        }

        static void WithoutStore(Action<bool, string> assert, string dir, int seed0, int cases)
        {
            string exe = typeof(Program).Assembly.Location;
            var faults = new List<string>(); int entries = 0;
            for (int c = 0; c < cases; c++)
            {
                int seed = seed0 + c;
                var r = new Random(seed);
                var caseDir = Path.Combine(dir, "plain-" + seed);
                Directory.CreateDirectory(caseDir);
                int tracks = 2 + r.Next(4);
                var sources = new List<Source>();
                for (int i = 0, n = 2 + r.Next(2); i < n; i++)
                {
                    var s = Make(r, tracks, mayBeEmpty: false);
                    Write(s, caseDir, "source" + (i + 1));
                    sources.Add(s);
                }
                string outDir = Path.Combine(caseDir, "out");
                Directory.CreateDirectory(outDir);
                string catalog = Path.Combine(outDir, "mbxmoods.json");
                string output = ListRecordSelfTest.RunChild(exe, caseDir, "--no-config --no-store --merge-moods"
                    + string.Concat(sources.Select(s => " --merge-source " + Q(s.File))) + " --merge-output " + Q(catalog), out int exit);
                if (exit != 0) { faults.Add($"seed {seed}: the merge ended with exit {exit}: {Last(output)}"); continue; }
                var published = PublishedTracks(catalog);
                var wanted = new SortedSet<int>(sources.SelectMany(s => s.Tracks.Keys));
                if (published.Count != wanted.Count || wanted.Any(t => !published.ContainsKey(PathOf(t))))
                {
                    faults.Add($"seed {seed}: the catalog should hold {string.Join(" ", wanted.Select(t => "t" + t))} and holds {string.Join(" ", published.Keys.Select(Path.GetFileNameWithoutExtension))}");
                    continue;
                }
                foreach (int t in wanted)
                {
                    entries++;
                    var last = sources.Last(s => s.Tracks.ContainsKey(t));
                    var track = published[PathOf(t)];
                    for (int f = 0; f < Fields.Length; f++)
                    {
                        var (cell, text) = last.Tracks[t][f];
                        string want = cell == Cell.Absent ? "left out" : cell == Cell.Null ? "null" : Compact(text);
                        string have = track.TryGetProperty(Fields[f].Name, out var v) ? Compact(v.GetRawText()) : "left out";
                        if (have == want) continue;
                        faults.Add($"seed {seed}: {Fields[f].Name} of t{t} should be as the last source with the track has it ({want}) and is {have}");
                        break;
                    }
                }
            }
            assert(faults.Count == 0, $"generated merge: with no store, each of {entries} merged tracks is the entry of the last source that has it" +
                (faults.Count == 0 ? "" : ": " + string.Join(" // ", faults.Take(4))));
        }

        static string Compact(string json) { using var d = JsonDocument.Parse(json); return JsonSerializer.Serialize(d.RootElement); }

        static string Last(string output)
        {
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? "" : lines[lines.Length - 1];
        }

        static Dictionary<string, JsonElement> PublishedTracks(string catalog)
        {
            var tracks = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(File.ReadAllText(catalog), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.TryGetProperty("tracks", out var all))
                foreach (var t in all.EnumerateObject()) tracks[t.Name] = t.Value.Clone();
            return tracks;
        }
    }
}
