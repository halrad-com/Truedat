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

        internal static bool Known(string? capture) => capture != null && Captures.Contains(capture, StringComparer.Ordinal);

        /// <summary>The producer whose runs and producer row go with the capture; null when it has none of its own.</summary>
        static string? ProducerOf(string capture) =>
            capture == "chromaprint" ? ChromaprintStore.ProducerKey :
            capture == "edges" ? global::Truedat.Edges.EdgeStore.ProducerKey : null;

        /// <summary>Rows this verb never deletes itself: the tag strings go when nothing names them any more, which is the
        /// shipped reclaim (<see cref="TagStrings.Reclaim"/>, its own transaction) rather than a blind delete of a table
        /// other rows could point into.</summary>
        static bool LeftToTheReclaim(string table) => string.Equals(table, "tag_str", StringComparison.Ordinal);

        /// <summary>The caller owns the transaction. <paramref name="dryRun"/> counts and changes nothing. For the tag
        /// capture the caller runs <see cref="TagStrings.Reclaim"/> after the transaction commits — it toggles foreign-key
        /// enforcement and opens its own, so it cannot run inside this one.</summary>
        internal static Result Purge(StoreDal dal, string capture, bool dryRun)
        {
            var r = new Result { Capture = capture };
            var db = dal.Db;

            // The opt-in edge arrays are a column, not a table, and have had their own discard since schema 4.
            if (string.Equals(capture, "edge-arrays", StringComparison.Ordinal))
            {
                var d = global::Truedat.Edges.EdgeStore.DropArrays(dal, dryRun);
                r.Rows = d.Rows; r.Bytes = d.Bytes;
                if (!dryRun && d.Rows > 0) { dal.AdvanceGeneration(); r.Generation = true; }
                return r;
            }

            foreach (var m in StoreSize.Map.Where(m => string.Equals(m.Purge, capture, StringComparison.Ordinal)))
            {
                r.Bytes += StoreSize.PayloadBytes(db, m.Table, m.Where, out long rows);
                r.Rows += rows;
                if (!dryRun && !LeftToTheReclaim(m.Table) && rows > 0)
                    db.Exec($"DELETE FROM \"{m.Table}\"" + (m.Where == null ? "" : " WHERE " + m.Where) + ";");
            }
            // Chained (operator 2026-12-13: "probably just remove it all"): the bookkeeping that exists only because of the
            // capture goes with it — its runs, the failed ones included, and its producer row. COUNTED on both paths, so a
            // dry run reports exactly what the purge will remove. Foreign keys are on, so a run another row still names
            // stops the whole transaction rather than leaving a dangling reference.
            string? producer = ProducerOf(capture);
            if (producer != null)
            {
                string where = "producer_key = '" + producer.Replace("'", "''") + "'";
                r.Bytes += StoreSize.PayloadBytes(db, "run", where, out long runRows);
                r.Rows += runRows;
                if (!dryRun)
                {
                    dal.ExecBound("DELETE FROM run WHERE producer_key = ?;", producer);
                    dal.ExecBound("DELETE FROM producer WHERE key = ?;", producer);
                }
            }
            if (dryRun) return r;

            // A copy that still says when its tags were read would never have them read again, so the capture would come
            // back on and capture nothing.
            if (string.Equals(capture, "tags", StringComparison.Ordinal))
            {
                db.Exec("UPDATE track_copy SET tags_read_utc = NULL, tags_read_run_id = NULL WHERE tags_read_utc IS NOT NULL OR tags_read_run_id IS NOT NULL;");
                TagStrings.MarkReclaimPending(dal);
            }

            // Only the edges are published: the catalog's companion changes, so a consumer must see a new generation. The
            // fingerprint, the tags and the SMFM blocks reach no file, so moving it would make the hub reload for nothing.
            if (string.Equals(capture, "edges", StringComparison.Ordinal) && r.Rows > 0) { dal.AdvanceGeneration(); r.Generation = true; }
            return r;
        }
    }
}
