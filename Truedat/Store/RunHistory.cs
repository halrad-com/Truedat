using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>What the store's run history holds, and the cap on it (config key <c>keep-runs</c>, operator 2026-12-11: "i need size
    /// per run metrics. and probably cap number of runs as a setting"). A run row records one attempt — what was analyzed, by which
    /// tool, with what outcome — and every full scan pass adds one per track per producer (the analysis and, with edges, the edge fold),
    /// so the history grows with every pass and nothing else removes it.</summary>
    internal sealed class RunHistory
    {
        /// <summary>Every run row.</summary>
        public long Runs;
        /// <summary>Runs a stored row still names: the description, copy, edge rows, values, durations, conflicts, the tags-read stamp.</summary>
        public long InUse;
        /// <summary>Bytes on the run table's pages and its indexes' pages, from SQLite's own page accounting; null when this Windows
        /// build of SQLite has no page accounting (dbstat), which some do not.</summary>
        public long? Bytes;
        public double? BytesPerRun => Bytes.HasValue && Runs > 0 ? Bytes.Value / (double)Runs : (double?)null;

        /// <summary>The columns that name a run, found in the store rather than listed here, so a later table that names a run is
        /// counted without anyone remembering to add it. <c>track_copy.tags_read_run_id</c> names a run without a foreign key.</summary>
        internal static readonly string[] RunColumns = { "run_id", "run_a", "run_b", "tags_read_run_id", "imported_run_id" };

        internal static List<KeyValuePair<string, string>> Referrers(SqliteDb db)
        {
            var tables = new List<string>();
            using (var st = db.Prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'run' ORDER BY name;"))
                while (st.Step()) tables.Add(st.GetString(0) ?? "");
            var r = new List<KeyValuePair<string, string>>();
            foreach (var t in tables)
                using (var st = db.Prepare($"PRAGMA table_info({SqliteDb.QuoteName(t)});"))
                    while (st.Step())
                    {
                        var col = st.GetString(1) ?? "";
                        if (RunColumns.Contains(col, StringComparer.OrdinalIgnoreCase)) r.Add(new KeyValuePair<string, string>(t, col));
                    }
            return r;
        }

        /// <summary>The referrers as SQL text: table and column each through <see cref="SqliteDb.QuoteName"/>, since the names
        /// come from the store.</summary>
        internal static List<KeyValuePair<string, string>> Quoted(List<KeyValuePair<string, string>> referrers)
            => referrers.ConvertAll(kv => new KeyValuePair<string, string>(SqliteDb.QuoteName(kv.Key), SqliteDb.QuoteName(kv.Value)));

        /// <summary>One SELECT of every run id a stored row names.</summary>
        static string NamedRuns(List<KeyValuePair<string, string>> referrers)
            => referrers.Count == 0 ? "SELECT NULL WHERE 0"
             : string.Join(" UNION ", Quoted(referrers).Select(kv => $"SELECT {kv.Value} FROM {kv.Key} WHERE {kv.Value} IS NOT NULL"));

        /// <summary><paramref name="countInUse"/>: whether to count the runs a stored row names, which reads every table that names a
        /// run (value has no index on run_id, so the whole of it). --store-info asks; the scan's line does not print it and skips it.</summary>
        internal static RunHistory Measure(SqliteDb db, bool countInUse = true)
        {
            var h = new RunHistory();
            h.Runs = long.Parse(db.ExecScalar("SELECT count(*) FROM run;") ?? "0");
            if (countInUse) h.InUse = long.Parse(db.ExecScalar($"SELECT count(*) FROM run WHERE id IN ({NamedRuns(Referrers(db))});") ?? "0");
            h.Bytes = PageBytes(db);
            return h;
        }

        /// <summary>Bytes on the pages of the run table and of each index on it. dbstat is a compile option that some Windows builds of
        /// SQLite lack; there the answer is null, never a guess.</summary>
        static long? PageBytes(SqliteDb db)
        {
            try
            {
                var names = new List<string> { "run" };
                using (var st = db.Prepare("SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'run';"))
                    while (st.Step()) names.Add(st.GetString(0) ?? "");
                long total = 0;
                using (var st = db.Prepare("SELECT coalesce(sum(pgsize), 0) FROM dbstat WHERE name = ?;"))
                    foreach (var n in names)
                    {
                        st.Bind(1, n);
                        if (st.Step()) total += st.GetInt64(0);
                        st.Reset();
                    }
                return total;
            }
            catch (SqliteException) { return null; }
        }

        internal static long AddedSince(SqliteDb db, string startedUtc)
        {
            using var st = db.Prepare("SELECT count(*) FROM run WHERE started_utc >= ?;");
            st.Bind(1, startedUtc);
            return st.Step() ? st.GetInt64(0) : 0;
        }

        /// <summary>Removes, per copy and producer, every run past the newest <paramref name="keep"/> (newest = highest id, the order runs are
        /// written in) whose outcome is ok and that no stored row names. Never a failed or skipped run (a failure is what stops a
        /// re-attempt), never a run with no copy, never a run anything names. 0 keeps everything. One transaction. Foreign keys are off
        /// for the delete and checked by hand inside it: a delete of a run makes SQLite look for rows naming it in every table that can,
        /// and value has no index on run_id, so with them on each removed run would read the whole value table. The check counts rows
        /// that name a run which is not there, before and after, and rolls back if the count grew.</summary>
        internal static long Prune(SqliteDb db, int keep)
        {
            if (keep <= 0) return 0;
            var referrers = Referrers(db);
            string Dangling() => referrers.Count == 0 ? "0" : string.Join(" + ", Quoted(referrers).Select(kv =>
                $"(SELECT count(*) FROM {kv.Key} x WHERE x.{kv.Value} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM run r WHERE r.id = x.{kv.Value}))"));
            db.Exec("PRAGMA foreign_keys=OFF;");
            try
            {
                using var tx = db.BeginTransaction();
                long before = long.Parse(db.ExecScalar("SELECT " + Dangling() + ";") ?? "0");
                db.Exec("DELETE FROM run WHERE id IN (SELECT id FROM (SELECT id, outcome, ROW_NUMBER() OVER (PARTITION BY location_id, producer_key ORDER BY id DESC) AS rn"
                      + " FROM run WHERE location_id IS NOT NULL) WHERE rn > " + keep + " AND outcome = 'ok') AND id NOT IN (" + NamedRuns(referrers) + ");");
                long removed = db.Changes;
                long after = long.Parse(db.ExecScalar("SELECT " + Dangling() + ";") ?? "0");
                if (after > before) throw new StoreException($"removing old runs would leave {after - before} stored row(s) naming a run that is gone; nothing was removed.");
                tx.Complete();
                return removed;
            }
            finally { db.Exec("PRAGMA foreign_keys=ON;"); }
        }
    }
}
