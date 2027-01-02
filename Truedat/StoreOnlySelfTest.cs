using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Truedat.Edges;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// A library that has its store and no catalog files (<c>--no-publish</c>, config <c>publish false</c>), through the real command
    /// line: each command that reads a library goes by the store, and none leaves a catalog behind.
    /// </summary>
    internal static class StoreOnlySelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store only: a library with a store and no catalog files");
            var here = Path.GetDirectoryName(ExecutableHost.CurrentExecutablePath) ?? ".";
            if (!File.Exists(Path.Combine(here, Extractor))) { Console.WriteLine("  NOT RUN  store only: needs " + Extractor + " beside the test binary"); return; }
            EvidenceSelfTest.Part(assert, "store only", Commands);
        }

        const string Extractor = "essentia_streaming_extractor_music.exe";
        static string Q(string p) => "\"" + p + "\"";
        static string Last(string log) => log.Trim().Split('\n').Last().Trim();

        static void Commands(Action<bool, string> check, string root)
        {
            // The program sits in a folder of the library, so the library is found when a command names none.
            string lib = Directory.CreateDirectory(Path.Combine(root, "lib")).FullName, prog = Directory.CreateDirectory(Path.Combine(lib, "truedat")).FullName;
            string music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
            var here = Path.GetDirectoryName(ExecutableHost.CurrentExecutablePath) ?? ".";
            foreach (var f in new[] { Path.GetFileName(ExecutableHost.CurrentExecutablePath), Extractor, "mbxmoods-schema.json", "truedat-tag-names.json" })
                File.Copy(Path.Combine(here, f), Path.Combine(prog, f));
            string exe = Path.Combine(prog, Path.GetFileName(ExecutableHost.CurrentExecutablePath));
            string a = Path.Combine(music, "a.wav"), b = Path.Combine(music, "b.wav");
            DeferPublishSelfTest.Tone(a, 440); DeferPublishSelfTest.Tone(b, 330);
            string moods = Path.Combine(lib, Program.MoodsFileName), store = Path.Combine(lib, "truedat.db"), named = " --moods " + Q(moods);

            // On a computer with a MusicBee of its own the search could end at that library: then the commands name this one.
            string mine = Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MusicBee")) ? "--library " + Q(lib) + " " : "";
            string Cmd(string args, out int exit) => ListRecordSelfTest.RunChild(exe, prog, "--no-config --no-publish " + mine + args, out exit);
            string? Ask(string sql) { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar(sql); }
            string Tracks() => Ask("SELECT count(*) FROM track_location WHERE state = 'present';") ?? "";
            bool NoFiles() => CatalogArchive.CatalogFiles(moods).Count == 0 && !File.Exists(Path.Combine(lib, "mbxmoods.mbxs")) && !File.Exists(Path.Combine(lib, EdgeCompanion.FileName));

            var log = Cmd("--folder " + Q(music) + named + " --store " + Q(store) + " -p 2", out int exit);
            check(exit == 0 && Tracks() == "2" && NoFiles(), $"fixture: a scan makes the store and no catalog files (exit {exit}, {Tracks()} tracks)");
            check(Ask("SELECT count(*) FROM edge;") == "4" && Ask($"SELECT value FROM store_meta WHERE key = '{EdgeStore.SelectedVersionKey}';") == new EdgeSettings().ProducerVersion,
                "the store names its edge version, so a reader of the store serves the edges");

            log = Cmd("--verify" + named, out exit);
            check(exit == 0 && log.Contains("Loaded 2 entries"), $"--verify checks the store's tracks (exit {exit}; {Last(log)})");
            log = Cmd("--verify --quick" + named, out exit);
            check(exit == 0 && log.Contains("matched: 2"), $"--verify --quick checks the store's tracks (exit {exit}; {Last(log)})");
            log = Cmd("--list-formats" + named, out exit);
            check(exit == 0 && !log.Contains("not found"), $"--list-formats lists the store's tracks (exit {exit}; {Last(log)})");
            log = Cmd("--prune-entry " + Q(a) + " --dry-run" + named, out exit);
            check(exit == 0 && log.Contains("DRY RUN") && log.Contains("Entries:") && Tracks() == "2", $"--prune-entry --dry-run reports on the store's tracks (exit {exit}; {Last(log)})");
            log = Cmd("--strip-smfm --dry-run" + named, out exit);
            check(exit == 0 && log.Contains("nothing to strip") && NoFiles(), $"--strip-smfm --dry-run reports on the store's tracks (exit {exit}; {Last(log)})");
            var xml = Path.Combine(prog, "preview-library.xml");
            CatalogWriteSelfTest.WriteLibrary(xml, a, b);
            log = Cmd("--preview " + Q(Path.Combine(prog, "preview.json")) + " " + Q(xml) + named, out exit);
            check(exit == 0 && log.Contains("Existing moods: 2"), $"--preview counts the store's tracks as analyzed (exit {exit}; {Last(log)})");
            log = Cmd("--inspect " + Q(a) + named, out exit);
            check(exit == 0 && log.Contains("audioStreamSha256") && NoFiles(), $"--inspect shows what the store holds of the file (exit {exit}; {Last(log)})");
            SmfmCaptureSelfTest.Child(exe, prog, "--no-config --no-publish " + mine + "--inspect " + Q(a) + " --json" + named, out exit, out string json, out _);
            bool whole = false; try { using (System.Text.Json.JsonDocument.Parse(json)) whole = true; } catch (System.Text.Json.JsonException) { }
            check(exit == 0 && whole, $"--inspect --json stays one JSON document (exit {exit}; {json.Split('\n')[0].Trim()})");
            log = Cmd("--store-info" + named, out exit);
            check(exit == 0 && !log.Contains("files are published"), $"--store-info does not say that files are published (exit {exit})");

            // Found with nothing named, and scanned with no folder and no iTunes XML.
            log = Cmd("--stats", out exit);
            check(exit == 0 && log.Contains(store), $"a library with only a store is found beside truedat (exit {exit}; {Last(log)})");
            log = Cmd("-p 2", out exit);
            check(exit == 0 && log.Contains("the 2 track(s)") && Tracks() == "2" && NoFiles(), $"a scan with nothing named goes over the store's tracks (exit {exit}; {Last(log)})");
            log = Cmd("--check-filenames" + named, out exit);
            check(exit == 0 && log.Contains("Found 2 tracks"), $"--check-filenames goes over the store's tracks (exit {exit}; {Last(log)})");
            log = Cmd("--migrate" + named, out exit);
            check(exit == 0 && Tracks() == "2" && NoFiles() && !log.Contains("published at"), $"--migrate runs on the store, leaves no catalog and does not say it published one (exit {exit}; {Last(log)})");
            log = Cmd("--verify --backfill --backfill-level identity" + named, out exit);
            check(exit == 0 && Tracks() == "2" && NoFiles(), $"--verify --backfill runs on the store and leaves no catalog (exit {exit}; {Last(log)})");

            // A snapshot is whole without the store too: the catalog in it is written from the store.
            var zip = Path.Combine(root, "snapshot.zip");
            log = Cmd("--snapshot " + Q(zip) + named, out exit);
            int inZip = 0; bool storeInZip = false;
            if (File.Exists(zip))
                using (var z = ZipFile.OpenRead(zip))
                {
                    storeInZip = z.GetEntry(StoreTransfer.StoreEntryName) != null;
                    if (z.GetEntry(CatalogArchive.CatalogEntryName) is ZipArchiveEntry e)
                        using (var s = e.Open()) using (var doc = JsonDocument.Parse(s)) inZip = doc.RootElement.GetProperty("tracks").EnumerateObject().Count();
                }
            check(exit == 0 && storeInZip && inZip == 2 && NoFiles(), $"--snapshot holds the store and a catalog written from it (exit {exit}, {inZip} tracks; {Last(log)})");
            check(Directory.GetFileSystemEntries(root).Length == 3, "and leaves nothing but the archive: " + string.Join(", ", Directory.GetFileSystemEntries(root).Select(Path.GetFileName)));
            log = Cmd("--restore " + Q(zip) + named, out exit);
            check(exit == 0 && Tracks() == "2" && NoFiles() && !log.Contains("Published:"), $"--restore puts the store back and does not say it published files (exit {exit}; {Last(log)})");

            File.Delete(b);
            log = Cmd("--fixup" + named, out exit);
            check(exit == 0 && Tracks() == "1" && NoFiles(), $"--fixup drops a file that is gone (exit {exit}, {Tracks()} tracks; {Last(log)})");

            log = Cmd("--clear --imeanit -p 2", out exit);
            check(exit == 0 && Tracks() == "1" && NoFiles(), $"--clear starts over from the store's tracks (exit {exit}; {Last(log)})");

            // With the store left out there is nothing to read, as before.
            log = Cmd("--no-store --verify" + named, out exit);
            check(exit == 2 && log.Contains("Catalog not found"), $"--no-store on such a library is refused (exit {exit})");
        }
    }
}
