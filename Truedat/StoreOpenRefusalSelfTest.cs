using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Two things a run record and a scan must get right about the store.
    ///
    /// A store file that cannot be written (its read-only attribute is set, or the account may not write it) is refused
    /// in one sentence when it is opened — before a backup is made of it, before a migration starts, and before a scan
    /// analyzes anything it could not then save. And a scan's record names the store generation the run ended at, not
    /// the one it read before its last publication moved it.
    /// </summary>
    internal static class StoreOpenRefusalSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: a file that cannot be written is refused at open; the run record names the final generation");
            TestReadOnly(assert);
            TestRecordGeneration(assert);
            TestCli(assert);
            TestPreviewStoreCompleted(assert);
            TestChangedViewReplaced(assert);
            TestStoreReadErrorIsRefusal(assert);
            TestCrashReport(assert);
        }

        // A view whose text changed in the current schema's script since a store was made. Every view is made with CREATE VIEW IF
        // NOT EXISTS, which leaves an existing view as it is, so the store kept the older text for good: a reader asking for a
        // column the view gained got "no such column" from a store at the right schema number (reader review 2026-12-08). A view
        // holds no rows, so a store opened for writing has each such view dropped and made again from the script. Nothing the
        // store holds changes: no copy is made, no line is printed, and no rescan is asked for.
        static void TestChangedViewReplaced(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            var said = new List<string>(); var sinkWas = StoreLog.Sink; var thresholdWas = StoreLog.Threshold;
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = new TrackEntry
                    {
                        Features = new TrackFeatures { Artist = "A", Title = "a", Bpm = 120 },
                        LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('a', 64),
                    },
                }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

                List<string> behind;
                using (var db = SqliteDb.Open(store, false)) behind = SchemaMigrator.ViewsBehindCurrentScript(db);
                assert(behind.Count == 0, $"store-open: a store this build made has no view behind the script ({string.Join(", ", behind)})");

                // An earlier build's present_copy: fewer columns, and no hash kind.
                string presenceWas;
                using (var db = SqliteDb.Open(store, false))
                {
                    presenceWas = db.ExecScalar("SELECT sql FROM sqlite_master WHERE type = 'view' AND name = 'tag_presence';") ?? "";
                    db.Exec("DROP VIEW present_copy; CREATE VIEW present_copy AS SELECT l.id AS location_id, l.display_path FROM track_location l WHERE l.state = 'present';");
                    behind = SchemaMigrator.ViewsBehindCurrentScript(db);
                }
                assert(behind.Count == 1 && behind[0] == "present_copy", $"store-open: a view whose text differs from the script's is found, and only that one ({string.Join(", ", behind)})");

                StoreLog.Sink = said.Add; StoreLog.Threshold = StoreLogLevel.Notice;
                string? message = null; string? mark = null;
                try { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) mark = os.Dal.MetaGet(StoreScan.RescanPendingKey); }
                catch (Exception ex) { message = ex.GetType().Name + ": " + ex.Message; }
                assert(message == null, $"store-open: a store with an older view opens ({message})");

                string? kind = null, readError = null, presenceNow = null;
                using (var db = SqliteDb.Open(store, false))
                {
                    try { kind = db.ExecScalar("SELECT audio_sha256_kind FROM present_copy LIMIT 1;"); }
                    catch (Exception ex) { readError = ex.Message; }
                    behind = SchemaMigrator.ViewsBehindCurrentScript(db);
                    presenceNow = db.ExecScalar("SELECT sql FROM sqlite_master WHERE type = 'view' AND name = 'tag_presence';");
                }
                assert(readError == null && kind != null && kind.StartsWith("content_hash:audio-stream-sha256", StringComparison.Ordinal),
                    $"store-open: afterwards the view is the script's: a column it gained can be read ({readError ?? kind ?? "no row"})");
                assert(behind.Count == 0, $"store-open: and no view is behind the script any more, so the next open replaces nothing ({string.Join(", ", behind)})");
                assert(presenceNow == presenceWas, "store-open: a view whose text had not changed is left as it was");
                assert(said.Count == 0, $"store-open: replacing a view prints nothing: no row changed ({string.Join(" | ", said)})");
                assert(string.IsNullOrEmpty(mark), $"store-open: and asks for no rescan ({mark})");
                assert(Directory.GetFiles(dir, "truedat.db.bak.*").Length == 0, "store-open: and no copy of the store is made");
            }
            finally
            {
                StoreLog.Sink = sinkWas; StoreLog.Threshold = thresholdWas;
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // Any SQLite error while a scan loads its store is a refusal, not an unhandled error. The earlier-preview case above is
        // one shape with its own sentence; this is every other one (a table gone, a damaged page, a store another program left
        // half written): the scan stops with one sentence naming the store and what SQLite said, and an ordinary exit code.
        // Field report 2026-12-08: a build without the column check ended a library scan in an unhandled "no such column".
        static void TestStoreReadErrorIsRefusal(Action<bool, string> assert)
        {
            // Each table is removed from its own seeded store (one root, one track), so the failure falls wherever that table is
            // first read: at open for some, in the load of the entries for others (track_location is the shape of the field report),
            // not at all for the last three. None may leave the scan as an exception, and a table the load reads refuses it.
            var thrown = new List<string>(); var notRefused = new List<string>(); var unnamed = new List<string>(); var untargeted = new List<string>();
            foreach (var table in new[] { "library_root", "track_location", "track_copy", "track_content", "file_entity", "identity_facet", "run" })
            {
                var dir = NewDir();
                // Not the default names, and a space in each: the advice must name these two, quoted, not a bare command.
                var store = Path.Combine(dir, "cache dir", "my store.db");
                var catalogAt = Path.Combine(dir, "lib b", Program.MoodsFileName);
                Directory.CreateDirectory(Path.GetDirectoryName(store)!);
                try
                {
                    var one = new Dictionary<string, TrackEntry>(PathComparer.Instance)
                    {
                        [@"D:\music\a.flac"] = new TrackEntry
                        {
                            Features = new TrackFeatures { Artist = "A", Title = "a", Bpm = 120 },
                            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('a', 64),
                        },
                    };
                    ImportCommand.ExecuteEntries(store, one, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                    using (var db = SqliteDb.Open(store, false))
                    {
                        db.Exec("PRAGMA foreign_keys=OFF;");
                        db.Exec($"DROP TABLE {table};");
                    }
                    var target = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    try
                    {
                        var load = StoreScan.LoadAuthoritative(store, catalogAt, target);
                        if (load.Refused && (!(load.Refusal ?? "").Contains($"--store-import --moods \"{catalogAt}\" --store \"{store}\"") || !(load.Refusal ?? "").Contains($"ove \"{store}\" aside")))
                            untargeted.Add($"{table}: {load.Refusal}");
                        bool read = table == "library_root" || table == "track_location" || table == "track_copy" || table == "track_content";
                        if (read && !load.Refused) notRefused.Add(table);
                        // track_copy / track_content gone reads as the earlier-preview shape (every column missing), with its own sentence.
                        bool sqliteSaid = table == "library_root" || table == "track_location";
                        if (load.Refused && (!(load.Refusal ?? "").Contains("Nothing was scanned") || (sqliteSaid && !(load.Refusal ?? "").Contains(table))))
                            unnamed.Add($"{table}: {load.Refusal}");
                    }
                    catch (Exception ex) { thrown.Add($"{table}: {ex.GetType().Name}: {ex.Message}"); }
                }
                finally { Writable(store); try { Directory.Delete(dir, true); } catch { } }
            }
            assert(thrown.Count == 0, $"store-open: a store SQLite cannot read never leaves a scan's load as an exception ({(thrown.Count == 0 ? "none" : string.Join(" | ", thrown))})");
            assert(notRefused.Count == 0, $"store-open: and a table the load reads refuses the scan ({(notRefused.Count == 0 ? "all refused" : string.Join(", ", notRefused))})");
            assert(untargeted.Count == 0, $"store-open: the way out names this run's store file and gives the import with this run's catalog and store, quoted ({(untargeted.Count == 0 ? "all" : string.Join(" | ", untargeted))})");
            assert(unnamed.Count == 0, $"store-open: with a sentence that says nothing was scanned, and what SQLite said when that is the reason ({(unnamed.Count == 0 ? "all" : string.Join(" | ", unnamed))})");
        }

        // An error nothing handles ends the run with the CLR's own text on the console, which scrolls away or closes with the
        // window (operator 2026-12-08: "its kind of lost at the console"). Its message, stack, build and command line are also
        // written to truedat.log beside the catalog, added to what the file holds.
        static void TestCrashReport(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                Exception caught;
                try { throw new SqliteException(1, "no such column: c.example"); } catch (Exception ex) { caught = ex; }
                var when = new DateTime(2026, 12, 8, 23, 43, 20);
                var block = CrashReport.Block(caught, "1.0.0.0-test", new[] { "--folder", @"D:\music dir", "--audit" }, when);
                assert(block.Contains("2026-12-08 23:43:20") && block.Contains("1.0.0.0-test"), $"crash report: carries the time and the build ({block})");
                assert(block.Contains("SqliteException") && block.Contains("no such column: c.example"), "crash report: carries the error's type and message");
                assert(block.Contains(nameof(TestCrashReport)), "crash report: carries the stack");
                assert(block.Contains("--folder \"D:\\music dir\" --audit"), $"crash report: carries the command line, quoted where it has a space ({block})");

                var log = Path.Combine(dir, CrashReport.LogName);
                File.WriteAllText(log, "earlier line\r\n");
                var where = CrashReport.Append(dir, block);
                var text = File.Exists(log) ? File.ReadAllText(log) : "";
                assert(where == log && text.StartsWith("earlier line") && text.Contains("no such column: c.example"),
                    $"crash report: added to truedat.log beside the catalog, after what it holds ({where ?? "not written"})");
                assert(CrashReport.Append(null, block) == null, "crash report: no library settled yet means no file, and no error");
                var line = CrashReport.StoreErrorLine(@"D:\cache dir\b.db", @"D:\lib b\mbxmoods.json", "no such table: example", log);
                assert(line.StartsWith("Error: The store D:\\cache dir\\b.db could not be used (no such table: example).")
                       && line.Contains("move \"D:\\cache dir\\b.db\" aside") && line.Contains("truedat --store-import --moods \"D:\\lib b\\mbxmoods.json\" --store \"D:\\cache dir\\b.db\"") && line.EndsWith(log),
                    $"crash report: a store error's line names the store, what SQLite said, the import for this catalog and store, and where the details are ({line})");
                var noCatalog = CrashReport.StoreErrorLine(@"D:\cache dir\b.db", null, "x", null);
                assert(!noCatalog.Contains("details") && !noCatalog.Contains("--store-import --moods") && noCatalog.Contains("naming that catalog"),
                    $"crash report: with no catalog known no command is made up, and with no file written none is named ({noCatalog})");
                string? gone = "unset"; string? threw = null;
                try { gone = CrashReport.Append(Path.Combine(dir, "no-such-folder", "deeper"), block); } catch (Exception ex) { threw = ex.Message; }
                assert(threw == null && gone == null, $"crash report: a folder it cannot write to is no file, never a second error ({threw ?? gone})");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // A store made by an earlier build of the CURRENT schema lacks the columns added to that schema's script since (tempo and
        // tempoAgreement on 2026-12-08, the four tempo relatives on 2026-12-09): the migrator runs no script on a store already
        // at its version. Operator 2026-12-09: "it should treat it as optional like no edges, no worse than before but once
        // rescanned or migrated then its better" - so the store is not refused. The columns the script declares with ADD COLUMN
        // are added, empty, when the store opens; everything in it is as it was, and a track gains the new values when it is
        // analyzed again. Adding an empty column rewrites no row, so no backup is made. A column no ADD COLUMN line declares
        // cannot be added, and such a store is still refused with the way to rebuild it.
        static void TestPreviewStoreCompleted(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            var other = Path.Combine(dir, "other", "truedat.db");
            var said = new List<string>(); var sinkWas = StoreLog.Sink; var thresholdWas = StoreLog.Threshold;
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "other"));
                Dictionary<string, TrackEntry> One() => new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = new TrackEntry
                    {
                        Features = new TrackFeatures { Artist = "A", Title = "a", Bpm = 120 },
                        LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('a', 64),
                    },
                };
                var later = new[] { "tempo", "tempoAgreement", "tempoHalf", "tempoHalfStrength", "tempoDouble", "tempoDoubleStrength" };
                ImportCommand.ExecuteEntries(store, One(), @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                // ... and the per-copy columns the same script adds (when the tags were read, the change number), with the index and
                // views built on them: the mapper never lists those three, so a check of the mapper's columns alone misses them and
                // the store fails later on the first statement that names one (review 2026-12-09).
                var copyLater = new[] { "tags_read_utc", "tags_read_run_id", "change_seq" };
                using (var db = SqliteDb.Open(store, false))
                {
                    db.Exec("DROP VIEW IF EXISTS analysis;");   // a view on these columns; the earlier build had none, and SQLite will not drop a column a view uses
                    foreach (var c in later) db.Exec($"ALTER TABLE track_content DROP COLUMN {c};");
                    db.Exec("DROP VIEW IF EXISTS present_copy; DROP VIEW IF EXISTS tag_presence; DROP VIEW IF EXISTS tag_fact_typed; DROP INDEX IF EXISTS ix_copy_change_seq;");
                    foreach (var c in copyLater) db.Exec($"ALTER TABLE track_copy DROP COLUMN {c};");
                }

                StoreLog.Sink = said.Add; StoreLog.Threshold = StoreLogLevel.Notice;
                string? message = null; int stillMissing = -1;
                try { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) stillMissing = TrackEntryMapper.MissingStoreColumns(os.Db).Count; }
                catch (Exception ex) { message = ex.GetType().Name + ": " + ex.Message; }
                assert(message == null && stillMissing == 0, $"store-open: a store from an earlier build of this schema opens, and has the newer columns afterwards ({message ?? stillMissing + " missing"})");
                assert(said.Count == 1 && said[0] == $"[store] the store was updated to schema {StoreSchema.CurrentVersion}.",
                    $"store-open: one line says the store was updated and to which schema, and lists no fields ({string.Join(" | ", said)})");
                assert(Directory.GetFiles(dir, "truedat.db.bak.*").Length == 0, "store-open: no copy of the store is made: adding an empty column rewrites nothing");
                var lacking = new List<string>();
                using (var db = SqliteDb.Open(store, false))
                {
                    foreach (var c in copyLater)
                        if (db.ExecScalar($"SELECT count(*) FROM pragma_table_info('track_copy') WHERE name = '{c}';") != "1") lacking.Add("track_copy." + c);
                    foreach (var o in new[] { "present_copy", "tag_presence", "tag_fact_typed", "ix_copy_change_seq" })
                        if (db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE name = '{o}';") != "1") lacking.Add(o);
                }
                assert(lacking.Count == 0, $"store-open: everything the script adds is there afterwards, the per-copy columns, their index and the views included ({(lacking.Count == 0 ? "all" : string.Join(", ", lacking))})");

                var target = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                StoreScan.LoadResult? load = null; string? thrown = null;
                try { load = StoreScan.LoadAuthoritative(store, Path.Combine(dir, Program.MoodsFileName), target); }
                catch (Exception ex) { thrown = ex.GetType().Name + ": " + ex.Message; }
                assert(thrown == null && load != null && !load.Refused && target.Count == 1 && target.Values.First().Features.Bpm == 120 && target.Values.First().Features.Tempo == null,
                    $"store-open: a scan loads it, with what it held and no tempo yet ({thrown ?? load?.Refusal ?? target.Count + " entries"})");
                // Detect, upgrade, and force the rescan: the completed store is marked, a scan's load reports it, and the mark stays
                // through further opens until a whole scan has run to its end.
                string? mark = null;
                try { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) mark = os.Dal.MetaGet(StoreScan.RescanPendingKey); } catch { }
                assert(!string.IsNullOrEmpty(mark) && mark!.Contains("tempo"), $"store-open: the completed store is marked for a rescan, naming what was added ({mark ?? "no mark"})");
                assert(load != null && load.RescanPending, "store-open: and a scan's load of it says a rescan is pending");
                StoreScan.ClearRescanPending(store);
                var after = StoreScan.LoadAuthoritative(store, Path.Combine(dir, Program.MoodsFileName), new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance));
                assert(!after.Refused && !after.RescanPending, "store-open: once a whole scan has cleared the mark, the next load does not ask again");

                // The mark is lifted when nothing from before the upgrade is left, and only then (review 2026-12-09): not when a
                // folder of the library has been scanned, and not when a scan ended with tracks that failed. So it is decided from
                // the catalog a scan has just loaded, never from how a scan ended.
                bool refreshWas = Program._refreshChroma, forcedWas = Program._rescanForced;
                try
                {
                    TrackEntry E(int marker, double? tempo = null, double? half = null) => new TrackEntry { Features = new TrackFeatures {
                        DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = marker, Tempo = tempo, TempoAgreement = tempo.HasValue ? 1 : (double?)null,
                        TempoHalf = half, TempoHalfStrength = half.HasValue ? 0.1 : (double?)null } };
                    string? Mark() { try { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) return os.Dal.MetaGet(StoreScan.RescanPendingKey); } catch { return null; } }
                    void Pend() { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) os.Dal.MetaSet(StoreScan.RescanPendingKey, "tempoHalf"); }

                    var w = new StringWriter();
                    Program._refreshChroma = false; Program._rescanForced = false;
                    Program.NoteRescanPending(false, new[] { E(4) }, w, store);
                    assert(!Program._refreshChroma && !Program._rescanForced && w.ToString().Length == 0, "store-open: with no rescan pending a scan is as it was, and says nothing");

                    Pend();
                    Program.NoteRescanPending(true, new[] { E(5, 120, 60), E(4), E(5, 120), E(5) }, w, store);
                    assert(Program._refreshChroma && Program._rescanForced, "store-open: with one pending the scan analyzes again every track analyzed before the upgrade");
                    assert(w.ToString().Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Length == 1 && w.ToString().Contains("analyzed again") && w.ToString().Contains("--budget"),
                        $"store-open: and says so in one line, with the way to limit a run ({w.ToString().Trim()})");
                    assert(w.ToString().Contains("2 tracks"), $"store-open: the line counts what is left: the track at an older marker and the one with a tempo and no relatives ({w.ToString().Trim()})");
                    assert(!string.IsNullOrEmpty(Mark()), "store-open: while any is left the mark stays, whatever part of the library a scan covers and however it ends");

                    w = new StringWriter(); Program._refreshChroma = false; Program._rescanForced = false;
                    Program.NoteRescanPending(true, new[] { E(5, 120, 60), E(5) }, w, store);
                    assert(!Program._refreshChroma && !Program._rescanForced && w.ToString().Length == 0, "store-open: with nothing left the scan is an ordinary one and says nothing");
                    assert(string.IsNullOrEmpty(Mark()), $"store-open: and the mark is lifted then ({Mark()})");

                    // A scan that loaded one part of the library (the catalog of one mirror root) and finds nothing left in it says
                    // nothing about the rest: the mark stays for the scans of the whole library (review 2026-12-09).
                    Pend();
                    w = new StringWriter(); Program._refreshChroma = false; Program._rescanForced = false;
                    Program.NoteRescanPending(true, new[] { E(5, 120, 60), E(5) }, w, store, wholeLibrary: false);
                    assert(!Program._rescanForced && w.ToString().Length == 0 && !string.IsNullOrEmpty(Mark()),
                        $"store-open: a scan of one part of the library with nothing left in it does not lift the mark ({Mark() ?? "lifted"})");
                    Program.NoteRescanPending(true, new[] { E(5, 120, 60), E(5) }, w, store);
                    assert(string.IsNullOrEmpty(Mark()), "store-open: the next scan of the whole library, with nothing left, lifts it");
                }
                finally { Program._refreshChroma = refreshWas; Program._rescanForced = forcedWas; }

                int lines = said.Count;
                try { using (OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } } catch { }
                assert(said.Count == lines, "store-open: the next open says nothing more: the columns are there");

                // A column the scripts create with the table, not with a later ADD COLUMN: nothing can add it back.
                ImportCommand.ExecuteEntries(other, One(), @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                using (var db = SqliteDb.Open(other, false)) db.Exec("DROP VIEW IF EXISTS analysis; ALTER TABLE track_content DROP COLUMN bpm;");
                var before = File.ReadAllBytes(other);
                bool plain = false; message = null;
                try { using (OpenStore.Open(other, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } }
                catch (StoreException ex) { plain = true; message = ex.Message; }
                catch (Exception ex) { message = ex.GetType().Name + ": " + ex.Message; }
                assert(plain && message != null && message.Contains("bpm") && message.Contains("--store-import"),
                    $"store-open: a store missing a column nothing can add is refused, naming it and the way to rebuild ({message ?? "opened"})");
                assert(System.Linq.Enumerable.SequenceEqual(before, File.ReadAllBytes(other)), "store-open: and nothing is written to that store");
                var otherCatalog = Path.Combine(dir, "other", Program.MoodsFileName);
                var refusedLoad = StoreScan.LoadAuthoritative(other, otherCatalog, new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance));
                assert(refusedLoad.Refused && (refusedLoad.Refusal ?? "").Contains($"Move \"{other}\" aside and run: truedat --store-import --moods \"{otherCatalog}\" --store \"{other}\""),
                    $"store-open: a scan's refusal of it gives the import for this catalog and store ({refusedLoad.Refusal})");

                var odd = SchemaMigrator.CurrentScriptStatementsNotRepeatable();
                assert(odd.Count == 0, $"store-open: every statement of the current schema's script can be run again on a store that has it (ADD COLUMN or CREATE IF NOT EXISTS only): {(odd.Count == 0 ? "all" : string.Join(" | ", odd))}");

                MakeStore(Path.Combine(dir, "whole.db"), StoreSchema.CurrentVersion);
                bool opened = false; lines = said.Count;
                try { using (OpenStore.Open(Path.Combine(dir, "whole.db"), false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) opened = true; } catch { }
                assert(opened && said.Count == lines, "store-open: a store with every column opens as before, with nothing said");
                var wholeLoad = StoreScan.LoadAuthoritative(Path.Combine(dir, "whole.db"), Path.Combine(dir, "whole", Program.MoodsFileName), new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance));
                assert(!wholeLoad.RescanPending, "store-open: and no rescan is pending for it");
            }
            catch (Exception ex) { assert(false, "store-open: the earlier-build store test threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { StoreLog.Sink = sinkWas; StoreLog.Threshold = thresholdWas; Writable(store); try { Directory.Delete(dir, true); } catch { } }
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "storeopen-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
        static void MakeStore(string path, int schema) { using (var db = SqliteDb.Open(path, create: true)) SchemaMigrator.Apply(db, "selftest", schema); }
        static void Writable(string path) { try { if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal); } catch { } }

        static void TestReadOnly(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                MakeStore(store, 4);
                assert(OpenStore.NotWritableReason(store) == null, "store-open: an ordinary store file is writable");
                assert(OpenStore.NotWritableReason(Path.Combine(dir, "absent.db")) == null, "store-open: a store that does not exist yet is not 'read-only'");
                File.SetAttributes(store, FileAttributes.ReadOnly);
                assert(OpenStore.NotWritableReason(store) != null, "store-open: a store file with the read-only attribute is seen as not writable");

                string? message = null; bool threwPlain = false;
                try { using (OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } }
                catch (StoreException ex) { threwPlain = true; message = ex.Message; }
                catch (Exception ex) { message = ex.GetType().Name + ": " + ex.Message; }
                assert(threwPlain && message != null && message.Contains("read-only") && message.Contains(store),
                    $"store-open: opening it is refused in one sentence that names the file and says read-only ({message})");
                assert(Directory.GetFiles(dir, "truedat.db.bak.*").Length == 0, "store-open: and no backup of it was made first — nothing was going to change");

                var target = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                StoreScan.LoadResult? load = null; string? thrown = null;
                try { load = StoreScan.LoadAuthoritative(store, Path.Combine(dir, Program.MoodsFileName), target); }
                catch (Exception ex) { thrown = ex.GetType().Name; }
                assert(thrown == null && load != null && load.Refused && (load.Refusal ?? "").Contains("read-only"),
                    $"store-open: a scan's load of that store is a refusal, not an exception ({thrown ?? load?.Refusal ?? "not refused"})");

                Writable(store);
                bool opened = false;
                try { using (OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) opened = true; } catch { }
                assert(opened, "store-open: with the attribute cleared the same store opens");
            }
            finally { Writable(store); try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The record's store block is read at a flush; a publication after it can advance the generation (the edge
        /// version stamp does). The publication knows the generation it published at, and the record takes it.</summary>
        static void TestRecordGeneration(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            var record = Path.Combine(dir, StoreResultFile.FileName);
            StoreResult.ResetScanForTest();
            try
            {
                StoreResult.BeginScan(store, "2026-11-21T00:00:00.0000000Z");
                StoreResult.NoteScanExport(new ExportReport { Published = true, Generation = 7 }, null);
                StoreResult.FinishScan(0);
                bool read = StoreResult.TryRead(record, out var r);
                assert(read && r.Export.Performed && r.Export.Generation == 7 && r.Store.Generation == 7,
                    $"record-generation: after a publication the record's store generation is the one published at (store {r.Store.Generation?.ToString() ?? "null"}, export {r.Export.Generation?.ToString() ?? "null"})");

                StoreResult.BeginScan(store, "2026-11-21T00:00:00.0000000Z");
                StoreResult.NoteScanExport(new ExportReport { Published = true, Generation = 7 }, null);
                StoreResult.NoteScanExport(new ExportReport { Published = false, Generation = 9 }, new IOException("disk full"));
                StoreResult.FinishScan(1);
                bool read2 = StoreResult.TryRead(record, out var r2);
                assert(read2 && !r2.Export.Performed && r2.Store.Generation == 7,
                    $"record-generation: a publication that failed does not move it ({r2.Store.Generation?.ToString() ?? "null"})");
            }
            finally { StoreResult.ResetScanForTest(); try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestCli(Action<bool, string> assert)
        {
            var exe = typeof(Program).Assembly.Location;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")))
            {
                Console.WriteLine("  NOT RUN  a read-only store through a scan: a scan refuses to start without essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            var root = NewDir();
            var store = Path.Combine(root, "truedat.db");
            bool keep = false;
            try
            {
                string Q(string v) => "\"" + v + "\"";
                void Check(bool cond, string msg) { if (!cond) keep = true; assert(cond, msg + (cond ? "" : "  [fixture kept: " + root + "]")); }
                var catalog = Path.Combine(root, "mbxmoods.json");
                var list = Path.Combine(root, "new.txt");
                File.WriteAllLines(list, new[] { Path.Combine(root, "music", "gone.flac") });

                // ---- an older store marked read-only: the scan refuses; it does not crash on the way through the upgrade
                MakeStore(store, 4);
                File.SetAttributes(store, FileAttributes.ReadOnly);
                var output = ListRecordSelfTest.RunChild(exe, root, "--no-config --store --no-edges --file-list " + Q(list) + " --moods " + Q(catalog) + " -p 1", out int exit);
                File.WriteAllText(Path.Combine(root, "run-readonly.log"), output);
                Check(!output.Contains("Unhandled Exception"), "store-open-cli: a scan over a read-only store does not end in an unhandled error");
                Check(exit == 2, $"store-open-cli: it is refused with an ordinary exit code ({exit})");
                Check(output.Contains("read-only"), "store-open-cli: and says the store is read-only");
                Check(Directory.GetFiles(root, "truedat.db.bak.*").Length == 0, "store-open-cli: no backup was written for an upgrade that could not happen");
                bool have = StoreResult.TryRead(Path.Combine(root, StoreResultFile.FileName), out var r);
                Check(have && r.Outcome == StoreResult.OutcomeFailed && r.ExitCode == 2 && (r.Reason ?? "").Contains("read-only"),
                    $"store-open-cli: the run record says why ({(have ? r.Outcome + ", " + r.ExitCode + ", " + r.Reason : "no record")})");
                Writable(store);

                // ---- a list scan with a store and edges: the record's store generation is the store's
                var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
                var fresh = Path.Combine(root, "fresh"); var music = Path.Combine(fresh, "music"); Directory.CreateDirectory(music);
                if (File.Exists(ffmpeg)) ListRecordSelfTest.RunChild(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y tone.flac", out _);
                var track = Path.Combine(music, "tone.flac");
                if (!File.Exists(track)) { Console.WriteLine("  NOT RUN  the record's generation after a scan that folds edges: needs ffmpeg.exe beside the test binary to make a track"); return; }
                var list2 = Path.Combine(fresh, "new.txt"); File.WriteAllLines(list2, new[] { track });
                var out2 = ListRecordSelfTest.RunChild(exe, fresh, "--no-config --store --file-list " + Q(list2) + " --moods " + Q(Path.Combine(fresh, "mbxmoods.json")) + " -p 1", out int exit2);
                File.WriteAllText(Path.Combine(root, "run-edges.log"), out2);
                bool have2 = StoreResult.TryRead(Path.Combine(fresh, StoreResultFile.FileName), out var r2);
                long stored = -1;
                // The DAL is disposed before the connection: it caches its prepared statements, and a statement left open keeps
                // SQLite from closing the file, so the folder could not be deleted afterwards.
                try { using (var db = SqliteDb.OpenReadOnly(Path.Combine(fresh, "truedat.db"))) using (var dal = new StoreDal(db)) stored = dal.Generation(); } catch { }
                Check(exit2 == 0 && have2 && r2.Export.Performed && r2.Store.Generation == stored && r2.Export.Generation == stored && stored > 0,
                    $"store-open-cli: after a list scan that folds edges the record's store generation is the store's (record {r2.Store.Generation?.ToString() ?? "null"}, published {r2.Export.Generation?.ToString() ?? "null"}, store {stored}, exit {exit2})");
            }
            catch (Exception ex) { keep = true; assert(false, "store-open-cli: the test itself failed: " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { Writable(store); if (!keep) { try { Directory.Delete(root, true); } catch { } } }
            if (!keep) assert(!Directory.Exists(root), "store-open-cli: its folder is removed afterwards — nothing the test opened still holds a file in it");
        }
    }
}
