using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Truedat.Store;

namespace Truedat.Edges
{
    /// <summary>
    /// The store's SELECTED edge version, store_meta 'edges.selectedVersion'. Driven
    /// through the real verbs (--store-export via ExportCommand.Run, --edges-export via Program.RunEdgesExport). Pins: the key and the
    /// value format; absent until a publish site runs on a store holding edge results; the stamp equals the companion header's
    /// producerVersion; a CHANGED stamp advances the generation once, an unchanged one never; the stamp and its advance are committed
    /// BEFORE publication, so a publish that fails afterwards leaves both committed, claims no published file, and leaves an older
    /// companion behind by the existing generation rule; an older-version-only track is absent from the companion.
    /// </summary>
    internal static class EdgeStampSelfTest
    {
        static readonly string Current = new EdgeSettings().ProducerVersion;
        const string Older = "edges@v1;e30;p10";
        /// <summary>The version the edge key was estimated under WITHOUT the extractor's preprocessing. Its stored keys are wrong, so
        /// rows under it must read as stale.</summary>
        const string PreKeyFix = "edges@v2;e30;p10";
        const string KindSha = "content_hash:audio-stream-sha256";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Edge stamp self-test (store_meta 'edges.selectedVersion' — written by the two publish sites before their snapshot, advancing only on change)");
            Block(assert, "key and format", () => TestKeyAndFormat(assert));
            Block(assert, "edges-export restamp", () => TestEdgesExportRestamp(assert));
            Block(assert, "no edge results", () => TestNoEdgeResults(assert));
            Block(assert, "older-only rows", () => TestOlderOnly(assert));
            Block(assert, "publish fails after restamp", () => TestPublishFailsAfterRestamp(assert));
            Block(assert, "publication off", () => TestPublicationOff(assert));
            Block(assert, "algorithm generation", () => TestAlgorithmGeneration(assert));
            Block(assert, "older extractor's edges", () => TestOlderExtractorEdges(assert));
            Block(assert, "single-file refresh", () => TestSingleFileRefresh(assert));
        }

