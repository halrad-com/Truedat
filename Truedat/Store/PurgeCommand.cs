using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>
    /// <c>--purge &lt;capture&gt; [--dry-run]</c>: the one way a capture's stored rows leave the store. Turning a capture off
    /// stops it being written and never removes what is already there (CLAUDE.md), so a store carries what earlier builds
    /// captured until this verb is run — the operator's 2026-12-13 ruling: "we need a purge verb for all of the things that
    /// can be enabled and disabled", chained, "probably just remove it all".
    ///
    /// What a capture owns is derived from <see cref="StoreSize.Map"/>, the same table the size report reads, so the line
    /// that says what a feature costs and the verb that removes it can never come to disagree. Chained means the
    /// bookkeeping that exists only because of the capture goes with it: its run rows, failed ones included, and its
    /// producer row. The analysis itself and the per-file bookkeeping name no capture, so no spelling of this verb can
    /// reach them.
    /// </summary>
    internal static class PurgeCommand
    {
        internal sealed class Result
        {
            public string Capture = "";
            public long Rows, Bytes;        // what was removed, or what a dry run would remove
            public bool Generation;         // whether a real purge moved the store's generation (a consumer sees the change)
        }

        /// <summary>The captures, in the order the help lists them. <c>edge-arrays</c> is a column inside the edge row
        /// rather than a table of its own, which is why it is named here and not in the map.</summary>
        internal static readonly string[] Captures = { "chromaprint", "tags", "edges", "edge-arrays", "smfm" };

        /// <summary>The line a purge prints when the install's config will have later scans write the capture again, with the
        /// command that keeps it off; null when the config leaves it off. Edges are on for every store unless the config says
        /// <c>edges false</c>; each other capture comes back only when its own key is on. SMFM is the exception: the catalog keeps
        /// each track's SMFM values, a library holding them is read for SMFM again, and only <c>no-smfm true</c> stops that.</summary>
        internal static string? ComesBackLine(string capture, IReadOnlyDictionary<string, string> config)
        {
            bool Is(string key, string value) => config.TryGetValue(key, out var v) && string.Equals(v?.Trim(), value, StringComparison.OrdinalIgnoreCase);
            string On(string key, string what, bool plural)
                => $"  The config has {key} true, so later scans write {what} again. To keep {(plural ? "them" : "it")} off: truedat --config {key} false";
            switch (capture)
            {
                case "edges":
                    return Is("edges", "false") ? null
                        : "  Edges are made for every store unless the config says edges false, so later scans write them again for the tracks they analyze. To keep them off: truedat --config edges false";
                case "edge-arrays": return Is("edge-arrays", "true") ? On("edge-arrays", "edge arrays", true) : null;
                case "chromaprint": return Is("chromaprint", "true") ? On("chromaprint", "fingerprints", true) : null;
                case "tags": return Is("tag-capture", "true") ? On("tag-capture", "tag readings", true) : null;
                case "smfm":
                    if (Is("no-smfm", "true")) return null;
                    return "  The catalog keeps each track's SMFM values, and a library that holds them is read for SMFM again on later scans."
                        + " To keep it off: truedat --config no-smfm true"
                        + (Is("refresh-smfm", "true") ? Environment.NewLine + "  The config also has refresh-smfm true, which a scan refuses beside no-smfm: truedat --config refresh-smfm false" : "");
                default: return null;
            }
        }

        internal static bool Known(string? capture) => capture != null && Captures.Contains(capture, StringComparer.Ordinal);

        /// <summary>The producer whose runs and producer row go with the capture; null when it has none of its own.</summary>
        static string? ProducerOf(string capture) =>
            capture == "chromaprint" ? ChromaprintStore.ProducerKey :
            capture == "edges" ? global::Truedat.Edges.EdgeStore.ProducerKey : null;

        /// <summary>What the capture owns: the map's tables, and the runs of its producer. The tag strings are counted and left: they
        /// go with <see cref="TagStrings.Reclaim"/>, which removes only what no row names, in a transaction of its own.</summary>
        static IEnumerable<(string Table, string? Where)> Owned(string capture)
        {
            foreach (var m in StoreSize.Map.Where(m => string.Equals(m.Purge, capture, StringComparison.Ordinal))) yield return (m.Table, m.Where);
            if (ProducerOf(capture) is string producer) yield return ("run", $"producer_key = '{producer}'");
        }

        /// <summary>The copies a reader must hear about, as a query of location ids; null for a capture the writers do not number
        /// either (the edges and the fingerprint belong to the audio, and writing them gives no copy a new number).</summary>
        static string? CopiesChanged(string capture) =>
            capture == "smfm" ? "SELECT location_id FROM smfm_copy" :
            capture == "tags" ? "SELECT location_id FROM track_copy WHERE tags_read_utc IS NOT NULL OR tags_read_run_id IS NOT NULL UNION SELECT location_id FROM tag_copy"
                + " UNION SELECT location_id FROM tag_fact_c UNION SELECT location_id FROM tag_item_c UNION SELECT location_id FROM tag_found_c" : null;

        /// <summary>What a purge would remove. Reads only, so it answers on a read-only connection; the purge reports this same count,
        /// which is what makes a dry run a preview of it.</summary>
        internal static Result Count(SqliteDb db, string capture)
        {
            var r = new Result { Capture = capture };
            if (string.Equals(capture, "edge-arrays", StringComparison.Ordinal))
            {
                r.Rows = long.Parse(db.ExecScalar("SELECT count(*) FROM edge WHERE arrays IS NOT NULL;") ?? "0");
                r.Bytes = long.Parse(db.ExecScalar("SELECT coalesce(sum(length(arrays)), 0) FROM edge;") ?? "0");
                return r;
            }
            foreach (var (table, where) in Owned(capture)) { r.Bytes += StoreSize.PayloadBytes(db, table, where, out long rows); r.Rows += rows; }
            return r;
        }

        /// <summary>Removes the capture, in one transaction of its own. Foreign keys are off for the deletes: nothing that names a run
        /// has an index on it, so with them on each removed run would read every row of every table that can name one
        /// (<see cref="RunHistory.Prune"/> has the same shape). The whole store is checked before and after instead, inside the
        /// transaction, and a row left naming something that is gone undoes all of it. For the tag capture the caller runs
        /// <see cref="TagStrings.Reclaim"/> afterwards.</summary>
        internal static Result Purge(StoreDal dal, string capture)
        {
            var db = dal.Db;
            db.Exec("PRAGMA foreign_keys=OFF;");
            try
            {
                using var tx = db.BeginTransaction();
                var r = Count(db, capture);
                if (r.Rows == 0) return r;
                long before = Dangling(db);

                // Before the rows go: they are what says which copies had any. "Known" becoming "not known" is a change
                // (CopyChange.TagsOutdated), and a reader that is not told keeps what was purged.
                if (CopiesChanged(capture) is string copies) CopyChange.ChangedCopies(dal, copies);

                if (string.Equals(capture, "edge-arrays", StringComparison.Ordinal)) global::Truedat.Edges.EdgeStore.DropArrays(dal, false);
                foreach (var (table, where) in Owned(capture))
                    if (!string.Equals(table, "tag_str", StringComparison.Ordinal))
                        db.Exec($"DELETE FROM \"{table}\"" + (where == null ? "" : " WHERE " + where) + ";");
                if (ProducerOf(capture) is string producer) db.Exec($"DELETE FROM producer WHERE key = '{producer}';");
                if (string.Equals(capture, "tags", StringComparison.Ordinal))
                {
                    // A copy that still says when its tags were read would never have them read again.
                    db.Exec("UPDATE track_copy SET tags_read_utc = NULL, tags_read_run_id = NULL WHERE tags_read_utc IS NOT NULL OR tags_read_run_id IS NOT NULL;");
                    TagStrings.MarkReclaimPending(dal);
                }

                long after = Dangling(db);
                if (after > before) throw new StoreException($"purging {capture} would leave {after - before} stored row(s) naming something that is gone; nothing was removed.");

                // Only the edges are published, so only they move the generation: the other captures reach no file, and moving it
                // would make the hub reload for nothing.
                if (capture == "edges" || capture == "edge-arrays") { dal.AdvanceGeneration(); r.Generation = true; }
                tx.Complete();
                return r;
            }
            finally { db.Exec("PRAGMA foreign_keys=ON;"); }
        }

        static long Dangling(SqliteDb db)
        {
            long n = 0;
            using var st = db.Prepare("PRAGMA foreign_key_check;");
            while (st.Step()) n++;
            return n;
        }
    }
}
