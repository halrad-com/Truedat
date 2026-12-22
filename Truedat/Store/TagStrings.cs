namespace Truedat.Store
{
    /// <summary>Schema v8: the list every repeating string of the tag capture is held in (tag_str), and the picture hash's form.
    /// No cache: an id handed out inside a transaction that then rolls back would point at a string that is not there, so each
    /// string is looked up through the unique index, which is fast enough at one lookup per tag.</summary>
    internal static class TagStrings
    {
        /// <summary>The string's id, added to the list when new. Inside the caller's transaction, so a row and the string it names
        /// are written or rolled back together.</summary>
        internal static long Id(StoreDal dal, string s)
        {
            var st = dal.Stmt("SELECT id FROM tag_str WHERE s = ?;");
            try
            {
                st.Bind(1, s);
                if (st.Step()) return st.GetInt64(0);
            }
            finally { st.Reset(); }
            dal.ExecBound("INSERT INTO tag_str(s) VALUES (?);", s);
            return dal.Db.LastInsertRowId;
        }

        /// <summary>The id, or null for a null string (the optional item columns).</summary>
        internal static long? IdOrNull(StoreDal dal, string? s) => s == null ? (long?)null : Id(dal, s);

        /// <summary>32 bytes for a hash that is 64 lower-case hex characters; null for anything else, which is kept as its text.</summary>
        internal static byte[]? HashBytes(string? hex)
        {
            if (hex == null || hex.Length != 64) return null;
            var raw = new byte[32];
            for (int i = 0; i < 32; i++)
            {
                int hi = Nibble(hex[2 * i]), lo = Nibble(hex[2 * i + 1]);
                if (hi < 0 || lo < 0) return null;
                raw[i] = (byte)(hi * 16 + lo);
            }
            return raw;
        }

        static int Nibble(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;

        /// <summary>store_meta key: set when tag rows were removed or replaced (the writers' Forget), in the same transaction, so a string
        /// may now be unused; cleared by a reclaim that succeeds. It lives in the store, not in the process: an autoscan's per-file run
        /// replaces tags and leaves the reclaim to the next library scan, and that scan may change no tags itself (review 2026-12-10 F2).</summary>
        internal const string ReclaimPendingKey = "tag_str.reclaim_pending";

        internal static void MarkReclaimPending(StoreDal dal) => dal.ExecBound("INSERT OR REPLACE INTO store_meta(key, value) VALUES (?, '1');", ReclaimPendingKey);

        internal static bool ReclaimPending(SqliteDb db) => db.ExecScalar($"SELECT value FROM store_meta WHERE key = '{ReclaimPendingKey}';") == "1";

        /// <summary>Every column that names a string, read from the tables' own foreign keys to tag_str, so a later column is covered.</summary>
        internal static System.Collections.Generic.List<(string Table, string Column)> Referrers(SqliteDb db)
        {
            var tables = new System.Collections.Generic.List<string>();
            using (var st = db.Prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'tag_str' ORDER BY name;"))
                while (st.Step()) tables.Add(st.GetString(0) ?? "");
            var r = new System.Collections.Generic.List<(string, string)>();
            foreach (var t in tables)
                using (var st = db.Prepare($"PRAGMA foreign_key_list({SqliteDb.QuoteName(t)});"))
                    while (st.Step())
                        if (string.Equals(st.GetString(2), "tag_str", System.StringComparison.OrdinalIgnoreCase)) r.Add((t, st.GetString(3) ?? ""));
            return r;
        }

        /// <summary>Removes the strings no row names any more (review 2026-12-11, finding 2: a replaced or removed capture left its
        /// strings for good, a lyrics file's name among them). Maintenance, outside the per-copy writes: run at the end of a library
        /// or --folder scan, before the compaction. One transaction, foreign keys off for the delete (tag_str's referrers have no
        /// index on most of their string columns, so each removed string would read every tag row) and checked by hand before it
        /// commits: a row naming a string that is gone rolls everything back. Returns how many were removed.</summary>
        internal static long Reclaim(SqliteDb db)
        {
            var refs = Referrers(db);
            if (refs.Count == 0) { db.Exec($"DELETE FROM store_meta WHERE key = '{ReclaimPendingKey}';"); return 0; }
            // The names come from the store, so each goes into the SQL through QuoteName.
            var quoted = refs.ConvertAll(r => (Table: SqliteDb.QuoteName(r.Table), Column: SqliteDb.QuoteName(r.Column)));
            string used = string.Join(" UNION ", quoted.ConvertAll(r => $"SELECT {r.Column} FROM {r.Table} WHERE {r.Column} IS NOT NULL"));
            string dangling = string.Join(" + ", quoted.ConvertAll(r =>
                $"(SELECT count(*) FROM {r.Table} x WHERE x.{r.Column} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM tag_str s WHERE s.id = x.{r.Column}))"));
            db.Exec("PRAGMA foreign_keys=OFF;");
            try
            {
                using var tx = db.BeginTransaction();
                long before = long.Parse(db.ExecScalar("SELECT " + dangling + ";") ?? "0");
                db.Exec("DELETE FROM tag_str WHERE id NOT IN (" + used + ");");
                long removed = db.Changes;
                long after = long.Parse(db.ExecScalar("SELECT " + dangling + ";") ?? "0");
                if (after > before) throw new StoreException($"removing unused tag strings would leave {after - before} row(s) naming a string that is gone; nothing was removed.");
                db.Exec($"DELETE FROM store_meta WHERE key = '{ReclaimPendingKey}';");   // done: only a later removal marks it again
                tx.Complete();
                return removed;
            }
            finally { db.Exec("PRAGMA foreign_keys=ON;"); }
        }

        /// <summary>The value a writer binds for a picture hash: its bytes when it is lower-case hex, otherwise its text.</summary>
        internal static object? HashValue(string? hex) => (object?)HashBytes(hex) ?? hex;
    }
}