        /// <summary>Edges made by an extractor before build 10 hold the old loudness. --refresh makes them again
        /// once the newer extractor is installed, once, and an older extractor never asks for any.</summary>
        static void TestOlderExtractorEdges(Action<bool, string> assert)
        {
            using var d = new Dir("oldext");
            var store = d.P("truedat.db");
            BuildStore(d.Root, store);
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            var x = os.Db.ExecScalar("SELECT content_key FROM track_content WHERE content_key_kind <> 'entity' ORDER BY content_key LIMIT 1;") ?? "";
            var entity = os.Db.ExecScalar("SELECT entity_id FROM track_content WHERE content_key = '" + x + "';") ?? "";
            void Fold(string extractor, string status = "ok")
            {
                using var tx = os.Db.BeginTransaction();
                var fold = EdgeSelfTest.SyntheticFold(d.Root, status == "ok" ? 240 : 10, true); fold.Extractor = extractor;
                os.Dal.EnsureProducer(EdgeStore.ProducerKey, Current, "analysis", needsAudio: true);
                long run = os.Dal.InsertRun(EdgeStore.ProducerKey, Current, entity, x, KindSha, null, DateTime.UtcNow.ToString("o"), 1, "selftest", "selftest", "ok", null, null, null, "selftest");
                EdgeStore.Write(os.Dal, x, KindSha, run, fold, false); tx.Complete();
            }
            int alike = 0, apart = 0;
            bool Asked(string? installed, bool includeFailed = false)
            {
                bool older = os.Dal.ContentKeysWithOlderEdges(EdgeStore.ProducerKey, Current, installed, includeFailed).Contains(x);
                bool either = older || os.Dal.ContentKeysLackingEdges(EdgeStore.ProducerKey, Current, includeFailed).Contains(x);
                if (os.Dal.EdgesStaleFor(x, EdgeStore.ProducerKey, Current, installed, includeFailed) == either) alike++; else apart++;
                return older;
            }
            assert(x.Length == 64 && !Asked("output-x64.10"), "a track with no edges is not on this list (the lacking list has it)");
            Fold("output-x64.9");
            assert(Asked("output-x64.10"), "edges made by .9, with .10 installed: --refresh makes them again");
            assert(!Asked("output-x64.9") && !Asked("output-x64.8") && !Asked("unknown") && !Asked(null), "with an older extractor installed none is asked for, so it cannot loop");
            os.Dal.InsertRun(EdgeStore.ProducerKey, Current, entity, x, KindSha, null, DateTime.UtcNow.ToString("o"), 1, "selftest", "selftest", "failed", null, null, "selftest", "selftest");
            assert(!Asked("output-x64.10") && Asked("output-x64.10", includeFailed: true), "a fold that failed since is not tried on every --refresh, only with --retry-errors");
            Fold("output-x64.10");
            assert(!Asked("output-x64.10") && !Asked("output-x64.10", includeFailed: true), "made by .10: done");
            assert(!Asked("output-x64.11") && !Asked("output-x64.11", includeFailed: true), "made by .10, with .11 installed: the same values, so not made again");
            Fold("");
            assert(Asked("output-x64.10"), "edges that name no extractor are older");
            Fold("output-x64.9", status: "unavailable");
            assert(!Asked("output-x64.10"), "a track too short for edges is not analyzed again for them");
            assert(apart == 0 && alike >= 12, $"one file's own question answers as the two lists do ({alike} alike, {apart} apart)");
            assert(!os.Dal.EdgesStaleFor(new string('7', 64), EdgeStore.ProducerKey, Current, "output-x64.10", false), "audio the store does not hold is not asked for");
            // One file's question must not read every track's row.
            // The fixture's statistics say one row, for which walking the table is the right plan; without them the planner answers as for a library.
            if (os.Db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE name = 'sqlite_stat1';") == "1") os.Db.Exec("DELETE FROM sqlite_stat1;");
            if (os.Db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE name = 'sqlite_stat4';") == "1") os.Db.Exec("DELETE FROM sqlite_stat4;");
            os.Db.Exec("ANALYZE sqlite_master;");
            var plan = new List<string>();
            foreach (var sql in StoreDal.EdgesStaleForSql)
                using (var st = os.Db.Prepare("EXPLAIN QUERY PLAN " + sql)) while (st.Step()) plan.Add(st.GetString(3) ?? "");
            assert(plan.Count > 0 && !plan.Any(p => p.StartsWith("SCAN")), "one file's question walks no table: " + string.Join("; ", plan));
        }

        /// <summary>--analyze-file --refresh asks the store about this file's edges, as the
        /// library and list scans do. Through the real command line and the installed extractor.</summary>
        static void TestSingleFileRefresh(Action<bool, string> assert)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            var extractor = Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe");
            if (!File.Exists(extractor) || !Program.AveragesSoundOnly(extractor)) { Console.WriteLine("  NOT RUN  single-file refresh: needs extractor output-x64.10 beside the test binary"); return; }
            var installed = Program.ExtractorBuildId(extractor);
            using var d = new Dir("onefile");
            string wav = d.P("tone.wav"), store = d.P("truedat.db"), moods = d.P("mbxmoods.json");
            using (var w = new BinaryWriter(File.Create(wav)))
            {
                const int rate = 44100, n = rate * 40;
                w.Write(0x46464952); w.Write(36 + n * 2); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
                w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(0x61746164); w.Write(n * 2);
                for (int i = 0; i < n; i++) w.Write((short)(6000 * Math.Sin(2 * Math.PI * 440 * i / rate) * (i % 22050 < 11025 ? 1 : 0.4)));
            }
            string One(string more, out string stdout)
            {
                SmfmCaptureSelfTest.Child(exe, d.Root, $"--no-config --analyze-file \"{wav}\" --moods \"{moods}\" --store \"{store}\" --json-output {more}", out int exit, out stdout, out var stderr);
                return exit + " " + (stderr.Contains("Done (analyzed)") ? "analyzed" : stderr.Contains("Done (cached)") ? "cached" : stderr);
            }
            string? MadeBy() { using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")); return os.Db.ExecScalar("SELECT txt FROM value WHERE producer_key = 'edges' AND field = 'edges.extractor';"); }
            var first = One("--no-edges", out _);
            assert(first == "0 analyzed" && MadeBy() == null, $"one file, no edges asked for ({first}, edges by {MadeBy() ?? "nobody"})");
            var plain = One("--edges", out _);
            assert(plain == "0 cached", $"one file again without --refresh is cached ({plain})");
            var missing = One("--edges --refresh", out _);
            assert(missing == "0 analyzed" && MadeBy() == installed, $"--analyze-file --refresh makes the edges a file lacks ({missing}, edges by {MadeBy() ?? "nobody"})");
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) os.Db.Exec("UPDATE value SET txt = 'output-x64.9' WHERE producer_key = 'edges' AND field = 'edges.extractor';");
            var older = One("--edges --refresh", out var json);
            assert(older == "0 analyzed" && MadeBy() == installed, $"and makes again the edges an older extractor made ({older}, edges by {MadeBy() ?? "nobody"})");
            bool isJson; try { using (JsonDocument.Parse(json)) isJson = true; } catch { isJson = false; }
            assert(isJson, "with the result alone on stdout");
            var again = One("--edges --refresh", out _);
            assert(again == "0 cached", $"once: the next run is cached ({again})");
        }

        /// <summary>A fold-rule change is a new producer version (EdgeSettings' own contract). Rows folded before the key estimator's
        /// correction must be on the lacking-edges list (so --refresh re-folds them) and out of the companion, never served as
        /// current.</summary>
        static void TestAlgorithmGeneration(Action<bool, string> assert)
        {
            using var d = new Dir("algogen");
            var store = d.P("truedat.db");
            BuildStore(d.Root, store);
            assert(Current != PreKeyFix, $"the producer version moved past the pre-key-fix generation ({Current} vs {PreKeyFix})");
            string x;
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
            {
                // a DESCRIBED media (the lacking list is over track_content), folded under the pre-key-fix version
                x = os.Db.ExecScalar("SELECT content_key FROM track_content WHERE content_key_kind <> 'entity' ORDER BY content_key LIMIT 1;") ?? "";
                using (var tx = os.Db.BeginTransaction())
                {
                    var fold = EdgeSelfTest.SyntheticFold(d.Root, 240, true);
                    fold.ProducerVersion = PreKeyFix;
                    EdgeStore.Write(os.Dal, x, KindSha, null, fold, false);
                    tx.Complete();
                }
                var lackingBefore = os.Dal.ContentKeysLackingEdges(EdgeStore.ProducerKey, PreKeyFix, includeFailed: false);
                var lacking = os.Dal.ContentKeysLackingEdges(EdgeStore.ProducerKey, Current, includeFailed: false);
                assert(x.Length == 64 && !lackingBefore.Contains(x) && lacking.Contains(x),
                    $"a track folded under {PreKeyFix} lacks edges at {Current}: --refresh re-folds it (at the old version it did not lack; {lacking.Count} lacking now)");
            }
            var outPath = d.P(Path.Combine("out", "mbxmoods.json"));
            ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = outPath });
            assert(!File.Exists(Path.Combine(Path.GetDirectoryName(outPath)!, EdgeCompanion.FileName)) && State(store).Stamp == Current,
                $"a store holding only pre-key-fix rows publishes no companion and is stamped to {Current} (stamp '{State(store).Stamp}')");
        }

        static void Block(Action<bool, string> assert, string name, Action body)
        {
            try { body(); }
            catch (Exception ex) { assert(false, $"edge stamp {name}: threw {ex.GetType().Name}: {ex.Message}"); }
        }

        sealed class Dir : IDisposable
        {
            internal readonly string Root;
            internal Dir(string tag) { Root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "stamp-" + tag + "-" + Guid.NewGuid().ToString("N").Substring(0, 8)); Directory.CreateDirectory(Root); }
            internal string P(string name) => Path.Combine(Root, name);
            public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
        }

        /// <summary>A store with the verdict fixture's entries (so an export has a catalog to publish) and edge rows written through the
        /// real EdgeStore.Write: one content key per (key, version) pair given.</summary>
        static void BuildStore(string dir, string store, params (string Key, string Version)[] edges)
        {
            ImportCommand.ExecuteEntries(store, VerdictSelfTest.Fixture(), @"D:\music", "primary", true, "import", "1", "fixture", null, null);
            if (edges.Length == 0) return;
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = os.Db.BeginTransaction();
            foreach (var (key, version) in edges)
            {
                var fold = EdgeSelfTest.SyntheticFold(dir, 240, true);
                fold.ProducerVersion = version;
                EdgeStore.Write(os.Dal, key, KindSha, null, fold, false);
            }
            tx.Complete();
        }

        static (string? Stamp, long Generation) State(string store)
        {
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            return (os.Dal.MetaGet(EdgeStore.SelectedVersionKey), os.Dal.Generation());
        }

        static (string? ProducerVersion, long? Generation, List<string> Tracks) Companion(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var pv = root.TryGetProperty("producerVersion", out var v) ? v.GetString() : null;
            long? gen = root.TryGetProperty("origin", out var o) && o.TryGetProperty("generation", out var g) ? g.GetInt64() : (long?)null;
            var tracks = new List<string>();
            if (root.TryGetProperty("tracks", out var t)) foreach (var p in t.EnumerateObject()) tracks.Add(p.Name);
            tracks.Sort(StringComparer.Ordinal);
            return (pv, gen, tracks);
        }

        static void TestKeyAndFormat(Action<bool, string> assert)
        {
            using var d = new Dir("key");
            var store = d.P("truedat.db");
            BuildStore(d.Root, store, (new string('5', 64), Current));
            var before = State(store);
            assert(EdgeStore.SelectedVersionKey == "edges.selectedVersion", $"the key is spelled 'edges.selectedVersion' (the hub reads it by name; got '{EdgeStore.SelectedVersionKey}')");
            assert(before.Stamp == null, $"absent until a publish site runs, even with edge rows in the store (got '{before.Stamp}')");
            assert(new EdgeSettings().ProducerVersion == Current, $"the build's producer version is the pinned format '{Current}' (got '{new EdgeSettings().ProducerVersion}')");

            var outPath = d.P(Path.Combine("out", "mbxmoods.json"));
            int code = ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = outPath });
            var after = State(store);
            var comp = Companion(Path.Combine(Path.GetDirectoryName(outPath)!, EdgeCompanion.FileName));
            assert(code == 0 && after.Stamp == Current, $"--store-export stamps the selected version '{Current}' (exit {code}; stamp '{after.Stamp}')");
            assert(after.Stamp == comp.ProducerVersion, $"the stamp equals the companion header's producerVersion byte for byte ('{after.Stamp}' vs '{comp.ProducerVersion}')");
            assert(after.Generation == before.Generation + 1 && comp.Generation == after.Generation,
                $"stamping a new value is a visible mutation: one advance, and the companion carries it ({before.Generation} -> {after.Generation}; companion origin.generation {comp.Generation})");

            code = ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = outPath });
            var again = State(store);
            assert(code == 0 && again.Stamp == Current && again.Generation == after.Generation, $"a second export with the same value writes nothing and does not advance ({after.Generation} -> {again.Generation})");
        }

        static void TestEdgesExportRestamp(Action<bool, string> assert)
        {
            using var d = new Dir("edgesexport");
            var store = d.P("truedat.db");
            BuildStore(d.Root, store, (new string('5', 64), Current));
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                os.Dal.MetaSet(EdgeStore.SelectedVersionKey, Older);   // setup: an older build's stamp, set without its advance
            var before = State(store);
            var target = d.P(EdgeCompanion.FileName);
            int code = Program.RunEdgesExport(store, target, new EdgeSettings());
            var after = State(store);
            var comp = Companion(target);
            assert(code == 0 && after.Stamp == Current && after.Stamp == comp.ProducerVersion,
                $"--edges-export restamps an older stamp to the version its companion is built with ('{before.Stamp}' -> '{after.Stamp}'; companion '{comp.ProducerVersion}'; exit {code})");
            assert(after.Generation == before.Generation + 1 && comp.Generation == after.Generation,
                $"the restamp advances once and the companion carries the new generation ({before.Generation} -> {after.Generation}; companion {comp.Generation})");
            code = Program.RunEdgesExport(store, target, new EdgeSettings());
            assert(code == 0 && State(store).Generation == after.Generation, $"a second --edges-export does not advance (stays {after.Generation}; got {State(store).Generation})");
        }

        static void TestNoEdgeResults(Action<bool, string> assert)
        {
            using var d = new Dir("noedges");
            var store = d.P("truedat.db");
            BuildStore(d.Root, store);
            var before = State(store);
            int code = ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = d.P(Path.Combine("out", "mbxmoods.json")) });
            var after = State(store);
            assert(code == 0 && after.Stamp == null && after.Generation == before.Generation,
                $"a store that never captured edges stays unstamped and the export does not advance (stamp '{after.Stamp}'; generation {before.Generation} -> {after.Generation})");
        }

        static void TestOlderOnly(Action<bool, string> assert)
        {
            using var d = new Dir("olderonly");
            var store = d.P("truedat.db");
            string x = new string('7', 64), y = new string('8', 64);
            BuildStore(d.Root, store, (x, Older), (y, Current));
            var outPath = d.P(Path.Combine("out", "mbxmoods.json"));
            ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = outPath });
            var comp = Companion(Path.Combine(Path.GetDirectoryName(outPath)!, EdgeCompanion.FileName));
            assert(State(store).Stamp == Current && comp.Tracks.Count == 1 && comp.Tracks[0] == y,
                $"a track with rows only under an older version is absent from the companion; the stamp names the current version (tracks [{string.Join(", ", comp.Tracks)}], stamp '{State(store).Stamp}')");

            using var d2 = new Dir("olderonly2");
            var store2 = d2.P("truedat.db");
            BuildStore(d2.Root, store2, (x, Older));
            var b2 = State(store2);
            var out2 = d2.P(Path.Combine("out", "mbxmoods.json"));
            ExportCommand.Run(new ExportOptions { StorePath = store2, OutPath = out2 });
            var a2 = State(store2);
            assert(a2.Stamp == Current && a2.Generation == b2.Generation + 1 && !File.Exists(Path.Combine(Path.GetDirectoryName(out2)!, EdgeCompanion.FileName)),
                $"a store holding ONLY older-version rows is stamped to the current version (so a reader serves what the current companion would: nothing), with one advance and no companion ('{a2.Stamp}'; {b2.Generation} -> {a2.Generation})");
        }

        /// <summary>With publication off the store is what a reader of the edges has, so the run that would have published stamps it.</summary>
        static void TestPublicationOff(Action<bool, string> assert)
        {
            using var d = new Dir("puboff");
            var store = d.P("truedat.db"); var catalog = d.P("mbxmoods.json");
            BuildStore(d.Root, store, (new string('5', 64), Current));
            var before = State(store);
            bool was = StoreScan.PublishOff;
            try
            {
                StoreScan.PublishOff = true;
                var error = StoreScan.Publish(store, catalog, out var report);
                var after = State(store);
                assert(error == null && report.PublicationOff && !File.Exists(catalog) && after.Stamp == Current && after.Generation == before.Generation + 1,
                    $"publication off: nothing is published, and the store is stamped with one advance ('{after.Stamp}'; {before.Generation} -> {after.Generation}; {error?.Message ?? "no error"})");
                StoreScan.Publish(store, catalog, out _);
                assert(State(store).Generation == after.Generation, "and the next run does not advance");
            }
            finally { StoreScan.PublishOff = was; }
        }

        static void TestPublishFailsAfterRestamp(Action<bool, string> assert)
        {
            using var d = new Dir("pubfail");
            var store = d.P("truedat.db");
            BuildStore(d.Root, store, (new string('5', 64), Current));
            var outPath = d.P(Path.Combine("out", "mbxmoods.json"));
            int code = ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = outPath });
            var compPath = Path.Combine(Path.GetDirectoryName(outPath)!, EdgeCompanion.FileName);
            var first = State(store); var oldComp = Companion(compPath);
            assert(code == 0 && oldComp.Generation == first.Generation, $"setup: a first export published a companion at generation {first.Generation}");

            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                os.Dal.MetaSet(EdgeStore.SelectedVersionKey, Older);   // setup: the stored stamp differs, so this export restamps
            int failCode;
            using (new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.None))   // the catalog is held open: publication must fail
                failCode = ExportCommand.Run(new ExportOptions { StorePath = store, OutPath = outPath });
            var after = State(store);
            var rec = new StoreResultFile();
            bool read = StoreResult.TryRead(StoreResult.PathFor(store), out rec);
            assert(failCode != 0, $"setup: the export failed at publication (exit {failCode})");
            assert(after.Stamp == Current && after.Generation == first.Generation + 1,
                $"the restamp and its advance were committed BEFORE publication and survive its failure (stamp '{after.Stamp}'; generation {first.Generation} -> {after.Generation})");
            assert(read && rec.Outcome == "failed" && !rec.Export.Performed && rec.Export.Catalog == null && rec.Export.Companion == null,
                $"the failed record claims no published file (outcome {rec.Outcome}; performed {rec.Export?.Performed}; catalog {(rec.Export?.Catalog == null ? "none" : rec.Export.Catalog.Path)}; companion {(rec.Export?.Companion == null ? "none" : rec.Export.Companion.Path)})");
            // The publish order moves the live companion ASIDE first (Publication step 1), so an interrupted
            // publish leaves NO previous companion live: a hub sees "no edges", never the old generation's beside the new store.
            // The aside copy stays as evidence and still names its own, older generation.
            var aside = compPath + Publication.CompanionAsideSuffix;
            assert(!File.Exists(compPath), "after the failed publish no companion is live (it was set aside before the catalog rename failed)");
            var stale = File.Exists(aside) ? Companion(aside) : (null, (long?)null, new List<string>());
            assert(stale.Generation == first.Generation && stale.Generation != after.Generation,
                $"the aside copy keeps its own generation ({stale.Generation?.ToString() ?? "no aside file"}), behind the store ({after.Generation}) — the existing binding would reject it");
        }
    }
}
