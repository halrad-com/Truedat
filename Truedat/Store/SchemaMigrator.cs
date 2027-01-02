using System;
using System.Collections.Generic;
using System.IO;

namespace Truedat.Store
{
    /// <summary>Thrown for store-level refusals that are not SQLite errors (schema newer than the exe, …).</summary>
    internal class StoreException : Exception
    {
        /// <summary>The exit code a run ends with when this stops it: 7, the store could not be used, unless the thrower says otherwise.</summary>
        public int ExitCode { get; }
        /// <summary>The store has to be rebuilt from its catalog before this build can use it. A caller that knows the run's
        /// catalog and store adds the exact command (<see cref="StoreScan.RebuildAdvice"/>); this message cannot, it knows only the store.</summary>
        public bool NeedsRebuild { get; set; }
        /// <summary>SQLite could not open or read the store (not a database, a table gone, a damaged page): a rebuild from the
        /// catalog is the way out if it keeps happening, which a caller that knows the catalog says with the exact command.</summary>
        public bool RebuildMayHelp { get; set; }
        /// <summary>A verb that only reads met a store a scan has to update first (an earlier schema, or an earlier build of this
        /// one). A caller whose report is in the catalog too reads it there.</summary>
        public bool NeedsScan { get; set; }
        public StoreException(string message, int exitCode = StoreExitCodes.StoreUnavailable) : base(message) { ExitCode = exitCode; }
        public StoreException(string message, Exception inner) : this(message, inner, Failure.Kind.StoreUnusable) { }
        StoreException(string message, Exception inner, Failure.Kind otherwise) : base(message, inner) { ExitCode = Failure.ExitFor(Failure.KindOf(inner) ?? otherwise); }
        /// <summary>The store is as it was and the request is refused: a file that is not there, a value that is not allowed, a
        /// store this build does not read.</summary>
        internal static StoreException Refused(string message) => new StoreException(message, Failure.RefusedExit);
        internal static StoreException Refused(string message, Exception inner) => new StoreException(message, inner, Failure.Kind.Refused);
        /// <summary>There is not enough room on the disk for what the store needs to do.</summary>
        internal static StoreException NoRoom(string message) => new StoreException(message, DiskFull.Exit);
    }

    /// <summary>The catalog about to be imported could not be pinned beside itself (ImportCommand.PinCatalog). The import does not
    /// proceed, and a scan that was about to seed a store from that catalog refuses rather than run without one.</summary>
    internal sealed class CatalogPinException : StoreException
    {
        public CatalogPinException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>Names shared by the DDL (Schema/v1.sql), the drift test and the mapper.</summary>
    internal static class StoreSchema
    {
        internal const int CurrentVersion = 9;   // v9: the SMFM blocks in an ordinary table, same rows and view; v8: the tag capture keeps each repeating string once (tag_str), same rows, v7 names kept as views; v7: a file's lengths with their sources (track_duration, the duration view); v6: ten fields hold more decimal places (FieldPrecision.StoreDpBeforeV6), existing values rescaled exactly; v5: track_content.chromaFold (how hpcp12 / thpcp12 were grouped); v4: the typed edge table + value.dtype, the per-location verdict projection; v3: typed columns

        /// <summary>Columns of track_content / track_copy that are not catalog JSON keys (v2 split).</summary>
        internal static readonly string[] TrackContentMetaColumns = { "entity_id", "content_key", "content_key_kind", "run_id", "updated_utc" };
        internal static readonly string[] TrackCopyMetaColumns = { "location_id", "run_id", "updated_utc", "tags_read_utc", "tags_read_run_id", "change_seq" };   // v7 added the last three: the copy's stamps, not catalog keys

        /// <summary>The one flattening rule: nested blocks join with '_', and '.' in a key becomes '_'
        /// (<c>fingerprint.v1</c> → <c>fingerprint_v1</c>). Used by the drift test and the mapper so they
        /// cannot disagree.</summary>
        internal static string FlattenKey(string? prefix, string key)
            => (string.IsNullOrEmpty(prefix) ? key : prefix + "_" + key).Replace('.', '_');
    }

    /// <summary>Forward-only schema migrations from embedded <c>Schema/v{n}.sql</c> scripts. A store
    /// newer than this exe is refused, never guessed at.</summary>
    internal static class SchemaMigrator
    {
        /// <summary>0 when the store has no schema_version table yet (a freshly created file).</summary>
        internal static int ReadVersion(SqliteDb db)
        {
            var has = db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='schema_version';");
            if (has != "1") return 0;
            var v = db.ExecScalar("SELECT max(version) FROM schema_version;");
            return string.IsNullOrEmpty(v) ? 0 : int.Parse(v!);
        }

