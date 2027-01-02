using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// --purge &lt;capture&gt;: a capture's rows and the bookkeeping only it owns leave together, a dry run changes nothing,
    /// the analysis is not reachable by any spelling of the verb, and a purged capture can be captured again.
    /// </summary>
    internal static class PurgeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: --purge removes a capture and what only it owns");
            TestNames(assert);
            TestChromaprint(assert, dryRun: true);
            TestChromaprint(assert, dryRun: false);
            TestTags(assert);
            TestNothingStored(assert);
            TestSmfm(assert);
            TestEdges(assert);
            TestComesBack(assert);
            TestTagsReachReaders(assert);
            TestDryRunWritesNothing(assert, schema: 7);
            TestDryRunWritesNothing(assert, schema: 0);
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "purge-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        static TrackEntry Entry(string name, char hash) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = name, Bpm = 120, Hpcp12 = new double[12], Loudness = -14.2 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(hash, 64),
        };

        static string Store(string dir) => Path.Combine(dir, "truedat.db");

        static void Seed(string store)
        {
            var entries = new Dictionary<string, TrackEntry>(PathComparer.Instance)
            {
                [@"D:\music\a.flac"] = Entry("a", 'a'),
                [@"D:\music\b.flac"] = Entry("b", 'b'),
            };
            ImportCommand.ExecuteEntries(store, entries, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = os.Db.BeginTransaction();
            os.Dal.EnsureProducer("fpcalc", "1.6.0;len120", "analysis", needsAudio: true);   // a run names its producer
            long run = os.Dal.InsertRun("fpcalc", "1.6.0;len120", null, null, null, null, DateTime.UtcNow.ToString("o"), null,
                Environment.MachineName, VersionInfo.Display, "ok", null, null, null, "fixture");
            ChromaprintStore.Write(os.Dal, new string('a', 64), "content_hash:audio-stream-sha256", run,
                new Fpcalc.Result { Fingerprint = new string('Q', 3000), DurationSec = 271.4, ProducerVersion = "1.6.0;len120" });
            foreach (var loc in Locations(os))
                TagFactStore.Write(os.Dal, loc, new List<TagFacts.Fact>
                {
                    new TagFacts.Fact { Name = "artist", Value = "A", Source = "TPE1" },
                }, DateTime.UtcNow.ToString("o"));
            os.Db.Exec("UPDATE track_copy SET tags_read_utc = '2026-12-13T00:00:00Z';");
            tx.Complete();
        }

        static List<long> Locations(OpenStore os)
        {
            var r = new List<long>();
            using var st = os.Db.Prepare("SELECT id FROM track_location ORDER BY id;");
            while (st.Step()) r.Add(long.Parse(st.GetString(0) ?? "0"));
            return r;
        }

        static long Count(string store, string sql)
        {
            using var db = SqliteDb.OpenReadOnly(store);
            return long.Parse(db.ExecScalar(sql) ?? "0");
        }

        /// <summary>Every capture the map names is a capture the verb takes, and nothing the analysis owns is reachable.</summary>
        static void TestNames(Action<bool, string> assert)
        {
            var mapped = StoreSize.Map.Where(m => m.Purge != null).Select(m => m.Purge!).Distinct().ToList();
            var missing = mapped.Where(c => !PurgeCommand.Known(c)).ToList();
            assert(missing.Count == 0, "purge: every capture the size map names is one the verb takes; missing: " + (missing.Count == 0 ? "none" : string.Join(", ", missing)));
            assert(!PurgeCommand.Known("mood data") && !PurgeCommand.Known("track_content") && !PurgeCommand.Known(null) && !PurgeCommand.Known(""),
                "purge: the analysis is not reachable by any spelling of the verb");
            var notPurgeable = StoreSize.Map.Where(m => m.Purge == null).Select(m => m.Table).ToList();
            assert(notPurgeable.Contains("track_content") && notPurgeable.Contains("track_copy") && notPurgeable.Contains("run"),
                "purge: the analysis, the per-file bookkeeping and the run history are not captures");
        }

        static void TestChromaprint(Action<bool, string> assert, bool dryRun)
        {
            var dir = NewDir();
            var store = Store(dir);
            string what = dryRun ? "--dry-run" : "real";
            try
            {
                Seed(store);
                long before = Count(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';");
                long moodBefore = Count(store, "SELECT count(*) FROM track_content;");
                long genBefore;
                PurgeCommand.Result r;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    genBefore = os.Dal.Generation();
                    r = dryRun ? PurgeCommand.Count(os.Db, "chromaprint") : PurgeCommand.Purge(os.Dal, "chromaprint");
                }
                assert(before == 1, $"purge chromaprint ({what}): the fixture stored a fingerprint");
                // The fingerprint's row + the run that wrote it: the dry run and the purge
                // itself must name the same thing, or the dry run is not a preview of anything.
                assert(r.Bytes > 2250 && r.Rows == 2, $"purge chromaprint ({what}): names the rows and their bytes, the run included ({r.Rows} rows, {r.Bytes} bytes)");
                long after = Count(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';");
                long runs = Count(store, "SELECT count(*) FROM run WHERE producer_key = 'fpcalc';");
                long prod = Count(store, "SELECT count(*) FROM producer WHERE key = 'fpcalc';");
                if (dryRun)
                    assert(after == 1 && runs == 1 && prod == 1, $"purge chromaprint (--dry-run): changes nothing (rows {after}, runs {runs}, producer {prod})");
                else
                    assert(after == 0 && runs == 0 && prod == 0, $"purge chromaprint: the rows, its run and its producer row go together (rows {after}, runs {runs}, producer {prod})");
                assert(Count(store, "SELECT count(*) FROM track_content;") == moodBefore && Count(store, "SELECT count(*) FROM tag_fact_c;") > 0,
                    $"purge chromaprint ({what}): the analysis and the tag capture are untouched");
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Dal.Generation() == genBefore && !r.Generation,
                        $"purge chromaprint ({what}): no consumer reads it, so the generation does not move");
            }
            catch (Exception ex) { assert(false, $"purge chromaprint ({what}): " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestTags(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Store(dir);
            try
            {
                Seed(store);
                PurgeCommand.Result r;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    r = PurgeCommand.Purge(os.Dal, "tags");
                Program.ReclaimTagStrings(store);   // what the verb does after its transaction: the reclaim owns its own

                long facts = Count(store, "SELECT count(*) FROM tag_fact_c;"), copies = Count(store, "SELECT count(*) FROM tag_copy;");
                long strs = Count(store, "SELECT count(*) FROM tag_str;");
                assert(facts == 0 && copies == 0, $"purge tags: the tag rows are gone (facts {facts}, copies {copies})");
                assert(strs == 0, $"purge tags: the strings they were the only use of are reclaimed ({strs} left)");
                assert(Count(store, "SELECT count(*) FROM track_copy WHERE tags_read_utc IS NOT NULL;") == 0,
                    "purge tags: no copy still says its tags were read, so the capture reads them again when it is turned back on");
                assert(r.Rows > 0 && r.Bytes > 0, $"purge tags: names what it removed ({r.Rows} rows, {r.Bytes} bytes)");
                assert(Count(store, "SELECT count(*) FROM track_content;") == 2 && Count(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';") == 1,
                    "purge tags: the analysis and the fingerprint are untouched");
            }
            catch (Exception ex) { assert(false, "purge tags: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestNothingStored(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Store(dir);
            try
            {
                Seed(store);
                PurgeCommand.Result r;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    r = PurgeCommand.Purge(os.Dal, "smfm");
                assert(r.Rows == 0 && r.Bytes == 0, $"purge smfm: a capture with nothing stored removes nothing and says so ({r.Rows} rows)");
            }
            catch (Exception ex) { assert(false, "purge smfm: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static string Sha(string file) { using var h = System.Security.Cryptography.SHA256.Create(); using var f = File.OpenRead(file); return BitConverter.ToString(h.ComputeHash(f)).Replace("-", ""); }

        /// <summary>A capture whose tables point at each other: the blocks name their copy, so the rows must go whatever order the map
        /// lists them in, and a reader of the copy's change number must see it move.</summary>
        static void TestSmfm(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Store(dir);
            try
            {
                Seed(store);
                long with, without, seen;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    var locs = Locations(os); with = locs[0]; without = locs[1];
                    using var tx = os.Db.BeginTransaction();
                    SmfmStore.Write(os.Dal, with, SmfmCaptureSelfTest.Payload(), "flac", "t");
                    tx.Complete();
                }
                seen = Count(store, "SELECT coalesce(max(change_seq), 0) FROM track_copy;");
                long blocks = Count(store, "SELECT count(*) FROM smfm_block;");
                int exit = Program.RunPurge(store, "smfm", dryRun: false);
                assert(blocks > 0 && exit == 0 && Count(store, "SELECT count(*) FROM smfm_block;") == 0 && Count(store, "SELECT count(*) FROM smfm_copy;") == 0,
                    $"purge smfm: a store that holds blocks gives them up, blocks and copies both (had {blocks} blocks, exit {exit})");
                assert(Count(store, "SELECT count(*) FROM track_content;") == 2, "purge smfm: the analysis is untouched");
                assert(Count(store, $"SELECT count(*) FROM track_copy WHERE change_seq > {seen} AND location_id = {with};") == 1
                       && Count(store, $"SELECT count(*) FROM track_copy WHERE change_seq > {seen} AND location_id = {without};") == 0,
                    "purge smfm: a reader asking what changed is told of the copy that lost its blocks, and of no other");
            }
            catch (Exception ex) { assert(false, "purge smfm (stored): " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestEdges(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Store(dir);
            try
            {
                Seed(store);
                var fold = global::Truedat.Edges.EdgeSelfTest.SyntheticFold(dir, 240, true);
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                using (var tx = os.Db.BeginTransaction())
                {
                    os.Dal.EnsureProducer("edges", fold.ProducerVersion, "analysis", needsAudio: true);
                    long run = os.Dal.InsertRun("edges", fold.ProducerVersion, null, null, null, null, DateTime.UtcNow.ToString("o"), null,
                        Environment.MachineName, VersionInfo.Display, "ok", null, null, null, "fixture");
                    global::Truedat.Edges.EdgeStore.Write(os.Dal, new string('a', 64), "content_hash:audio-stream-sha256", run, fold, true);
                    tx.Complete();
                }
                long edges = Count(store, "SELECT count(*) FROM edge;"), gen = Count(store, "SELECT value FROM store_meta WHERE key = 'generation';");
                var config = new Dictionary<string, string>(Program._configValues, StringComparer.OrdinalIgnoreCase);
                var was = Console.Out;
                var said = new StringWriter();
                int exit;
                try { Program._configValues.Clear(); Console.SetOut(said); exit = Program.RunPurge(store, "edges", dryRun: false); }
                finally
                {
                    Console.SetOut(was);
                    Program._configValues.Clear();
                    foreach (var kv in config) Program._configValues[kv.Key] = kv.Value;
                }
                assert(said.ToString().Contains("truedat --config edges false"), "purge edges: says later scans write edges again and how to keep them off: " + said.ToString().Trim());
                long left = Count(store, "SELECT (SELECT count(*) FROM edge) + (SELECT count(*) FROM segment WHERE set_key LIKE 'edges@%') + (SELECT count(*) FROM value WHERE producer_key = 'edges')"
                                       + " + (SELECT count(*) FROM run WHERE producer_key = 'edges') + (SELECT count(*) FROM producer WHERE key = 'edges');");
                assert(edges == 2 && exit == 0 && left == 0, $"purge edges: the rows, the segments, the values, the runs and the producer all go (had {edges} edges, exit {exit}, {left} rows left)");
                assert(Count(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';") == 1 && Count(store, "SELECT count(*) FROM track_content;") == 2,
                    "purge edges: the fingerprint and the analysis are untouched");
                assert(Count(store, "SELECT value FROM store_meta WHERE key = 'generation';") == gen + 1, "purge edges: the published files change, so the generation moves once");
            }
            catch (Exception ex) { assert(false, "purge edges: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A purge says when the install's config has later scans write the capture again, with the command that keeps it
        /// off, and says nothing when the config leaves it off.</summary>
        static void TestComesBack(Action<bool, string> assert)
        {
            IReadOnlyDictionary<string, string> C(params string[] kv)
            {
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
                return d;
            }
            string? Line(string capture, IReadOnlyDictionary<string, string> c) => PurgeCommand.ComesBackLine(capture, c);
            assert(Line("edges", C())?.Contains("truedat --config edges false") == true, "purge: edges come back on any store unless the config says edges false");
            assert(Line("edges", C("edges", "false")) == null, "purge: config edges false keeps them off, nothing said");
            assert(Line("edge-arrays", C()) == null && Line("edge-arrays", C("edge-arrays", "true")) == null, "purge: no setting brings edge arrays back");
            EdgeArraysAreNoSetting(assert);
            assert(Line("chromaprint", C()) == null && Line("chromaprint", C("chromaprint", "true"))?.Contains("truedat --config chromaprint false") == true,
                "purge: fingerprints come back only with config chromaprint true");
            assert(Line("tags", C("tag-capture", "false")) == null && Line("tags", C("tag-capture", "TRUE"))?.Contains("truedat --config tag-capture false") == true,
                "purge: tags come back only with config tag-capture true");
            assert(Line("smfm", C())?.Contains("truedat --config no-smfm true") == true && Line("smfm", C("smfm", "true"))?.Contains("truedat --config no-smfm true") == true
                && Line("smfm", C())?.Contains("catalog keeps each track's SMFM values") == true && Line("smfm", C("smfm", "false"))?.Contains("smfm false") != true,
                "purge: SMFM comes back from the values the catalog keeps, whatever config smfm says; no-smfm true keeps it off");
            assert(Line("smfm", C("smfm", "true", "no-smfm", "true")) == null, "purge: config no-smfm true already keeps SMFM off, nothing said");
            assert(Line("smfm", C("refresh-smfm", "true"))?.Contains("truedat --config refresh-smfm false") == true && Line("smfm", C())?.Contains("refresh-smfm") == false,
                "purge: config refresh-smfm true is named, since a scan refuses it beside no-smfm");
        }

        /// <summary>Edge arrays take more room than everything else an edge holds, so only the run that types --edge-arrays keeps them. A
        /// config file that still has the old key loads, without it, and the run says so.</summary>
        static void EdgeArraysAreNoSetting(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var file = Path.Combine(dir, TruedatConfig.FileName);
                File.WriteAllText(file, "{ \"edge-arrays\": true, \"parallel\": 4 }");
                var loaded = TruedatConfig.Load(dir);
                assert(TruedatConfig.Find("edge-arrays") == null && loaded.Errors.Count == 0 && loaded.Values.Count == 1 && loaded.Values["parallel"] == "4",
                    $"edge arrays: a saved edge-arrays is passed over and the rest of the file is used ({string.Join(", ", loaded.Values.Keys)}; {loaded.Errors.FirstOrDefault() ?? "no error"})");
                bool set = TruedatConfig.TrySet(file, "edge-arrays", "true", out var why);
                assert(!set && why.Contains("--edge-arrays"), $"edge arrays: --config refuses the key and names the flag ({why})");
                assert(TruedatConfig.TrySet(file, "parallel", "5", out _) && !File.ReadAllText(file).Contains("edge-arrays"), "edge arrays: the next setting saved drops the old key from the file");

                var typed = Program.SettingTypedWithValue("--edge-arrays", "true");
                assert(typed != null && typed.Contains("takes no value") && !typed.Contains("--config"), $"edge arrays: --edge-arrays true is refused, not read as a library, and no setting is offered ({typed})");

                var exe = ExecutableHost.CurrentExecutablePath;
                var mine = Path.Combine(dir, Path.GetFileName(exe));
                File.Copy(exe, mine);
                File.Copy(Path.Combine(Path.GetDirectoryName(exe) ?? ".", "mbxmoods-schema.json"), Path.Combine(dir, "mbxmoods-schema.json"));
                File.WriteAllText(Path.Combine(dir, Program.MoodsFileName), "{\"version\":1,\"trackCount\":0,\"tracks\":{}}");
                int exit = -1;
                string Stats(string config) { File.WriteAllText(file, config); return ListRecordSelfTest.RunChild(mine, dir, "--stats --moods \"" + Path.Combine(dir, Program.MoodsFileName) + "\"", out exit); }
                var on = Stats("{ \"edge-arrays\": true }");
                assert(exit == 0 && on.Contains("edge-arrays"), $"edge arrays: a run with the old key goes on and says the key does nothing (exit {exit})");
                var off = Stats("{ \"edge-arrays\": false }");
                assert(exit == 0 && !off.Contains("edge-arrays"), $"edge arrays: an old key that was off is not worth a line (exit {exit})");
            }
            catch (Exception ex) { assert(false, "edge arrays: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>"Known" became "not known" (CopyChange.TagsOutdated states the rule): a reader that keeps the highest change number it
        /// has seen would otherwise hold the purged tags for good.</summary>
        static void TestTagsReachReaders(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Store(dir);
            try
            {
                Seed(store);
                long without;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                using (var tx = os.Db.BeginTransaction())
                {
                    without = Locations(os)[1];   // this copy's tags were never read: nothing of it is purged
                    os.Db.Exec($"DELETE FROM tag_fact_c WHERE location_id = {without}; DELETE FROM tag_copy WHERE location_id = {without}; UPDATE track_copy SET tags_read_utc = NULL WHERE location_id = {without};");
                    tx.Complete();
                }
                long seen = Count(store, "SELECT coalesce(max(change_seq), 0) FROM track_copy;");
                int exit = Program.RunPurge(store, "tags", dryRun: false);
                long told = Count(store, $"SELECT count(*) FROM track_copy WHERE change_seq > {seen};"), wrong = Count(store, $"SELECT count(*) FROM track_copy WHERE change_seq > {seen} AND location_id = {without};");
                assert(exit == 0 && told == 1 && wrong == 0, $"purge tags: a reader asking what changed is told of the copy that lost its tags, and of no other (exit {exit}, told {told}, wrongly {wrong})");
                long counter = Count(store, "SELECT value FROM store_meta WHERE key = 'change_seq';"), top = Count(store, "SELECT max(change_seq) FROM track_copy;");
                assert(counter == top, $"purge tags: the store's own counter names the number it gave ({counter}, {top})");
            }
            catch (Exception ex) { assert(false, "purge tags (readers): " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A preview leaves the file as it was, byte for byte. An older store is not updated to be previewed: opening it as a
        /// writer would migrate it, so the run says so and stops. Schema 0 = this build's own.</summary>
        static void TestDryRunWritesNothing(Action<bool, string> assert, int schema)
        {
            var dir = NewDir();
            var store = Store(dir);
            string what = schema == 0 ? "current store" : $"schema {schema} store";
            try
            {
                if (schema == 0) Seed(store);
                else using (var db = SqliteDb.Open(store, true)) SchemaMigrator.Apply(db, VersionInfo.Display, targetVersion: schema);
                string before = Sha(store);
                int exit = Program.RunPurge(store, "tags", dryRun: true);
                bool same = Sha(store) == before;
                int copies = Directory.GetFiles(dir, "*.bak.*").Length;
                assert(same && copies == 0, $"purge --dry-run ({what}): the file is the same, byte for byte, and nothing is copied (same {same}, copies {copies})");
                assert(schema == 0 ? exit == 0 : exit != 0, $"purge --dry-run ({what}): " + (schema == 0 ? "previews" : "says it cannot preview without updating the store") + $" (exit {exit})");
            }
            catch (Exception ex) { assert(false, $"purge --dry-run ({what}): " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
