using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>
    /// What a store's bytes are being spent on, by FEATURE rather than by table — the answer to "why is that file so big",
    /// and to "how much do I care", since each line names the switch that turns the feature off and the verb that removes
    /// what it already wrote (operator 2026-12-13: "a way to answer the question, why is that file so big" ... "when its
    /// broken down into features its a way you can decide how much you care").
    ///
    /// Measured as the rows' own payload: every column summed at the width SQLite stores it in — an integer at 1/2/3/4/6/8
    /// bytes by magnitude, a REAL at 8, text and blobs by length, plus the record header. Index b-trees and the slack in
    /// part-filled pages are not row payload and are reported as one remainder, so the parts and the remainder add up to
    /// the file. dbstat would give both exactly, but its compile option is absent on some Windows builds of winsqlite3
    /// (measured 2026-10-11), and one method that answers the same way everywhere beats a figure that changes shape per
    /// machine.
    /// </summary>
    internal static class StoreSize
    {
        internal sealed class Part
        {
            public string Feature = "";
            public string? Remedy;          // the switch or verb that stops it / removes it; null when it is not optional
            public long Rows, Bytes;
        }

        /// <summary>Every table the schema declares, placed in exactly one feature. A table missing from this map is a
        /// drift the self-test fails on: a new table must be placed deliberately, never fall into a catch-all.</summary>
        internal static readonly (string Feature, string Table, string? Where, string? Remedy, string? Purge)[] Map =
        {
            // The two opt-in captures, and the run history: the lines a person can act on.
            ("Chromaprint fingerprints", "value",       "producer_key = 'fpcalc'", "--purge chromaprint", "chromaprint"),
            ("tag capture",              "tag_fact_c",  null, "--purge tags", "tags"),
            ("tag capture",              "tag_item_c",  null, "--purge tags", "tags"),
            ("tag capture",              "tag_found_c", null, "--purge tags", "tags"),
            ("tag capture",              "tag_copy",    null, "--purge tags", "tags"),
            ("tag capture",              "tag_str",     null, "--purge tags", "tags"),
            ("SMFM blocks",              "smfm_copy",   null, "--purge smfm", "smfm"),
            ("SMFM blocks",              "smfm_block",  null, "--purge smfm", "smfm"),
            ("run history",              "run",         null, "--keep-runs N", null),

            // What a consumer reads. Removable (--purge edges), but the hub serves these and getting them back is a
            // full re-analysis, so the size line offers no remedy for them.
            ("edges",                    "edge",        null, null, "edges"),
            ("edges",                    "segment",     "set_key LIKE 'edges@%'", null, "edges"),
            ("edges",                    "value",       "producer_key = 'edges'", null, "edges"),
            ("mood data",                "track_content", null, null, null),
            ("verdicts",                 "verdict",     null, null, null),

            // Per-file bookkeeping: what the store must hold to know which file is which.
            ("per-file bookkeeping",     "track_location", null, null, null),
            ("per-file bookkeeping",     "track_copy",     null, null, null),
            ("per-file bookkeeping",     "identity_facet", null, null, null),
            ("per-file bookkeeping",     "file_entity",    null, null, null),
            ("per-file bookkeeping",     "track_duration", null, null, null),

            // The rest: small, and none of it optional.
            ("other measurements",       "value",       "producer_key NOT IN ('fpcalc', 'edges')", null, null),
            ("other measurements",       "segment",     "set_key NOT LIKE 'edges@%'", null, null),
            ("store bookkeeping",        "machine",         null, null, null),
            ("store bookkeeping",        "library_root",    null, null, null),
            ("store bookkeeping",        "producer",        null, null, null),
            ("store bookkeeping",        "store_meta",      null, null, null),
            ("store bookkeeping",        "schema_version",  null, null, null),
            ("store bookkeeping",        "media_type_name", null, null, null),
            ("store bookkeeping",        "tag_fact_name",   null, null, null),
            ("store bookkeeping",        "conflict",        null, null, null),
            ("store bookkeeping",        "work_item",       null, null, null),
            ("store bookkeeping",        "check_result",    null, null, null),
            ("store bookkeeping",        "artifact",        null, null, null),
        };

        /// <summary>The features with rows, biggest first. A feature with nothing stored is left out.</summary>
        internal static List<Part> ByFeature(SqliteDb db)
        {
            var byFeature = new Dictionary<string, Part>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var m in Map)
            {
                long bytes = PayloadBytes(db, m.Table, m.Where, out long rows);
                if (!byFeature.TryGetValue(m.Feature, out var part))
                {
                    byFeature[m.Feature] = part = new Part { Feature = m.Feature, Remedy = m.Remedy };
                    order.Add(m.Feature);
                }
                if (part.Remedy == null) part.Remedy = m.Remedy;
                part.Bytes += bytes; part.Rows += rows;
            }

            // The opt-in edge arrays are a column inside the edge row, not a table: name them separately when any are
            // captured, and take their bytes off the edges line so the two do not count the same blob twice.
            long arrays = Scalar(db, "SELECT coalesce(sum(length(arrays)), 0) FROM edge WHERE arrays IS NOT NULL;");
            long arrayRows = Scalar(db, "SELECT count(*) FROM edge WHERE arrays IS NOT NULL;");
            if (arrays > 0 && byFeature.TryGetValue("edges", out var edges))
            {
                edges.Bytes -= Math.Min(arrays, edges.Bytes);
                byFeature["edge arrays (opt-in)"] = new Part { Feature = "edge arrays (opt-in)", Remedy = "--purge edge-arrays", Bytes = arrays, Rows = arrayRows };
            }

            return byFeature.Values.Where(p => p.Bytes > 0 || p.Rows > 0).OrderByDescending(p => p.Bytes).ThenBy(p => p.Feature, StringComparer.Ordinal).ToList();
        }

        /// <summary>The rows' payload in one table, at the widths SQLite stores them in, with the record header;
        /// <paramref name="where"/> narrows it. 0 when the table is not in this store's schema.
        /// <para>Text is measured as ENCODED BYTES (<c>length(CAST(c AS BLOB))</c>), not characters: SQLite's
        /// <c>length()</c> on text counts characters, so a library of non-ASCII titles and paths undercounts its own
        /// storage by however much UTF-8 adds (review 2026-12-13, P2). The header is measured too — the serial type of a
        /// long text or blob takes two or three bytes, not one — so what the features do not account for really is index
        /// b-trees and page slack, which is what the report calls it.</para></summary>
        internal static long PayloadBytes(SqliteDb db, string table, string? where, out long rows)
        {
            rows = 0;
            if (!TableExists(db, table)) return 0;
            var payload = new List<string>();
            var header = new List<string>();
            using (var st = db.Prepare($"PRAGMA table_info(\"{table}\");"))
                while (st.Step())
                {
                    string col = st.GetString(1) ?? "", decl = (st.GetString(2) ?? "").ToUpperInvariant();
                    string q = "\"" + col.Replace("\"", "\"\"") + "\"";
                    if (decl.Contains("INT")) { payload.Add(IntWidth(q)); header.Add("1"); }
                    else if (decl.Contains("REAL") || decl.Contains("FLOA") || decl.Contains("DOUB")) { payload.Add($"(CASE WHEN {q} IS NULL THEN 0 ELSE 8 END)"); header.Add("1"); }
                    else
                    {
                        string bytes = $"length(CAST({q} AS BLOB))";
                        payload.Add($"coalesce({bytes}, 0)");
                        // the column's serial type is 2n+12 or 2n+13, a varint: one byte to 57 bytes of value, two to 8,185, three beyond
                        header.Add($"(CASE WHEN {q} IS NULL THEN 1 WHEN {bytes} <= 57 THEN 1 WHEN {bytes} <= 8185 THEN 2 ELSE 3 END)");
                    }
                }
            if (payload.Count == 0) return 0;
            string hw = "(" + string.Join(" + ", header) + ")";
            // + the varint that states the header's own length: one byte while the header stays under 128
            string expr = "(" + string.Join(" + ", payload) + ") + " + hw + " + (CASE WHEN " + hw + " + 1 <= 127 THEN 1 ELSE 2 END)";
            string sql = $"SELECT count(*), coalesce(sum({expr}), 0) FROM \"{table}\"" + (where == null ? "" : " WHERE " + where) + ";";
            using (var st = db.Prepare(sql))
            {
                if (!st.Step()) return 0;
                rows = long.Parse(st.GetString(0) ?? "0");
                return long.Parse(st.GetString(1) ?? "0");
            }
        }

        /// <summary>SQLite stores an integer in as few bytes as its magnitude needs, and 0 and 1 in the header alone.</summary>
        static string IntWidth(string q) =>
            $"(CASE WHEN {q} IS NULL THEN 0 WHEN {q} = 0 OR {q} = 1 THEN 0 " +
            $"WHEN abs({q}) < 128 THEN 1 WHEN abs({q}) < 32768 THEN 2 WHEN abs({q}) < 8388608 THEN 3 " +
            $"WHEN abs({q}) < 2147483648 THEN 4 WHEN abs({q}) < 140737488355328 THEN 6 ELSE 8 END)";

        static bool TableExists(SqliteDb db, string table)
        {
            using var st = db.Prepare("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = ?;");
            st.Bind(1, table);
            return st.Step() && st.GetString(0) == "1";
        }

        static long Scalar(SqliteDb db, string sql)
        {
            try { return long.Parse(db.ExecScalar(sql) ?? "0"); } catch (StoreException) { return 0; }
        }
    }
}