        /// <summary><paramref name="targetVersion"/> is a test seam (build an older store to migrate from); production
        /// callers leave it null and always reach <see cref="StoreSchema.CurrentVersion"/>.</summary>
        internal static void Apply(SqliteDb db, string truedatVersion, int? targetVersion = null)
        {
            int target = targetVersion ?? StoreSchema.CurrentVersion;
            int current = ReadVersion(db);
            if (current > StoreSchema.CurrentVersion)
                throw StoreException.Refused(
                    $"The store {db.Path} is at schema version {current}, which is newer than this truedat understands " +
                    $"(schema {StoreSchema.CurrentVersion}). Use the truedat that created it, or newer. Nothing was changed.");
            if (current >= target)
            {
                StoreLog.Debug($"schema at v{current}, nothing to apply");
                return;
            }

            // An EXISTING store is backed up before anything is changed — a consistent snapshot via VACUUM INTO (SQLite ≥ 3.27),
            // beside the store, named with the schema it holds — and the message names that path. A fresh file (current == 0)
            // has nothing to back up. No manual step is needed to keep the store as it was.
            string? backup = null;
            if (current > 0)
            {
                // The backup is a second copy of the whole store; refuse up front, with the
                // numbers, rather than fail half way through VACUUM INTO on a full disk.
                try
                {
                    long need = new FileInfo(db.Path).Length;
                    var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(db.Path));
                    if (!string.IsNullOrEmpty(root))
                    {
                        long free = new DriveInfo(root!).AvailableFreeSpace;
                        long required = SpaceNeededForMigration(need);
                        if (free < required)
                            throw StoreException.NoRoom($"The store {db.Path} is schema v{current} and needs migrating to v{target}, which writes a backup copy first and then rewrites the store through its write-ahead log ({required / 1048576:N0} MB needed: backup + log, about the store's size each, + 10 %), but only {free / 1048576:N0} MB are free on {root}. Nothing was changed; free the space and open the store again.");
                    }
                }
                catch (StoreException) { throw; }
                catch (Exception ex) { StoreLog.Debug($"free-space check skipped: {ex.Message}"); }   // an exotic path (UNC without a drive) — VACUUM INTO's own error is the fallback
                backup = BackupBeside(db, $"v{current}");
                StoreLog.Info($"store is schema v{current}; this build uses v{target}. Migrating now; backup first at {backup}");
                // A table rebuild (v3 re-stores every row into typed tables, then renames) follows SQLite's documented recipe: foreign-key
                // enforcement off for the rebuild, on again after. The rows are copied as they are; whatever referential state the old
                // store had, it keeps — the migration neither repairs nor judges it. (Must be set outside the transaction.)
                db.Exec("PRAGMA foreign_keys=OFF;");
            }

            try
            {
            using (var tx = db.BeginTransaction())
            {
                for (int v = current + 1; v <= target; v++)
                {
                    StoreLog.Info($"applying schema v{v} to {db.Path}");
                    db.Exec(LoadScript(v));
                    SchemaV2Migration.RunDataStep(db, v);
                    SchemaV3Migration.RunDataStep(db, v);
                    SchemaV4Migration.RunDataStep(db, v);
                    SchemaV6Migration.RunDataStep(db, v, current);
                    SchemaV8Migration.RunDataStep(db, v);
                    SchemaV9Migration.RunDataStep(db, v);
                    using (var st = db.Prepare("INSERT INTO schema_version(version, applied_utc, truedat_version) VALUES (?, ?, ?);"))
                    {
                        st.Bind(1, (long)v).Bind(2, DateTime.UtcNow.ToString("o")).Bind(3, truedatVersion);
                        st.Step();
                    }
                }
                tx.Complete();
            }
            }
            finally { if (current > 0) db.Exec("PRAGMA foreign_keys=ON;"); }
            if (backup != null) StoreLog.Notice($"the store was updated to schema {StoreSchema.CurrentVersion}. The store as it was is kept at {backup}");
            else StoreLog.Info($"schema now v{StoreSchema.CurrentVersion}");
        }

