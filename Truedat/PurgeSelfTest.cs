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
                    using var tx = os.Db.BeginTransaction();
                    r = PurgeCommand.Purge(os.Dal, "chromaprint", dryRun);
                    tx.Complete();
                }
                assert(before == 2, $"purge chromaprint ({what}): the fixture stored a fingerprint and its duration");
                // 2 value rows (the fingerprint and its duration) + the run that wrote them: the dry run and the purge
                // itself must name the same thing, or the dry run is not a preview of anything.
                assert(r.Bytes > 3000 && r.Rows == 3, $"purge chromaprint ({what}): names the rows and their bytes, the run included ({r.Rows} rows, {r.Bytes} bytes)");
                long after = Count(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';");
                long runs = Count(store, "SELECT count(*) FROM run WHERE producer_key = 'fpcalc';");
                long prod = Count(store, "SELECT count(*) FROM producer WHERE key = 'fpcalc';");
                if (dryRun)
                    assert(after == 2 && runs == 1 && prod == 1, $"purge chromaprint (--dry-run): changes nothing (rows {after}, runs {runs}, producer {prod})");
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
                using (var tx = os.Db.BeginTransaction()) { r = PurgeCommand.Purge(os.Dal, "tags", false); tx.Complete(); }
                Program.ReclaimTagStrings(store);   // what the verb does after its transaction: the reclaim owns its own

                long facts = Count(store, "SELECT count(*) FROM tag_fact_c;"), copies = Count(store, "SELECT count(*) FROM tag_copy;");
                long strs = Count(store, "SELECT count(*) FROM tag_str;");
                assert(facts == 0 && copies == 0, $"purge tags: the tag rows are gone (facts {facts}, copies {copies})");
                assert(strs == 0, $"purge tags: the strings they were the only use of are reclaimed ({strs} left)");
                assert(Count(store, "SELECT count(*) FROM track_copy WHERE tags_read_utc IS NOT NULL;") == 0,
                    "purge tags: no copy still says its tags were read, so the capture reads them again when it is turned back on");
                assert(r.Rows > 0 && r.Bytes > 0, $"purge tags: names what it removed ({r.Rows} rows, {r.Bytes} bytes)");
                assert(Count(store, "SELECT count(*) FROM track_content;") == 2 && Count(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';") == 2,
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
                using (var tx = os.Db.BeginTransaction()) { r = PurgeCommand.Purge(os.Dal, "smfm", false); tx.Complete(); }
                assert(r.Rows == 0 && r.Bytes == 0, $"purge smfm: a capture with nothing stored removes nothing and says so ({r.Rows} rows)");
            }
            catch (Exception ex) { assert(false, "purge smfm: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
