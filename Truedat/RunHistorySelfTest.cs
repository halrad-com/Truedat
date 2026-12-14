using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// The run history: what it holds (runs, runs a stored row still names, bytes) and the keep-runs cap. The cap keeps, per copy
    /// and producer, the newest N runs, and never removes a failed run, a run with no copy, or a run any stored row names.
    /// </summary>
    internal static class RunHistorySelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: the run history is measured, and keep-runs caps it without touching a run anything names");
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "runhistory-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = Entry("a", 'a'),
                    [@"D:\music\b.flac"] = Entry("b", 'b'),
                }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

                using var db = SqliteDb.Open(store, false);
                long locA = long.Parse(db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%a.flac';") ?? "0");
                long locB = long.Parse(db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%b.flac';") ?? "0");
                string entA = db.ExecScalar($"SELECT entity_id FROM track_location WHERE id = {locA};") ?? "";

                long Add(long? loc, string producer, string outcome, int second)
                {
                    db.Exec($"INSERT INTO run(producer_key, producer_version, location_id, started_utc, outcome) VALUES ('{producer}', 'x', "
                            + (loc.HasValue ? loc.Value.ToString() : "NULL") + $", '2026-01-01T00:00:0{second}.0000000Z', '{outcome}');");
                    return db.LastInsertRowId;
                }
                // Copy a: five more runs after the one the import made (which the description and copy name).
                long rConflict = Add(locA, "essentia", "ok", 0); // named by a conflict row, so kept however old
                long r1 = Add(locA, "essentia", "ok", 1);
                long r2 = Add(locA, "essentia", "ok", 2);       // the tags were read by this one
                long r3 = Add(locA, "essentia", "failed", 3);
                long r4 = Add(locA, "essentia", "ok", 4);
                long r5 = Add(locA, "essentia", "ok", 5);
                db.Exec($"UPDATE track_copy SET tags_read_run_id = {r2} WHERE location_id = {locA};");
                db.Exec($"INSERT INTO conflict(entity_a, kind, state, created_utc, run_a) VALUES ('{entA}', 'value-drift', 'resolved', '2026-01-01', {rConflict});");
                // Copy b: one edges run, the newest of its producer — kept with keep-runs 1.
                long r6 = Add(locB, "essentia", "ok", 6);
                db.Exec($"UPDATE run SET producer_key = 'import' WHERE id = {r6};");
                // A run with no copy (a ledger imported from the errors CSV).
                long r7 = Add(null, "essentia", "ok", 7);

                var referrers = RunHistory.Referrers(db).Select(kv => kv.Key + "." + kv.Value).ToList();
                foreach (var must in new[] { "track_content.run_id", "track_copy.run_id", "track_copy.tags_read_run_id", "conflict.run_a", "conflict.run_b", "value.run_id", "edge.run_id", "track_duration.run_id" })
                    assert(referrers.Contains(must), $"run history: {must} is found as a column that names a run ({string.Join(", ", referrers)})");

                long total = long.Parse(db.ExecScalar("SELECT count(*) FROM run;") ?? "0");
                var m = RunHistory.Measure(db);
                assert(m.Runs == total, $"run history: every run is counted ({m.Runs} of {total})");
                long named = long.Parse(db.ExecScalar("SELECT count(*) FROM run r WHERE EXISTS (SELECT 1 FROM track_content c WHERE c.run_id = r.id) OR EXISTS (SELECT 1 FROM track_copy c WHERE c.run_id = r.id OR c.tags_read_run_id = r.id) OR EXISTS (SELECT 1 FROM conflict c WHERE c.run_a = r.id OR c.run_b = r.id) OR EXISTS (SELECT 1 FROM value v WHERE v.run_id = r.id) OR EXISTS (SELECT 1 FROM track_duration d WHERE d.run_id = r.id);") ?? "0");
                assert(m.InUse == named && named >= 3, $"run history: the runs a stored row names are counted as in use ({m.InUse}, expected {named})");
                var quick = RunHistory.Measure(db, countInUse: false);
                assert(quick.Runs == total && quick.InUse == 0, $"run history: the scan's measure counts runs and skips the in-use count ({quick.Runs}, {quick.InUse})");
                long pageSize = long.Parse(db.ExecScalar("PRAGMA page_size;") ?? "0");
                assert(m.Bytes == null || (m.Bytes > 0 && m.Bytes % pageSize == 0), $"run history: its bytes are whole pages, or not measured ({m.Bytes})");
                assert(m.BytesPerRun == null || Math.Abs(m.BytesPerRun.Value - m.Bytes!.Value / (double)m.Runs) < 1e-9, "run history: bytes per run is bytes over runs");

                assert(RunHistory.AddedSince(db, "2026-01-01T00:00:04.0000000Z") == total - 4,
                    $"run history: runs started at or after a time are counted ({RunHistory.AddedSince(db, "2026-01-01T00:00:04.0000000Z")}, expected {total - 4})");
                assert(RunHistory.AddedSince(db, "2999-01-01T00:00:00.0000000Z") == 0, "run history: nothing started after a time in the future");

                bool Has(long id) => db.ExecScalar($"SELECT count(*) FROM run WHERE id = {id};") == "1";

                assert(RunHistory.Prune(db, 0) == 0 && long.Parse(db.ExecScalar("SELECT count(*) FROM run;") ?? "0") == total, "run history: keep-runs 0 keeps every run");

                long removed3 = RunHistory.Prune(db, 3);
                assert(removed3 == 1 && !Has(r1), $"run history: keep-runs 3 removes the one run past the newest three that nothing names ({removed3})");
                assert(Has(r2) && Has(rConflict), "run history: a run the tags-read stamp or a conflict names is kept, however old");

                long removed1 = RunHistory.Prune(db, 1);
                assert(removed1 == 1 && !Has(r4), $"run history: keep-runs 1 then removes the next older one ({removed1})");
                assert(Has(r5), "run history: the newest run of a copy is kept");
                assert(Has(r3), "run history: a failed run is never removed");
                assert(Has(r6), "run history: the newest run of another producer on another copy is kept");
                assert(Has(r7), "run history: a run with no copy is never removed");
                long named2 = long.Parse(db.ExecScalar($"SELECT count(*) FROM run WHERE id IN (SELECT run_id FROM track_content UNION SELECT run_id FROM track_copy);") ?? "0");
                assert(named2 >= 2, "run history: the runs the descriptions and copies name are still there");

                assert(RunHistory.Prune(db, 1) == 0, "run history: a second prune at the same cap removes nothing");
                using (var st = db.Prepare("PRAGMA foreign_key_check;"))
                    assert(!st.Step(), "run history: no stored row names a removed run (foreign_key_check is empty)");
                assert(db.ExecScalar("PRAGMA foreign_keys;") == "1", "run history: foreign keys are on again after a prune");
            }
            catch (Exception ex) { assert(false, "run history: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }

            // --- the size cap: evict oldest first, never the newest line of a file and tool, never a failure, and never
            // re-point a value at a surviving line (operator 2026-12-13: "im less concerned with count as i am with size").
            var qdir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "logquota-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(qdir);
            var qstore = Path.Combine(qdir, "truedat.db");
            try
            {
                ImportCommand.ExecuteEntries(qstore, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = Entry("a", 'a'),
                    [@"D:\music\b.flac"] = Entry("b", 'b'),
                }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

                using var qdb = SqliteDb.Open(qstore, false);
                long qa = long.Parse(qdb.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%a.flac';") ?? "0");
                long qb = long.Parse(qdb.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%b.flac';") ?? "0");
                long QAdd(long? loc, string producer, string outcome, int n)
                {
                    qdb.Exec($"INSERT INTO run(producer_key, producer_version, location_id, started_utc, outcome) VALUES ('{producer}', 'x', "
                             + (loc.HasValue ? loc.Value.ToString() : "NULL") + $", '2026-02-01T00:00:{n:00}.0000000Z', '{outcome}');");
                    return qdb.LastInsertRowId;
                }
                long oldest = QAdd(qa, "essentia", "ok", 1);
                long middle = QAdd(qa, "essentia", "ok", 2);
                long failed = QAdd(qa, "essentia", "failed", 3);
                long newestA = QAdd(qa, "essentia", "ok", 4);
                long otherToolA = QAdd(qa, "import", "ok", 5);   // newest of another tool on the same file
                long newestB = QAdd(qb, "essentia", "ok", 6);
                long noCopy = QAdd(null, "essentia", "ok", 7);
                // The oldest line is what a copy's tags-read stamp points at: evicting it must clear the stamp, not move it.
                qdb.Exec($"UPDATE track_copy SET tags_read_run_id = {oldest} WHERE location_id = {qa};");

                bool QHas(long id) => qdb.ExecScalar($"SELECT count(*) FROM run WHERE id = {id};") == "1";
                long qBytes = StoreSize.PayloadBytes(qdb, "run", null, out long qRows);

                var none = LogQuota.Enforce(qdb, 0);
                assert(!none.Enforced && none.Removed == 0 && QHas(oldest), $"log quota: no cap removes nothing ({none.Removed})");

                var under = LogQuota.Enforce(qdb, qBytes * 10);
                assert(under.Enforced && under.Removed == 0 && under.BytesBefore == qBytes && under.Lines == qRows,
                    $"log quota: under budget, the log is measured and nothing is evicted ({under.Removed} removed, {under.BytesBefore} of {qBytes} bytes)");

                var trimmed = LogQuota.Enforce(qdb, qBytes / 2);
                assert(trimmed.Removed > 0 && !QHas(oldest),
                    $"log quota: over budget, the oldest evictable line goes first ({trimmed.Removed} removed, oldest still there: {QHas(oldest)})");
                assert(QHas(newestA) && QHas(otherToolA) && QHas(newestB),
                    "log quota: the newest line of each file and tool is never evicted");
                assert(QHas(failed), "log quota: a failed line is never evicted");
                assert(QHas(noCopy), "log quota: a line with no file is never evicted");
                assert(qdb.ExecScalar($"SELECT count(*) FROM track_copy WHERE location_id = {qa} AND tags_read_run_id IS NULL;") == "1"
                       && trimmed.PointersCleared >= 1,
                    $"log quota: a row that named an evicted line records no run, rather than being re-pointed ({trimmed.PointersCleared} cleared)");
                assert(trimmed.BytesAfter < trimmed.BytesBefore, $"log quota: the log is smaller afterwards ({trimmed.BytesAfter} of {trimmed.BytesBefore})");
                assert(trimmed.ProvenanceSince == qdb.ExecScalar("SELECT min(started_utc) FROM run;"),
                    $"log quota: it reports how far back the history now reaches ({trimmed.ProvenanceSince})");
                using (var st = qdb.Prepare("PRAGMA foreign_key_check;"))
                    assert(!st.Step(), "log quota: no stored row names an evicted line (foreign_key_check is empty)");
                assert(qdb.ExecScalar("PRAGMA foreign_keys;") == "1", "log quota: foreign keys are on again");

                var floored = LogQuota.Enforce(qdb, 1);
                assert(floored.AtFloor && QHas(newestA) && QHas(failed) && QHas(noCopy),
                    $"log quota: a budget under the floor keeps current provenance and failures, and says so ({floored.AtFloor}, removed {floored.Removed})");
                assert(LogQuota.Enforce(qdb, 1).Removed == 0, "log quota: nothing left to evict, so a second run removes nothing");
            }
            catch (Exception ex) { assert(false, "log quota: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(qdir, true); } catch { } }

            var measured = new RunHistory { Runs = 430536, InUse = 143519, Bytes = 149143552 };
            var line = Program.RunHistoryLine(measured, 143513, 0, 0);
            assert(line == "  [run history: 430,536 runs, 142.2 MB (346 bytes a run); this scan added 143,513 (about 47.4 MB)]", "run history line: runs, bytes, bytes a run and what the scan added (" + line + ")");
            line = Program.RunHistoryLine(measured, 143513, 287017, 1);
            assert(line.EndsWith("; removed 287,017 older (keep-runs 1)]"), "run history line: what keep-runs removed, and the cap (" + line + ")");
            line = Program.RunHistoryLine(new RunHistory { Runs = 12 }, 4, 0, 0);
            assert(line == "  [run history: 12 runs (bytes not measured: this SQLite has no page accounting); this scan added 4]", "run history line: no page accounting is said, not estimated (" + line + ")");
        }

        static TrackEntry Entry(string name, char hash) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = name, Bpm = 120 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(hash, 64),
        };
    }
}
