using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// A scan keeps up what the library's store holds: an existing store is used, and the edges, tag readings and fingerprints
    /// it holds are added to with no flag. A --no- flag skips one run, config false keeps a capture off, only --purge removes one, and the listing says
    /// for each feature whether the library holds it, whether the next scan keeps it up, and whether this computer can.
    /// </summary>
    internal static class LibraryFeaturesSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Library features: a scan keeps up what the library holds");
            TestRules(assert);
            TestRead(assert);
            TestCatalog(assert);
            TestContinue(assert);
            TestBackfill(assert);
            TestBackfillCli(assert);
            TestList(assert);
            TestJson(assert);
            TestPerFileHit(assert);
            TestPerFileSmfm(assert);
            TestReport(assert);
            TestPathsRefusesWriters(assert);
        }

        /// <summary>--paths only reports. A writing verb beside it on one command line, which a saved argument list can put there,
        /// is refused before anything runs, the config verb included, and leaves every file as it was.</summary>
        static void TestPathsRefusesWriters(Action<bool, string> assert)
        {
            assert(Program.ConfigBesidePaths(new[] { "--config", "smfm", "true", "paths" }) && Program.ConfigBesidePaths(new[] { "--paths", "--config" })
                && !Program.ConfigBesidePaths(new[] { "--config", "smfm", "true" }), "paths: --paths is found beside the config verb the way the config verb is found");

            var dir = NewDir();
            try
            {
                // A copy of this build in the fixture, with a config of its own: the install's config is never read or written.
                var bin = Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName;
                var exe = RuntimeCompatibilitySelfTest.CopyHost(bin);
                var config = Path.Combine(bin, TruedatConfig.FileName);
                assert(TruedatConfig.TrySet(config, "smfm", "false", out var setErr), "paths: the fixture's config is written (" + setErr + ")");
                var configBefore = File.ReadAllBytes(config);
                var catalog = Path.Combine(dir, Program.MoodsFileName);
                var entries = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                entries[Path.Combine(dir, "a.flac")] = Entry("a", 'a');
                Program.SaveResultsForStore(catalog, entries);
                var before = File.ReadAllBytes(catalog);
                var listing = Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
                bool Same() => File.ReadAllBytes(catalog).SequenceEqual(before)
                    && Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).SequenceEqual(listing, StringComparer.OrdinalIgnoreCase);
                bool ConfigSame() => File.Exists(config) && File.ReadAllBytes(config).SequenceEqual(configBefore);
                string moods = " --moods " + Q(catalog);
                foreach (var line in new[]
                {
                    "--paths --json" + moods + " --compact",
                    "--paths --json" + moods + " compact",                 // a bare word is dispatched as a flag is
                    "--paths --json" + moods + " --restore " + Q(catalog),
                    "--paths --json" + moods + " --snapshot",
                    "--paths --json" + moods + " --config smfm true",
                    "--paths --json" + moods + " config smfm true",
                    "--json" + moods + " --config smfm true paths",
                })
                {
                    var output = SmfmCaptureSelfTest.Child(exe, dir, line, out int exit, out _);
                    bool same = Same(), configSame = ConfigSame();
                    assert(exit == 2 && same && configSame && output.Contains("--paths only reports"),
                        $"paths: '{line.Replace(moods, "")}' is refused and changes nothing (exit {exit}, files kept {same}, config kept {configSame})");
                }
                // A value is not a verb: a catalog named compact is the catalog, and the listing runs.
                File.Copy(catalog, Path.Combine(dir, "compact"));
                listing = Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
                var asValue = SmfmCaptureSelfTest.Child(exe, dir, "--paths --json --moods compact", out int valueExit, out _);
                assert(valueExit == 0 && !asValue.Contains("--paths only reports") && Same() && ConfigSame(),
                    $"paths: a catalog named compact is read as the catalog, not as --compact (exit {valueExit})");
                // A saved post-scan fixup is a setting, not a verb beside the listing, which never scans; typed, it is still refused.
                assert(TruedatConfig.TrySet(config, "fixup-after-scan", "true", out var fixErr), "paths: the fixture's config saves fixup-after-scan (" + fixErr + ")");
                configBefore = File.ReadAllBytes(config);
                var saved = SmfmCaptureSelfTest.Child(exe, dir, "--paths --json" + moods, out int savedExit, out _);
                assert(savedExit == 0 && !saved.Contains("--paths only reports") && saved.Contains("\"features\"") && Same() && ConfigSame(),
                    $"paths: a saved fixup-after-scan does not stop the listing, and nothing changes (exit {savedExit}, files kept {Same()}, config kept {ConfigSame()})");
                var typed = SmfmCaptureSelfTest.Child(exe, dir, "--paths --json" + moods + " --fixup-after-scan", out int typedExit, out _);
                assert(typedExit == 2 && typed.Contains("--paths only reports") && Same() && ConfigSame(),
                    $"paths: a typed --fixup-after-scan beside it is still refused (exit {typedExit})");
            }
            catch (Exception ex) { assert(false, "paths: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }

            static string Q(string v) => "\"" + v + "\"";
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "features-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        static TrackEntry Entry(string name, char hash) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = name, Bpm = 120, Hpcp12 = new double[12], Loudness = -14.2 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(hash, 64),
        };

        /// <summary>A store with the analysis of two tracks and nothing else.</summary>
        static string SeedBare(string dir)
        {
            var store = Path.Combine(dir, "truedat.db");
            var entries = new Dictionary<string, TrackEntry>(PathComparer.Instance)
            {
                [@"D:\music\a.flac"] = Entry("a", 'a'),
                [@"D:\music\b.flac"] = Entry("b", 'b'),
            };
            ImportCommand.ExecuteEntries(store, entries, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
            return store;
        }

        static void AddTags(string store)
        {
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = os.Db.BeginTransaction();
            var locations = new List<long>();
            using (var st = os.Db.Prepare("SELECT id FROM track_location ORDER BY id;"))
                while (st.Step()) locations.Add(long.Parse(st.GetString(0) ?? "0"));
            foreach (var loc in locations)
                TagFactStore.Write(os.Dal, loc, new List<TagFacts.Fact> { new TagFacts.Fact { Name = "artist", Value = "A", Source = "TPE1" } }, DateTime.UtcNow.ToString("o"));
            os.Db.Exec("UPDATE track_copy SET tags_read_utc = '2026-01-01T00:00:00Z';");
            tx.Complete();
        }

        static void AddFingerprint(string store)
        {
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = os.Db.BeginTransaction();
            os.Dal.EnsureProducer("fpcalc", "1.6.0;len120", "analysis", needsAudio: true);
            long run = os.Dal.InsertRun("fpcalc", "1.6.0;len120", null, null, null, null, DateTime.UtcNow.ToString("o"), null,
                Environment.MachineName, VersionInfo.Display, "ok", null, null, null, "fixture");
            ChromaprintStore.Write(os.Dal, new string('a', 64), "content_hash:audio-stream-sha256", run,
                new Fpcalc.Result { Fingerprint = new string('Q', 3000), DurationSec = 271.4, ProducerVersion = "1.6.0;len120" });
            tx.Complete();
        }

        static void AddEdges(string store, string dir)
        {
            var fold = global::Truedat.Edges.EdgeSelfTest.SyntheticFold(dir, 240, true);
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = os.Db.BeginTransaction();
            os.Dal.EnsureProducer("edges", fold.ProducerVersion, "analysis", needsAudio: true);
            long run = os.Dal.InsertRun("edges", fold.ProducerVersion, null, null, null, null, DateTime.UtcNow.ToString("o"), null,
                Environment.MachineName, VersionInfo.Display, "ok", null, null, null, "fixture");
            global::Truedat.Edges.EdgeStore.Write(os.Dal, new string('a', 64), "content_hash:audio-stream-sha256", run, fold, true);
            tx.Complete();
        }

        static string Show(LibraryFeatures.Held h) => $"store {h.Store}, edges {h.Edges}, tags {h.Tags}, fingerprints {h.Fingerprints}";

        static void TestRules(Action<bool, string> assert)
        {
            assert(LibraryFeatures.Keeps(asked: false, held: true, skippedThisRun: false, configOff: false), "features: a capture the library holds is kept up with no flag");
            assert(LibraryFeatures.Keeps(asked: true, held: false, skippedThisRun: false, configOff: false), "features: a flag turns a capture on for a library that holds none");
            assert(!LibraryFeatures.Keeps(asked: false, held: false, skippedThisRun: false, configOff: false), "features: a capture nobody asked for and the library does not hold stays off");
            assert(!LibraryFeatures.Keeps(asked: true, held: true, skippedThisRun: true, configOff: false), "features: the --no- flag skips a capture for one run, held or asked");
            assert(!LibraryFeatures.Keeps(asked: false, held: true, skippedThisRun: false, configOff: true), "features: false in the config keeps a capture off for a library that holds it");
            assert(LibraryFeatures.Keeps(asked: true, held: true, skippedThisRun: false, configOff: true), "features: a typed flag turns a capture on over false in the config");

            assert(LibraryFeatures.KeepsEdges(storeInUse: true, skippedThisRun: false, configOff: false), "features: a store in use gets edges by default");
            assert(!LibraryFeatures.KeepsEdges(storeInUse: true, skippedThisRun: false, configOff: true), "features: config edges false keeps edges off for a store in use");
            assert(!LibraryFeatures.KeepsEdges(storeInUse: true, skippedThisRun: true, configOff: false), "features: --no-edges skips edges for one run");
            assert(!LibraryFeatures.KeepsEdges(storeInUse: false, skippedThisRun: false, configOff: false), "features: no store in use means no edges");
        }

        static string? Config(string key) => Program._configValues.TryGetValue(key, out var v) ? v : null;

        static void SetConfig(string key, string? value)
        {
            if (value == null) Program._configValues.Remove(key); else Program._configValues[key] = value;
        }

        static void Exec(string store, string sql)
        {
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            os.Db.Exec(sql);
        }

        /// <summary>A library with no store holds SMFM when its catalog does.</summary>
        static void TestCatalog(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                string without = Path.Combine(dir, "without.json"), with = Path.Combine(dir, "with.json"), edge = Path.Combine(dir, "edge.json");
                File.WriteAllText(without, "{\"tracks\":{\"a\":{\"bpm\":120,\"smfm\":\"no\"}}}");
                File.WriteAllText(with, "{\"tracks\":{\"a\":{\"bpm\":120,\"smfmScores\":[1,2]}}}");
                // The key lies across the end of the first block read.
                File.WriteAllText(edge, new string(' ', LibraryFeatures.CatalogReadBlock - 5) + "\"smfmScores\":[1]");
                assert(!LibraryFeatures.CatalogHoldsSmfm(without), "features catalog: a catalog with no SMFM values holds none");
                assert(LibraryFeatures.CatalogHoldsSmfm(with), "features catalog: a catalog with SMFM values holds SMFM");
                assert(LibraryFeatures.CatalogHoldsSmfm(edge), "features catalog: values written across two reads of the file are still found");
                assert(!LibraryFeatures.CatalogHoldsSmfm(Path.Combine(dir, "absent.json")) && !LibraryFeatures.CatalogHoldsSmfm(null), "features catalog: no catalog holds none");
                string split = Path.Combine(dir, "split.json");
                File.WriteAllText(split + ".1", "{\"tracks\":{\"a\":{\"bpm\":120}}}");
                File.WriteAllText(split + ".2", "{\"tracks\":{\"b\":{\"smfmScores\":[3]}}}");
                assert(LibraryFeatures.CatalogHoldsSmfm(split), "features catalog: a catalog kept in numbered parts is read part by part");
            }
            catch (Exception ex) { assert(false, "features catalog: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestRead(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var none = LibraryFeatures.Read(Path.Combine(dir, "truedat.db"));
                assert(!none.Store && !none.Edges && !none.Tags && !none.Fingerprints, "features read: no store file holds nothing (" + Show(none) + ")");
                var nul = LibraryFeatures.Read(null);
                assert(!nul.Store, "features read: no store path holds nothing");

                var store = SeedBare(dir);
                var bare = LibraryFeatures.Read(store);
                assert(bare.Store && !bare.Edges && !bare.Tags && !bare.Fingerprints, "features read: a store with only the analysis holds the store and no capture (" + Show(bare) + ")");

                assert(!bare.Smfm, "features read: a store with no SMFM values and no SMFM blocks holds none");
                Exec(store, "UPDATE track_copy SET smfmScores = x'0100000002000000' WHERE location_id = (SELECT min(location_id) FROM track_copy);");
                assert(LibraryFeatures.Read(store).Smfm, "features read: SMFM values in the store are seen");
                Exec(store, "UPDATE track_copy SET smfmScores = NULL;");
                assert(!LibraryFeatures.Read(store).Smfm, "features read: SMFM values that were removed are no longer held");
                Exec(store, "INSERT INTO smfm_copy (location_id, carrier, bytes, read_utc) SELECT min(id), 'flac', 4, '2026-01-01T00:00:00Z' FROM track_location;");
                assert(LibraryFeatures.Read(store).Smfm, "features read: SMFM blocks in the store are seen");
                Exec(store, "DELETE FROM smfm_copy;");
                assert(!LibraryFeatures.Read(store).Smfm, "features read: SMFM blocks that were removed are no longer held");

                AddTags(store);
                var t = LibraryFeatures.Read(store);
                assert(t.Tags && !t.Edges && !t.Fingerprints, "features read: tag readings are seen (" + Show(t) + ")");
                AddFingerprint(store);
                var f = LibraryFeatures.Read(store);
                assert(f.Tags && f.Fingerprints && !f.Edges, "features read: fingerprints are seen (" + Show(f) + ")");
                AddEdges(store, dir);
                var e = LibraryFeatures.Read(store);
                assert(e.Store && e.Tags && e.Fingerprints && e.Edges, "features read: edges are seen (" + Show(e) + ")");

                // Purge is the only lasting off: each capture stops being held when it is purged, and only that one.
                assert(Program.RunPurge(store, "tags", dryRun: false) == 0, "features read: the tag purge ran");
                var p1 = LibraryFeatures.Read(store);
                assert(!p1.Tags && p1.Fingerprints && p1.Edges, "features read: purged tags are no longer held, the rest is (" + Show(p1) + ")");
                assert(Program.RunPurge(store, "chromaprint", dryRun: false) == 0, "features read: the fingerprint purge ran");
                var p2 = LibraryFeatures.Read(store);
                assert(!p2.Tags && !p2.Fingerprints && p2.Edges, "features read: purged fingerprints are no longer held (" + Show(p2) + ")");
                assert(Program.RunPurge(store, "edges", dryRun: false) == 0, "features read: the edges purge ran");
                var p3 = LibraryFeatures.Read(store);
                assert(p3.Store && !p3.Tags && !p3.Fingerprints && !p3.Edges, "features read: purged edges are no longer held, the store still is (" + Show(p3) + ")");
            }
            catch (Exception ex) { assert(false, "features read: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The scan's own step: what the store holds comes on for the run, and a --no- flag keeps it off.</summary>
        static void TestContinue(Action<bool, string> assert)
        {
            var dir = NewDir();
            bool tags = Program._tagCaptureOn, tagsNo = Program._tagCaptureRefused, fp = Program._chromaprintOn, fpNo = Program._chromaprintRefused;
            bool edges = Program._stageOpts.Edges, edgesSoft = Program._edgesFromConfig, noEdges = Program._noEdgesTyped;
            bool noSmfm = Program._noSmfm, smfmExcluded = Program._smfmExcluded;
            string? configTags = Config("tag-capture"), configFp = Config("chromaprint");
            void Reset(bool noTags = false, bool noFp = false, bool noEdge = false, bool excludeSmfm = false, bool configTagsOff = false, bool configFpOff = false)
            {
                SetConfig("tag-capture", configTagsOff ? "false" : null); SetConfig("chromaprint", configFpOff ? "false" : null);
                Program._noSmfm = true; Program._smfmExcluded = excludeSmfm;
                Program._tagCaptureOn = false; Program._tagCaptureRefused = noTags;
                Program._chromaprintOn = false; Program._chromaprintRefused = noFp;
                Program._stageOpts.Edges = false; Program._edgesFromConfig = false; Program._noEdgesTyped = noEdge;
            }
            try
            {
                var store = SeedBare(dir);
                Reset();
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: true);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && !Program._stageOpts.Edges,
                    "features scan: a store that holds no capture turns none on (config edges false)");
                Reset();
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false);
                assert(Program._stageOpts.Edges && Program._edgesFromConfig && !Program._tagCaptureOn && !Program._chromaprintOn,
                    "features scan: edges ride a store that is in use, asked softly");

                AddTags(store); AddFingerprint(store); AddEdges(store, dir);
                Reset();
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: true);
                assert(Program._tagCaptureOn, "features scan: a store that holds tag readings has tags read with no flag");
                assert(Program._chromaprintOn, "features scan: a store that holds fingerprints has them computed with no flag");
                assert(!Program._stageOpts.Edges, "features scan: config edges false keeps edges off for a store that holds edges");
                Reset();
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false);
                assert(Program._stageOpts.Edges && Program._edgesFromConfig, "features scan: a store that holds edges gets edges with no flag, asked softly");
                Reset(configTagsOff: true, configFpOff: true);
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && Program._stageOpts.Edges,
                    "features scan: false in the config keeps held tag readings and fingerprints off, and nothing else");
                Reset(configTagsOff: true);
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false);
                assert(!Program._tagCaptureOn && Program._chromaprintOn, "features scan: config tag-capture false turns off tag reading only");
                Reset(configTagsOff: true, configFpOff: true);
                Program._tagCaptureOn = true; Program._chromaprintOn = true; Program._stageOpts.Edges = true;
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: true);
                assert(Program._tagCaptureOn && Program._chromaprintOn && Program._stageOpts.Edges, "features scan: a capture its flag turned on stays on over false in the config");

                Reset(noTags: true, noFp: true, noEdge: true);
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && !Program._stageOpts.Edges,
                    "features scan: --no-tag-capture, --no-chromaprint and --no-edges each skip one run");

                // SMFM: the store decides when one is in use, the catalog when there is none, and --no-smfm wins.
                string smfmCatalog = Path.Combine(dir, "with.json"), plainCatalog = Path.Combine(dir, "without.json");
                File.WriteAllText(smfmCatalog, "{\"tracks\":{\"a\":{\"smfmScores\":[1,2]}}}");
                File.WriteAllText(plainCatalog, "{\"tracks\":{\"a\":{\"bpm\":120}}}");
                Reset();
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false, smfmCatalog);
                assert(Program._noSmfm, "features scan: with a store in use that holds no SMFM, SMFM stays off whatever a catalog file says");
                // Asked for (--smfm or the config) on a library that holds none: unchanged files are read for it too.
                Reset(); Program._noSmfm = false; Program._refreshSmfm = false;
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false, plainCatalog);
                bool readsEveryHitWhenNone = Program._refreshSmfm;
                Exec(store, "UPDATE track_copy SET smfmScores = x'0100000002000000' WHERE location_id = (SELECT min(location_id) FROM track_copy);");
                Reset(); Program._noSmfm = false; Program._refreshSmfm = false;
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false, plainCatalog);
                bool readsEveryHitWhenHeld = Program._refreshSmfm;
                Program._refreshSmfm = false;
                assert(readsEveryHitWhenNone && !readsEveryHitWhenHeld,
                    $"features scan: --smfm reads unchanged files while the library holds no SMFM, and only new and changed ones once it holds some (none {readsEveryHitWhenNone}, held {readsEveryHitWhenHeld})");
                Reset();
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false, plainCatalog);
                assert(!Program._noSmfm, "features scan: a store that holds SMFM has SMFM read with no flag");
                Reset(excludeSmfm: true);
                Program.ContinueWhatTheLibraryHolds(store, configEdgesOff: false, plainCatalog);
                assert(Program._noSmfm, "features scan: --no-smfm keeps SMFM off for a library that holds it");
                Reset();
                Program.ContinueWhatTheLibraryHolds(null, configEdgesOff: false, smfmCatalog);
                assert(!Program._noSmfm && !Program._tagCaptureOn && !Program._stageOpts.Edges, "features scan: with no store, a catalog that holds SMFM has SMFM read, and nothing else comes on");
                Reset();
                Program.ContinueWhatTheLibraryHolds(null, configEdgesOff: false, plainCatalog);
                assert(Program._noSmfm, "features scan: with no store and no SMFM in the catalog, SMFM stays off");
                Reset(excludeSmfm: true);
                Program.ContinueWhatTheLibraryHolds(null, configEdgesOff: false, smfmCatalog);
                assert(Program._noSmfm, "features scan: --no-smfm keeps SMFM off for a catalog that holds it");

                Reset();
                Program.ContinueWhatTheLibraryHolds(Path.Combine(dir, "absent.db"), configEdgesOff: false);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && !Program._stageOpts.Edges, "features scan: no store, nothing turned on");
                Reset();
                Program.ContinueWhatTheLibraryHolds(null, configEdgesOff: false);
                assert(!Program._tagCaptureOn && !Program._stageOpts.Edges, "features scan: no store path, nothing turned on");
            }
            catch (Exception ex) { assert(false, "features scan: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                Program._tagCaptureOn = tags; Program._tagCaptureRefused = tagsNo; Program._chromaprintOn = fp; Program._chromaprintRefused = fpNo;
                Program._stageOpts.Edges = edges; Program._edgesFromConfig = edgesSoft; Program._noEdgesTyped = noEdges;
                Program._noSmfm = noSmfm; Program._smfmExcluded = smfmExcluded;
                SetConfig("tag-capture", configTags); SetConfig("chromaprint", configFp);
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>A backfill follows the same on and off as a scan, for the captures it can make.</summary>
        static void TestBackfill(Action<bool, string> assert)
        {
            var dir = NewDir();
            bool tags = Program._tagCaptureOn, tagsNo = Program._tagCaptureRefused, fp = Program._chromaprintOn, fpNo = Program._chromaprintRefused;
            bool edges = Program._stageOpts.Edges, edgesSoft = Program._edgesFromConfig;
            bool noSmfm = Program._noSmfm, smfmExcluded = Program._smfmExcluded;
            string? configTags = Config("tag-capture"), configFp = Config("chromaprint");
            void Reset(bool noTags = false, bool noFp = false, bool excludeSmfm = false, bool configTagsOff = false, bool configFpOff = false)
            {
                SetConfig("tag-capture", configTagsOff ? "false" : null); SetConfig("chromaprint", configFpOff ? "false" : null);
                Program._noSmfm = true; Program._smfmExcluded = excludeSmfm;
                Program._tagCaptureOn = false; Program._tagCaptureRefused = noTags;
                Program._chromaprintOn = false; Program._chromaprintRefused = noFp;
                Program._stageOpts.Edges = false; Program._edgesFromConfig = false;
            }
            try
            {
                var store = SeedBare(dir);
                Reset();
                Program.ContinueForBackfill(store);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && Program._noSmfm,
                    "features backfill: a capture the store does not hold is off, and the backfill passes it over");

                AddTags(store); AddFingerprint(store); AddEdges(store, dir);
                Exec(store, "UPDATE track_copy SET smfmScores = x'0100000002000000' WHERE location_id = (SELECT min(location_id) FROM track_copy);");
                Reset();
                Program.ContinueForBackfill(store);
                assert(Program._tagCaptureOn, "features backfill: a store that holds tag readings has tags read with no flag");
                assert(Program._chromaprintOn, "features backfill: a store that holds fingerprints has the missing ones computed with no flag");
                assert(!Program._noSmfm, "features backfill: a store that holds SMFM has SMFM read with no flag");
                assert(!Program._stageOpts.Edges && !Program._edgesFromConfig, "features backfill: edges are not turned on, because a backfill makes none");

                Reset(noTags: true, noFp: true);
                Program.ContinueForBackfill(store);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn, "features backfill: --no-tag-capture and --no-chromaprint each skip one run");
                Reset(excludeSmfm: true);
                Program.ContinueForBackfill(store);
                assert(Program._noSmfm && Program._tagCaptureOn, "features backfill: --no-smfm, or the config key no-smfm, keeps SMFM off for a store that holds it, and nothing else");
                Reset(configTagsOff: true, configFpOff: true);
                Program.ContinueForBackfill(store);
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && !Program._noSmfm,
                    "features backfill: false in the config keeps held tag readings and fingerprints off, and nothing else");
                Reset(configFpOff: true);
                Program.ContinueForBackfill(store);
                assert(Program._tagCaptureOn && !Program._chromaprintOn, "features backfill: config chromaprint false turns off fingerprints only");

                Reset();
                Program.ContinueForBackfill(null);
                Program.ContinueForBackfill(Path.Combine(dir, "absent.db"));
                assert(!Program._tagCaptureOn && !Program._chromaprintOn && Program._noSmfm, "features backfill: with no store, nothing is turned on");
            }
            catch (Exception ex) { assert(false, "features backfill: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                Program._tagCaptureOn = tags; Program._tagCaptureRefused = tagsNo; Program._chromaprintOn = fp; Program._chromaprintRefused = fpNo;
                Program._stageOpts.Edges = edges; Program._edgesFromConfig = edgesSoft;
                Program._noSmfm = noSmfm; Program._smfmExcluded = smfmExcluded;
                SetConfig("tag-capture", configTags); SetConfig("chromaprint", configFp);
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>Through the real command line: a backfill of a library whose store holds tag readings, SMFM and fingerprints
        /// reads them with no flag, reads none for a store that holds none, and each --no- flag skips its capture.</summary>
        static void TestBackfillCli(Action<bool, string> assert)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")) || !File.Exists(ffmpeg))
            {
                Console.WriteLine("  NOT RUN  features backfill through the command line: needs essentia_streaming_extractor_music.exe and ffmpeg.exe beside the test binary");
                return;
            }
            bool fpcalc = File.Exists(Path.Combine(exeDir, Fpcalc.ExeName));
            var root = NewDir();
            bool keep = false;
            try
            {
                var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
                var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
                var catalog = Path.Combine(root, "mbxmoods.json"); var store = Path.Combine(root, "truedat.db");
                var tone = Path.Combine(music, "tone.flac");
                string Q(string v) => "\"" + v + "\"";
                void Flac(string name, int hz, string artist)
                    => SmfmCaptureSelfTest.Child(ffmpeg, music, $"-v error -f lavfi -i sine=frequency={hz}:duration=25 -ac 2 -ar 44100 -metadata artist={artist} -y {name}", out _, out _);
                // The same audio each time, with this step's artist and SMFM block, and the file's time as it first was.
                DateTime? stamp = null;
                void Tone(string artist, byte[]? smfm)
                {
                    Flac("tone.flac", 440, artist);
                    if (smfm != null) File.WriteAllBytes(tone, SmfmCaptureSelfTest.WithSmfm(File.ReadAllBytes(tone), smfm));
                    if (stamp == null) stamp = File.GetLastWriteTimeUtc(tone); else File.SetLastWriteTimeUtc(tone, stamp.Value);
                }
                var said = new List<string>();
                string common = "--no-config --moods " + Q(catalog) + " --store " + Q(store) + " --stage-dir " + Q(stage) + " -p 1 ";
                int Run(string args) { said.Add("> " + args + "\n" + SmfmCaptureSelfTest.Child(exe, root, common + args, out int code, out _)); return code; }
                string One(string sql) { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar(sql) ?? ""; }
                bool Has(string artist) => One($"SELECT count(*) FROM tag_fact WHERE name = 'artist' AND value = '{artist}';") != "0";
                string Smfm() => One("SELECT coalesce(max(bytes), 0) FROM smfm_copy;");
                string Prints() => One($"SELECT count(*) FROM value WHERE producer_key = '{ChromaprintStore.ProducerKey}';");
                void Check(bool ok, string what)
                {
                    if (!ok && !keep) { keep = true; File.WriteAllText(Path.Combine(root, "runs.log"), string.Join("\n", said)); }
                    assert(ok, "features backfill cli: " + what + (ok ? "" : "  [fixture kept: " + root + "]"));
                }
                byte[] a = SmfmCaptureSelfTest.Payload(), b = SmfmCaptureSelfTest.Payload(tail: new byte[] { 2, 2 }), c = SmfmCaptureSelfTest.Payload(tail: new byte[] { 3, 3, 3 });
                string scan = "--folder " + Q(music), backfill = "--verify --backfill";

                Tone("Zero", null);
                int scanned = Run(scan);
                Tone("One", a);
                int none = Run(backfill);
                Check(scanned == 0 && none == 0 && One("SELECT count(*) FROM tag_fact;") == "0" && Smfm() == "0" && Prints() == "0",
                    $"a backfill of a library whose store holds no capture reads none (exits {scanned}/{none}, tag facts {One("SELECT count(*) FROM tag_fact;")}, smfm {Smfm()}, fingerprints {Prints()})");

                Flac("b.flac", 660, "Bee");
                int asked = Run(scan + " --tag-capture --smfm --refresh-smfm" + (fpcalc ? " --chromaprint" : ""));
                Check(asked == 0 && Has("One") && Has("Bee") && Smfm() == a.Length.ToString() && (!fpcalc || Prints() != "0"),
                    $"a scan asked for the captures fills the store (exit {asked}, One {Has("One")}, Bee {Has("Bee")}, smfm {Smfm()} of {a.Length}, fingerprints {Prints()})");
                Flac("c.flac", 880, "Cee");
                int skipped = Run(scan + " --no-chromaprint");
                string before = Prints();

                Tone("Two", b);
                int kept = Run(backfill);
                Check(skipped == 0 && kept == 0 && Has("Two") && !Has("One"),
                    $"a backfill reads the tags with no flag when the store holds tag readings (exits {skipped}/{kept}, Two {Has("Two")}, One {Has("One")})");
                Check(Smfm() == b.Length.ToString(), $"a backfill reads SMFM with no flag when the store holds SMFM ({Smfm()} of {b.Length})");
                if (fpcalc) Check(Prints() == "3", $"a backfill computes the fingerprints the store lacks with no flag when it holds some ({before} before, {Prints()} after, 3 files)");
                else Console.WriteLine("  NOT RUN  features backfill cli: fingerprints need " + Fpcalc.ExeName + " beside the test binary");

                Tone("Three", c);
                int off = Run(backfill + " --no-tag-capture --no-smfm --no-chromaprint");
                Check(off == 0 && Has("Two") && !Has("Three") && Smfm() == b.Length.ToString(),
                    $"--no-tag-capture and --no-smfm each keep a backfill from reading theirs (exit {off}, Two {Has("Two")}, Three {Has("Three")}, smfm {Smfm()} of {b.Length})");

                // A file under 5 seconds gets no fingerprint and is not counted; a damaged one is named with the reason.
                if (!fpcalc) return;
                SmfmCaptureSelfTest.Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=520:duration=4 -ac 2 -ar 44100 -y short.flac", out _, out _);
                SmfmCaptureSelfTest.Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=600:duration=60 -ac 2 -ar 44100 -b:a 128k -y hit.mp3", out _, out _);
                var bad = Path.Combine(music, "hit.mp3"); var bytes = File.ReadAllBytes(bad); var noise = new byte[6000]; new Random(1).NextBytes(noise);
                Array.Copy(noise, 0, bytes, bytes.Length / 2, noise.Length); File.WriteAllBytes(bad, bytes);
                before = Prints();
                int more = Run(scan + " --chromaprint"); string tracks = One("SELECT count(*) FROM track_content;");
                Check(more == 0 && tracks == "5" && Prints() == before, $"a scan makes no fingerprint for a file under 5 seconds or a damaged one, and still analyzes both (exit {more}, {tracks} tracks, {before} before, {Prints()} after)");
                int filled = Run(backfill); var list = Path.Combine(root, "mbxmoods-no-fingerprint.csv");
                string listed = File.Exists(list) ? File.ReadAllText(list) : "no list";
                Check(filled == 0 && Prints() == before && listed.Contains("hit.mp3") && listed.Contains("bad data at 0:") && !listed.Contains("short.flac"),
                    $"a backfill lists the damaged file with the reason, and not the short one (exit {filled}, {Prints()} fingerprints) {listed}");
                Check(said[said.Count - 1].Contains("1 file(s) still have none") && said[said.Count - 1].Contains(list), "and its count leaves the short one out and names the list");
                SmfmCaptureSelfTest.Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=600:duration=60 -ac 2 -ar 44100 -b:a 128k -y hit.mp3", out _, out _);
                File.SetLastWriteTimeUtc(bad, DateTime.UtcNow.AddMinutes(5));
                // The same size and beginning as the damaged one: a scan takes it as unchanged until --verify has read it all.
                string Audio() => One("SELECT c.audioStreamSha256 FROM track_content c JOIN track_location l ON l.entity_id = c.entity_id WHERE l.display_path LIKE '%hit.mp3' AND l.state = 'present';");
                string damaged = Audio(); long size = new FileInfo(bad).Length;
                Run(scan); string trusted = Audio();
                int found = Run(backfill), again = Run(scan); string fresh = Audio();
                Check(size == bytes.Length && trusted == damaged && found == Program.VerifyFoundExit && again == 0 && fresh != damaged,
                    $"a scan analyzes again a file --verify found changed (size {size} of {bytes.Length}, exits {found}/{again}, {damaged} then {fresh})");
                Run(scan);
                Check(said[said.Count - 1].Contains("[CACHED] hit.mp3"), "and once only");
                Run(backfill);
                Check(!File.Exists(list) && int.Parse(Prints()) == int.Parse(before) + 1, $"once the file is replaced it gets one and the list goes ({Prints()} fingerprints)");
            }
            catch (Exception ex) { keep = true; assert(false, "features backfill cli: threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }
        }

        static LibraryFeatures.Feature? Find(List<LibraryFeatures.Feature> l, string key) => l.FirstOrDefault(f => f.Key == key);
        static string Line(LibraryFeatures.Feature? f) => f == null ? "missing" : $"held {(f.Held == null ? "null" : f.Held.ToString())}, enabled {f.Enabled}, why {f.Why}, possible {f.Possible}";

        static void TestList(Action<bool, string> assert)
        {
            var none = LibraryFeatures.List(new LibraryFeatures.Inputs());
            assert(string.Join(",", none.Select(f => f.Key)) == "store,edges,tag-capture,chromaprint,smfm", "features list: the five features, in order (" + string.Join(",", none.Select(f => f.Key)) + ")");
            assert(Find(none, "smfm") is LibraryFeatures.Feature m0 && m0.Held == false && !m0.Enabled && m0.Why == "off" && m0.Possible && m0.TurnOn == "--smfm" && m0.TurnOff == "--no-smfm",
                "features list: SMFM a library does not hold is off, possible, and names its flag and its override (" + Line(Find(none, "smfm")) + ")");
            var smfmCatalog = LibraryFeatures.List(new LibraryFeatures.Inputs { CatalogSmfm = true });
            assert(Find(smfmCatalog, "smfm") is LibraryFeatures.Feature m1 && m1.Held == true && m1.Enabled && m1.Why == "library",
                "features list: with no store, SMFM the catalog holds is kept up (" + Line(Find(smfmCatalog, "smfm")) + ")");
            var smfmStore = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true, Smfm = true } });
            assert(Find(smfmStore, "smfm") is LibraryFeatures.Feature m2 && m2.Held == true && m2.Enabled && m2.Why == "library",
                "features list: SMFM the store holds is kept up (" + Line(Find(smfmStore, "smfm")) + ")");
            var smfmStoreOnly = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true }, CatalogSmfm = true });
            assert(Find(smfmStoreOnly, "smfm") is LibraryFeatures.Feature m3 && m3.Held == false && !m3.Enabled,
                "features list: with a store in use the store decides, not a catalog file (" + Line(Find(smfmStoreOnly, "smfm")) + ")");
            var smfmSkipped = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true, Smfm = true }, SmfmAsked = true, NoSmfm = true });
            assert(Find(smfmSkipped, "smfm") is LibraryFeatures.Feature m4 && m4.Held == true && !m4.Enabled && m4.Why == "skipped",
                "features list: --no-smfm wins over held and asked (" + Line(Find(smfmSkipped, "smfm")) + ")");
            var smfmAsked = LibraryFeatures.List(new LibraryFeatures.Inputs { SmfmAsked = true });
            assert(Find(smfmAsked, "smfm") is LibraryFeatures.Feature m5 && m5.Held == false && m5.Enabled && m5.Why == "asked",
                "features list: --smfm turns SMFM on for a library that holds none, store or not (" + Line(Find(smfmAsked, "smfm")) + ")");
            var s = Find(none, "store"); var e = Find(none, "edges"); var t = Find(none, "tag-capture"); var c = Find(none, "chromaprint");
            assert(s != null && s.Held == false && !s.Enabled && s.Why == "off" && s.Possible && s.TurnOn == "--store" && s.TurnOff == null,
                "features list: a library with no store and nothing asked: the store is off and possible (" + Line(s) + ")");
            assert(e != null && e.Held == null && !e.Enabled && e.Why == "needs-store" && t != null && t.Held == null && !t.Enabled && t.Why == "needs-store"
                && c != null && c.Held == null && !c.Enabled && c.Why == "needs-store",
                "features list: with no store the captures are not held and need the store (" + Line(e) + " / " + Line(t) + " / " + Line(c) + ")");
            assert(e != null && e.TurnOff == "--purge edges" && t != null && t.TurnOn == "--tag-capture" && t.TurnOff == "--purge tags"
                && c != null && c.TurnOn == "--chromaprint" && c.TurnOff == "--purge chromaprint", "features list: each capture names the flag that turns it on and the purge that removes it");

            var held = LibraryFeatures.List(new LibraryFeatures.Inputs
            {
                Held = new LibraryFeatures.Held { Store = true, Edges = true, Tags = true, Fingerprints = false },
                EdgesConfigOff = true, FingerprintToolMissing = "fpcalc.exe was not found.",
            });
            s = Find(held, "store"); e = Find(held, "edges"); t = Find(held, "tag-capture"); c = Find(held, "chromaprint");
            assert(s != null && s.Held == true && s.Enabled && s.Why == "library", "features list: a store that is there is used (" + Line(s) + ")");
            assert(e != null && e.Held == true && !e.Enabled && e.Why == "off", "features list: config edges false keeps held edges off (" + Line(e) + ")");
            assert(t != null && t.Held == true && t.Enabled && t.Why == "library", "features list: held tag readings are kept up with no flag (" + Line(t) + ")");
            assert(c != null && c.Held == false && !c.Enabled && c.Why == "off" && !c.Possible && c.WhyNot == "fpcalc.exe was not found.",
                "features list: fingerprints not held and not asked are off, and not possible without the tool (" + Line(c) + ")");

            var asked = LibraryFeatures.List(new LibraryFeatures.Inputs
            {
                Held = new LibraryFeatures.Held { Store = true, Tags = true }, TagsAsked = true, NoTags = true, FingerprintsAsked = true, EdgesConfigOff = true,
            });
            assert(Find(asked, "tag-capture") is LibraryFeatures.Feature at && !at.Enabled && at.Why == "skipped" && at.Held == true,
                "features list: --no-tag-capture shows as skipped, and the data is still held (" + Line(Find(asked, "tag-capture")) + ")");
            assert(Find(asked, "chromaprint") is LibraryFeatures.Feature ac && ac.Enabled && ac.Why == "asked", "features list: an asked capture is on (" + Line(Find(asked, "chromaprint")) + ")");
            assert(Find(asked, "edges") is LibraryFeatures.Feature ae && !ae.Enabled && ae.Why == "off" && ae.Held == false,
                "features list: a store with no edges and config edges false has edges off (" + Line(Find(asked, "edges")) + ")");

            var configOff = LibraryFeatures.List(new LibraryFeatures.Inputs
            {
                Held = new LibraryFeatures.Held { Store = true, Edges = true, Tags = true, Fingerprints = true },
                TagsConfigOff = true, FingerprintsConfigOff = true, FingerprintsAsked = true,
            });
            assert(Find(configOff, "tag-capture") is LibraryFeatures.Feature ot && ot.Held == true && !ot.Enabled && ot.Why == "off" && ot.TurnOn == "--tag-capture",
                "features list: config tag-capture false keeps held tag readings off (" + Line(Find(configOff, "tag-capture")) + ")");
            assert(Find(configOff, "chromaprint") is LibraryFeatures.Feature oc && oc.Held == true && oc.Enabled && oc.Why == "library",
                "features list: a typed flag keeps a held capture on over false in the config (" + Line(Find(configOff, "chromaprint")) + ")");
            assert(Find(configOff, "edges") is LibraryFeatures.Feature oe && oe.Held == true && oe.Enabled && oe.Why == "library",
                "features list: turning one capture off in the config leaves the others on (" + Line(Find(configOff, "edges")) + ")");
            var configOffFp = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true, Fingerprints = true }, FingerprintsConfigOff = true });
            assert(Find(configOffFp, "chromaprint") is LibraryFeatures.Feature of && of.Held == true && !of.Enabled && of.Why == "off",
                "features list: config chromaprint false keeps held fingerprints off (" + Line(Find(configOffFp, "chromaprint")) + ")");

            var fresh = LibraryFeatures.List(new LibraryFeatures.Inputs { StoreAsked = true, TagsAsked = true });
            assert(Find(fresh, "store") is LibraryFeatures.Feature fs && fs.Enabled && fs.Why == "asked" && fs.Held == false, "features list: an asked store on a library with none is on (" + Line(Find(fresh, "store")) + ")");
            assert(Find(fresh, "edges") is LibraryFeatures.Feature fe && fe.Enabled && fe.Why == "default", "features list: edges come with a new store by default (" + Line(Find(fresh, "edges")) + ")");
            assert(Find(fresh, "tag-capture") is LibraryFeatures.Feature ft && ft.Enabled && ft.Why == "asked", "features list: tags asked with a new store are on (" + Line(Find(fresh, "tag-capture")) + ")");

            // A typed --edges, or the install's config asking for edges, is part of the answer like any other flag.
            var edgesAsked = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true }, EdgesConfigOff = true, EdgesAsked = true });
            assert(Find(edgesAsked, "edges") is LibraryFeatures.Feature ea && ea.Enabled && ea.Why == "asked" && ea.Held == false,
                "features list: --edges turns edges on for a store that holds none, over config edges false (" + Line(Find(edgesAsked, "edges")) + ")");
            var edgesAskedSkipped = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true }, EdgesAsked = true, NoEdges = true });
            assert(Find(edgesAskedSkipped, "edges") is LibraryFeatures.Feature es && !es.Enabled && es.Why == "skipped",
                "features list: --no-edges wins over --edges (" + Line(Find(edgesAskedSkipped, "edges")) + ")");
            var edgesAskedNoStore = LibraryFeatures.List(new LibraryFeatures.Inputs { EdgesAsked = true });
            assert(Find(edgesAskedNoStore, "edges") is LibraryFeatures.Feature en && !en.Enabled && en.Why == "needs-store",
                "features list: --edges with no store still needs the store (" + Line(Find(edgesAskedNoStore, "edges")) + ")");
            var edgesAskedHeld = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true, Edges = true }, EdgesAsked = true });
            assert(Find(edgesAskedHeld, "edges") is LibraryFeatures.Feature eh && eh.Enabled && eh.Why == "library",
                "features list: edges the store holds are on because the library holds them, asked or not (" + Line(Find(edgesAskedHeld, "edges")) + ")");
            var edgesAskedNew = LibraryFeatures.List(new LibraryFeatures.Inputs { StoreAsked = true, EdgesAsked = true });
            assert(Find(edgesAskedNew, "edges") is LibraryFeatures.Feature ew && ew.Enabled && ew.Why == "asked",
                "features list: --edges with a new store is asked for, not the default (" + Line(Find(edgesAskedNew, "edges")) + ")");

            var skipped = LibraryFeatures.List(new LibraryFeatures.Inputs { Held = new LibraryFeatures.Held { Store = true, Edges = true }, NoStore = true });
            assert(Find(skipped, "store") is LibraryFeatures.Feature ss && !ss.Enabled && ss.Why == "skipped" && ss.Held == true
                && Find(skipped, "edges") is LibraryFeatures.Feature se && !se.Enabled && se.Why == "needs-store" && se.Held == true,
                "features list: --no-store skips the store for one run and the captures with it (" + Line(Find(skipped, "store")) + " / " + Line(Find(skipped, "edges")) + ")");

            var noSqlite = LibraryFeatures.List(new LibraryFeatures.Inputs { SqliteMissing = "SQLite is not available.", EdgesMissing = "The extractor was not found." });
            assert(noSqlite.Count == 5 && noSqlite.Where(f => f.Key != "smfm").All(f => !f.Possible && f.WhyNot == "SQLite is not available.")
                && Find(noSqlite, "smfm") is LibraryFeatures.Feature ms && ms.Possible && ms.WhyNot == null,
                "features list: without SQLite nothing that needs the store is possible, and each says why; SMFM still is");
            var noExtractor = LibraryFeatures.List(new LibraryFeatures.Inputs { EdgesMissing = "The extractor was not found." });
            assert(Find(noExtractor, "edges") is LibraryFeatures.Feature ne && !ne.Possible && ne.WhyNot == "The extractor was not found."
                && Find(noExtractor, "store") is LibraryFeatures.Feature ns && ns.Possible && ns.WhyNot == null, "features list: edges say why they are not possible; the store is");
        }

        /// <summary>A per-file scan's cache hit reads an unchanged file's tags only where the store lacks them.</summary>
        static void TestPerFileHit(Action<bool, string> assert)
        {
            var index = new Dictionary<string, DateTime>(PathComparer.Instance)
            {
                [@"D:\m\read.flac"] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                [@"D:\m\unread.flac"] = DateTime.MinValue,
            };
            Func<string, FileStat> nothingBeside = p => default(FileStat);
            assert(!Program.PerFileHitReadsTags(true, index, @"D:\m\read.flac", nothingBeside), "features per-file: an unchanged file whose tags the store has read is not read again");
            assert(Program.PerFileHitReadsTags(true, index, @"D:\m\unread.flac", nothingBeside), "features per-file: an unchanged file whose tags were never read is read");
            assert(Program.PerFileHitReadsTags(true, index, @"D:\m\new.flac", nothingBeside), "features per-file: an unchanged file the store does not hold is read");
            assert(Program.PerFileHitReadsTags(false, index, @"D:\m\read.flac", nothingBeside), "features per-file: a hit that changed the entry reads the tags");
            assert(!Program.PerFileHitReadsTags(true, null, @"D:\m\read.flac", nothingBeside), "features per-file: with no index an unchanged file is not read");
            Func<string, FileStat> lyricsNewer = p => p.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase)
                ? new FileStat { Exists = true, LastWriteTimeUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc) } : default(FileStat);
            assert(Program.PerFileHitReadsTags(true, index, @"D:\m\read.flac", lyricsNewer), "features per-file: a lyrics file written since the read has the tags read again");
        }

        /// <summary>A per-file scan's cache hit opens the file for SMFM when its tags are read or --refresh-smfm asks.</summary>
        static void TestPerFileSmfm(Action<bool, string> assert)
        {
            assert(!Program.PerFileHitReadsSmfm(tagsRead: false, refreshSmfm: false), "features per-file: an unchanged file is not opened for SMFM again");
            assert(Program.PerFileHitReadsSmfm(tagsRead: false, refreshSmfm: true), "features per-file: --refresh-smfm reads an unchanged file's SMFM");
            assert(Program.PerFileHitReadsSmfm(tagsRead: true, refreshSmfm: false), "features per-file: a hit whose tags are read has its SMFM read too");
        }

        /// <summary>The report's own step: the store is read, and each feature is one line a person can act on.</summary>
        static void TestReport(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var store = SeedBare(dir);
                AddTags(store);
                var l = Program.FeaturesFor(store, Path.Combine(dir, "mbxmoods.json"), new LibraryFeatures.Inputs { EdgesConfigOff = true });
                var s = Find(l, "store"); var t = Find(l, "tag-capture"); var c = Find(l, "chromaprint"); var e = Find(l, "edges");
                assert(s != null && s.Held == true && s.Enabled && s.Possible, "features report: the store that is there is held, on and possible (" + Line(s) + ")");
                assert(t != null && t.Held == true && t.Enabled && t.Why == "library", "features report: the tag readings in the store are seen (" + Line(t) + ")");
                assert(c != null && c.Held == false && !c.Enabled && e != null && e.Held == false && !e.Enabled, "features report: what the store does not hold and nothing asks for is off");
                File.WriteAllText(Path.Combine(dir, "with.json"), "{\"tracks\":{\"a\":{\"smfmScores\":[1,2]}}}");
                var absent = Program.FeaturesFor(Path.Combine(dir, "absent.db"), Path.Combine(dir, "with.json"), new LibraryFeatures.Inputs());
                assert(Find(absent, "store") is LibraryFeatures.Feature a && a.Held == false && !a.Enabled, "features report: a library with no store says so");
                assert(Find(absent, "smfm") is LibraryFeatures.Feature am && am.Held == true && am.Enabled && am.Why == "library",
                    "features report: with no store, the catalog's SMFM is seen (" + Line(Find(absent, "smfm")) + ")");
                assert(Find(l, "smfm") is LibraryFeatures.Feature lm && lm.Held == false && !lm.Enabled, "features report: a store with no SMFM says so");

                string line = t == null ? "" : Program.FeatureLine(t);
                assert(line.StartsWith("tag-capture  held      on   the library holds it", StringComparison.Ordinal) && line.Contains("(remove with --purge tags)"),
                    "features report: a held capture's line says held, on, why, and how to remove it: " + line);
                string off = Program.FeatureLine(new LibraryFeatures.Feature { Key = "chromaprint", Held = false, Why = "off", Possible = false, WhyNot = "fpcalc.exe was not found.", TurnOn = "--chromaprint", TurnOff = "--purge chromaprint" });
                assert(off == "chromaprint  not held  off  turn on with --chromaprint; cannot run here: fpcalc.exe was not found.", "features report: a capture that is off says how to turn it on and why it cannot run: " + off);
                string configLine = Program.FeatureLine(new LibraryFeatures.Feature { Key = "tag-capture", Held = true, Enabled = false, Why = "off", Possible = true, TurnOn = "--tag-capture", TurnOff = "--purge tags" });
                assert(configLine == "tag-capture  held      off  turned off by config tag-capture false (remove with --purge tags)", "features report: a held capture the config turns off says so: " + configLine);
                string smfmOn = Program.FeatureLine(new LibraryFeatures.Feature { Key = "smfm", Held = true, Enabled = true, Why = "library", Possible = true, TurnOn = "--smfm", TurnOff = "--no-smfm" });
                assert(smfmOn == "smfm         held      on   the library holds it (keep out with --no-smfm)", "features report: SMFM that is read names its override: " + smfmOn);
                string smfmOut = Program.FeatureLine(new LibraryFeatures.Feature { Key = "smfm", Held = true, Enabled = false, Why = "skipped", Possible = true, TurnOn = "--smfm", TurnOff = "--no-smfm" });
                assert(smfmOut == "smfm         held      off  kept out by --no-smfm", "features report: SMFM kept out says what keeps it out: " + smfmOut);
                string smfmNone = Program.FeatureLine(new LibraryFeatures.Feature { Key = "smfm", Held = false, Enabled = false, Why = "off", Possible = true, TurnOn = "--smfm", TurnOff = "--no-smfm" });
                assert(smfmNone == "smfm         not held  off  turn on with --smfm", "features report: SMFM a library holds none of says how to turn it on: " + smfmNone);
            }
            catch (Exception ex) { assert(false, "features report: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestJson(Action<bool, string> assert)
        {
            try
            {
                var json = LibraryFeatures.Json(LibraryFeatures.List(new LibraryFeatures.Inputs
                {
                    Held = new LibraryFeatures.Held { Store = true, Tags = true }, FingerprintToolMissing = "fpcalc.exe was not found beside truedat.exe.",
                }));
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                assert(root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 5, "features json: an array of the five features");
                if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 5) return;
                assert(root[4].GetProperty("key").GetString() == "smfm" && root[4].GetProperty("held").ValueKind == JsonValueKind.False && root[4].GetProperty("turnOff").GetString() == "--no-smfm",
                    "features json: SMFM is the fifth, and its held is never null");
                var names = new[] { "key", "held", "enabled", "why", "possible", "whyNot", "turnOn", "turnOff" };
                assert(root.EnumerateArray().All(f => string.Join(",", f.EnumerateObject().Select(p => p.Name)) == string.Join(",", names)),
                    "features json: every feature has the same eight fields, in order");
                var t = root[2]; var c = root[3]; var s = root[0];
                assert(t.GetProperty("key").GetString() == "tag-capture" && t.GetProperty("held").ValueKind == JsonValueKind.True && t.GetProperty("enabled").ValueKind == JsonValueKind.True
                    && t.GetProperty("why").GetString() == "library" && t.GetProperty("whyNot").ValueKind == JsonValueKind.Null && t.GetProperty("turnOff").GetString() == "--purge tags",
                    "features json: held tag readings read as held, enabled, why library");
                assert(c.GetProperty("possible").ValueKind == JsonValueKind.False && c.GetProperty("whyNot").GetString() == "fpcalc.exe was not found beside truedat.exe."
                    && c.GetProperty("held").ValueKind == JsonValueKind.False, "features json: what is not possible says why in a sentence");
                assert(s.GetProperty("turnOff").ValueKind == JsonValueKind.Null && s.GetProperty("turnOn").GetString() == "--store", "features json: the store has no purge");

                using var none = JsonDocument.Parse(LibraryFeatures.Json(LibraryFeatures.List(new LibraryFeatures.Inputs())));
                assert(none.RootElement.GetArrayLength() == 5 && none.RootElement[1].GetProperty("held").ValueKind == JsonValueKind.Null,
                    "features json: with no store a capture's held is null, not false");
            }
            catch (Exception ex) { assert(false, "features json: " + ex.GetType().Name + ": " + ex.Message); }
        }
    }
}