        /// <summary>A consistent snapshot of the store beside it — VACUUM INTO (SQLite ≥ 3.27) — named for what is about to change it
        /// (<c>.bak.v2.&lt;stamp&gt;</c> for a migration, <c>.bak.roots.&lt;stamp&gt;</c> for the fold on open). Shared by the schema migration
        /// and every repair on open that deletes rows: nothing deletes without a copy first (default safe).
        /// Must run outside a transaction.</summary>
        internal static string BackupBeside(SqliteDb db, string label)
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            // A store beside the catalog of a library this run has settled backs up into that library's work folder; a store kept in
            // its own folder backs up beside itself, as before (WorkFolder.BackupPath).
            var name = Path.GetFileName(db.Path);
            string backup = global::Truedat.WorkFolder.BackupPath(db.Path, $"{name}.bak.{label}.{stamp}");
            for (int n = 2; File.Exists(backup); n++) backup = global::Truedat.WorkFolder.BackupPath(db.Path, $"{name}.bak.{label}.{stamp}-{n}");   // two in one second (self-tests) never collide
            db.Exec($"VACUUM INTO '{backup.Replace("'", "''")}';");
            // A copy is made to undo one change, and nothing else removes one: the newest keep-backups are kept, this one included.
            StoreTransfer.RotateBackupsAndSay(db.Path, global::Truedat.Program._keepBackups, protect: backup);
            return backup;
        }

        const System.Text.RegularExpressions.RegexOptions ScriptLines =
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline;
        const string AddColumnLine = @"^[ \t]*ALTER\s+TABLE\s+(\w+)\s+ADD\s+COLUMN\s+(\w+)\b[^;\r\n]*;[ \t]*\r?$";

        /// <summary>What the CURRENT schema's script declares that this store does not have: each column it adds with an
        /// ALTER TABLE ... ADD COLUMN line ("table.column", for a table that exists) and each table, index and view it creates.
        /// Empty for a store the migrator brought to the current schema; not empty for one an earlier build of the same schema
        /// made, before lines were added to its script in place. Read from the script itself, so it covers every column the
        /// script adds - the per-copy ones no row mapper lists included.</summary>
        /// <summary>The first schema whose script is run again on open. v7 was edited in place while unreleased, so stores from its
        /// earlier builds exist; from v8 on its script is frozen, but those stores still need what it adds. Every script from here
        /// to the current one holds only ADD COLUMN lines and CREATE ... IF NOT EXISTS statements (pinned by a self-test).</summary>
        internal const int FirstRepeatableScript = 7;

