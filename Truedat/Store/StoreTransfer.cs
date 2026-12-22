using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Truedat.Store
{
    /// <summary>
    /// store-v3 T09 — snapshot / transfer / restore of the STORE itself, which is a different act from
    /// exporting a catalog: the catalog is derived (restoring it puts back the files the hub reads), the
    /// store is the authority (restoring it puts back what those files are derived FROM).
    ///
    /// A live store is never copied as a file. Under WAL the committed state lives across three files
    /// (<c>truedat.db</c>, <c>-wal</c>, <c>-shm</c>) and a plain copy of the first one is a torn read of
    /// whatever was in flight (G07). Every copy here goes through <c>VACUUM INTO</c>, which SQLite runs
    /// against a read snapshot and writes as one consistent, already-compacted database.
    ///
    /// Restore is a MUTATION, not a transfer of state the files already show: the caller publishes the
    /// restored store under a NEW generation, so a hub holding the old triple sees it move. The store
    /// being replaced is snapshotted first, so undoing a restore is the same command.
    /// </summary>
    internal static class StoreTransfer
    {
        /// <summary>The store's entry name inside a snapshot archive. An archive carrying it is a store
        /// snapshot; one that does not is a catalog archive and cannot restore a store.</summary>
        internal const string StoreEntryName = "truedat.db";

        internal readonly struct StoreCopy
        {
            internal StoreCopy(string path, long bytes, string sha256, int schema, long generation, int entries)
            { Path = path; Bytes = bytes; Sha256 = sha256; Schema = schema; Generation = generation; Entries = entries; }
            internal string Path { get; }
            internal long Bytes { get; }
            internal string Sha256 { get; }
            internal int Schema { get; }
            internal long Generation { get; }
            internal int Entries { get; }
        }

        /// <summary>Write a consistent copy of <paramref name="storePath"/> to <paramref name="destFile"/> via
        /// <c>VACUUM INTO</c> — never a file copy, so a live WAL store is safe to snapshot while a scan reads it.
        /// The destination must not exist: SQLite refuses to overwrite, and silently overwriting a store is the
        /// mistake this verb exists to make impossible. Returns the facts a manifest records.</summary>
        /// <param name="readOnlySource">Open the source with <see cref="SqliteDb.OpenReadOnly"/>: for a source that is not ours to
        /// change (a merge source), since the writing open switches a file to WAL mode.</param>
        internal static StoreCopy VacuumInto(string storePath, string destFile, bool readOnlySource = false)
        {
            var dest = Path.GetFullPath(destFile);
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir!);
            if (File.Exists(dest)) throw StoreException.Refused($"the snapshot target already exists: {dest}");

            // The facts are read on the SAME connection that then copies, and NOT inside a transaction: VACUUM INTO
            // refuses to run in one, and opening the finished copy to interrogate it would put that file into WAL mode
            // and leave a handle on it — which is how the staged copy ends up undeletable. truedat is single-writer by
            // design, so between these reads and the copy nothing of ours commits; VACUUM INTO's own read snapshot is
            // what makes the copy itself consistent.
            int schema; long generation; int entries;
            using (var db = readOnlySource ? SqliteDb.OpenReadOnly(storePath, queryOnly: false, leaveNoSideFiles: true) : SqliteDb.Open(storePath, create: false))
            {
                schema = SchemaMigrator.ReadVersion(db);
                generation = ReadGeneration(db);
                entries = (int)(ToLong(db.ExecScalar("SELECT COUNT(*) FROM track_location WHERE state <> 'retired';")) ?? 0);
                db.Exec($"VACUUM INTO '{dest.Replace("'", "''")}';");
            }
            return new StoreCopy(dest, new FileInfo(dest).Length, Sha256File(dest), schema, generation, entries);
        }

        /// <summary>True when a ZIP archive carries a store, or when the file IS a store — the raw <c>.bak.&lt;ts&gt;.db</c> a restore
        /// makes of the store it replaces, whose documented undo is this same command (codex review 2026-10-20 #5). False for a gz or
        /// plain catalog, which cannot carry one.</summary>
        internal static bool ArchiveContainsStore(string archivePath)
        {
            if (LooksLikeStore(archivePath)) return true;
            try
            {
                if (CatalogArchive.SniffFile(archivePath) != CatalogArchive.CatalogFormat.Zip) return false;
                using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                return FindStoreEntry(zip) != null;
            }
            catch (Exception) { return false; }
        }

        static ZipArchiveEntry? FindStoreEntry(ZipArchive zip)
            => zip.GetEntry(StoreEntryName)
               ?? zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".db", StringComparison.OrdinalIgnoreCase));

        /// <summary>Extract the store out of a snapshot archive to <paramref name="destFile"/> (streaming).</summary>
        internal static void ExtractStoreTo(string archivePath, string destFile)
        {
            // A raw store file (the undo backup, or any store): a consistent SQLite snapshot, never a file copy — a WAL store's committed
            // state spans the main file and its -wal, and a copy of the main file alone is an older checkpoint that passes every check
            // (rescan-2 R3). VacuumInto's read snapshot is what makes the staged copy whole. The source is opened read-only: it is
            // the file a person kept, and the writing open would switch it to WAL mode and checkpoint it.
            if (LooksLikeStore(archivePath)) { VacuumInto(archivePath, destFile, readOnlySource: true); return; }
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = FindStoreEntry(zip)
                ?? throw StoreException.Refused($"the archive carries no {StoreEntryName}: {archivePath}");
            using var es = entry.Open();
            using var dst = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            es.CopyTo(dst);
        }

        /// <summary>What a candidate store file has to be: it opens, it passes SQLite's own integrity check, and its
        /// schema is one this build reads. Throws <see cref="StoreException"/> naming the defect otherwise — a restore
        /// refuses a damaged or future store BEFORE the live one is replaced.</summary>
        /// <param name="inArchive">How a refusal says where the store came from; empty for --adopt-store, whose source is no archive.</param>
        internal static StoreCopy Validate(string candidate, string inArchive = " in the archive")
        {
            int schema; long generation; int entries;
            try
            {
                using var db = SqliteDb.Open(candidate, create: false);
                var check = db.ExecScalar("PRAGMA quick_check;");
                if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                    throw StoreException.Refused($"the store{inArchive} fails SQLite's integrity check ({check ?? "no answer"}); nothing was replaced.");
                schema = SchemaMigrator.ReadVersion(db);
                if (schema <= 0)
                    throw StoreException.Refused($"the file{inArchive} is a database but not a truedat store (no schema version); nothing was replaced.");
                if (schema > StoreSchema.CurrentVersion)
                    throw StoreException.Refused($"the store{inArchive} is schema v{schema} and this build reads v{StoreSchema.CurrentVersion}; "
                        + "nothing was replaced. Restore it with the truedat that wrote it, or upgrade truedat.");
                generation = ReadGeneration(db);
                entries = (int)(ToLong(db.ExecScalar("SELECT COUNT(*) FROM track_location WHERE state <> 'retired';")) ?? 0);
            }
            catch (StoreException) { throw; }
            catch (Exception ex)
            {
                throw StoreException.Refused($"the file{inArchive} is not a readable store ({ex.Message}); nothing was replaced.");
            }
            return new StoreCopy(candidate, new FileInfo(candidate).Length, Sha256File(candidate), schema, generation, entries);
        }

        internal readonly struct RestoreResult
        {
            internal RestoreResult(StoreCopy restored, string? backupPath, long generation, int installedSchema, string? damagedPath = null)
            { Restored = restored; BackupPath = backupPath; Generation = generation; InstalledSchema = installedSchema; DamagedPath = damagedPath; }
            /// <summary>Where the store that was replaced is kept when it could not be read, and so has no snapshot. Null otherwise.</summary>
            internal string? DamagedPath { get; }
            /// <summary>The store as the archive held it: its schema, its generation, its bytes.</summary>
            internal StoreCopy Restored { get; }
            /// <summary>The schema of the store now in place. An archive from an earlier release holds an older schema and the
            /// restore brings it up to date before installing it, so this is what a report of the installed store must say.</summary>
            internal int InstalledSchema { get; }
            /// <summary>The snapshot of the store that was replaced — null when there was none to replace.</summary>
            internal string? BackupPath { get; }
            /// <summary>The generation the restored store now carries: advanced, because a restore is a change the
            /// consumer must see even when the restored bytes are older than what it cached.</summary>
            internal long Generation { get; }
        }

        /// <summary>Replace <paramref name="storePath"/> with the store inside <paramref name="archivePath"/>:
        /// extract beside the target, validate it, snapshot the store being replaced (<c>VACUUM INTO</c>, rotated),
        /// swap atomically, drop the replaced store's WAL pair, advance the generation. The files are NOT published
        /// here — the caller publishes from the restored store, so the triple still has one writer (T07). A store being
        /// replaced that SQLite cannot read has no snapshot: it is moved aside whole (<see cref="SetAsideDamaged"/>) and
        /// <see cref="RestoreResult.DamagedPath"/> names it.</summary>
        /// <param name="filesGeneration">The generation the PUBLISHED files beside the destination already carry (the catalog's origin, the
        /// companion's), or 0. The restored store's generation must exceed this too: with the destination store MISSING there is no
        /// replaced store to floor on, and the files still say what a consumer last saw (execution review 2026-10-21, D2).</param>
        /// <param name="adopt">--adopt-store: the source is another computer's live store, copied by its own rules, and its folders are
        /// moved in the staged copy before anything here is replaced.</param>
        /// <param name="dryRun">Stage, validate and prepare, then remove the staged copy: nothing is replaced.</param>
        internal static RestoreResult RestoreStore(string archivePath, string storePath, int keepBackups, long filesGeneration = 0, AdoptStore? adopt = null, bool dryRun = false)
        {
            string inArchive = adopt == null ? " in the archive" : "";
            var store = Path.GetFullPath(storePath);
            var dir = Path.GetDirectoryName(store);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);

            // One name per run, never a shared one: a --dry-run preview takes no writer lock, so a preview and a real restore of the
            // same store overlapped on <store>.restore.tmp and each deleted the other's staging copy (MBXGO review 2026-12-13). The
            // name carries this process and the moment it began, and nothing removes a staging copy it did not make. A copy left by
            // a run that died is swept at the next scan, like every other working file.
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var staged = store + ".restore." + System.Diagnostics.Process.GetCurrentProcess().Id.ToString(inv) + "-"
                       + DateTime.UtcNow.Ticks.ToString(inv) + ".tmp";
            StoreCopy candidate;
            long generation; int installedSchema;
            // The restored store's generation must exceed the one it REPLACES, not just its own. A snapshot taken at
            // generation 1 and restored over a store at generation 2 would otherwise republish generation 2 with
            // different content, and a consumer holding 2 would never look again — the one thing the generation
            // exists to prevent. The floor is read now; a writer advancing the live store under a restore is the
            // single-writer rule broken, and the swap below re-checks it anyway.
            long floor = filesGeneration;
            if (File.Exists(store))
            {
                // labs 2026-10-24 finding 2: --restore is run precisely when the live store is torn, corrupt or held open, and this read
                // sat outside every guard — a raw SqliteException instead of the one sentence everything below produces. An unreadable
                // live store has no generation to floor on; the snapshot of it taken below is what decides whether the restore proceeds.
                try { floor = Math.Max(ReadGenerationOf(store), filesGeneration); }
                catch (Exception) { }
            }
            // labs 2026-10-24 finding 5: a torn zip, a missing entry or a full volume is the ARCHIVE failing to be read, and said so;
            // folded into the open's catch it read "the store in the archive cannot be opened by this build" and sent the operator to
            // schema versions.
            try { if (adopt != null) adopt.CopyTo(staged); else ExtractStoreTo(archivePath, staged); }
            catch (StoreException) { DeleteStaged(staged); throw; }
            catch (Exception ex)
            {
                DeleteStaged(staged);
                throw StoreException.Refused($"{(adopt == null ? "the archive" : "the store")} could not be read ({ex.Message}): {archivePath}; nothing was replaced.", ex);
            }
            try
            {
                candidate = Validate(staged, inArchive);   // the archive's store as it was written: its schema, its generation
                // codex 2026-10-23 F2: everything this build does when it opens a store — the schema migration, the root fold, the
                // flatness conversion, the verdict derivation — runs on the STAGED copy, so a candidate the validator accepts but this
                // build cannot open is refused while the working store is still in place. It used to be installed first and opened
                // second, and the refusal left an unopenable store where the working one had been. The generation is set here too,
                // so the restored store is never opened again after the swap.
                using (StoreLog.WorkingCopy())
                using (var os = OpenStore.Open(staged, create: false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                using (var tx = os.Db.BeginTransaction())
                {
                    installedSchema = SchemaMigrator.ReadVersion(os.Db);
                    adopt?.Prepare(os, dryRun);
                    generation = os.Dal.AdvanceGeneration();
                    CopyChange.NewEpoch(os.Dal);   // S7-3: the restored numbers can repeat ones a reader saw for another state
                    if (generation <= floor)
                    {
                        generation = floor + 1;
                        os.Dal.MetaSet(StoreDal.GenerationKey, generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    tx.Complete();
                }
                foreach (var side in StagedBackups(staged))   // a migration's own backup, of a copy
                    try { File.Delete(side); } catch { }
            }
            catch (StoreException) { DeleteStaged(staged); throw; }
            catch (Exception ex)
            {
                DeleteStaged(staged);
                throw StoreException.Refused($"the store{inArchive} cannot be opened by this build ({ex.Message}); nothing was replaced.", ex);
            }

            if (dryRun) { DeleteStaged(staged); return new RestoreResult(candidate, null, generation, installedSchema); }

            // The store being replaced becomes a snapshot of its own, so this is reversible by the same command.
            string? backup = null, damaged = null;
            long replacedGeneration = 0;
            if (File.Exists(store))
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd.HHmmss");
                var storeName = Path.GetFileName(store);
                // WorkFolder.BackupPath: the work folder for a store beside a settled catalog, beside the store otherwise.
                backup = global::Truedat.WorkFolder.BackupPath(store, storeName + ".bak." + stamp + ".db");
                for (int n = 2; File.Exists(backup); n++) backup = global::Truedat.WorkFolder.BackupPath(store, storeName + ".bak." + stamp + "-" + n + ".db");   // two restores in one second (an undo) never collide
                try
                {
                    replacedGeneration = VacuumInto(store, backup).Generation;
                }
                catch (Exception ex) when (IsDamaged(ex))
                {
                    // A store SQLite cannot read has no snapshot to take, and a restore is what repairs it: the file is kept
                    // under a name of its own and the restore goes on. Its WAL pair goes with it, since it describes that file.
                    try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                    backup = null;
                    try { damaged = SetAsideDamaged(store, stamp); }
                    catch (Exception moveEx)
                    {
                        DeleteStaged(staged);
                        throw new StoreException($"the store being replaced is damaged ({ex.Message}) and could not be moved aside ({moveEx.Message}); nothing was replaced.", moveEx);
                    }
                    StoreLog.Info($"restore: the store being replaced could not be read ({ex.Message}); kept aside as {damaged}");
                }
                catch (Exception ex)
                {
                    DeleteStaged(staged);
                    throw new StoreException($"could not snapshot the store being replaced ({ex.Message}); nothing was replaced.", ex);
                }
            }

            try { Program.AtomicReplace(staged, store); }
            catch (Exception ex)
            {
                DeleteStaged(staged);
                throw new StoreException($"could not install the restored store ({ex.Message}); the store was left as it was"
                    + (backup != null ? $" and its snapshot is {backup}" : "") + ".", ex);
            }
            // Older copies go only now that the restored store is in place, and never the one just made or the one restored.
            if (backup != null) RotateStoreBackups(store, keepBackups, backup, archivePath);
            // A WAL/-shm pair left from the replaced store describes a database that is gone, and SQLite would read it
            // as this file's, so they go with it.
            foreach (var side in new[] { store + "-wal", store + "-shm" })
                try { if (File.Exists(side)) File.Delete(side); } catch { }

            // The live store moved past the floor between the read above and its snapshot: set the generation past what was replaced.
            if (replacedGeneration >= generation)
            {
                using var os = OpenStore.Open(store, create: false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                using var tx = os.Db.BeginTransaction();
                generation = replacedGeneration + 1;
                os.Dal.MetaSet(StoreDal.GenerationKey, generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
                tx.Complete();
            }
            return new RestoreResult(candidate, backup, generation, installedSchema, damaged);
        }

        /// <summary>Whether a failure to copy a store says the file itself is damaged: SQLite's "malformed" (11) or "not a
        /// database" (26). A full disk, a store another program holds and a file that cannot be opened are not damage, and keep
        /// their own refusals and exit codes.</summary>
        internal static bool IsDamaged(Exception ex)
        {
            if (DiskFull.Is(ex)) return false;
            for (Exception? e = ex; e != null; e = e.InnerException)
                if (e is SqliteException se) return (se.ResultCode & 0xFF) == 11 || (se.ResultCode & 0xFF) == 26;
            return false;
        }

        /// <summary>Moves a store that cannot be read, and its WAL pair, to <c>&lt;store&gt;.damaged.&lt;time&gt;.db</c> where its
        /// backups go. The name is not a backup's, so no rotation counts it or removes it. Returns the new path.</summary>
        static string SetAsideDamaged(string store, string stamp)
        {
            var storeName = Path.GetFileName(store);
            var aside = global::Truedat.WorkFolder.BackupPath(store, storeName + ".damaged." + stamp + ".db");
            for (int n = 2; File.Exists(aside); n++) aside = global::Truedat.WorkFolder.BackupPath(store, storeName + ".damaged." + stamp + "-" + n + ".db");
            var asideDir = Path.GetDirectoryName(aside);
            if (!string.IsNullOrEmpty(asideDir)) Directory.CreateDirectory(asideDir!);
            File.Move(store, aside);
            foreach (var suffix in new[] { "-wal", "-shm" })
                try { if (File.Exists(store + suffix)) File.Move(store + suffix, aside + suffix); }
                catch (Exception ex) { StoreLog.Info($"restore: {store + suffix} could not be moved beside the damaged store ({ex.Message})"); }
            return aside;
        }

        /// <summary>The staging file and whatever opening it left beside it (its WAL pair, a migration's backup of it).</summary>
        static void DeleteStaged(string staged)
        {
            foreach (var f in new[] { staged, staged + "-wal", staged + "-shm" })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            try
            {
                foreach (var f in StagedBackups(staged))
                    try { File.Delete(f); } catch { }
            }
            catch { }
        }

        /// <summary>The backups a migration on open made of a staged copy: beside it, or in the work folder when the copy sits in a
        /// settled catalog folder (SchemaMigrator.BackupBeside goes through WorkFolder.BackupPath).</summary>
        static IEnumerable<string> StagedBackups(string staged)
        {
            var found = new List<string>();
            foreach (var d in global::Truedat.WorkFolder.BackupFolders(staged))
                try { found.AddRange(Directory.GetFiles(d, Path.GetFileName(staged) + ".bak.*")); } catch { }
            return found;
        }

        /// <summary>The generation a store records, read without changing it. The read-write opener sets the write-ahead journal on
        /// whatever it opens, so reading the floor this way turned a destination that keeps a rollback journal into a WAL store --
        /// during a preview that is supposed to leave it alone (MBXGO review 2026-12-13).</summary>
        static long ReadGenerationOf(string storePath)
        {
            using var db = SqliteDb.OpenReadOnly(storePath);
            return ReadGeneration(db);
        }

        /// <summary>Keep the newest <paramref name="keepN"/> store snapshots beside a store (names matching
        /// "&lt;store file name&gt;.bak."). Rotation, never truncation: keepN &lt;= 0 keeps everything — the ruling
        /// the catalog backups already follow. Two naming formats share the prefix — the migration's <c>.bak.v2.&lt;stamp&gt;</c> and the
        /// restore's <c>.bak.&lt;stamp&gt;.db</c> — and by NAME every <c>v…</c> sorts above every dated one, so a name sort deleted the
        /// undo snapshot a restore had just made (codex review 2026-10-20 #4). Newest is by write time; <paramref name="protect"/>
        /// is never deleted.</summary>
        /// <summary>The rotation with the one line an operator sees, used wherever a store copy is made or a scan ends. Field report
        /// 2026-12-13: four copies and 2.8 GB beside a library whose keep-backups is 2 — the setting was honoured by this rotation and
        /// this rotation had exactly one caller, --restore, so every copy a schema upgrade, a --purge or a --remap made was kept for
        /// good. The number means the number.</summary>
        internal static int RotateBackupsAndSay(string storePath, int keepN, string? protect = null)
        {
            int removed = RotateStoreBackups(storePath, keepN, protect);
            if (removed > 0)
                StoreLog.Notice($"{removed} older store {(removed == 1 ? "copy" : "copies")} removed; the newest {keepN} {(keepN == 1 ? "is" : "are")} kept (--keep-backups)");
            return removed;
        }

        internal static int RotateStoreBackups(string storePath, int keepN, params string?[] protect)
        {
            if (keepN <= 0) return 0;
            var dir = Path.GetDirectoryName(Path.GetFullPath(storePath));
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            var prefix = Path.GetFileName(storePath) + ".bak.";
            // Fail-safe (operator 2026-11-06), the catalog backups' rule: keep the newest N AND the newest N at least half the
            // largest, so small store backups never push the full ones out; a file that is not a SQLite database is never deleted
            // and never counted.
            // Both places a store's backups can be (WorkFolder.BackupFolders): its backup folder, then the store's own folder.
            var backups = global::Truedat.WorkFolder.BackupFolders(storePath)
                .SelectMany(d => { try { return Directory.GetFiles(d); } catch { return new string[0]; } })
                .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(f => (Path: f, Bytes: StoreBackupBytes(f)))
                .Where(b => b.Bytes.HasValue)
                .OrderByDescending(b => File.GetLastWriteTimeUtc(b.Path))
                .ThenByDescending(b => Path.GetFileName(b.Path), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (backups.Count <= keepN) return 0;
            long largest = backups.Max(b => b.Bytes!.Value);
            var keep = new HashSet<string>(backups.Take(keepN).Select(b => Path.GetFullPath(b.Path)), StringComparer.OrdinalIgnoreCase);
            foreach (var b in backups.Where(b => b.Bytes!.Value * 2 >= largest).Take(keepN)) keep.Add(Path.GetFullPath(b.Path));
            foreach (var p in protect) if (p != null) keep.Add(Path.GetFullPath(p));
            int deleted = 0;
            foreach (var old in backups.Where(b => !keep.Contains(Path.GetFullPath(b.Path))))
                try { File.Delete(old.Path); deleted++; } catch { }
            return deleted;
        }

        /// <summary>A store backup's size for rotation; null when the file is not a SQLite database (wrong header, or too short).</summary>
        static long? StoreBackupBytes(string path)
        {
            try
            {
                var len = new FileInfo(path).Length;
                if (len < 512) return null;
                var head = new byte[16];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    if (fs.Read(head, 0, 16) != 16) return null;
                return System.Text.Encoding.ASCII.GetString(head) == "SQLite format 3\0" ? len : (long?)null;
            }
            catch { return null; }
        }

        /// <summary>store-v3 T10: every live entry of another store, display path → entry, across EVERY root — a shard
        /// store minted on another machine names its own root, and a merge reading only the primary root would drop
        /// exactly the shard's share. Read in one snapshot; the source is opened read-only and never migrated.
        /// An OLDER store is read through a migrated working copy: this build's mapper reads only the current column types,
        /// and a v2 REAL read as a scaled integer turned bpm 120.5 into 12 (2026-10-20).</summary>
        internal static Dictionary<string, TrackEntry> ReadEntries(string storePath) => ReadAtCurrentSchema(storePath, ReadCurrent);

        /// <summary>Runs <paramref name="read"/> on a store at this build's schema: the store itself when it is current, otherwise a working
        /// copy migrated to the current schema and removed afterwards. Every pass that reads a merge source goes through here, so the track
        /// pass and the edge pass see the same tables. A store from a newer schema, or a file that is not a store, is refused.</summary>
        internal static T ReadAtCurrentSchema<T>(string storePath, Func<string, T> read)
        {
            // Every open of the source is read-only: the writing open switches a file to WAL mode, which changed a source kept in
            // DELETE mode (MBXGO review DB2). The older-schema copy is migrated on its own, never the source.
            int schema;
            using (var probe = SqliteDb.OpenReadOnly(storePath)) schema = SchemaMigrator.ReadVersion(probe);
            if (schema <= 0) throw StoreException.Refused($"not a truedat store: {storePath}");
            if (schema > StoreSchema.CurrentVersion)
                throw StoreException.Refused($"{storePath} is schema v{schema} and this build reads v{StoreSchema.CurrentVersion}.");
            if (schema == StoreSchema.CurrentVersion) return read(storePath);

            var work = Path.Combine(Path.GetTempPath(), ".truedat-merge-" + Guid.NewGuid().ToString("N"));
            try
            {
                var copy = VacuumInto(storePath, Path.Combine(work, "source.db"), readOnlySource: true).Path;
                StoreLog.Info($"merge source {storePath} is schema v{schema}: reading a copy migrated to v{StoreSchema.CurrentVersion}; the source is not changed");
                using (OpenStore.Open(copy, create: false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { }   // migrates the copy, backup first
                return read(copy);
            }
            finally { try { Directory.Delete(work, true); } catch (Exception ex) { StoreLog.Warn($"could not remove the working copy {work}: {ex.Message}"); } }
        }

        static Dictionary<string, TrackEntry> ReadCurrent(string storePath)
        {
            var result = new Dictionary<string, TrackEntry>(PathComparer.Instance);
            using var db = SqliteDb.OpenReadOnly(storePath);
            using var dal = new StoreDal(db);
            using var snap = db.BeginRead();
            foreach (var root in dal.ListRoots())
                foreach (var (display, entry) in dal.ReadEntries(root.Id))
                    result[display] = entry;
            snap.Complete();
            return result;
        }

        /// <summary>True when a file is a SQLite database by its own header magic — the one honest way to tell a merge
        /// source that is a store from one that is a catalog, since either may be named anything.</summary>
        internal static bool LooksLikeStore(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var head = new byte[16];
                int n = fs.Read(head, 0, head.Length);
                return n == 16 && Encoding.ASCII.GetString(head, 0, 15) == "SQLite format 3";
            }
            catch (Exception) { return false; }
        }

        /// <summary>The store's generation read with a plain scalar query rather than through <see cref="StoreDal"/>.
        /// The DAL caches prepared statements and holds them until it is disposed; an undisposed one leaves the
        /// connection with unfinalized statements, so <c>sqlite3_close_v2</c> defers and the FILE stays locked —
        /// which is exactly what stopped a validated copy from being moved into place.</summary>
        static long ReadGeneration(SqliteDb db)
            => ToLong(db.ExecScalar($"SELECT value FROM store_meta WHERE key = '{StoreDal.GenerationKey}';")) ?? 0;

        static long? ToLong(string? s) => long.TryParse(s, out var v) ? v : (long?)null;

        internal static string Sha256File(string path)
        {
            using var sha = SHA256.Create();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            var sb = new StringBuilder(64);
            foreach (var b in sha.ComputeHash(fs)) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
