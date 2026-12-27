using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Truedat.Store;

namespace Truedat
{
    /// <summary>--restore keeps the archive it was given and the backups already there until the restored catalog or store is in
    /// place, and installs only what is a catalog.</summary>
    internal static class RestoreSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Restore: the archive and the backups outlive the restore, and only a catalog is installed");
            Guard(assert, "own backup", TestOwnBackup);
            Guard(assert, "held", TestHeld);
            Guard(assert, "not a catalog", TestNotACatalog);
            Guard(assert, "changed archive", TestManifestHash);
            Guard(assert, "numbered parts", TestParts);
            Guard(assert, "store", TestStore);
            Guard(assert, "current folder", TestBareFolder);
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>, string> test)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "restore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { test(assert, dir); }
            catch (Exception ex) { assert(false, $"restore ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static ConcurrentDictionary<string, TrackEntry> Tracks(params string[] names)
        {
            var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            foreach (var n in names)
                d[@"D:\Music\" + n] = new TrackEntry
                {
                    LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(n[0], 64),
                    Features = new TrackFeatures { FilePath = @"D:\Music\" + n, Artist = "Artist", Title = n, Bpm = 100 + n[0] - 'a' },
                };
            return d;
        }

        static string Q(string s) => "\"" + s + "\"";
        static string Holds(string catalog)
        {
            var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            Program.LoadExistingMoodsForStore(catalog, d);
            return string.Join(",", d.Keys.Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal));
        }
        static string[] Backups(string dir) => Directory.GetFiles(dir, "mbxmoods.json.bak.*", SearchOption.AllDirectories);
        static string[] Staged(string dir) => Directory.GetFiles(dir, "*.tmp", SearchOption.AllDirectories);

        static string Restore(string dir, string archive, out int exit, string extra = "--no-store")
            => ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir,
                "--no-config " + extra + " --moods " + Q(Path.Combine(dir, "mbxmoods.json")) + " --restore " + Q(archive), out exit);

        /// <summary>A catalog of three tracks beside its one backup, which holds the single track it had before.</summary>
        static string Library(string dir, out string backup)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            Program.SaveResultsForStore(catalog, Tracks("a.flac"));
            backup = catalog + ".bak.20260101.000000.zip";
            CatalogArchive.WriteZipBackup(catalog, backup);
            Program.SaveResultsForStore(catalog, Tracks("a.flac", "b.flac", "c.flac"));
            return catalog;
        }

        static void TestOwnBackup(Action<bool, string> assert, string dir)
        {
            var catalog = Library(dir, out var backup);
            var output = Restore(dir, backup, out int exit);
            assert(exit == 0 && Holds(catalog) == "a.flac", $"restore: the library's own backup is restored (exit {exit}, holds {Holds(catalog)})");
            assert(File.Exists(backup), "restore: the backup that was restored is still there");
            var undo = Backups(dir).FirstOrDefault(b => Path.GetFileName(b) != Path.GetFileName(backup));
            assert(undo != null, "restore: the catalog it replaced is kept as a backup");
        }

        static void TestHeld(Action<bool, string> assert, string dir)
        {
            var catalog = Library(dir, out var backup);
            int exit;
            using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read)) Restore(dir, backup, out exit);
            assert(exit == 5 && Holds(catalog) == "a.flac,b.flac,c.flac", $"restore: a catalog another program holds is left as it was, exit 5 (exit {exit}, holds {Holds(catalog)})");
            assert(File.Exists(backup) && Staged(dir).Length == 0, $"restore: a restore that failed removes no backup and leaves no working file ({string.Join(", ", Staged(dir).Select(Path.GetFileName))})");
        }

        static void TestNotACatalog(Action<bool, string> assert, string dir)
        {
            var catalog = Library(dir, out _);
            foreach (var (name, text) in new[] { ("notes.txt", "buy milk"), ("review.json", "{\"kind\":\"dupes\",\"rows\":[]}"), ("cut.json", "{\"tracks\":{\"D:\\\\Music\\\\a.flac\":{\"bpm\":1") })
            {
                var file = Path.Combine(dir, name);
                File.WriteAllText(file, text);
                Restore(dir, file, out int exit);
                assert(exit == 2 && HoldsOrBroken(catalog) == "the catalog", $"restore: {name} is not a catalog and is refused (exit {exit}, holds {HoldsOrBroken(catalog)})");
            }
        }

        static string HoldsOrBroken(string catalog)
        {
            var text = File.ReadAllText(catalog);
            return text.Contains("c.flac") ? "the catalog" : "SOMETHING ELSE";
        }

        static void TestManifestHash(Action<bool, string> assert, string dir)
        {
            var catalog = Library(dir, out _);
            var snap = Path.Combine(dir, "snap.zip");
            CatalogArchive.WriteSnapshot(catalog, null, snap, "selftest");
            Restore(dir, snap, out int whole);
            assert(whole == 0, $"restore: a snapshot whose catalog is the one it was made with is restored (exit {whole})");
            var other = Path.Combine(dir, "other.json");
            Program.SaveResultsForStore(other, Tracks("z.flac"));
            using (var zip = ZipFile.Open(snap, ZipArchiveMode.Update))
            {
                zip.GetEntry(CatalogArchive.CatalogEntryName)!.Delete();
                zip.CreateEntryFromFile(other, CatalogArchive.CatalogEntryName);
            }
            Restore(dir, snap, out int exit);
            assert(exit == 2 && Holds(catalog) == "a.flac,b.flac,c.flac", $"restore: a snapshot whose catalog is not the one its manifest describes is refused (exit {exit}, holds {Holds(catalog)})");
        }

        static void TestParts(Action<bool, string> assert, string dir)
        {
            var catalog = Library(dir, out var backup);
            File.Move(catalog, catalog + ".1");
            var second = Path.Combine(dir, "second.json");
            Program.SaveResultsForStore(second, Tracks("d.flac"));
            File.Move(second, catalog + ".2");
            Restore(dir, backup, out int exit);
            assert(exit == 0 && Holds(catalog) == "a.flac" && !File.Exists(catalog + ".1") && !File.Exists(catalog + ".2"),
                $"restore: a catalog kept as numbered files is replaced whole (exit {exit}, holds {Holds(catalog)}, .1 {(File.Exists(catalog + ".1") ? "left" : "gone")})");
            var undo = Backups(dir).FirstOrDefault(b => Path.GetFileName(b) != Path.GetFileName(backup));
            string held = "";
            if (undo != null) using (var zip = ZipFile.OpenRead(undo)) held = string.Join(",", zip.Entries.Select(e => e.FullName));
            assert(held == "mbxmoods.json.1,mbxmoods.json.2", $"restore: and every one of its files is in the backup ({(held == "" ? "no backup" : held)})");
        }

        static void TestStore(Action<bool, string> assert, string dir)
        {
            var store = Path.Combine(dir, "truedat.db");
            using (StoreLog.Quiet())
            {
                ImportCommand.ExecuteEntries(store, Tracks("a.flac"), @"D:\Music", "primary", true, "essentia", "x", "fixture", null, null);
                var backup = store + ".bak.20260101.000000.db";
                StoreTransfer.VacuumInto(store, backup);
                File.SetLastWriteTimeUtc(backup, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                ImportCommand.ExecuteEntries(store, Tracks("a.flac", "b.flac"), @"D:\Music", "primary", true, "essentia", "x", "fixture", null, null);

                Failure.Kind? kind = null; bool threw = false;
                using (new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    try { StoreTransfer.RestoreStore(backup, store, 1); } catch (StoreException ex) { threw = true; kind = Failure.KindOf(ex); }
                assert(threw && File.Exists(backup), $"restore: a store that cannot be replaced removes no backup ({(threw ? "refused" : "REPLACED")}, backup {(File.Exists(backup) ? "there" : "GONE")})");
                assert(kind == Failure.Kind.CannotWrite, $"restore: and the failure keeps its cause ({kind?.ToString() ?? "none"})");

                if (!File.Exists(backup)) return;
                var r = StoreTransfer.RestoreStore(backup, store, 1);
                assert(File.Exists(backup) && r.BackupPath != null && File.Exists(r.BackupPath), "restore: the store backup that was restored is still there, beside the one of the store it replaced");
            }
        }

        static void TestBareFolder(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            Program.SaveResultsForStore(catalog, Tracks("a.flac", "b.flac", "c.flac"));
            var before = File.ReadAllBytes(catalog);
            var from = Path.Combine(dir, "elsewhere"); Directory.CreateDirectory(from);
            var archive = Path.Combine(from, "truedat.db");
            using (StoreLog.Quiet())
                ImportCommand.ExecuteEntries(archive, Tracks("z.flac"), @"D:\Music", "primary", true, "essentia", "x", "fixture", null, null);
            var output = ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir,
                "--no-config --store " + Q(Path.Combine(from, "live.db")) + " --restore " + Q(archive), out int exit);
            assert(exit != 0 && File.ReadAllBytes(catalog).SequenceEqual(before),
                $"restore: with no catalog named, a store restore does not publish over the one in the current folder (exit {exit}, {(File.ReadAllBytes(catalog).SequenceEqual(before) ? "unchanged" : "CHANGED")})");
        }
    }
}
