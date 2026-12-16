using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Truedat.Store
{
    /// <summary>CLI regressions for a merge's content-presence rule, reached by the global --self-test through GenerationSelfTest.</summary>
    internal static class StoreMergeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            foreach (var shape in new[] { "omitted", "null", "value" }) TestContentPresence(assert, shape);
            TestNoHashHistogram(assert);
            TestEdgesFromShardStores(assert);
            foreach (bool machineStore in new[] { false, true })
                foreach (bool chunkFirst in new[] { false, true })
                    TestChunkedVerifyUsesLibraryStore(assert, machineStore, chunkFirst);
            TestFolderRefusesChunk(assert);
        }

        /// <summary>--verify --chunk slices the walk over the library's own catalog and store. It never takes a machine's store, so
        /// it neither refuses for want of one nor publishes a machine's share over the library's catalog, whichever order the
        /// arguments come in, and a machine store beside the library is left as it was.</summary>
        static void TestChunkedVerifyUsesLibraryStore(Action<bool, string> assert, bool machineStore, bool chunkFirst)
        {
            string label = $"verify chunk ({(machineStore ? "a newer machine store beside it" : "no machine store")}, --chunk {(chunkFirst ? "first" : "last")})";
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "verify-chunk-" + Guid.NewGuid().ToString("N"));
            var music = Path.Combine(dir, "music");
            Directory.CreateDirectory(music);
            bool keepFixture = false;
            try
            {
                var store = Path.Combine(dir, "truedat.db");
                var catalog = Path.Combine(dir, "mbxmoods.json");
                string host = "." + Program.SanitizeForFilename(Environment.MachineName);
                var machine = Path.Combine(dir, "truedat" + host + ".db");
                var modified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
                TrackEntry Entry(char sha, string title) => new TrackEntry
                {
                    AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "whole-file", LastModified = modified,
                    Features = new TrackFeatures { Artist = "Artist", Title = title, Bpm = 120 },
                };
                string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac");
                using (StoreLog.Quiet())
                    ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [a] = Entry('a', "A"), [b] = Entry('b', "B") },
                        music, "primary", true, "essentia", "selftest-verify", "fixture", null, null);
                var pub = StoreScan.Publish(store, catalog, out _, force: true);
                assert(pub == null, $"{label}: the library's catalog is published from its store ({pub?.Message})");
                string? machineHash = null;
                if (machineStore)
                {
                    using (StoreLog.Quiet())
                        ImportCommand.ExecuteEntries(machine, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [a] = Entry('a', "A from one machine") },
                            music, "primary", true, "essentia", "selftest-verify", "fixture", null, null);
                    using (var os = OpenStore.Open(machine, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                        for (int g = 0; g < 5; g++) { using var tx = os.Db.BeginTransaction(); os.Dal.AdvanceGeneration(); tx.Complete(); }
                    machineHash = FileSha(machine);
                }

                string Q(string x) => "\"" + x + "\"";
                string args = chunkFirst
                    ? "--no-config --chunk 1/2 --store --moods " + Q(catalog) + " --verify --backfill"
                    : "--no-config --store --moods " + Q(catalog) + " --verify --backfill --chunk 1/2";
                int exit = RunChild(assert, label, dir, args, ref keepFixture, out string output);
                if (exit == int.MinValue) return;

                var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, held);
                assert(held.Count == 2 && held.ContainsKey(a) && held.ContainsKey(b) && held[a].Features?.Title == "A",
                    $"{label}: the library's catalog keeps both tracks as the library's store holds them (exit {exit}, {held.Count} tracks, A titled {(held.TryGetValue(a, out var e) ? e.Features?.Title : "none")})"
                    + (held.Count == 2 ? "" : ": " + output.Substring(0, Math.Min(output.Length, 600))));
                assert(File.Exists(StoreResult.PathFor(store)) && !File.Exists(Path.Combine(dir, "store-result" + host + ".json")),
                    $"{label}: the run recorded itself against the library's store, not a machine's");
                assert(machineStore ? FileSha(machine) == machineHash : !File.Exists(machine),
                    $"{label}: {(machineStore ? "the machine store is left as it was" : "no machine store is made")}");
                // Both files are missing, so the walk finds entries that need a person: its own code, and a record that says it completed.
                bool recRead = StoreResult.TryRead(StoreResult.PathFor(store), out var rec);
                assert(exit == Program.VerifyFoundExit && recRead && rec.Outcome == StoreResult.OutcomeCompleted && rec.ExitCode == Program.VerifyFoundExit,
                    $"{label}: missing files end with exit {Program.VerifyFoundExit} and a completed record (exit {exit}, outcome {(recRead ? rec.Outcome : "unread")}, code {(recRead ? rec.ExitCode : (int?)null)})");
                if (!machineStore && !chunkFirst)
                {
                    // A review list it cannot read is a refusal: nothing is written, exit 2.
                    var ledger = Path.Combine(dir, "mbxmoods-review.json");
                    File.WriteAllText(ledger, "{ not json");
                    int refused = RunChild(assert, label + " unreadable review list", dir, args, ref keepFixture, out string refusedOut);
                    var after = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    Program.LoadExistingMoodsForStore(catalog, after);
                    assert(refused == 2 && after.Count == 2 && File.ReadAllText(ledger) == "{ not json",
                        $"{label}: an unreadable review list is a refusal, exit 2; the catalog keeps both tracks and the list is left as it was (exit {refused}, {after.Count} tracks)"
                        + (refused == 2 ? "" : ": " + refusedOut.Substring(0, Math.Min(refusedOut.Length, 400))));
                }
            }
            finally { if (!keepFixture) try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>--folder scans the folders it is given and has no share to split, so --chunk with it is refused before anything is read
        /// or written, whichever order the arguments come in.</summary>
        static void TestFolderRefusesChunk(Action<bool, string> assert)
        {
            foreach (bool chunkFirst in new[] { false, true })
            {
                string label = $"folder chunk (--chunk {(chunkFirst ? "first" : "last")})";
                var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "folder-chunk-" + Guid.NewGuid().ToString("N"));
                var music = Path.Combine(dir, "music");
                Directory.CreateDirectory(music);
                File.WriteAllText(Path.Combine(music, "a.flac"), "not audio");
                bool keepFixture = false;
                try
                {
                    string Q(string x) => "\"" + x + "\"";
                    var catalog = Path.Combine(dir, "mbxmoods.json");
                    string args = chunkFirst
                        ? "--no-config --chunk 1/2 --store --folder " + Q(music) + " --moods " + Q(catalog)
                        : "--no-config --store --folder " + Q(music) + " --moods " + Q(catalog) + " --chunk 1/2";
                    int exit = RunChild(assert, label, dir, args, ref keepFixture, out string output);
                    if (exit == int.MinValue) continue;
                    var top = Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(x => x).ToList();
                    var inMusic = Directory.GetFileSystemEntries(music).Select(Path.GetFileName).ToList();
                    assert(exit == 2 && output.Contains("--chunk") && top.SequenceEqual(new[] { "music" }) && inMusic.SequenceEqual(new[] { "a.flac" }),
                        $"{label}: refused with exit 2 before anything was written (exit {exit}; files: {string.Join(", ", top)}; music: {string.Join(", ", inMusic)})"
                        + (exit == 2 ? "" : ": " + output.Substring(0, Math.Min(output.Length, 400))));
                }
                finally { if (!keepFixture) try { Directory.Delete(dir, true); } catch { } }
            }
        }

        static string FileSha(string path)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var f = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(f));
        }

        /// <summary>Runs this build with <paramref name="args"/> in <paramref name="dir"/>. Returns its exit code, or int.MinValue when it did
        /// not finish in time (the fixture is then kept).</summary>
        static int RunChild(Action<bool, string> assert, string label, string dir, string args, ref bool keepFixture, out string output)
        {
            output = "";
            var start = new ProcessStartInfo
            {
                FileName = typeof(Program).Assembly.Location, WorkingDirectory = dir, Arguments = args,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the test child."))
            {
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                if (!child.WaitForExit(60000))
                {
                    keepFixture = true; // Do not terminate a process or remove a fixture it may still be using.
                    assert(false, $"{label}: child did not exit within 60 seconds; fixture kept at {dir}");
                    return int.MinValue;
                }
                output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
                return child.ExitCode;
            }
        }

        /// <summary>Two shard stores, each holding its own tracks and their edges, merged into the library's store: every edge keyed by an
        /// audio hash arrives exactly as the shard held it, an edge keyed by a shard's own entity id stays behind, a row the library
        /// already holds stands, and the copied rows point at no log line.</summary>
        static void TestEdgesFromShardStores(Action<bool, string> assert)
        {
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "merge-edges-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            bool keepFixture = false;
            try
            {
                var store = Path.Combine(dir, "truedat.db");
                var catalog = Path.Combine(dir, "mbxmoods.json");
                var pc1 = Path.Combine(dir, "truedat.PC1.db");
                var pc2 = Path.Combine(dir, "truedat.PC2.db");
                var modified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
                string Sha(char c) => new string(c, 64);
                TrackEntry Entry(char sha, string title) => new TrackEntry
                {
                    AudioStreamSha256 = Sha(sha), AudioStreamSha256Source = "flac-frames", LastModified = modified,
                    Features = new TrackFeatures { Artist = "Artist", Title = title, Bpm = 120 },
                };
                void Seed(string path, Dictionary<string, TrackEntry> entries)
                {
                    using (StoreLog.Quiet())
                        ImportCommand.ExecuteEntries(path, entries, @"D:\music", "primary", true, "essentia", "selftest-merge", "fixture", null, null);
                }
                // One edge (head and tail), its two segments and its whole-track values, with a log line behind it as a scan leaves it.
                void Edge(string path, string key, string version, double bpm)
                {
                    using var os = OpenStore.Open(path, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                    using var tx = os.Db.BeginTransaction();
                    os.Dal.EnsureProducer("edges", version, "analysis", needsAudio: true);
                    os.Dal.ExecBound("INSERT INTO run(producer_key, producer_version, content_hash, started_utc, outcome) VALUES ('edges', ?, ?, '2026-05-01T00:00:00Z', 'ok');", version, key);
                    long run = os.Db.LastInsertRowId;
                    foreach (var kind in new[] { "head", "tail" })
                    {
                        os.Dal.ExecBound("INSERT INTO edge(content_hash, content_hash_kind, producer_version, kind, run_id, status, start_ms, end_ms, key_name, bpm, hpcp, updated_utc) " +
                                         "VALUES (?, 'content_hash:test', ?, ?, ?, 'ok', 0, 30000, 'C', ?, ?, '2026-05-01T00:00:00Z');",
                                         key, version, kind, run, bpm, new byte[] { 1, 2, 3, (byte)kind.Length });
                        os.Dal.UpsertSegment(key, "content_hash:test", version, kind, 0, 0, 30000);
                    }
                    os.Dal.UpsertValue(key, "content_hash:test", 0, "edges.status", "edges", version, run, null, "ok", null, null, null, null);
                    tx.Complete();
                }
                // A track too short for edge windows: the fold records its status and length, and no head or tail.
                void TooShort(string path, string key, string version)
                {
                    using var os = OpenStore.Open(path, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                    using var tx = os.Db.BeginTransaction();
                    os.Dal.EnsureProducer("edges", version, "analysis", needsAudio: true);
                    os.Dal.UpsertValue(key, "content_hash:test", 0, "edges.status", "edges", version, null, null, "unavailable", null, null, null, null);
                    tx.Complete();
                }
                const string V = "edges@v3;e30;p10";
                Seed(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\held.flac"] = Entry('h', "Held") });
                Edge(store, Sha('h'), V, 100);
                Seed(pc1, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = Entry('a', "A"), [@"D:\music\held.flac"] = Entry('h', "Held") });
                Edge(pc1, Sha('a'), V, 111);
                Edge(pc1, Sha('h'), V, 999);   // the library already holds this edge: its own row must stand
                Seed(pc2, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\b.flac"] = Entry('b', "B"), [@"D:\music\c.flac"] = Entry('c', "C") });
                Edge(pc2, Sha('b'), V, 122);
                TooShort(pc2, Sha('c'), V);
                Edge(pc2, "entity:only-in-pc2", V, 133);   // keyed by PC2's own entity id: means nothing in another store

                string Rows(string path, string where)
                {
                    using var db = SqliteDb.OpenReadOnly(path);
                    using var st = db.Prepare("SELECT group_concat(r, '|') FROM (SELECT content_hash || ',' || producer_version || ',' || kind || ',' || status || ',' || " +
                                              "start_ms || ',' || end_ms || ',' || key_name || ',' || bpm || ',' || hex(hpcp) AS r FROM edge WHERE " + where + " ORDER BY 1);");
                    return st.Step() ? st.GetString(0) ?? "" : "";
                }
                string shardRowsA = Rows(pc1, $"content_hash = '{Sha('a')}'"), shardRowsB = Rows(pc2, $"content_hash = '{Sha('b')}'");
                string heldBefore = Rows(store, $"content_hash = '{Sha('h')}'");
                long generation;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) generation = os.Dal.Generation();

                if (!RunMerge(assert, "merge edges", dir, store, catalog, ref keepFixture, pc1, pc2)) return;

                assert(Rows(store, $"content_hash = '{Sha('a')}'") == shardRowsA && shardRowsA.Length > 0,
                    "merge edges: the first shard's edges arrive exactly as it held them");
                assert(Rows(store, $"content_hash = '{Sha('b')}'") == shardRowsB && shardRowsB.Length > 0,
                    "merge edges: the second shard's edges arrive exactly as it held them");
                assert(Rows(store, $"content_hash = '{Sha('h')}'") == heldBefore,
                    "merge edges: an edge the library already holds keeps the library's row");
                assert(Rows(store, "content_hash LIKE 'entity:%'") == "",
                    "merge edges: an edge keyed by a shard's own entity id is not copied");
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    long copiedRun = os.Dal.ScalarLong($"SELECT count(*) FROM edge WHERE content_hash IN ('{Sha('a')}', '{Sha('b')}') AND run_id IS NOT NULL;");
                    long copied = os.Dal.ScalarLong($"SELECT count(*) FROM edge WHERE content_hash IN ('{Sha('a')}', '{Sha('b')}');");
                    long segments = os.Dal.ScalarLong($"SELECT count(*) FROM segment WHERE content_hash IN ('{Sha('a')}', '{Sha('b')}') AND set_key = ?;", V);
                    long status = os.Dal.ScalarLong($"SELECT count(*) FROM value WHERE content_hash IN ('{Sha('a')}', '{Sha('b')}') AND field = 'edges.status' AND run_id IS NULL;");
                    assert(copied == 4 && copiedRun == 0, $"merge edges: four edge rows copied, none pointing at a log line (got {copied}, {copiedRun} with a run)");
                    assert(segments == 4 && status == 2, $"merge edges: their segments and whole-track values come with them (segments {segments}, status rows {status})");
                    assert(os.Dal.ScalarLong($"SELECT count(*) FROM value WHERE content_hash = '{Sha('c')}' AND field = 'edges.status' AND txt = 'unavailable';") == 1,
                        "merge edges: a track too short for edge windows brings its status");
                    assert(os.Dal.Generation() > generation, $"merge edges: the merge advances the generation ({generation} -> {os.Dal.Generation()})");
                    assert(os.Dal.ScalarLong("SELECT count(*) FROM pragma_foreign_key_check;") == 0, "merge edges: the store's references all resolve after the copy");
                }
                var companion = Path.Combine(dir, global::Truedat.Edges.EdgeCompanion.FileName);
                string companionText = File.Exists(companion) ? File.ReadAllText(companion) : "";
                assert(companionText.Contains(Sha('a')) && companionText.Contains(Sha('b')),
                    "merge edges: the published edges file carries the shards' edges");
            }
            finally { if (!keepFixture) try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestContentPresence(Action<bool, string> assert, string shape)
        {
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "merge-presence-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            bool keepFixture = false;
            try
            {
                const string path = @"D:\music\p.flac", otherPath = @"D:\music\untouched.flac";
                var store = Path.Combine(dir, "truedat.db");
                var catalog = Path.Combine(dir, "mbxmoods.json");
                var winner = Path.Combine(dir, "winner.json");
                var modified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
                TrackEntry Seed(char hash, string title) => new TrackEntry
                {
                    AudioStreamSha256 = new string(hash, 64), AudioStreamSha256Source = "flac-frames", LastModified = modified,
                    Features = new TrackFeatures { Artist = "Artist", Title = title, Bpm = 120, Key = "C", Mode = "major" },
                };
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [path] = Seed('a', "Original"), [otherPath] = Seed('b', "Untouched"),
                }, @"D:\music", "primary", true, "essentia", "selftest-merge", "fixture", null, null);
                long generation;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) generation = os.Dal.Generation();

                // Raw JSON preserves absence and explicit null, which constructing TrackFeatures would turn into zero/empty first.
                var track = new JsonObject
                {
                    ["audioStreamSha256"] = new string('a', 64), ["audioStreamSha256Source"] = "flac-frames",
                    ["lastModified"] = modified.ToString("o"), ["title"] = "Retitled",
                };
                if (shape == "null") { track["bpm"] = null; track["key"] = null; track["mode"] = null; }
                if (shape == "value") { track["bpm"] = 0; track["key"] = ""; track["mode"] = ""; }
                File.WriteAllText(winner, new JsonObject { ["tracks"] = new JsonObject { [path] = track } }.ToJsonString());

                // The child invokes this build's real merge and wrapper, never --self-test recursively. The wrapper publishes the
                // seeded store before it reads the first source; no audio files or operator config are involved.
                if (!RunMerge(assert, "merge content " + shape, dir, store, catalog, ref keepFixture, winner)) return;

                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    var entries = os.Dal.ReadEntries(os.Dal.LibraryRoots().Select(r => r.Id)).ToDictionary(e => e.DisplayPath, e => e.Entry, PathComparer.Instance);
                    var actual = entries[path].Features;
                    bool supplied = shape == "value";
                    assert(actual.Bpm == (supplied ? 0 : 120) && actual.Key == (supplied ? "" : "C") && actual.Mode == (supplied ? "" : "major"),
                        $"merge content {shape}: {(supplied ? "supplied zero/empty values replace" : "unobserved values preserve")} bpm/key/mode after reopen (got {actual.Bpm}, '{actual.Key}', '{actual.Mode}')");
                    assert(actual.Title == "Retitled" && actual.Artist == "Artist", $"merge content {shape}: supplied title lands and omitted artist stays");
                    var untouched = entries[otherPath].Features;
                    assert(entries.Count == 2 && untouched.Title == "Untouched" && untouched.Bpm == 120 && untouched.Key == "C" && untouched.Mode == "major",
                        $"merge content {shape}: the unrelated destination entry stays unchanged");
                    assert(os.Dal.Generation() == generation + 1, $"merge content {shape}: one visible merge advances generation once ({generation} -> {os.Dal.Generation()})");
                }
            }
            finally { if (!keepFixture) try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestNoHashHistogram(Action<bool, string> assert)
        {
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "merge-no-hash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            bool keepFixture = false;
            try
            {
                const string newPath = @"D:\music\new.flac", replacePath = @"D:\music\replace.flac", nullPath = @"D:\music\null.flac",
                    untouchedPath = @"D:\music\untouched.flac", losingPath = @"D:\music\losing.flac";
                var store = Path.Combine(dir, "truedat.db");
                var catalog = Path.Combine(dir, "mbxmoods.json");
                var winner = Path.Combine(dir, "winner.db");
                var loser = Path.Combine(dir, "loser.db");
                var modified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
                double[] H(int bin) { var histogram = new double[250]; histogram[bin] = 1; return histogram; }
                TrackEntry Entry(string title, double[]? histogram, string? sha = null) => new TrackEntry
                {
                    AudioStreamSha256 = sha, AudioStreamSha256Source = sha == null ? null : "flac-frames", LastModified = modified,
                    Features = new TrackFeatures { Artist = "Artist", Title = title, Bpm = 120, BpmHistogram = histogram },
                };
                void Seed(string destination, Dictionary<string, TrackEntry> entries)
                {
                    using (StoreLog.Quiet())
                        ImportCommand.ExecuteEntries(destination, entries, @"D:\music", "primary", true, "essentia", "selftest-merge", "fixture", null, null);
                }
                Seed(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [replacePath] = Entry("Original", H(20)), [nullPath] = Entry("Original", H(30)),
                    [untouchedPath] = Entry("Untouched", H(40)),
                });
                Seed(loser, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [losingPath] = Entry("Losing hashed source", H(50), new string('a', 64)),
                });
                Seed(winner, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [newPath] = Entry("New winner", H(10)), [replacePath] = Entry("Replacement winner", H(21)),
                    [nullPath] = Entry("Null winner", null), [losingPath] = Entry("No-hash winner", null),
                });
                // The winning store really carries the cut fields; its own entry is the authority for them even without a hash.
                var source = StoreTransfer.ReadEntries(winner);
                assert(source.Count == 4 && source.Values.All(e => string.IsNullOrEmpty(e.AudioStreamSha256))
                    && source[newPath].Features.BpmHistogram?.SequenceEqual(H(10)) == true
                    && source[replacePath].Features.BpmHistogram?.SequenceEqual(H(21)) == true
                    && source[nullPath].Features.BpmHistogram == null,
                    "merge no-hash histogram: source fixture retains supplied histograms and an unobserved NULL without inventing hashes");
                long generation;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) generation = os.Dal.Generation();

                if (!RunMerge(assert, "merge no-hash histogram", dir, store, catalog, ref keepFixture, loser, winner)) return;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    var entries = os.Dal.ReadEntries(os.Dal.LibraryRoots().Select(r => r.Id)).ToDictionary(e => e.DisplayPath, e => e.Entry, PathComparer.Instance);
                    assert(entries.Count == 5 && entries.Values.All(e => string.IsNullOrEmpty(e.AudioStreamSha256)),
                        "merge no-hash histogram: all five winning paths persist without borrowing the losing source's hash");
                    CheckHistogram(newPath, H(10), "the new winning store entry supplies its own histogram");
                    CheckHistogram(replacePath, H(21), "the winning store's supplied histogram replaces the destination value");
                    CheckHistogram(nullPath, H(30), "a winning store's NULL preserves the destination histogram");
                    CheckHistogram(untouchedPath, H(40), "an unrelated destination entry retains its histogram");
                    CheckHistogram(losingPath, null, "the no-hash winner never borrows the losing hashed source's histogram");
                    assert(entries[newPath].Features.Title == "New winner" && entries[replacePath].Features.Title == "Replacement winner"
                        && entries[nullPath].Features.Title == "Null winner" && entries[untouchedPath].Features.Title == "Untouched"
                        && entries[losingPath].Features.Title == "No-hash winner",
                        "merge no-hash histogram: supplied winning titles land while the unrelated title stays");
                    assert(os.Dal.Generation() == generation + 1,
                        $"merge no-hash histogram: one merge advances the destination generation once ({generation} -> {os.Dal.Generation()})");
                    generation = os.Dal.Generation();

                    void CheckHistogram(string path, double[]? expected, string message)
                    {
                        var actual = entries.TryGetValue(path, out var entry) ? entry.Features.BpmHistogram : null;
                        bool equal = entries.ContainsKey(path) && (expected == null ? actual == null : actual?.SequenceEqual(expected) == true);
                        string bins = actual == null ? "NULL" : string.Join(",", actual.Select((value, bin) => (value, bin)).Where(v => v.value != 0).Select(v => v.bin));
                        assert(equal, $"merge no-hash histogram: {message} (got {bins})");
                    }
                }
                if (!RunMerge(assert, "merge no-hash histogram repeat", dir, store, catalog, ref keepFixture, loser, winner)) return;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Dal.Generation() == generation,
                        $"merge no-hash histogram: repeating the same merge is a no-op ({generation} -> {os.Dal.Generation()})");
            }
            finally { if (!keepFixture) try { Directory.Delete(dir, true); } catch { } }
        }

        static bool RunMerge(Action<bool, string> assert, string label, string dir, string store, string catalog, ref bool keepFixture, params string[] sources)
        {
            string Q(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
            var start = new ProcessStartInfo
            {
                FileName = typeof(Program).Assembly.Location, WorkingDirectory = dir,
                Arguments = "--no-config --store " + Q(store) + " --merge-moods --merge-source " + Q(catalog)
                    + string.Concat(sources.Select(source => " --merge-source " + Q(source))) + " --merge-output " + Q(catalog),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the merge test child."))
            {
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                if (!child.WaitForExit(30000))
                {
                    keepFixture = true; // Do not terminate a process or remove a fixture it may still be using.
                    assert(false, $"{label}: child did not exit within 30 seconds; fixture kept at {dir}");
                    return false;
                }
                string output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
                assert(child.ExitCode == 0, $"{label}: CLI exits 0 (got {child.ExitCode})"
                    + (child.ExitCode == 0 ? "" : ": " + output.Substring(0, Math.Min(output.Length, 600))));
                return child.ExitCode == 0;
            }
        }
    }
}
