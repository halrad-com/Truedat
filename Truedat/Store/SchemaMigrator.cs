using System;
using System.IO;

namespace Truedat.Store
{
    /// <summary>Thrown for store-level refusals that are not SQLite errors (schema newer than the exe, …).</summary>
    internal class StoreException : Exception
    {
        /// <summary>Process exit code for this refusal: 1 generic, StoreExitCodes.StoreUnavailable (4) when SQLite itself is missing or too old.</summary>
        public int ExitCode { get; }
        public StoreException(string message, int exitCode = 1) : base(message) { ExitCode = exitCode; }
        public StoreException(string message, Exception inner) : base(message, inner) { ExitCode = 1; }
    }

    /// <summary>The catalog about to be imported could not be pinned beside itself (ImportCommand.PinCatalog). The import does not
    /// proceed, and a scan that was about to seed a store from that catalog refuses rather than run without one.</summary>
    internal sealed class CatalogPinException : StoreException
    {
        public CatalogPinException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>Names shared by the DDL (Schema/v1.sql), the drift test and the C4 mapper.</summary>
    internal static class StoreSchema
    {
        internal const int CurrentVersion = 7;   // v7: a file's lengths with their sources (track_duration, the duration view); v6: ten fields hold more decimal places (FieldPrecision.StoreDpBeforeV6), existing values rescaled exactly; v5: track_content.chromaFold (how hpcp12 / thpcp12 were grouped); v4 (T05 + T19): the typed edge table + value.dtype, the per-location verdict projection; v3 (T04): typed columns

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
    /// newer than this exe is refused, never guessed at (spec §3, settled core).</summary>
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
                throw new StoreException(
                    $"The store {db.Path} is at schema version {current}, which is newer than this truedat understands " +
                    $"(schema {StoreSchema.CurrentVersion}). Use the truedat that created it, or newer. Nothing was changed.");
            if (current >= target)
            {
                StoreLog.Debug($"schema at v{current}, nothing to apply");
                return;
            }

            // T04b: an EXISTING store is backed up before anything is changed — a consistent snapshot via VACUUM INTO (SQLite ≥ 3.27),
            // beside the store, named with the schema it holds — and the message names that path. A fresh file (current == 0)
            // has nothing to back up. The backup is the operator's "archive what I have" without a manual step.
            string? backup = null;
            if (current > 0)
            {
                // The backup is a second copy of the whole store (a real store is hundreds of MB to a few GB); refuse up front, with the
                // numbers, rather than fail half way through VACUUM INTO on a full disk (review finding 7).
                try
                {
                    long need = new FileInfo(db.Path).Length;
                    var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(db.Path));
                    if (!string.IsNullOrEmpty(root))
                    {
                        long free = new DriveInfo(root!).AvailableFreeSpace;
                        long required = SpaceNeededForMigration(need);
                        if (free < required)
                            throw new StoreException($"The store {db.Path} is schema v{current} and needs migrating to v{target}, which writes a backup copy first and then rewrites the store through its write-ahead log ({required / 1048576:N0} MB needed: backup + log, about the store's size each, + 10 %), but only {free / 1048576:N0} MB are free on {root}. Nothing was changed; free the space and open the store again.");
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
                    db.Exec(v >= 7 ? WithoutColumnsHeld(db, LoadScript(v)) : LoadScript(v));   // v7 onward may run over tables an unreleased build made
                    SchemaV2Migration.RunDataStep(db, v);
                    SchemaV3Migration.RunDataStep(db, v);
                    SchemaV4Migration.RunDataStep(db, v);
                    SchemaV6Migration.RunDataStep(db, v, current);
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
            if (backup != null) StoreLog.Notice($"the store was updated for this version of truedat (schema {current} to {StoreSchema.CurrentVersion}). The store as it was is kept at {backup}");
            else StoreLog.Info($"schema now v{StoreSchema.CurrentVersion}");
        }

        /// <summary>A consistent snapshot of the store beside it — VACUUM INTO (SQLite ≥ 3.27) — named for what is about to change it
        /// (<c>.bak.v2.&lt;stamp&gt;</c> for a migration, <c>.bak.roots.&lt;stamp&gt;</c> for the fold on open). Shared by the schema migration
        /// and every repair on open that deletes rows: nothing deletes without a copy first (default safe, review 2026-10-24 #5).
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
            return backup;
        }

        /// <summary>Disk the migration needs beyond the store itself: the VACUUM INTO backup (about the store's size) AND the transaction's
        /// write-ahead log, which a table rebuild grows to about the store's size too (keeper's real MB3 v3 -> v4: WAL 101.5 MB on a 139.9 MB
        /// store), plus 10 % margin (TDA F10).</summary>
        internal static long SpaceNeededForMigration(long storeBytes) => storeBytes * 2 + storeBytes / 10;

        /// <summary>Schema 7 gained tables across builds made before it was released. A store one of those builds left at 7 gets
        /// the rest here: the script only creates what is missing.</summary>
        internal static void CompleteCurrent(SqliteDb db)
        {
            if (ReadVersion(db) != 7) return;
            bool hadFound = db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'tag_found';") != "0";
            bool hadStamps = db.ExecScalar("SELECT count(*) FROM pragma_table_info('track_copy') WHERE name = 'change_seq';") != "0";
            // Before the script: its view tag_fact_typed reads mapped.
            if (db.ExecScalar("SELECT count(*) FROM pragma_table_info('tag_fact');") != "0" && db.ExecScalar("SELECT count(*) FROM pragma_table_info('tag_fact') WHERE name = 'mapped';") == "0")
            {
                db.Exec("ALTER TABLE tag_fact ADD COLUMN mapped INTEGER NOT NULL DEFAULT 1;");
                StoreLog.Info("tag_fact gained its mapped column");
            }
            // Every statement in the v7 script is CREATE ... IF NOT EXISTS, or an ADD COLUMN skipped when the column is held, so running
            // it again adds exactly what an earlier unreleased build's v7 lacked.
            db.Exec(WithoutColumnsHeld(db, LoadScript(7)));
            if (!hadFound)
                StoreLog.Notice("The store gained the table for what comments and lyrics hold (tag_found); --verify --backfill --backfill-level identity fills it for files already scanned.");
            if (!hadStamps)
                StoreLog.Info("track_copy gained tags_read_utc, tags_read_run_id and change_seq, and the views present_copy and tag_fact_typed were added");
        }

        /// <summary>The script less each <c>ALTER TABLE t ADD COLUMN c</c> whose column the store already holds, so the v7 script can be
        /// run again over a store an earlier unreleased build left at 7. Every other statement in it is CREATE ... IF NOT EXISTS.</summary>
        static string WithoutColumnsHeld(SqliteDb db, string script)
        {
            var rx = new System.Text.RegularExpressions.Regex(@"^\s*ALTER\s+TABLE\s+(\w+)\s+ADD\s+COLUMN\s+(\w+)[^;]*;\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);
            return rx.Replace(script, m =>
                db.ExecScalar($"SELECT count(*) FROM pragma_table_info('{m.Groups[1].Value}') WHERE name = '{m.Groups[2].Value}';") == "0" ? m.Value : "");
        }

        static string LoadScript(int version)
        {
            var name = $"Truedat.Store.Schema.v{version}.sql";
            using var s = typeof(SchemaMigrator).Assembly.GetManifestResourceStream(name)
                ?? throw new StoreException($"schema script {name} is not embedded in this build");
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
    }
}
