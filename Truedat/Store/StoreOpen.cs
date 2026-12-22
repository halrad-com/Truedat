using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>The one way every store verb opens a store: probe winsqlite3 (refuse, exit 4), open or
    /// create, apply the schema, read or mint the machine identity. Every refusal is a StoreException
    /// carrying the operator-facing sentence and the exit code.</summary>
    internal sealed class OpenStore : IDisposable
    {
        internal SqliteDb Db { get; }
        internal StoreDal Dal { get; }
        internal MachineIdentity Machine { get; }
        internal SqliteProbeResult Probe { get; }
        internal string Path { get; }

        OpenStore(SqliteDb db, StoreDal dal, MachineIdentity machine, SqliteProbeResult probe, string path)
        { Db = db; Dal = dal; Machine = machine; Probe = probe; Path = path; }

        /// <summary>Why an existing store file cannot be written, or null when it can (or does not exist yet). Asked before the
        /// file is opened: SQLite opens a read-only file without complaint and fails at its first write, which for an older store
        /// is in the middle of the upgrade (after the backup was made) and for a current one is the scan's first save, after the
        /// analysis it then cannot keep. A file in use or on a volume that is away is not this finding — SQLite reports those.</summary>
        internal static string? NotWritableReason(string storePath)
        {
            try
            {
                if (!File.Exists(storePath)) return null;
                if ((File.GetAttributes(storePath) & FileAttributes.ReadOnly) != 0) return "its read-only attribute is set";
                using (new FileStream(storePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { }
                return null;
            }
            catch (UnauthorizedAccessException) { return "this account may not write to it"; }
            catch { return null; }
        }

        internal static OpenStore Open(string? storePath, bool create, string truedatVersion, string nowUtc)
        {
            if (string.IsNullOrWhiteSpace(storePath))
                throw StoreException.Refused("No store resolved. Pass --store <path\\truedat.db>, or run from a library so the default (truedat.db beside mbxmoods.json, or a local per-library path when the catalog is on a share) can be found.");
            var full = System.IO.Path.GetFullPath(storePath!);

            var probe = SqliteProbe.Probe();
            if (!probe.Ok)
            {
                StoreLog.Error(probe.Message ?? "SQLite unavailable");
                throw new StoreException(probe.Message ?? "SQLite unavailable", StoreExitCodes.StoreUnavailable);
            }

            if (!create && !File.Exists(full))
                throw StoreException.Refused($"Store not found: {full}. Run --store-import first to create it.");
            if (create)
            {
                var dir = System.IO.Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
            }

            if (NotWritableReason(full) is string notWritable)
                throw StoreException.Refused($"The store {full} is read-only ({notWritable}), so nothing can be saved to it. Make the file writable and run again.");

            bool network = StoreLocation.IsNetworkPath(full);
            if (network)
                StoreLog.Warn($"store on a network path: {full} — not recommended (every page read and write is a round trip); opening with exclusive locking, one process only");

            SqliteDb? db = null;
            StoreDal? dal = null;
            try
            {
                db = SqliteDb.Open(full, create, exclusiveLocking: network);
                SchemaMigrator.Apply(db, truedatVersion);
                // A store at the current number made by an earlier build, before a column was added to that schema's script in
                // place: the migrator runs no script on it, so it lacks what this build reads. Such a store is not refused (operator
                // 2026-12-09: optional, like no edges - no worse than before, better once rescanned): the columns the script adds
                // with ADD COLUMN are added here, empty. Only a column nothing can add leaves the store unusable, and that one is
                // refused before anything is written to it.
                // What the mapper needs and no script line adds cannot be made: such a store is refused, untouched.
                string Names(List<string> cols) => string.Join(", ", cols.ConvertAll(m => m.Substring(m.IndexOf('.') + 1)));
                var gaps = SchemaMigrator.MissingFromCurrentScript(db);
                var cannot = TrackEntryMapper.MissingStoreColumns(db).FindAll(c => !gaps.Contains(c));
                if (cannot.Count > 0)
                    throw new StoreException($"The store {full} was made by an earlier build of schema {SchemaMigrator.ReadVersion(db)} and lacks "
                        + $"columns this build cannot add ({Names(cannot)}). It has to be rebuilt from its catalog with truedat --store-import.") { NeedsRebuild = true };
                string? addedFields = null;
                if (gaps.Count > 0)
                {
                    SchemaMigrator.CompleteFromCurrentScript(db);
                    var columns = gaps.FindAll(g => g.Contains("."));
                    addedFields = columns.Count > 0 ? Names(columns) : string.Join(", ", gaps);
                    // The console gets the schema number only; what was added is for the log (the scan's own Store line says
                    // how many tracks are analyzed again).
                    StoreLog.Notice($"the store was updated to schema {SchemaMigrator.ReadVersion(db)}.");
                    StoreLog.Info($"store completed from the current script: {addedFields} added. {full}");
                }
                // A view whose text changed in the script since this store was made is made again from the script: IF NOT EXISTS
                // never replaces one. No row changes, so nothing is said on the console and no rescan is asked for.
                var staleViews = SchemaMigrator.ViewsBehindCurrentScript(db);
                if (staleViews.Count > 0)
                {
                    SchemaMigrator.ReplaceViews(db, staleViews);
                    StoreLog.Info($"store views made again from the current script: {string.Join(", ", staleViews)}. {full}");
                }
                dal = new StoreDal(db);
                // Detect, upgrade, force the rescan (operator 2026-12-09): the mark makes every scan analyze again the tracks analyzed
                // before the upgrade, until a whole scan has run to its end (StoreScan.RescanPendingKey).
                if (addedFields != null) dal.MetaSet(StoreScan.RescanPendingKey, addedFields);
                MediaTypes.SyncNames(dal);   // the list of types a media can be, for readers; written only when it differs
                var machine = MachineIdentity.EnsureMinted(dal, Environment.MachineName, nowUtc);
                FoldNestedRoots(db, dal, nowUtc);   // a store left with nested primary roots is repaired before anything reads it
                ConvertSpectralFlatness(db, dal);   // rows an older build wrote with the three-band average get Essentia's value
                VerdictStore.EnsureCurrent(db, dal, nowUtc);   // T19: derive / re-derive the verdict projection when the build's tags differ
                StoreLog.Info($"store open: {full} (schema v{SchemaMigrator.ReadVersion(db)}, sqlite {probe.VersionText}, machine {machine.Id} on {machine.CreatedByHost})");
                return new OpenStore(db, dal, machine, probe, full);
            }
            catch (SqliteException ex)
            {
                // Not a database, locked, read-only share: one plain sentence, never an escaping stack trace (review #6).
                // The DAL's cached statements go first: a connection closed under live statements stays open, and the file
                // stayed locked — a refused restore could not delete its staging copy (codex 2026-10-23 F2 follow-up).
                dal?.Dispose(); db?.Dispose();
                throw new StoreException($"The store {full} could not be opened: {ex.Message}") { RebuildMayHelp = true };
            }
            catch { dal?.Dispose(); db?.Dispose(); throw; }
        }

        /// <summary>The open of a verb that only reports (--store-info, --store-roundtrip, --stats and --duplicates with a store):
        /// SQLite's read-only open, and nothing of what <see cref="Open"/> does to bring a store up to date. No migration, no
        /// backup, no completed column, no machine id minted, no checkpoint when it closes, so the store's file holds the same
        /// bytes afterwards and its folder the same files. A store this build would first have to change is refused in one
        /// sentence (exit 2): one of another schema number, or one an earlier build of this schema made. A scan is what
        /// updates a store.</summary>
        internal static OpenStore OpenToRead(string? storePath)
        {
            if (string.IsNullOrWhiteSpace(storePath))
                throw StoreException.Refused("No store resolved. Pass --store <path\\truedat.db>, or run from a library so the default (truedat.db beside mbxmoods.json, or a local per-library path when the catalog is on a share) can be found.");
            var full = System.IO.Path.GetFullPath(storePath!);

            var probe = SqliteProbe.Probe();
            if (!probe.Ok)
            {
                StoreLog.Error(probe.Message ?? "SQLite unavailable");
                throw new StoreException(probe.Message ?? "SQLite unavailable", StoreExitCodes.StoreUnavailable);
            }
            if (!File.Exists(full))
                throw StoreException.Refused($"Store not found: {full}. Run --store-import first to create it.");

            SqliteDb? db = null;
            StoreDal? dal = null;
            try
            {
                db = SqliteDb.OpenReadOnly(full, leaveNoSideFiles: true);
                int version = SchemaMigrator.ReadVersion(db);
                string? refusal = null;
                bool needsScan = false;
                if (version <= 0)
                    refusal = $"The file at {full} holds no truedat store (no schema version). Nothing was changed.";
                else if (version > StoreSchema.CurrentVersion)
                    refusal = $"The store at {full} is at schema {version}; this build reads schema {StoreSchema.CurrentVersion}. It was written by a later build of truedat. Nothing was changed.";
                else if (version != StoreSchema.CurrentVersion)
                {
                    needsScan = true;
                    refusal = $"The store at {full} is at schema {version}; this build reads schema {StoreSchema.CurrentVersion}. A scan with this build updates it, with a backup first. Nothing was changed.";
                }
                else
                {
                    // The same two questions Open asks of a store at the current number: what the current script would add, and
                    // what the mapper reads that no script line adds. The second has the sentence and exit code Open gives it.
                    var gaps = SchemaMigrator.MissingFromCurrentScript(db);
                    var cannot = TrackEntryMapper.MissingStoreColumns(db).FindAll(c => !gaps.Contains(c));
                    if (cannot.Count > 0)
                        throw new StoreException($"The store {full} was made by an earlier build of schema {version} and lacks columns this build cannot add "
                            + $"({string.Join(", ", cannot.ConvertAll(m => m.Substring(m.IndexOf('.') + 1)))}). It has to be rebuilt from its catalog with truedat --store-import.") { NeedsRebuild = true };
                    if (gaps.Count > 0)
                    {
                        needsScan = true;
                        refusal = $"The store at {full} was made by an earlier build of schema {version} and lacks {string.Join(", ", gaps)}. A scan with this build completes it. Nothing was changed.";
                    }
                }
                if (refusal != null)
                {
                    StoreLog.Info("read-only open refused: " + refusal);
                    var refused = StoreException.Refused(refusal);
                    refused.NeedsScan = needsScan;
                    throw refused;
                }
                dal = new StoreDal(db);
                var machine = MachineIdentity.Read(dal, Environment.MachineName);
                StoreLog.Info($"store open, read-only: {full} (schema v{version}, sqlite {probe.VersionText}, machine {machine.Id} on {machine.CreatedByHost})");
                return new OpenStore(db, dal, machine, probe, full);
            }
            catch (SqliteException ex)
            {
                dal?.Dispose(); db?.Dispose();
                throw new StoreException($"The store {full} could not be opened: {ex.Message}") { RebuildMayHelp = true };
            }
            catch { dal?.Dispose(); db?.Dispose(); throw; }
        }

        /// <summary>The repair half of <see cref="StoreDal.FoldNestedRoots"/>: a store written before the fold ran at root minting
        /// (or by any path that minted a sub-folder root first) is folded the first time it is opened, so every reader — the
        /// export, the scan's load, --store-info, the hub — sees one root instead of each needing its own workaround. A mutation
        /// a consumer can see (the locations' roots), so it advances the generation. A healthy store's open stays a read.</summary>
        static void FoldNestedRoots(SqliteDb db, StoreDal dal, string nowUtc)
        {
            if (!dal.HasNestedRoots()) return;
            // Default safe (operator 2026-10-15): this repair DELETES rows — the losing duplicate location's copy and verdict — so the store
            // is copied beside itself first, as the schema migration does (review 2026-10-24 #5). VACUUM INTO runs outside the transaction.
            string backup = SchemaMigrator.BackupBeside(db, "roots");
            List<RootFold> folds;
            using (var tx = db.BeginTransaction())
            {
                folds = dal.FoldNestedRoots();
                // A merge dropped one location's verdict; the projection is a row iff the block, so it is derived again.
                if (folds.Any(f => f.Merged > 0)) VerdictStore.DeriveAll(dal, nowUtc);
                if (folds.Count > 0) dal.AdvanceGeneration();
                tx.Complete();
            }
            foreach (var f in folds) StoreLog.Info("root " + f);
            if (folds.Count > 0) StoreLog.Notice($"the store listed one library folder more than once; the entries were merged into one. The store as it was is kept at {backup}");
        }

        /// <summary>store_meta key: "1" once an open has found no description left to convert (<see cref="ConvertSpectralFlatness"/>).
        /// The key travels with the store's file, so a restored or adopted store is looked through unless a build that sets the
        /// key already did. Every later description is written through <see cref="StoreDal.UpsertContent"/>, which keeps the two
        /// values equal, so nothing clears the key.</summary>
        internal const string FlatnessConvertedKey = "spectralFlatness.converted";

        /// <summary>spectralFlatness is Essentia's spectral_flatness_db: FlatnessDB over the Bark bands, emitted by the music extractor as
        /// barkbands_flatness_db, so it equals barkFlatness. Rows written 2026-08-11 .. 2026-10-19 carry truedat's old three-band
        /// average instead; they are converted from the stored Bark value (same 4-dp scaled integer, so the copy is exact), no audio
        /// read. A consumer-visible change, so the generation advances. A store with nothing to convert opens as a read. The look
        /// reads every description (no index serves it), so it is made once: <see cref="FlatnessConvertedKey"/> records the answer.</summary>
        static void ConvertSpectralFlatness(SqliteDb db, StoreDal dal)
        {
            if (dal.MetaGet(FlatnessConvertedKey) == "1") return;
            const string Differs = "barkFlatness IS NOT NULL AND spectralFlatness IS NOT barkFlatness";
            if (dal.ScalarLong($"SELECT EXISTS(SELECT 1 FROM track_content WHERE {Differs});") == 0)
            {
                dal.MetaSet(FlatnessConvertedKey, "1");
                StoreLog.Info("spectralFlatness: no description left to convert; recorded, so later opens do not look again");
                return;
            }
            int converted;
            using (var tx = db.BeginTransaction())
            {
                dal.ExecBound($"UPDATE track_content SET spectralFlatness = barkFlatness WHERE {Differs};");
                converted = db.Changes;
                dal.AdvanceGeneration();
                dal.MetaSet(FlatnessConvertedKey, "1");
                tx.Complete();
            }
            StoreLog.Info($"spectralFlatness is Essentia's Bark-band flatness: {converted:N0} descriptions converted from the old three-band average, from the stored Bark value");
        }

        public void Dispose() { Dal.Dispose(); Db.Dispose(); }
    }
}
