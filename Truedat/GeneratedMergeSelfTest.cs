using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truedat
{
    /// <summary>Merges over generated sources, through the real command line. Each case comes from a numbered seed, as in
    /// <see cref="GeneratedSelfTest"/>, and the same two environment variables move the seed and multiply the cases.
    /// What a merge should leave is worked out here from the rule alone, with no call into the merge:
    /// <list type="bullet">
    /// <item>The result holds the tracks its sources hold, and no others.</item>
    /// <item>With a store, each value of a track is the one the last source wrote out for it. A source that leaves a value
    /// out, or has it as null, leaves alone what an earlier source or the library's own store gave. A zero or an empty text
    /// that is written out is a value. The sources of a generated case have the same audio for a track.</item>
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
            /// <summary>The audio hash of every track of this source, when it is not the track's usual one.</summary>
            public string? Sha;
            /// <summary>How this source writes a track's path, when not as <see cref="PathOf"/> gives it.</summary>
            public Func<string, string>? Spell;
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
                sb.Append(JsonSerializer.Serialize(s.Spell?.Invoke(PathOf(kv.Key)) ?? PathOf(kv.Key))).Append(":{\"audioStreamSha256\":\"").Append(s.Sha ?? ShaOf(kv.Key))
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
                try { OneRecording(assert, dir); }
                catch (Exception ex) { assert(false, $"generated merge, one recording in two sources: threw {ex.GetType().Name}: {ex.Message}"); }
                try { WrittenOutZero(assert, dir); }
                catch (Exception ex) { assert(false, $"generated merge, a zero written out: threw {ex.GetType().Name}: {ex.Message}"); }
                try { OnePathTwoSpellings(assert, dir); }
                catch (Exception ex) { assert(false, $"generated merge, one path spelled two ways: threw {ex.GetType().Name}: {ex.Message}"); }
                try { MarkerWithItsValues(assert, dir); }
                catch (Exception ex) { assert(false, $"generated merge, the chroma marker: threw {ex.GetType().Name}: {ex.Message}"); }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void WithStore(Action<bool, string> assert, string dir, int seed0, int cases)
        {
            string exe = ExecutableHost.CurrentExecutablePath;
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
                        // The rule: the last source that wrote the value out. Else what the library held.
                        string? want = null;
                        foreach (var s in new[] { there }.Concat(sources))
                            if (s.Tracks.TryGetValue(t, out var cells) && (cells[f].Cell == Cell.Empty || cells[f].Cell == Cell.Value)) want = cells[f].Text;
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
                $"and each value is the one the last source wrote out for the track, or else the one the library held{(faults.Count == 0 ? "" : $" ({faults.Count} of {merges} merges differ): " + string.Join(" // ", faults.Take(4)))}");
        }

        /// <summary>A store that a merge filled is itself a source. What its own sources left out it does not hold, so it clears
        /// nothing in the library it is merged into.</summary>
        static void FromAMergedStore(Action<bool, string> assert, string dir)
        {
            string exe = ExecutableHost.CurrentExecutablePath, caseDir = Path.Combine(dir, "chain"), partDir = Path.Combine(caseDir, "part");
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

        /// <summary>A source with one track that carries only the values named.</summary>
        static Source One(bool asStore, params (string Name, string Text)[] carried)
        {
            var cells = Fields.Select(f => (Cell.Absent, "")).ToArray();
            foreach (var (name, text) in carried)
            {
                int f = Array.FindIndex(Fields, x => x.Name == name);
                cells[f] = (text == Empty(Fields[f].Kind) ? Cell.Empty : Cell.Value, text);
            }
            var s = new Source { IsStore = asStore };
            s.Tracks[0] = cells;
            return s;
        }

        static string MergeInto(string dir, string store, IEnumerable<string> sources, out int exit)
            => ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir, "--no-config --store " + Q(store) + " --merge-moods"
                + string.Concat(sources.Select(s => " --merge-source " + Q(s))) + " --merge-output " + Q(Path.Combine(dir, "mbxmoods.json")), out exit);

        /// <summary>How many entries the merge that last ran in the folder wrote into its store.</summary>
        static long Written(string dir)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "store-result.json")));
            return doc.RootElement.GetProperty("detail").GetProperty("written").GetInt64();
        }

        static TrackEntry? Entry(string store)
        {
            Dictionary<string, TrackEntry> got;
            using (Store.StoreLog.Quiet()) got = Store.StoreTransfer.ReadEntries(store);
            return got.TryGetValue(PathOf(0), out var e) ? e : null;
        }

        static string Value(TrackEntry e, string name) => Read(Array.FindIndex(Fields, x => x.Name == name), e.Features);

        /// <summary>Whether the store holds a value in the column. An entry shows 0 or an empty text for one it does not hold.</summary>
        static bool Holds(TrackEntry e, string column)
        {
            for (int k = 0; k < Store.TrackEntryMapper.ContentColumnCount; k++)
                if (Store.TrackEntryMapper.ContentColumnName(k) == column)
                    return e.StoreHoldsContent != null && Store.TrackEntryMapper.ContentIsObserved(e.StoreHoldsContent, k);
            int c = Store.TrackEntryMapper.CopyColumnNames.ToList().IndexOf(column);
            return c >= 0 && e.StoreHoldsCopy is ulong copy && (copy & (1UL << c)) != 0;
        }

        /// <summary>Two sources that have one recording at one path, each with a value the other leaves out. Both values are kept,
        /// whichever source comes first. Other audio at the path is another recording, and the later source has it whole.</summary>
        static void OneRecording(Action<bool, string> assert, string dir)
        {
            string Kind(bool isStore) => isStore ? "a store" : "a catalog";
            foreach (var (firstIsStore, secondIsStore) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                var faults = new List<string>();
                foreach (bool tempoFirst in new[] { true, false })
                {
                    string caseDir = Path.Combine(dir, $"one-{(firstIsStore ? "s" : "c")}{(secondIsStore ? "s" : "c")}-{(tempoFirst ? "ab" : "ba")}");
                    Directory.CreateDirectory(caseDir);
                    var tempo = One(tempoFirst ? firstIsStore : secondIsStore, ("bpm", "120"));
                    var title = One(tempoFirst ? secondIsStore : firstIsStore, ("title", "\"Other title\""));
                    Write(tempo, caseDir, "tempo");
                    Write(title, caseDir, "title");
                    string store = Path.Combine(caseDir, "truedat.db");
                    string output = MergeInto(caseDir, store, tempoFirst ? new[] { tempo.File, title.File } : new[] { title.File, tempo.File }, out int exit);
                    string order = tempoFirst ? "the tempo first" : "the title first";
                    if (exit != 0) { faults.Add($"{order}: exit {exit}: {Last(output)}"); continue; }
                    var e = Entry(store);
                    string have = e == null ? "no track" : $"bpm {Value(e, "bpm")}, title {Value(e, "title")}";
                    if (have != "bpm 120, title \"Other title\"") faults.Add($"{order}: {have}");
                }
                assert(faults.Count == 0, $"generated merge: {Kind(firstIsStore)} then {Kind(secondIsStore)} with one recording, one carrying its tempo and one its title: " +
                    $"the result has both, whichever comes first{(faults.Count == 0 ? "" : " (" + string.Join(" // ", faults) + ")")}");
            }

            // Other audio at the same path.
            {
                string caseDir = Path.Combine(dir, "one-other-audio");
                Directory.CreateDirectory(caseDir);
                var tempo = One(false, ("bpm", "120"));
                var title = One(false, ("title", "\"Other title\""));
                title.Sha = new string('f', 64);
                Write(tempo, caseDir, "tempo");
                Write(title, caseDir, "title");
                string store = Path.Combine(caseDir, "truedat.db");
                string output = MergeInto(caseDir, store, new[] { tempo.File, title.File }, out int exit);
                var e = exit == 0 ? Entry(store) : null;
                bool right = e != null && e.AudioStreamSha256 == title.Sha && Value(e, "title") == "\"Other title\"" && !Holds(e, "bpm");
                assert(right, "generated merge: a later source with other audio at the path has the entry whole, and the earlier source's tempo is not carried into it" +
                    (right ? "" : e == null ? $" (exit {exit}: {Last(output)})" : $" (bpm {Value(e, "bpm")}, held {Holds(e, "bpm")}, title {Value(e, "title")})"));
            }

            // A value the catalog never shows (the tempo histogram), in two stores that have the recording.
            {
                TrackEntry Recording(double[]? histogram) => new TrackEntry
                {
                    Features = new TrackFeatures { Title = "Song", Bpm = 120, BpmHistogram = histogram },
                    LastModified = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = ShaOf(0), AudioStreamSha256Source = "flac-frames",
                };
                var faults = new List<string>();
                foreach (bool histogramFirst in new[] { true, false })
                {
                    string caseDir = Path.Combine(dir, "one-histogram-" + (histogramFirst ? "ab" : "ba"));
                    Directory.CreateDirectory(caseDir);
                    string StoreWith(string name, TrackEntry e)
                    {
                        string p = Path.Combine(caseDir, name);
                        using (Store.StoreLog.Quiet())
                            Store.ImportCommand.ExecuteEntries(p, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [PathOf(0)] = e }, Root, "primary", true, "essentia", "x", "fixture", null, null);
                        return p;
                    }
                    var bins = new double[250]; bins[10] = 1.0;
                    string with = StoreWith("with.db", Recording(bins)), without = StoreWith("without.db", Recording(null));
                    string store = Path.Combine(caseDir, "truedat.db");
                    string output = MergeInto(caseDir, store, histogramFirst ? new[] { with, without } : new[] { without, with }, out int exit);
                    var histogram = exit == 0 ? Entry(store)?.Features.BpmHistogram : null;
                    if (histogram == null || histogram.Length != 250 || histogram[10] != 1.0)
                        faults.Add((histogramFirst ? "the store that has it first" : "the store that has it last") + (exit == 0 ? ": none" : $": exit {exit}: {Last(output)}"));
                }
                assert(faults.Count == 0, "generated merge: two stores with one recording, one of them holding its tempo histogram: the result holds it, whichever comes first" +
                    (faults.Count == 0 ? "" : " (" + string.Join(" // ", faults) + ")"));
            }

            // An old name for an SMFM value in the later source, over the current name in the earlier one.
            {
                var into = JsonNode.Parse("{\"smfmBpm\":100,\"bpm\":90}")!.AsObject();
                Store.TrackEntryMapper.OverlayCarried(into, JsonNode.Parse("{\"sensmeBpm\":120,\"bpm\":null}")!.AsObject(), null, null);
                using var doc = JsonDocument.Parse(into.ToJsonString());
                bool read = Program.SelectSmfmKey(doc.RootElement, "smfmBpm", out var smfm);
                assert(read && smfm.GetDouble() == 120 && doc.RootElement.GetProperty("bpm").GetDouble() == 90,
                    $"generated merge: a later entry's SMFM value under its old name is the one read, and its null leaves the earlier value alone ({into.ToJsonString()})");
            }
        }

        /// <summary>A zero or an empty text that a source writes out is a value, also where the library's store holds nothing and shows
        /// the same 0 or empty text. A store that took it hands it on as a value. A store that was given none hands on nothing.</summary>
        static void WrittenOutZero(Action<bool, string> assert, string dir)
        {
            string root = Path.Combine(dir, "zero");
            Directory.CreateDirectory(root);
            string none = Path.Combine(root, "none.json");
            File.WriteAllText(none, "{\"tracks\":{}}");

            // A store filled by one merge for each step. The last step is merged twice, and the second time should write nothing.
            (string Store, string Fault, long WrittenAgain) Filled(string name, params Source[] steps)
            {
                string d = Path.Combine(root, name), store = Path.Combine(d, "truedat.db");
                Directory.CreateDirectory(d);
                for (int i = 0; i < steps.Length; i++)
                {
                    Write(steps[i], d, "step" + (i + 1));
                    string output = MergeInto(d, store, new[] { none, steps[i].File }, out int exit);
                    if (exit != 0) return (store, $"step {i + 1} ended with exit {exit}: {Last(output)}", -1);
                }
                string again = MergeInto(d, store, new[] { none, steps[steps.Length - 1].File }, out int exitAgain);
                return exitAgain != 0 ? (store, $"the last step again ended with exit {exitAgain}: {Last(again)}", -1) : (store, "", Written(d));
            }
            // What a library that holds a title and a tempo has after the store is merged into it.
            string Into(string name, string sourceStore)
            {
                string d = Path.Combine(root, "library-" + name), store = Path.Combine(d, "truedat.db"), catalog = Path.Combine(d, "mbxmoods.json");
                Directory.CreateDirectory(d);
                string seed = Path.Combine(d, "seed.json");
                File.WriteAllText(seed, CatalogText(One(false, ("title", "\"Song\""), ("bpm", "120"))));
                using (Store.StoreLog.Quiet())
                {
                    Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = store, CatalogPath = seed, LibraryRoot = Root, MachineAdopt = true });
                    Store.ExportCommand.Execute(new Store.ExportOptions { StorePath = store, OutPath = catalog }, new Store.ExportReport());
                }
                string output = MergeInto(d, store, new[] { catalog, sourceStore }, out int exit);
                var e = exit == 0 ? Entry(store) : null;
                return e == null ? $"exit {exit}: {Last(output)}" : $"bpm {Value(e, "bpm")}, title {Value(e, "title")}";
            }

            var zero = Filled("tempo-zero", One(false, ("title", "\"Song\"")), One(false, ("title", "\"Song\""), ("bpm", "0")));
            var held = zero.Fault == "" ? Entry(zero.Store) : null;
            assert(held != null && Holds(held, "bpm") && Value(held, "bpm") == "0",
                "generated merge: a tempo of 0 written out by a source is held by a store that held no tempo for the track" +
                (held != null ? $" (held {Holds(held, "bpm")}, bpm {Value(held, "bpm")})" : $" ({zero.Fault})"));
            assert(zero.WrittenAgain == 0, $"generated merge: the same merge again writes nothing once the 0 is held ({zero.WrittenAgain} written)");
            string after = Into("tempo-zero", zero.Store);
            assert(after == "bpm 0, title \"Song\"", $"generated merge: that store, merged into a library whose tempo is 120, gives it the 0 ({after})");

            var plain = Filled("tempo-left-out", One(false, ("title", "\"Song\"")), One(false, ("title", "\"Song\"")));
            held = plain.Fault == "" ? Entry(plain.Store) : null;
            assert(held != null && !Holds(held, "bpm") && plain.WrittenAgain == 0,
                "generated merge: a source that leaves the tempo out leaves a store with no tempo as it is, and writes nothing" +
                (held != null ? $" (held {Holds(held, "bpm")}, {plain.WrittenAgain} written)" : $" ({plain.Fault})"));
            after = Into("tempo-left-out", plain.Store);
            assert(after == "bpm 120, title \"Song\"", $"generated merge: that store, merged into a library whose tempo is 120, leaves the 120 ({after})");

            var empty = Filled("title-empty", One(false, ("bpm", "120")), One(false, ("bpm", "120"), ("title", "\"\"")));
            held = empty.Fault == "" ? Entry(empty.Store) : null;
            assert(held != null && Holds(held, "title") && Value(held, "title") == "\"\"" && empty.WrittenAgain == 0,
                "generated merge: an empty title written out by a source is held by a store that held no title for the track" +
                (held != null ? $" (held {Holds(held, "title")}, title {Value(held, "title")}, {empty.WrittenAgain} written again)" : $" ({empty.Fault})"));
            after = Into("title-empty", empty.Store);
            assert(after == "bpm 120, title \"\"", $"generated merge: that store, merged into a library whose title is Song, gives it the empty title ({after})");
        }

        /// <summary>One Windows path written two ways, in other capitals or with forward slashes, is one path. Sources that spell it
        /// differently are merged as sources that spell it the same, and the result has one entry for it.</summary>
        static void OnePathTwoSpellings(Action<bool, string> assert, string dir)
        {
            var spellings = new (string Name, Func<string, string> Spell)[]
            {
                ("in other capitals", p => p.ToUpperInvariant()), ("with forward slashes", p => p.Replace('\\', '/')),
            };
            for (int n = 0; n < spellings.Length; n++)
            {
                var (name, spell) = spellings[n];
                foreach (bool respelledIsStore in new[] { false, true })
                {
                    var faults = new List<string>();
                    foreach (bool tempoFirst in new[] { true, false })
                    {
                        string caseDir = Path.Combine(dir, $"spell-{n}-{(respelledIsStore ? "s" : "c")}-{(tempoFirst ? "ab" : "ba")}");
                        Directory.CreateDirectory(caseDir);
                        var tempo = One(false, ("bpm", "120"));
                        var title = One(respelledIsStore, ("title", "\"Other title\""));
                        title.Spell = spell;
                        Write(tempo, caseDir, "tempo");
                        Write(title, caseDir, "title");
                        string store = Path.Combine(caseDir, "truedat.db");
                        string output = MergeInto(caseDir, store, tempoFirst ? new[] { tempo.File, title.File } : new[] { title.File, tempo.File }, out int exit);
                        string order = tempoFirst ? "the tempo first" : "the title first";
                        if (exit != 0) { faults.Add($"{order}: exit {exit}: {Last(output)}"); continue; }
                        Dictionary<string, TrackEntry> got;
                        using (Store.StoreLog.Quiet()) got = Store.StoreTransfer.ReadEntries(store);
                        var e = Entry(store);
                        string have = e == null ? "no track" : $"{got.Count} entry, bpm {Value(e, "bpm")}, title {Value(e, "title")}";
                        if (have != "1 entry, bpm 120, title \"Other title\"") faults.Add($"{order}: {have}");
                    }
                    assert(faults.Count == 0, $"generated merge: {(respelledIsStore ? "a store" : "a catalog")} that writes the path {name} is joined with a catalog that has the same recording, " +
                        $"whichever comes first{(faults.Count == 0 ? "" : " (" + string.Join(" // ", faults) + ")")}");
                }

                // The library's own store has the path as usual, and a source writes it the other way.
                foreach (bool libraryHasTempo in new[] { true, false })
                {
                    string caseDir = Path.Combine(dir, $"spell-{n}-library-{(libraryHasTempo ? "tempo" : "title")}");
                    Directory.CreateDirectory(caseDir);
                    var tempo = One(false, ("bpm", "120"));
                    var title = One(false, ("title", "\"Other title\""));
                    var (own, arriving) = libraryHasTempo ? (tempo, title) : (title, tempo);
                    arriving.Spell = spell;
                    Write(own, caseDir, "own");
                    Write(arriving, caseDir, "arriving");
                    string store = Path.Combine(caseDir, "truedat.db");
                    using (Store.StoreLog.Quiet())
                        Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = store, CatalogPath = own.File, LibraryRoot = Root, MachineAdopt = true });
                    string none = Path.Combine(caseDir, "none.json");
                    File.WriteAllText(none, "{\"tracks\":{}}");
                    string output = MergeInto(caseDir, store, new[] { none, arriving.File }, out int exit);
                    string have = $"exit {exit}: {Last(output)}";
                    if (exit == 0)
                    {
                        Dictionary<string, TrackEntry> got;
                        using (Store.StoreLog.Quiet()) got = Store.StoreTransfer.ReadEntries(store);
                        var e = Entry(store);
                        have = e == null ? "no track" : $"{got.Count} entry, bpm {Value(e, "bpm")}, title {Value(e, "title")}";
                    }
                    assert(have == "1 entry, bpm 120, title \"Other title\"", $"generated merge: a library that holds the {(libraryHasTempo ? "tempo" : "title")} keeps it " +
                        $"when a source with the same recording writes the path {name} ({have})");
                }

                // With no store: one entry, and it is the later source's.
                {
                    string caseDir = Path.Combine(dir, $"spell-{n}-plain"), outDir = Path.Combine(caseDir, "out");
                    Directory.CreateDirectory(outDir);
                    var both = One(false, ("bpm", "120"), ("title", "\"Song\""));
                    var title = One(false, ("title", "\"Other title\""));
                    title.Spell = spell;
                    Write(both, caseDir, "both");
                    Write(title, caseDir, "title");
                    string catalog = Path.Combine(outDir, "mbxmoods.json");
                    string output = ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, caseDir, "--no-config --no-store --merge-moods --merge-source " + Q(both.File)
                        + " --merge-source " + Q(title.File) + " --merge-output " + Q(catalog), out int exit);
                    string have = $"exit {exit}: {Last(output)}";
                    if (exit == 0)
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(catalog), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                        var entries = doc.RootElement.GetProperty("tracks").EnumerateObject().ToList();
                        have = $"{entries.Count} entry" + (entries.Count == 0 ? "" : $", title {entries[entries.Count - 1].Value.GetProperty("title").GetRawText()}, " +
                            (entries[entries.Count - 1].Value.TryGetProperty("bpm", out _) ? "with a tempo" : "no tempo"));
                    }
                    assert(have == "1 entry, title \"Other title\", no tempo",
                        $"generated merge: with no store, a later source that writes the path {name} has the one entry for it, whole ({have})");
                }
            }
        }

        /// <summary>The chroma marker says which rules made the chroma values beside it. A later source that brings chroma values and
        /// no marker does not get the earlier source's marker for them. One that brings a marker has it. One that brings neither
        /// leaves both as they were.</summary>
        static void MarkerWithItsValues(Action<bool, string> assert, string dir)
        {
            string Catalog(string members) => "{\"tracks\":{" + JsonSerializer.Serialize(PathOf(0)) + ":{\"audioStreamSha256\":\"" + ShaOf(0)
                + "\",\"audioStreamSha256Source\":\"flac-frames\",\"lastModified\":\"" + Modified + "\"," + members + "}}}";
            const string earlier = "\"title\":\"old\",\"hpcp12\":[1,0,0,0,0,0,0,0,0,0,0,0],\"chromaFold\":6";
            const string values = "\"title\":\"new\",\"hpcp12\":[0,1,0,0,0,0,0,0,0,0,0,0]";
            var cases = new (string Name, string Later, string Want)[]
            {
                ("chroma values and no marker", values, "no marker, the later source's values"),
                ("chroma values and a null marker", values + ",\"chromaFold\":null", "no marker, the later source's values"),
                ("chroma values and marker 5", values + ",\"chromaFold\":5", "marker 5, the later source's values"),
                ("a title and no chroma values", "\"title\":\"new\"", "marker 6, the earlier source's values"),
            };
            for (int n = 0; n < cases.Length; n++)
                foreach (string earlierIs in new[] { "a catalog", "a store", "the library" })
                foreach (string laterIs in new[] { "a catalog", "a store" })
                {
                    string caseDir = Path.Combine(dir, $"marker-{n}-{earlierIs.Replace(' ', '-')}-{laterIs.Replace(' ', '-')}");
                    Directory.CreateDirectory(caseDir);
                    string a = Path.Combine(caseDir, "a.json"), b = Path.Combine(caseDir, "b.json"), store = Path.Combine(caseDir, "truedat.db");
                    File.WriteAllText(a, Catalog(earlier));
                    File.WriteAllText(b, Catalog(cases[n].Later));
                    if (earlierIs != "a catalog")
                    {
                        string source = earlierIs == "a store" ? Path.Combine(caseDir, "a.db") : store;
                        using (Store.StoreLog.Quiet())
                            Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = source, CatalogPath = a, LibraryRoot = Root, MachineAdopt = true });
                        a = source;
                    }
                    if (earlierIs == "the library") File.WriteAllText(a = Path.Combine(caseDir, "none.json"), "{\"tracks\":{}}");
                    if (laterIs == "a store")
                    {
                        string source = Path.Combine(caseDir, "b.db");
                        using (Store.StoreLog.Quiet())
                            Store.ImportCommand.Execute(new Store.ImportOptions { StorePath = source, CatalogPath = b, LibraryRoot = Root, MachineAdopt = true });
                        b = source;
                    }
                    string output = MergeInto(caseDir, store, new[] { a, b }, out int exit);
                    var e = exit == 0 ? Entry(store) : null;
                    string have = e == null ? $"exit {exit}: {Last(output)}"
                        : (Holds(e, "chromaFold") ? "marker " + e.Features.ChromaFold : "no marker") + ", "
                          + (e.Features.Hpcp12 == null ? "no values" : e.Features.Hpcp12[1] == 1 ? "the later source's values" : "the earlier source's values");
                    assert(have == cases[n].Want, $"generated merge: {earlierIs} with chroma values under marker 6, then {laterIs} with {cases[n].Name}: " +
                        $"{cases[n].Want} ({have})");
                }
        }

        static void WithoutStore(Action<bool, string> assert, string dir, int seed0, int cases)
        {
            string exe = ExecutableHost.CurrentExecutablePath;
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
