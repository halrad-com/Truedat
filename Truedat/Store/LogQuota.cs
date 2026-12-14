using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>What a quota run did to the store's log.</summary>
    internal sealed class LogQuotaResult
    {
        /// <summary>Lines before, and the payload bytes they were measured at.</summary>
        public long Lines, BytesBefore;
        public long Removed, PointersCleared, BytesAfter;
        /// <summary>The oldest line left: what the log's history now reaches back to.</summary>
        public string? ProvenanceSince;
        /// <summary>A cap was set, so the log was measured. False when there is no cap.</summary>
        public bool Enforced;
        /// <summary>Over budget with nothing left that may be evicted: what remains is current provenance and failures.</summary>
        public bool AtFloor;
    }

    /// <summary>
    /// A size cap on the store's log (operator 2026-12-13: "im less concerned with count as i am with size"; "200MB was my
    /// default gut"). The log grows only when files are analysed again - one line per file per tool per pass - so a library
    /// rescanned six times carries six lines a file where one is current.
    ///
    /// Eviction is oldest first, and two kinds of line are never evicted: the NEWEST line per file per tool, which is the
    /// one a value you hold today points at, and a failed line, which is what stops a re-attempt. So a cap governs history
    /// only: the worst it can do is lose "this file was also analysed on these older dates", never "I do not know what
    /// wrote this value".
    ///
    /// An evicted line's pointers are set to NULL - the row records no run - rather than re-pointed at a surviving line,
    /// which would make the store claim a run wrote values it never touched. Every pointer column is nullable already, so
    /// there is no schema change in any of this.
    /// </summary>
    internal static class LogQuota
    {
        /// <summary>MB, config key <c>log-max-mb</c>. 0 = no cap.</summary>
        internal const int DefaultMaxMb = 200;

        /// <summary>Brings the log under <paramref name="maxBytes"/> by evicting the oldest lines that may go, in one transaction.
        /// 0 or less is no cap. Bytes are the row payload <see cref="StoreSize"/> reports, the same measurement the size-by-feature
        /// block prints, so the line that says what the log costs and the rule that trims it cannot come to disagree - and unlike
        /// page accounting it is there on every Windows build of winsqlite3.
        ///
        /// Foreign keys are off for the delete and checked by hand inside the transaction, as <see cref="RunHistory.Prune"/> does:
        /// with them on, deleting a run makes SQLite look for rows naming it in every table that can name one, and value has no index
        /// on run_id. The check counts rows naming a run that is not there, before and after, and rolls back if it grew.</summary>
        internal static LogQuotaResult Enforce(SqliteDb db, long maxBytes)
        {
            var r = new LogQuotaResult();
            if (maxBytes <= 0) return r;
            r.Enforced = true;
            r.BytesBefore = r.BytesAfter = StoreSize.PayloadBytes(db, "run", null, out long rows);
            r.Lines = rows;
            r.ProvenanceSince = db.ExecScalar("SELECT min(started_utc) FROM run;");
            if (rows <= 0 || r.BytesBefore <= maxBytes) return r;

            // How many lines that is, at the average line's payload. An estimate: lines differ in width (an error text, a reason),
            // so the result is checked by measuring again afterwards rather than trusted.
            double perLine = r.BytesBefore / (double)rows;
            long want = (long)Math.Ceiling((r.BytesBefore - maxBytes) / Math.Max(1.0, perLine));

            var referrers = RunHistory.Referrers(db);
            string Dangling() => referrers.Count == 0 ? "0" : string.Join(" + ", referrers.ConvertAll(kv =>
                $"(SELECT count(*) FROM \"{kv.Key}\" x WHERE x.\"{kv.Value}\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM run r WHERE r.id = x.\"{kv.Value}\"))"));

            db.Exec("CREATE TEMP TABLE IF NOT EXISTS log_evict(id INTEGER PRIMARY KEY);");
            db.Exec("PRAGMA foreign_keys=OFF;");
            try
            {
                using var tx = db.BeginTransaction();
                long before = long.Parse(db.ExecScalar("SELECT " + Dangling() + ";") ?? "0");
                db.Exec("DELETE FROM log_evict;");
                // Oldest first (by id, the order lines are written in), and never the newest line of a file and tool (rn = 1),
                // never a failed or skipped line, never a line with no file.
                db.Exec("INSERT INTO log_evict(id) SELECT id FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY location_id, producer_key ORDER BY id DESC) AS rn"
                      + " FROM run WHERE location_id IS NOT NULL AND outcome = 'ok') WHERE rn > 1 ORDER BY id LIMIT " + want + ";");
                foreach (var kv in referrers)
                {
                    db.Exec($"UPDATE \"{kv.Key}\" SET \"{kv.Value}\" = NULL WHERE \"{kv.Value}\" IN (SELECT id FROM log_evict);");
                    r.PointersCleared += db.Changes;
                }
                db.Exec("DELETE FROM run WHERE id IN (SELECT id FROM log_evict);");
                r.Removed = db.Changes;
                long after = long.Parse(db.ExecScalar("SELECT " + Dangling() + ";") ?? "0");
                if (after > before) throw new StoreException($"trimming the log would leave {after - before} stored row(s) naming a line that is gone; nothing was removed.");
                tx.Complete();
            }
            finally { db.Exec("PRAGMA foreign_keys=ON;"); }

            r.BytesAfter = StoreSize.PayloadBytes(db, "run", null, out long _);
            r.ProvenanceSince = db.ExecScalar("SELECT min(started_utc) FROM run;");
            r.AtFloor = r.BytesAfter > maxBytes;
            return r;
        }

        /// <summary>The scan's line: what the log holds, what the cap took, and how far back its history now reaches. Nothing is
        /// printed when there is no cap or nothing was over it - a reader can ask --store-info.</summary>
        internal static string? Line(LogQuotaResult r)
        {
            if (!r.Enforced || r.Removed == 0) return null;
            static string Mb(double b) => (b / 1048576.0).ToString("N1") + " MB";
            var line = $"  [log: {Mb(r.BytesBefore)} over the cap, {r.Removed:N0} older line(s) removed";
            if (r.PointersCleared > 0) line += $", {r.PointersCleared:N0} row(s) now record no run";
            line += $"; {Mb(r.BytesAfter)} left";
            if (r.ProvenanceSince != null && r.ProvenanceSince.Length >= 10) line += $", history back to {r.ProvenanceSince.Substring(0, 10)}";
            if (r.AtFloor) line += "; still over the cap - what is left is current provenance and failures";
            return line + "]";
        }
    }
}
