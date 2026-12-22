using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// --adopt-store: another computer's finished store becomes this library's, its folders moved to where the music is here.
    /// Driven through the real command line. The other computer's store is never written; a refusal leaves this library as it was.
    /// </summary>
    internal static class AdoptStoreSelfTest
    {
        const string TheirMusic = @"Q:\Their Music";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: --adopt-store takes another computer's store");
            TestCase(assert, "adopts", Adopts);
            TestCase(assert, "refusals", Refusals);
            TestCase(assert, "over a store", OverAStore);
            TestCase(assert, "older schema, new library", OlderSchemaNewLibrary);
        }

        static void TestCase(Action<bool, string> assert, string name, Action<Action<bool, string>, string> body)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "adopt-" + Guid.NewGuid().ToString("N"));
            try { Directory.CreateDirectory(root); using (StoreLog.Quiet()) body((ok, what) => assert(ok, "adopt-store: " + what), root); }
            catch (Exception ex) { assert(false, $"adopt-store ({name}): {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // -- fixture: their store, the same three files here under another folder ------------------------------------------------

        static TrackEntry Entry(string name, char hash) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = name, Bpm = 120, Hpcp12 = new double[12], Loudness = -14.2 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(hash, 64),
            Chromaprint = new Fpcalc.Result { Fingerprint = "AQAAAAAA", DurationSec = 200, ProducerVersion = Fpcalc.ProducerVersionOf("1.6.2") },
        };

        static readonly string[] Names = { @"One\a.flac", @"One\b.flac", @"Two\c.flac" };

        static string Seed(string dir, string music, string host, string title = "t")
        {
            Directory.CreateDirectory(dir);
            var store = Path.Combine(dir, "truedat.db");
            ImportCommand.ExecuteEntries(store, Names.Take(2).Select((n, i) => (n, i)).ToDictionary(x => music + "\\" + x.n, x => Entry(title + x.i, (char)('a' + x.i)), PathComparer.Instance),
                music, "primary", true, "essentia", "x", "fixture", null, null);
            using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = os.Db.BeginTransaction();
            // A file the scan met and could not analyze: a location with no copy row.
            CanonicalPath.Split(music, music + "\\" + Names[2], out var rel, out var canon);
            var now = DateTime.UtcNow.ToString("o");
            os.Dal.UpsertLocation(os.Dal.CreateEntity(now), os.Dal.LibraryRoots()[0].Id, rel, canon, music + "\\" + Names[2], null, now);
            os.Dal.MetaSet("created_by_host", host);
            os.Dal.ExecBound("UPDATE machine SET hostname = ?;", host);
            tx.Complete();
            return store;
        }

        static string Here(string root)
        {
            var music = Path.Combine(root, "My Music");
            foreach (var n in Names) { var f = Path.Combine(music, n); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, n); }
            return music;
        }

        static string Q(string s) => "\"" + s.TrimEnd('\\') + "\"";

        static string Truedat(string cwd, string args, out int exit)
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = typeof(Program).Assembly.Location, WorkingDirectory = cwd, Arguments = "--no-config " + args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
            child.StandardInput.Close();
            var so = child.StandardOutput.ReadToEndAsync(); var se = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(120000)) { try { child.Kill(); } catch { } throw new TimeoutException("the child did not exit within 120 seconds"); }
            exit = child.ExitCode;
            return so.GetAwaiter().GetResult() + se.GetAwaiter().GetResult();
        }

        static string One(string store, string sql) { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar(sql) ?? ""; }

        static string Paths(string store) => One(store, "SELECT group_concat(display_path, '|') FROM (SELECT display_path FROM track_location WHERE state = 'present' ORDER BY display_path);");

        static string Contents(string dir) => string.Join("\n", Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + " " + StoreTransfer.Sha256File(f)));

        static string Tail(string said) { said = said.Trim().Replace("\r", "").Replace("\n", " / "); return said.Length > 400 ? said.Substring(said.Length - 400) : said; }

        // -- cases ---------------------------------------------------------------------------------------------------------------

        static void Adopts(Action<bool, string> assert, string root)
        {
            string theirs = Path.Combine(root, "theirs"), lib = Path.Combine(root, "lib"), music = Here(root);
            Seed(theirs, TheirMusic, "OTHERPC"); Directory.CreateDirectory(lib);
            string catalog = Path.Combine(lib, "mbxmoods.json"), store = Path.Combine(lib, "truedat.db");
            File.WriteAllText(catalog, "{\"version\":1,\"tracks\":{}}");   // a catalog no store wrote: it is kept before it is replaced
            string theirFiles = Contents(theirs), myFiles = Contents(lib);
            string args = "--adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic + "=" + music) + " --moods " + Q(catalog);

            var said = Truedat(lib, args + " --dry-run", out int exit);
            assert(exit == 0 && said.Contains("3 of 3") && said.Contains("othing was changed") && Contents(lib) == myFiles, $"--dry-run says what it would do and changes no file here (exit {exit}; {Tail(said)})");

            said = Truedat(lib, args, out exit);
            assert(exit == 0, $"their store is taken (exit {exit}; {Tail(said)})");
            assert(Contents(theirs) == theirFiles, "their folder is as it was: the store unchanged, byte for byte, and no file added");
            assert(File.Exists(store), "the store is this library's, beside its catalog");
            if (!File.Exists(store)) return;
            string want = string.Join("|", Names.Select(n => music + "\\" + n));
            assert(Paths(store) == want, $"every file is under the folder named here, the one never analyzed included ({Paths(store)})");
            assert(One(store, "SELECT group_concat(path || ' ' || role) FROM library_root;") == music + " primary", "the library folder moved, it was not added beside the old one");
            assert(string.Equals(One(store, "SELECT value FROM store_meta WHERE key = 'created_by_host';"), Environment.MachineName, StringComparison.OrdinalIgnoreCase), "the store is this computer's: no --machine-adopt later");
            assert(One(store, "SELECT count(*) FROM value WHERE producer_key = 'fpcalc';") == "2" && One(store, "SELECT count(*) FROM track_content;") == "2", "the analysis and the fingerprints came with it");
            string text = File.ReadAllText(catalog);
            assert(text.Contains("a.flac") && text.Contains("My Music") && !text.Contains("Their Music"), "the catalog is published from it, with the paths here");
            assert(Directory.GetFiles(lib, "mbxmoods.json.imported.*.zip").Length == 1, "a catalog that no store held is kept beside the new one");
            assert(!Directory.GetFiles(lib).Any(f => f.EndsWith(".tmp") || f.EndsWith(".tmp-wal") || f.EndsWith(".tmp-shm")), "no working copy is left");
            string record = File.ReadAllText(Path.Combine(lib, "store-result.json"));
            assert(record.Contains("\"adopt-store\"") && record.Contains("\"completed\""), "the run record says so");
            said = Truedat(lib, "--fixup --remap " + Q(music + "=" + root + @"\Elsewhere") + " --moods " + Q(catalog), out exit);
            assert(exit == 0, $"and a later command writes it without being asked whose it is (exit {exit}; {Tail(said)})");
        }

        static void Refusals(Action<bool, string> assert, string root)
        {
            string theirs = Path.Combine(root, "theirs"), lib = Path.Combine(root, "lib"), music = Here(root);
            string source = Seed(theirs, TheirMusic, "OTHERPC"); Directory.CreateDirectory(lib);
            string catalog = Path.Combine(lib, "mbxmoods.json"); File.WriteAllText(catalog, "{\"version\":1,\"tracks\":{}}");
            string myFiles = Contents(lib), named = " --moods " + Q(catalog), good = " --remap " + Q(TheirMusic + "=" + music);

            void Refused(string args, string what, params string[] says)
            {
                var said = Truedat(lib, args + named, out int exit);
                assert(exit != 0 && says.All(said.Contains), $"{what}: refused, saying why (exit {exit}; {Tail(said)})");
                var after = string.Join("\n", Contents(lib).Split('\n').Where(l => !l.StartsWith("store-result.json ")));
                assert(after == myFiles, $"{what}: nothing here changed");
            }
            Refused("--adopt-store " + Q(theirs), "no --remap and their folder is not on this computer", "0 of 3", TheirMusic, "--remap");
            Refused("--adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic + "=" + Path.Combine(root, "Wrong")), "a folder here that does not hold the music", "0 of 3", "Wrong");
            Refused("--adopt-store " + Q(theirs) + " --remap " + Q(@"Q:\Other=" + music), "a folder their store does not have", TheirMusic);
            Refused("--adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic + @"\One=" + music), "a folder inside their library folder", TheirMusic);
            Refused("--adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic), "a --remap with no =", "old=new");
            Refused("--adopt-store " + Q(Path.Combine(root, "nowhere")) + good, "a store that is not there", "nowhere");
            Refused("--adopt-store " + Q(catalog) + good, "a file that is not a store", "not a truedat store");
            Refused("--adopt-store " + Q(Path.Combine(lib, "truedat.db")) + good, "this library's own store, or none", "truedat.db");

            File.WriteAllText(source + "-wal", "not folded in yet");
            Refused("--adopt-store " + Q(theirs) + good, "a store with changes still in its log", "-wal");
            File.Delete(source + "-wal");
            using (new FileStream(WriterLock.PathFor(source), FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
                Refused("--adopt-store " + Q(theirs) + good, "a store another truedat is writing", "writing");
        }

        static void OverAStore(Action<bool, string> assert, string root)
        {
            string theirs = Path.Combine(root, "theirs"), lib = Path.Combine(root, "lib"), music = Here(root);
            Seed(theirs, TheirMusic, "OTHERPC", "theirs");
            string store = Seed(lib, music, Environment.MachineName, "mine"), catalog = Path.Combine(lib, "mbxmoods.json");
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) os.Dal.MetaSet(StoreDal.GenerationKey, "41");
            StoreScan.Publish(store, catalog, out _);
            string mine = Contents(lib);
            using (new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))   // the hub, or any program, with the store open
            {
                var held = Truedat(lib, "--adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic + "=" + music) + " --moods " + Q(catalog), out int heldExit);
                assert(heldExit == Failure.ExitFor(Failure.Kind.CannotWrite) && held.Contains("in use") && held.Contains("MBXHub"), $"a store here that another program has open: refused, saying what to close (exit {heldExit}; {Tail(held)})");
            }
            assert(Contents(lib) == mine, "and refused before anything was copied");

            // A preview reads the generation of the store it would replace. Doing that through the writing opener set the
            // write-ahead journal on it, so previewing a store that keeps a rollback journal changed it (MBXGO review 2026-12-13).
            using (var db = SqliteDb.Open(store, create: false)) db.Exec("PRAGMA journal_mode=delete;");
            string before = One(store, "PRAGMA journal_mode;"), kept = Contents(lib);
            var preview = Truedat(lib, "--adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic + "=" + music) + " --moods " + Q(catalog) + " --dry-run", out int previewExit);
            string after = One(store, "PRAGMA journal_mode;");
            assert(previewExit == 0 && after == before && !File.Exists(store + "-wal"),
                $"a preview leaves the store's journal as it found it ({before} -> {after}; exit {previewExit}; {Tail(preview)})");
            assert(Contents(lib) == kept && !Directory.GetFiles(lib).Any(f => f.Contains(".restore.")),
                "and leaves the folder as it found it: no journal file of its own, no staging copy");

            var said = Truedat(lib, "--adopt-store " + Q(Path.Combine(theirs, "truedat.db")) + " --remap " + Q(TheirMusic + @"\=" + music + @"\\") + " --moods " + Q(catalog), out int exit);
            long generation = long.Parse(One(store, "SELECT value FROM store_meta WHERE key = 'generation';"));
            assert(exit == 0 && File.ReadAllText(catalog).Contains("theirs0") && generation > 41, $"the store here is replaced, and the generation goes on from it, never back ({generation}; exit {exit}; {Tail(said)})");
            var backups = Directory.GetFiles(lib, "truedat.db.bak.*.db");
            assert(backups.Length == 1 && said.Contains(backups[0]), $"the store it replaced is kept, and named ({backups.Length})");
            if (backups.Length != 1) return;
            said = Truedat(lib, "--restore " + Q(backups[0]) + " --moods " + Q(catalog), out exit);
            assert(exit == 0 && File.ReadAllText(catalog).Contains("mine0"), $"and --restore brings it back (exit {exit}; {Tail(said)})");
        }

        static void OlderSchemaNewLibrary(Action<bool, string> assert, string root)
        {
            string theirs = Path.Combine(root, "theirs"), lib = Path.Combine(root, "lib"), music = Here(root);
            string source = Seed(theirs, TheirMusic, "OTHERPC"); Directory.CreateDirectory(lib);
            using (var db = SqliteDb.Open(source, false)) { SchemaMigrator.DowngradeToV6ForTest(db); db.Exec("PRAGMA wal_checkpoint(TRUNCATE);"); }
            string theirFiles = Contents(theirs), xml = Path.Combine(lib, "iTunes Music Library.xml");
            File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>Tracks</key><dict></dict></dict></plist>");
            // A computer that has never run truedat: no catalog, only the library. Named by its XML.
            var said = Truedat(lib, Q(xml) + " --adopt-store " + Q(theirs) + " --remap " + Q(TheirMusic + "=" + music), out int exit);
            string store = Path.Combine(lib, "truedat.db");
            assert(exit == 0 && File.Exists(store) && File.Exists(Path.Combine(lib, "mbxmoods.json")), $"a library with no catalog yet gets the store and its files beside its XML (exit {exit}; {Tail(said)})");
            assert(!said.Contains(".restore.tmp"), $"and nothing is said about the working copy ({Tail(said)})");
            assert(Contents(theirs) == theirFiles, "a store from an earlier release is updated in the copy, never in place");
            assert(Directory.GetFiles(lib).Count(f => f.Contains(".bak.")) == 0, $"and the working copy's own backup is not left here ({string.Join(", ", Directory.GetFiles(lib).Select(Path.GetFileName))})");
        }
    }
}