        /// <summary>What the repeatable scripts declare, in the order they run: every ADD COLUMN line (table, column, statement),
        /// and each CREATE statement by object name, where a later script's definition of a name replaces an earlier one's (v8's
        /// tag_fact is a view where v7's was a table). An index on a name whose latest definition is a view is left out: the table
        /// it indexed is gone.</summary>
        internal static (List<(string Table, string Column, string Sql)> Columns, List<(string Name, string Kind, string Sql)> Objects) RepeatableDeclarations()
        {
            var columns = new List<(string, string, string)>();
            var order = new List<string>();
            var latest = new Dictionary<string, (string Kind, string Sql, string On)>(StringComparer.OrdinalIgnoreCase);
            for (int v = FirstRepeatableScript; v <= StoreSchema.CurrentVersion; v++)
            {
                var script = System.Text.RegularExpressions.Regex.Replace(LoadScript(v), @"--[^\r\n]*", "");
                foreach (var raw in script.Split(';'))
                {
                    var st = raw.Trim();
                    if (st.Length == 0) continue;
                    var add = System.Text.RegularExpressions.Regex.Match(st, @"^ALTER\s+TABLE\s+(\w+)\s+ADD\s+COLUMN\s+(\w+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (add.Success) { columns.Add((add.Groups[1].Value, add.Groups[2].Value, st)); continue; }
                    var cr = System.Text.RegularExpressions.Regex.Match(st, @"^CREATE\s+(TABLE|INDEX|VIEW)\s+IF\s+NOT\s+EXISTS\s+(\w+)(?:\s+ON\s+(\w+))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!cr.Success) continue;
                    string name = cr.Groups[2].Value;
                    order.Remove(name); order.Add(name);
                    latest[name] = (cr.Groups[1].Value.ToUpperInvariant(), st, cr.Groups[3].Value);
                }
            }
            var objects = new List<(string, string, string)>();
            foreach (var name in order)
            {
                var o = latest[name];
                if (o.Kind == "INDEX" && latest.TryGetValue(o.On, out var target) && target.Kind == "VIEW") continue;
                objects.Add((name, o.Kind, o.Sql));
            }
            return (columns, objects);
        }

        internal static List<string> MissingFromCurrentScript(SqliteDb db)
        {
            var (columns, objects) = RepeatableDeclarations();
            var missing = new List<string>();
            foreach (var c in columns)
            {
                if (db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{c.Table}';") != "1") continue;
                if (db.ExecScalar($"SELECT count(*) FROM pragma_table_info('{c.Table}') WHERE name = '{c.Column}';") != "1") missing.Add(c.Table + "." + c.Column);
            }
            foreach (var o in objects)
                if (db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE name = '{o.Name}';") != "1") missing.Add(o.Name);
            return missing;
        }

        /// <summary>Completes a store an earlier build of the CURRENT schema made: runs the current script again with the ADD COLUMN
        /// lines of columns the store already has taken out. Everything else in the script is CREATE ... IF NOT EXISTS, so what is
        /// there is left alone and what is missing is made (a test holds the script to those two kinds of statement).
        /// An added column is empty in every row (SQLite rewrites no row for it), so nothing the store held changes and
        /// no copy is made first; one transaction, so a failure leaves the store as it was. <paramref name="metaKey"/>, when given,
        /// is saved in <c>store_meta</c> with <paramref name="metaValue"/> in that transaction: the mark that asks for a rescan
        /// is then there whenever the columns are, also when the open is stopped right after.</summary>
        internal static void CompleteFromCurrentScript(SqliteDb db, string? metaKey = null, string? metaValue = null)
        {
            string Text(string? s) => "'" + (s ?? "").Replace("'", "''") + "'";
            var (columns, objects) = RepeatableDeclarations();
            using (var tx = db.BeginTransaction())
            {
                foreach (var c in columns)
                    if (db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{c.Table}';") == "1"
                        && db.ExecScalar($"SELECT count(*) FROM pragma_table_info('{c.Table}') WHERE name = '{c.Column}';") != "1")
                        db.Exec(c.Sql + ";");
                foreach (var o in objects) db.Exec(o.Sql + ";");   // every one is CREATE ... IF NOT EXISTS: what is there is left alone
                if (metaKey != null)
                    db.Exec($"INSERT INTO store_meta(key, value) VALUES ({Text(metaKey)}, {Text(metaValue)}) ON CONFLICT(key) DO UPDATE SET value = excluded.value;");
                tx.Complete();
            }
        }

        /// <summary>The views the current schema's script makes, by name, each with its whole CREATE statement (comments out).</summary>
        static Dictionary<string, string> CurrentScriptViews()
        {
            var views = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in RepeatableDeclarations().Objects) if (o.Kind == "VIEW") views[o.Name] = o.Sql;
            return views;
        }

        /// <summary>What a CREATE VIEW statement selects, for comparing two of them: comments out, the words before AS out (the
        /// script says IF NOT EXISTS and the store's own record of the statement does not), runs of white space as one space.</summary>
        internal static string ViewBody(string createStatement)
        {
            var s = System.Text.RegularExpressions.Regex.Replace(createStatement, @"--[^\r\n]*", "");
            var m = System.Text.RegularExpressions.Regex.Match(s, @"^\s*CREATE\s+VIEW\s+(?:IF\s+NOT\s+EXISTS\s+)?\S+\s+AS\s+(.*)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
            var body = m.Success ? m.Groups[1].Value : s;
            return System.Text.RegularExpressions.Regex.Replace(body, @"\s+", " ").Trim().TrimEnd(';').Trim();
        }

        /// <summary>The views this store has whose text is not the current script's. CREATE VIEW IF NOT EXISTS leaves an existing
        /// view as it is, so without this a view edited in the script after a store was made would stay the older one in that store
        /// for good. A view the store lacks is not listed: <see cref="CompleteFromCurrentScript"/> makes it.</summary>
        internal static List<string> ViewsBehindCurrentScript(SqliteDb db)
        {
            var behind = new List<string>();
            foreach (var view in CurrentScriptViews())
            {
                var stored = db.ExecScalar($"SELECT sql FROM sqlite_master WHERE type = 'view' AND name = '{view.Key}';");
                if (stored != null && ViewBody(stored) != ViewBody(view.Value)) behind.Add(view.Key);
            }
            return behind;
        }

        /// <summary>Drops each named view and makes it again from the current script, in one transaction. A view holds no rows,
        /// so nothing the store keeps changes and no copy is made first.</summary>
        internal static void ReplaceViews(SqliteDb db, List<string> names)
        {
            var views = CurrentScriptViews();
            using (var tx = db.BeginTransaction())
            {
                foreach (var name in names)
                {
                    db.Exec($"DROP VIEW IF EXISTS {name};");
                    db.Exec(views[name] + ";");
                }
                tx.Complete();
            }
        }

        /// <summary>Self-tests: the kinds of statement the current schema's script holds. <see cref="CompleteFromCurrentScript"/> may
        /// run it again on a store that already has most of it only while every statement is an ADD COLUMN or a CREATE ... IF NOT
        /// EXISTS; anything else (an UPDATE, a DROP, a CREATE without the guard) would run twice.</summary>
        internal static List<string> CurrentScriptStatementsNotRepeatable()
        {
            var odd = new List<string>();
            for (int v = FirstRepeatableScript; v <= StoreSchema.CurrentVersion; v++)
            foreach (var raw in System.Text.RegularExpressions.Regex.Replace(LoadScript(v), @"--[^\r\n]*", "").Split(';'))
            {
                var st = raw.Trim();
                if (st.Length == 0) continue;
                if (System.Text.RegularExpressions.Regex.IsMatch(st, @"^ALTER\s+TABLE\s+\w+\s+ADD\s+COLUMN\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                if (System.Text.RegularExpressions.Regex.IsMatch(st, @"^CREATE\s+(TABLE|INDEX|VIEW)\s+IF\s+NOT\s+EXISTS\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                odd.Add(st.Length > 60 ? st.Substring(0, 60) : st);
            }
            return odd;
        }

        /// <summary>Disk the migration needs beyond the store itself: the VACUUM INTO backup (about the store's size) AND the transaction's
        /// write-ahead log, which a table rebuild grows to about the store's size too, plus 10 % margin.</summary>
        internal static long SpaceNeededForMigration(long storeBytes) => storeBytes * 2 + storeBytes / 10;
        /// <summary>Self-tests only: undo what the v7 script added, read from the script itself so it cannot drift from it (views,
        /// indexes, tables, then columns), and remove the v7 version row. What is left is a real v6 store, for the tests that
        /// migrate one. Unreleased schemas are never upgraded in place by the product, so nothing else calls this.</summary>
        internal static void DowngradeToV6ForTest(SqliteDb db)
        {
            for (int v = StoreSchema.CurrentVersion; v >= 7; v--) UndoScriptForTest(db, v);
            db.Exec("DELETE FROM schema_version WHERE version >= 7;");
        }

        /// <summary>Self-tests only: drops what one script made (views, indexes, tables, then its added columns). Undoing v8 leaves
        /// no tag tables at all; undoing v7 after it is then a no-op for them.</summary>
        static void UndoScriptForTest(SqliteDb db, int version)
        {
            var script = LoadScript(version);
            System.Text.RegularExpressions.MatchCollection M(string p) => System.Text.RegularExpressions.Regex.Matches(script, p,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);
            foreach (System.Text.RegularExpressions.Match m in M(@"^\s*CREATE\s+VIEW\s+IF\s+NOT\s+EXISTS\s+(\w+)")) db.Exec($"DROP VIEW IF EXISTS {m.Groups[1].Value};");
            foreach (System.Text.RegularExpressions.Match m in M(@"^\s*CREATE\s+INDEX\s+IF\s+NOT\s+EXISTS\s+(\w+)")) db.Exec($"DROP INDEX IF EXISTS {m.Groups[1].Value};");
            foreach (System.Text.RegularExpressions.Match m in M(@"^\s*CREATE\s+TABLE\s+IF\s+NOT\s+EXISTS\s+(\w+)")) db.Exec($"DROP TABLE IF EXISTS {m.Groups[1].Value};");
            foreach (System.Text.RegularExpressions.Match m in M(@"^\s*ALTER\s+TABLE\s+(\w+)\s+ADD\s+COLUMN\s+(\w+)"))
                if (db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{m.Groups[1].Value}';") == "1")
                    db.Exec($"ALTER TABLE {m.Groups[1].Value} DROP COLUMN {m.Groups[2].Value};");
        }

        internal static string LoadScript(int version)
        {
            var name = $"Truedat.Store.Schema.v{version}.sql";
            using var s = typeof(SchemaMigrator).Assembly.GetManifestResourceStream(name)
                ?? throw new StoreException($"schema script {name} is not embedded in this build");
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
    }
}
