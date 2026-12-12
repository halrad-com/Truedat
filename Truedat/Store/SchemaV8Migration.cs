using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Truedat.Store
{
    /// <summary>Data step of the v7 → v8 migration, run by <see cref="SchemaMigrator"/> right after v8.sql inside the same
    /// transaction (the migrator has already backed the store up). The v7 tag tables are copied into the compact ones, every
    /// repeating string becoming a number into tag_str; the capture is then read back through the v7 names, now views, and must
    /// hash the same as before, row for row and value for value, or the step throws and the whole migration rolls back.
    /// A store with no tag capture converts in no time: the tables are empty.</summary>
    internal static class SchemaV8Migration
    {
        /// <summary>Test seam: throw after the rows were copied, to prove the transaction rolls back whole.</summary>
        internal static bool FailAfterCopyForTest;

        internal static void RunDataStep(SqliteDb db, int version)
        {
            if (version != 8) return;
            if (!IsTable(db, "tag_fact")) return;   // already in the v8 shape
            // A store from an earlier v7 build can lack tag_item or tag_found (they came later in v7's life): made empty from v7's
            // own script, so the copy below reads all three.
            var v7 = System.Text.RegularExpressions.Regex.Replace(SchemaMigrator.LoadScript(7), @"--[^\r\n]*", "");
            foreach (var table in new[] { "tag_item", "tag_found" })
                if (!IsTable(db, table))
                {
                    // v8.sql ran a moment ago and made this name a view over the new tables; the v7 table takes it back for the copy,
                    // and the script makes the view again once the v7 tables are dropped (review 2026-12-11, finding 1).
                    db.Exec($"DROP VIEW IF EXISTS {table};");
                    foreach (var st in v7.Split(';'))
                        if (System.Text.RegularExpressions.Regex.IsMatch(st, @"^\s*CREATE\s+TABLE\s+IF\s+NOT\s+EXISTS\s+" + table + @"\s*\(")) db.Exec(st + ";");
                }
            // The first v7 build that held tags had no `mapped` column and kept only names it maps (review 2026-12-12, TD-MIGRATE): its
            // facts are mapped ones, which is the default the column was given when it was added.
            if (!HasColumn(db, "tag_fact", "mapped")) db.Exec("ALTER TABLE tag_fact ADD COLUMN mapped INTEGER NOT NULL DEFAULT 1;");
            var counts = Counts(db);
            string before = CaptureHash(db);

            // The two published views name tag_fact; they are made again from the script once the v7 tables are gone.
            db.Exec("DROP VIEW IF EXISTS tag_fact_typed; DROP VIEW IF EXISTS tag_presence;");
            db.Exec("INSERT OR IGNORE INTO tag_str(s) SELECT s FROM (" +
                    "SELECT name AS s FROM tag_fact UNION SELECT source FROM tag_fact UNION SELECT block FROM tag_item UNION SELECT id FROM tag_item " +
                    "UNION SELECT detail FROM tag_item UNION SELECT kind FROM tag_item UNION SELECT encoding FROM tag_item WHERE encoding IS NOT NULL " +
                    "UNION SELECT mime FROM tag_item WHERE mime IS NOT NULL UNION SELECT picture_type FROM tag_item WHERE picture_type IS NOT NULL " +
                    "UNION SELECT source FROM tag_found UNION SELECT name FROM tag_found UNION SELECT origin FROM tag_found) ORDER BY s;");
            db.Exec("INSERT INTO tag_copy(location_id, facts_updated_utc) SELECT location_id, max(updated_utc) FROM tag_fact GROUP BY location_id;");
            db.Exec("INSERT INTO tag_fact_c(location_id, name_id, seq, value, source_id, mapped) " +
                    "SELECT f.location_id, n.id, f.seq, f.value, s.id, f.mapped FROM tag_fact f JOIN tag_str n ON n.s = f.name JOIN tag_str s ON s.s = f.source " +
                    "ORDER BY f.location_id, n.id, f.seq;");
            db.Exec("INSERT INTO tag_item_c(location_id, seq, block_id, id_id, detail_id, kind_id, encoding_id, bytes, non_ascii, mime_id, picture_type_id, width, height, content_sha256) " +
                    "SELECT i.location_id, i.seq, b.id, d.id, t.id, k.id, e.id, i.bytes, i.non_ascii, m.id, p.id, i.width, i.height, i.content_sha256 " +
                    "FROM tag_item i JOIN tag_str b ON b.s = i.block JOIN tag_str d ON d.s = i.id JOIN tag_str t ON t.s = i.detail JOIN tag_str k ON k.s = i.kind " +
                    "LEFT JOIN tag_str e ON e.s = i.encoding LEFT JOIN tag_str m ON m.s = i.mime LEFT JOIN tag_str p ON p.s = i.picture_type ORDER BY i.location_id, i.seq;");
            db.Exec("INSERT INTO tag_found_c(location_id, seq, source_id, name_id, value, origin_id) " +
                    "SELECT f.location_id, f.seq, s.id, n.id, f.value, o.id FROM tag_found f JOIN tag_str s ON s.s = f.source JOIN tag_str n ON n.s = f.name " +
                    "JOIN tag_str o ON o.s = f.origin ORDER BY f.location_id, f.seq;");
            long hashes = HashesToBytes(db);
            if (FailAfterCopyForTest) throw new StoreException("v8 migration: test seam fired after the rows were copied");

            db.Exec("DROP TABLE tag_fact; DROP TABLE tag_item; DROP TABLE tag_found;");
            db.Exec(SchemaMigrator.LoadScript(8));   // the v7 names are free now: the script makes them as views

            var after = Counts(db);
            for (int i = 0; i < counts.Length; i++)
                if (after[i] != counts[i])
                    throw new StoreException($"v8 migration: the tag capture held {counts[0]:N0} facts, {counts[1]:N0} items and {counts[2]:N0} found rows and would hold {after[0]:N0}, {after[1]:N0} and {after[2]:N0}; nothing was changed.");
            string afterHash = CaptureHash(db);
            if (afterHash != before)
                throw new StoreException("v8 migration: the tag capture did not read back the same after conversion; nothing was changed.");
            StoreLog.Info($"v8 data step: {counts[0]:N0} tag facts, {counts[1]:N0} items ({hashes:N0} picture hashes as bytes), {counts[2]:N0} found rows converted; capture reads back the same");
        }

        static bool IsTable(SqliteDb db, string name)
        {
            using var st = db.Prepare("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = ?;");
            st.Bind(1, name);
            return st.Step() && st.GetInt64(0) == 1;
        }

        static bool HasColumn(SqliteDb db, string table, string column)
        {
            using var st = db.Prepare("SELECT count(*) FROM pragma_table_info(?) WHERE name = ?;");
            st.Bind(1, table).Bind(2, column);
            return st.Step() && st.GetInt64(0) == 1;
        }

        static long[] Counts(SqliteDb db) => new[]
        {
            long.Parse(db.ExecScalar("SELECT count(*) FROM tag_fact;") ?? "0"),
            long.Parse(db.ExecScalar("SELECT count(*) FROM tag_item;") ?? "0"),
            long.Parse(db.ExecScalar("SELECT count(*) FROM tag_found;") ?? "0"),
        };

        /// <summary>A 64-character lower-case hex hash becomes its 32 bytes; anything else stays the text it was. Done here rather
        /// than with SQLite's unhex(), which needs 3.41 while truedat accepts 3.40.</summary>
        static long HashesToBytes(SqliteDb db)
        {
            var hex = new List<(long Loc, long Seq, byte[] Raw)>();
            using (var st = db.Prepare("SELECT location_id, seq, content_sha256 FROM tag_item_c WHERE typeof(content_sha256) = 'text' AND length(content_sha256) = 64;"))
                while (st.Step())
                {
                    var raw = TagStrings.HashBytes(st.GetString(2));
                    if (raw != null) hex.Add((st.GetInt64(0), st.GetInt64(1), raw));
                }
            using (var up = db.Prepare("UPDATE tag_item_c SET content_sha256 = ? WHERE location_id = ? AND seq = ?;"))
                foreach (var h in hex)
                {
                    up.Bind(1, h.Raw).Bind(2, h.Loc).Bind(3, h.Seq);
                    up.Step(); up.Reset();
                }
            return hex.Count;
        }

        /// <summary>SHA-256 over every copy's tag facts, items and found rows, read through the v7 names (tables in v7, views in v8)
        /// in key order, each value with its type, so a NULL, an empty string and a number never read alike.</summary>
        internal static string CaptureHash(SqliteDb db)
        {
            using var sha = SHA256.Create();
            void Rows(string sql, int cols)
            {
                // A v7 store from an earlier build may lack tag_item or tag_found: an absent table holds no rows.
                var from = System.Text.RegularExpressions.Regex.Match(sql, @"FROM (\w+)").Groups[1].Value;
                if (db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE name = '{from}';") != "1") return;
                using var st = db.Prepare(sql);
                while (st.Step())
                {
                    var sb = new StringBuilder();
                    for (int c = 0; c < cols; c++)
                    {
                        var v = st.GetString(c);
                        sb.Append(v == null ? "\u0001N" : "\u0001S" + v.Length + ":" + v);
                    }
                    sb.Append('\n');
                    var b = Encoding.UTF8.GetBytes(sb.ToString());
                    sha.TransformBlock(b, 0, b.Length, null, 0);
                }
            }
            Rows("SELECT location_id, name, seq, value, source, mapped, updated_utc FROM tag_fact ORDER BY location_id, name, seq;", 7);
            Rows("SELECT location_id, seq, block, id, detail, kind, encoding, bytes, non_ascii, mime, picture_type, width, height, content_sha256 FROM tag_item ORDER BY location_id, seq;", 14);
            Rows("SELECT location_id, seq, source, name, value, origin FROM tag_found ORDER BY location_id, seq;", 6);
            sha.TransformFinalBlock(new byte[0], 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
