using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>The store's upkeep and its read verbs: a table name from the store never ends the SQL it is put into, the
    /// flatness conversion is looked for once, a restore replaces a store that does not open and leaves its source file alone,
    /// and a verb that only reports leaves the store as it is.</summary>
    internal static class StoreUpkeepSelfTest
    {
        static readonly string Exe = ExecutableHost.CurrentExecutablePath;
        static readonly int Refused = Failure.ExitFor(Failure.Kind.Refused);

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store upkeep: names in SQL, the flatness mark, restore over a damaged store, read verbs");
            var root = Path.Combine(SelfTestTemp.Root, "upkeep-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var (name, test) in new (string, Action<Action<bool, string>, string>)[]
                {
                    ("names", Names), ("flatness", Flatness), ("damaged", Damaged), ("source", Source), ("read", ReadVerbs),
                })
                {
                    var dir = Path.Combine(root, name);
                    Directory.CreateDirectory(dir);
                    try { using (StoreLog.Quiet()) test(assert, dir); }
                    catch (Exception ex) { assert(false, $"upkeep ({name}): threw {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static string Q(string s) => "\"" + s + "\"";
        static string Name(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

        static TrackEntry Entry(char hash, double bpm = 100)
            => new TrackEntry
            {
                AudioStreamSha256 = new string(hash, 64), LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                Features = new TrackFeatures { Title = "T", Bpm = bpm },
            };

        static void Put(string store, string producer, params (string Path, TrackEntry Entry)[] entries)
        {
            var d = new Dictionary<string, TrackEntry>(PathComparer.Instance);
            foreach (var e in entries) d[e.Path] = e.Entry;
            ImportCommand.ExecuteEntries(store, d, @"D:\Music", "primary", true, producer, "1", "fixture", null, null);
        }

        static string? Read(string store, string sql) { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar(sql); }
        static void Write(string store, string sql) { using var db = SqliteDb.Open(store, false); db.Exec(sql); }

        static string Files(string dir) => string.Join("|", Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal));

        // ---- a table name that holds a quote and SQL

        static void Names(Action<bool, string> assert, string dir)
        {
            var store = Path.Combine(dir, "truedat.db");
            Put(store, "essentia", (@"D:\Music\a.wav", Entry('a')), (@"D:\Music\b.wav", Entry('b')));
            // Two tables as another computer's store could hold them: each name ends a quoted name and goes on with a statement.
            string oddTags = "tag_fact_c\");CREATE TABLE made_by_reclaim(x);--", oddRuns = "value\");CREATE TABLE made_by_runs(x);--";
            using var db = SqliteDb.Open(store, false);
            long loc = long.Parse(db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%a.wav';") ?? "0");
            long Add(string outcome, int second)
            {
                db.Exec($"INSERT INTO run(producer_key, producer_version, location_id, started_utc, outcome) VALUES ('essentia', '1', {loc}, '2026-01-01T00:00:0{second}.0000000Z', '{outcome}');");
                return db.LastInsertRowId;
            }
            long named = Add("ok", 1), old1 = Add("ok", 2), old2 = Add("ok", 3), newer = Add("ok", 4), newest = Add("ok", 5);
            db.Exec($"CREATE TABLE {Name(oddTags)} (name_id INTEGER REFERENCES tag_str(id), source_id INTEGER REFERENCES tag_str(id));");
            db.Exec($"CREATE TABLE {Name(oddRuns)} (run_id INTEGER REFERENCES run(id));");
            db.Exec("INSERT INTO tag_str(id, s) VALUES (1, 'named by a tag row'), (2, 'named by the odd table'), (3, 'named by nothing');");
            db.Exec($"INSERT INTO tag_fact_c(location_id, name_id, seq, value, source_id, mapped) VALUES ({loc}, 1, 0, 'v', 1, 1);");
            db.Exec($"INSERT INTO {Name(oddTags)}(name_id, source_id) VALUES (2, 2);");
            db.Exec($"INSERT INTO {Name(oddRuns)}(run_id) VALUES ({named});");
            db.Exec($"INSERT OR REPLACE INTO store_meta(key, value) VALUES ('{TagStrings.ReclaimPendingKey}', '1');");

            bool Made(string table) => db.ExecScalar($"SELECT count(*) FROM sqlite_master WHERE name = '{table}';") != "0";
            bool Has(long run) => db.ExecScalar($"SELECT count(*) FROM run WHERE id = {run};") == "1";
            string Strings() => db.ExecScalar("SELECT group_concat(id, ',') FROM (SELECT id FROM tag_str ORDER BY id);") ?? "";

            string? threw = null; long removed = -1;
            try { removed = TagStrings.Reclaim(db); } catch (Exception ex) { threw = ex.GetType().Name + ": " + ex.Message; }
            assert(!Made("made_by_reclaim"), "upkeep: removing unused tag strings runs no statement held in a table's name");
            assert(threw == null && removed == 1 && Strings() == "1,2" && !TagStrings.ReclaimPending(db),
                $"upkeep: it removes the one string nothing names and keeps the one that table names ({threw ?? removed + " removed, left " + Strings()})");

            threw = null; removed = -1;
            try { removed = RunHistory.Prune(db, 2); } catch (Exception ex) { threw = ex.GetType().Name + ": " + ex.Message; }
            assert(!Made("made_by_runs"), "upkeep: removing old runs runs no statement held in a table's name");
            assert(threw == null && removed == 2 && !Has(old1) && !Has(old2) && Has(named) && Has(newer) && Has(newest),
                $"upkeep: it removes the two old runs nothing names and keeps the one that table names ({threw ?? removed + " removed"})");

            threw = null; LogQuotaResult? trimmed = null;
            long bytes = StoreSize.PayloadBytes(db, "run", null, out _);
            try { trimmed = LogQuota.Enforce(db, bytes / 2); } catch (Exception ex) { threw = ex.GetType().Name + ": " + ex.Message; }
            assert(!Made("made_by_runs") && !Made("made_by_reclaim"), "upkeep: trimming the log runs no statement held in a table's name");
            bool whole; using (var st = db.Prepare("PRAGMA foreign_key_check;")) whole = !st.Step();
            assert(threw == null && trimmed != null && trimmed.Removed > 0 && whole,
                $"upkeep: it removes older lines, and no row is left naming one of them ({threw ?? trimmed?.Removed + " removed"})");
            assert(SqliteDb.QuoteName("a\"b") == "\"a\"\"b\"", $"upkeep: a name is quoted with each quote inside it doubled ({SqliteDb.QuoteName("a\"b")})");
        }

        // ---- the flatness conversion is looked for once

        static void Flatness(Action<bool, string> assert, string dir)
        {
            var store = Path.Combine(dir, "truedat.db");
            var a = Entry('a'); a.Features.BarkFlatness = 0.2396; a.Features.SpectralFlatness = 0.2396;
            Put(store, "essentia", (@"D:\Music\a.wav", a));
            string Mark() => Read(store, $"SELECT value FROM store_meta WHERE key = '{OpenStore.FlatnessConvertedKey}';") ?? "none";
            string Pair() => Read(store, "SELECT group_concat(spectralFlatness || '/' || coalesce(barkFlatness, 'null'), ' ') FROM (SELECT * FROM track_content ORDER BY entity_id);") ?? "";
            void Open() { using (OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } }

            // A store as an older build left it: the three-band average in the row, and no mark.
            Write(store, $"UPDATE track_content SET spectralFlatness = 2496; DELETE FROM store_meta WHERE key = '{OpenStore.FlatnessConvertedKey}';");
            Open();
            assert(Pair() == "2396/2396", $"upkeep: a store with rows to convert has them converted when it is opened ({Pair()})");
            assert(Mark() == "1", $"upkeep: and the store then records that nothing is left to convert (mark: {Mark()})");

            // With the mark, an open does not look through track_content: a row changed behind the mark stays as it is.
            Write(store, "UPDATE track_content SET spectralFlatness = 2496;");
            Open();
            assert(Pair() == "2496/2396", $"upkeep: with the mark, an open does not read every description to look for rows to convert ({Pair()})");
            Write(store, "UPDATE track_content SET spectralFlatness = barkFlatness;");

            // Entries that arrive after the mark with the older value are stored with the Bark value.
            var b = Entry('b'); b.Features.BarkFlatness = 0.3100; b.Features.SpectralFlatness = 0.3200;
            Put(store, "essentia", (@"D:\Music\b.wav", b));
            assert(Mark() == "1" && Read(store, "SELECT count(*) FROM track_content WHERE barkFlatness IS NOT NULL AND spectralFlatness IS NOT barkFlatness;") == "0",
                $"upkeep: an entry that arrives afterwards with the three-band average is stored with the Bark value ({Pair()})");

            // A description stored without a Bark value, then an import that supplies one: the Bark value fills the row, and the
            // flatness beside it follows.
            var other = Path.Combine(dir, "other.db");
            var bare = Entry('c'); bare.Features.SpectralFlatness = 0;
            Put(other, "import", (@"D:\Music\c.wav", bare));
            var full = Entry('c'); full.Features.BarkFlatness = 0.3100; full.Features.SpectralFlatness = 0.3100;
            Put(other, "import", (@"D:\Music\c.wav", full));
            var row = Read(other, "SELECT spectralFlatness || '/' || coalesce(barkFlatness, 'null') FROM track_content;");
            assert(row == "3100/3100", $"upkeep: a Bark value that fills a stored description brings the flatness with it ({row})");
        }

        // ---- a restore over a store that does not open

        static void Damaged(Action<bool, string> assert, string dir)
        {
            string store = Path.Combine(dir, "truedat.db"), catalog = Path.Combine(dir, "mbxmoods.json"), zip = Path.Combine(dir, "snap.zip");
            Put(store, "essentia", (@"D:\Music\a.wav", Entry('a')), (@"D:\Music\b.wav", Entry('b')));
            ExportCommand.Execute(new ExportOptions { StorePath = store, OutPath = catalog });
            var log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --snapshot {Q(zip)} --moods {Q(catalog)} --store {Q(store)}", out int exit);
            if (exit != 0 || !StoreTransfer.ArchiveContainsStore(zip)) { assert(false, $"upkeep: (fixture) a snapshot that carries the store (exit {exit}) {log}"); return; }

            foreach (var side in new[] { store + "-wal", store + "-shm" }) if (File.Exists(side)) File.Delete(side);
            using (var fs = new FileStream(store, FileMode.Open, FileAccess.Write)) fs.Write(new byte[4096], 0, 4096);
            long damagedLength = new FileInfo(store).Length;

            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --restore {Q(zip)} --moods {Q(catalog)} --store {Q(store)}", out exit);
            assert(exit == 0, $"upkeep: --restore over a store that does not open succeeds (exit {exit}) {(exit == 0 ? "" : log)}");
            var aside = Directory.GetFiles(dir, "truedat.db.damaged.*").Where(f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase)).ToList();
            bool kept = aside.Count == 1 && new FileInfo(aside[0]).Length == damagedLength && File.ReadAllBytes(aside[0]).Take(4096).All(x => x == 0);
            assert(kept && log.Contains(aside.Count == 1 ? aside[0] : "Damaged:"),
                $"upkeep: the damaged store is kept aside under a .damaged name, and the run names it ({aside.Count} kept) {(kept ? "" : log)}");
            assert(Directory.GetFiles(dir, "truedat.db.bak.*").Length == 0, "upkeep: and it is not counted as a backup");
            string? locations = null, opened = null;
            try { locations = Read(store, "SELECT count(*) FROM track_location;"); } catch (Exception ex) { opened = ex.Message; }
            assert(locations == "2", $"upkeep: the restored store opens and holds the snapshot's files ({opened ?? locations})");

            // A store another program holds is not a damaged one: the restore is refused and the store stays where it is.
            foreach (var side in new[] { store + "-wal", store + "-shm" }) if (File.Exists(side)) File.Delete(side);
            string bytes = StoreTransfer.Sha256File(store);
            int held;
            using (new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.None))
                log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --restore {Q(zip)} --moods {Q(catalog)} --store {Q(store)}", out held);
            int asideNow = Directory.GetFiles(dir, "truedat.db.damaged.*").Count(f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase));
            assert(held != 0 && asideNow == 1 && StoreTransfer.Sha256File(store) == bytes,
                $"upkeep: a store held by another program is not set aside: the restore is refused and the store is as it stood (exit {held}, {asideNow} kept aside) {log}");
        }

        // ---- a restore from a store file leaves that file alone

        static void Source(Action<bool, string> assert, string dir)
        {
            string lib = Path.Combine(dir, "lib"), kept = Path.Combine(dir, "kept");
            Directory.CreateDirectory(lib); Directory.CreateDirectory(kept);
            string store = Path.Combine(lib, "truedat.db"), catalog = Path.Combine(lib, "mbxmoods.json"), backup = Path.Combine(kept, "truedat.db.bak.20260501.000000.db");
            Put(store, "essentia", (@"D:\Music\a.wav", Entry('a')));
            ExportCommand.Execute(new ExportOptions { StorePath = store, OutPath = catalog });
            StoreTransfer.VacuumInto(store, backup);
            string before = StoreTransfer.Sha256File(backup), filesBefore = Files(kept);

            var log = ListRecordSelfTest.RunChild(Exe, lib, $"--no-config --restore {Q(backup)} --moods {Q(catalog)} --store {Q(store)}", out int exit);
            assert(exit == 0, $"upkeep: --restore from a store file succeeds (exit {exit}) {(exit == 0 ? "" : log)}");
            assert(StoreTransfer.Sha256File(backup) == before, "upkeep: the file it restores from holds the same bytes afterwards");
            assert(Files(kept) == filesBefore, $"upkeep: and nothing is written beside it ({Files(kept)})");

            // The same from a store file kept in WAL mode, where SQLite makes a -shm and a -wal for any reader.
            var live = Path.Combine(kept, "truedat.db");
            File.Copy(store, live);
            before = StoreTransfer.Sha256File(live); filesBefore = Files(kept);
            log = ListRecordSelfTest.RunChild(Exe, lib, $"--no-config --restore {Q(live)} --moods {Q(catalog)} --store {Q(store)}", out exit);
            assert(exit == 0 && StoreTransfer.Sha256File(live) == before && Files(kept) == filesBefore,
                $"upkeep: --restore from a store file kept in WAL mode leaves its bytes and its folder as they are (exit {exit}; {Files(kept)}) {(exit == 0 ? "" : log)}");
        }

        // ---- verbs that only report

        static void ReadVerbs(Action<bool, string> assert, string dir)
        {
            string home = Path.Combine(dir, "store"), lib = Path.Combine(dir, "lib"), keep = Path.Combine(dir, "keep");
            foreach (var d in new[] { home, lib, keep }) Directory.CreateDirectory(d);
            string store = Path.Combine(home, "truedat.db"), catalog = Path.Combine(lib, "mbxmoods.json");
            string current = Path.Combine(keep, "current.db"), previous = Path.Combine(keep, "previous.db");
            File.WriteAllText(catalog, "{\"version\":\"1.0\",\"trackCount\":1,\"tracks\":{\"D:\\\\Music\\\\a.wav\":{\"bpm\":100,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"" + new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ") + "\"}}}");

            // A store of this schema that a writing open would change: one of its media type names is missing.
            Put(current, "essentia", (@"D:\Music\a.wav", Entry('a')), (@"D:\Music\b.wav", Entry('b')));
            Write(current, "DELETE FROM media_type_name WHERE name = (SELECT min(name) FROM media_type_name);");
            // A store of the schema before this one.
            using (var db = SqliteDb.Open(previous, create: true)) SchemaMigrator.Apply(db, "selftest", StoreSchema.CurrentVersion - 1);
            foreach (var f in Directory.GetFiles(keep).Where(f => !f.EndsWith(".db", StringComparison.OrdinalIgnoreCase))) File.Delete(f);

            var verbs = new (string What, string Args, string Writes)[]
            {
                ("--store-info", $"--store-info --store {Q(store)} --moods {Q(catalog)}", StoreInfoCommand.ResultFileName),
                ("--store-roundtrip", $"--store-roundtrip {Q(catalog)} --store {Q(store)}", ""),
                ("--stats", $"--stats --store {Q(store)} --moods {Q(catalog)}", ""),
                ("--duplicates", $"--duplicates --store {Q(store)} --moods {Q(catalog)}", ""),
            };
            foreach (var (what, args, writes) in verbs)
            {
                foreach (var old in new[] { false, true })
                {
                    foreach (var f in Directory.GetFiles(home)) File.Delete(f);
                    File.Copy(old ? previous : current, store);
                    string bytes = StoreTransfer.Sha256File(store);
                    var log = ListRecordSelfTest.RunChild(Exe, lib, "--no-config " + args, out int exit);
                    // Every file in the folder is counted, the -shm and -wal SQLite makes for a reader included, but for the
                    // report the verb is documented to write there.
                    var made = Directory.GetFiles(home).Select(Path.GetFileName).Where(f => f != "truedat.db" && f != writes).ToList();
                    bool same = StoreTransfer.Sha256File(store) == bytes;
                    string seen = $"exit {exit}, bytes {(same ? "same" : "changed")}, made: {string.Join(", ", made)}";
                    if (!old)
                        assert(same && made.Count == 0 && (exit == 0 || exit == Program.VerifyFoundExit),
                            $"upkeep: {what} leaves the store's bytes and its folder as they are ({seen}) {(exit == 0 || exit == Program.VerifyFoundExit ? "" : log)}");
                    else if (what == "--stats" || what == "--duplicates")
                        // What these two report is in the catalog too, so they read it there and say so.
                        assert(same && made.Count == 0 && exit == 0 && log.Contains($"is at schema {StoreSchema.CurrentVersion - 1}") && log.Contains("Source: catalog " + catalog),
                            $"upkeep: {what} beside a store of the schema before this one reads the catalog, says so, and changes nothing ({seen}) {(exit == 0 ? "" : log)}");
                    else
                        assert(same && made.Count == 0 && exit == Refused && log.Contains($"is at schema {StoreSchema.CurrentVersion - 1}") && log.Contains("Nothing was changed"),
                            $"upkeep: {what} refuses a store of the schema before this one in one sentence, and changes nothing ({seen}) {(exit == Refused ? "" : log)}");
                }
            }
        }
    }
}
