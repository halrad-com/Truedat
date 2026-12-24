using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Truedat
{
    /// <summary>A command line does what it says and nothing else: a flag's output path is never a library, a catalog or a file
    /// the run reads; a remap prefix is a folder name a path can hold; --dry-run covers the verb that runs; a flag's value is never
    /// read as a verb; a level that does not exist is refused; the config file and a catalog in --synth-output are not cut or replaced.</summary>
    internal static class TypedArgumentSelfTest
    {
        static readonly string Exe = typeof(Program).Assembly.Location;
        static readonly int Refused = Failure.ExitFor(Failure.Kind.Refused);

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Typed arguments: output paths, remap prefixes, --dry-run, flag values, levels, the config file, --synth-output");
            var root = Path.Combine(SelfTestTemp.Root, "typed-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var (name, test) in new (string, Action<Action<bool, string>, string>)[]
                {
                    ("output", Output), ("edges", EdgesOutput), ("written", Written), ("remap", Remap), ("dryrun", DryRun), ("position", FlagPosition),
                    ("level", BackfillLevel), ("config", ConfigWrite), ("synth", Synthesize),
                })
                {
                    var dir = Path.Combine(root, name);
                    Directory.CreateDirectory(dir);
                    try { test(assert, dir); }
                    catch (Exception ex) { assert(false, $"typed ({name}): threw {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static string Q(string s) => "\"" + s + "\"";

        static string Child(string dir, string args, out int exit) => ListRecordSelfTest.RunChild(Exe, dir, args, out exit);

        static string Tail(string log)
        {
            log = log.Trim().Replace("\r", "").Replace("\n", " | ");
            return log.Length > 400 ? log.Substring(log.Length - 400) : log;
        }

        static readonly string Modified = new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ");

        static string Tracks(params string[] paths)
            => string.Join(",", paths.Select(p => JsonSerializer.Serialize(p) + ":{\"bpm\":100.5,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"" + Modified + "\"}"));

        static void WriteCatalog(string catalog, params string[] paths)
            => File.WriteAllText(catalog, "{\"version\":\"1.0\",\"trackCount\":" + paths.Length + ",\n \"tracks\":{" + Tracks(paths) + "}}");

        static void WriteLibrary(string xml, string track)
            => File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>Tracks</key><dict><key>1</key><dict><key>Track ID</key><integer>1</integer>"
                + "<key>Name</key><string>a</string><key>Location</key><string>file://localhost/" + track.Replace('\\', '/') + "</string></dict></dict></dict></plist>");

        static List<string> Keys(string catalog)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(catalog));
            return doc.RootElement.GetProperty("tracks").EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        /// <summary>Every file under a folder with its length and time, so a run that wrote anything shows.</summary>
        static string Listing(string dir)
            => string.Join("|", Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => f.Substring(dir.Length) + ":" + new FileInfo(f).Length + ":" + File.GetLastWriteTimeUtc(f).Ticks));

        static void Output(Action<bool, string> assert, string dir)
        {
            string xml = Path.Combine(dir, "iTunes Music Library.xml"), catalog = Path.Combine(dir, "mbxmoods.json"), track = Path.Combine(dir, "a.wav");
            File.WriteAllText(track, "RIFF");
            WriteLibrary(xml, track);
            WriteCatalog(catalog, track);
            var was = Listing(dir);
            string xmlWas = File.ReadAllText(xml), catalogWas = File.ReadAllText(catalog);
            bool Same() => File.ReadAllText(xml) == xmlWas && File.ReadAllText(catalog) == catalogWas && Listing(dir) == was;
            void Restore() { if (File.ReadAllText(xml) != xmlWas) File.WriteAllText(xml, xmlWas); if (File.ReadAllText(catalog) != catalogWas) File.WriteAllText(catalog, catalogWas); was = Listing(dir); }

            var log = Child(dir, $"--no-config --no-store --duplicates --manifest {Q(xml)}", out int exit);
            assert(exit == Refused && Same() && log.Contains(Q(xml) + " --duplicates --manifest"),
                $"typed: --manifest with the library after it is refused, nothing is written, and the line to type is given (exit {exit}, {(Same() ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");
            Restore();

            log = Child(dir, $"--no-config --no-store --duplicates --manifest {Q(catalog)}", out exit);
            assert(exit == Refused && Same() && log.Contains("--duplicates --manifest --moods " + Q(catalog)),
                $"typed: --manifest with the catalog after it is refused the same way (exit {exit}, {(Same() ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");
            Restore();

            log = Child(dir, $"--no-config --no-store --snapshot {Q(catalog)}", out exit);
            assert(exit == Refused && Same() && log.Contains("--snapshot --moods " + Q(catalog)),
                $"typed: --snapshot with the catalog after it is refused, and the catalog is not replaced by an archive (exit {exit}, {(Same() ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");
            Restore();

            // A catalog kept as numbered parts: one part named as the output.
            var parts = Path.Combine(dir, "parts"); Directory.CreateDirectory(parts);
            string split = Path.Combine(parts, "mbxmoods.json");
            string Part(int n, string path) => "{\"version\":\"1.0\",\"totalTrackCount\":2,\"partIndex\":" + n + ",\"tracks\":{" + Tracks(path) + "},\"trackCount\":1}";
            File.WriteAllText(split + ".1", Part(1, Path.Combine(parts, "a.wav")));
            File.WriteAllText(split + ".2", Part(2, Path.Combine(parts, "b.wav")));
            var partsWas = Listing(parts);
            log = Child(parts, $"--no-config --no-store --snapshot {Q(split + ".1")}", out exit);
            assert(exit == Refused && Listing(parts) == partsWas && log.Contains("--snapshot --moods " + Q(split)),
                $"typed: --snapshot with one part of a catalog after it is refused, and the line names the whole catalog (exit {exit}, {(Listing(parts) == partsWas ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");

            // A path that holds none of those is still the output.
            var review = Path.Combine(dir, "review"); Directory.CreateDirectory(review);
            string manifest = Path.Combine(review, "dupes.json"), zip = Path.Combine(dir, "kept.zip");
            foreach (var time in new[] { "first", "second" })
            {
                log = Child(dir, $"--no-config --no-store --duplicates --manifest {Q(manifest)}", out exit);
                assert(exit == 0 && File.Exists(manifest) && File.ReadAllText(manifest).Contains("\"dupes\"") && File.ReadAllText(catalog) == catalogWas,
                    $"typed: --manifest with a file of its own after it writes the manifest there, the {time} time (exit {exit}) {(exit == 0 ? "" : Tail(log))}");
                log = Child(dir, $"--no-config --no-store --snapshot {Q(zip)} --moods {Q(catalog)}", out exit);
                assert(exit == 0 && File.Exists(zip), $"typed: --snapshot with an archive of its own after it writes the archive there, the {time} time (exit {exit}) {(exit == 0 ? "" : Tail(log))}");
            }
        }

        static void EdgesOutput(Action<bool, string> assert, string dir)
        {
            string catalog = Path.Combine(dir, "mbxmoods.json"), store = Path.Combine(dir, "truedat.db"), edges = Path.Combine(dir, "edges-out.json");
            SafeWriteSelfTest.Put(store, new[] { @"D:\Music\good.wav" });
            WriteCatalog(catalog, @"D:\Music\good.wav");
            var catalogWas = File.ReadAllText(catalog);

            var log = Child(dir, $"--no-config --edges-export {Q(catalog)} --store {Q(store)}", out int exit);
            assert(exit == Refused && File.ReadAllText(catalog) == catalogWas && log.Contains("--edges-export --moods " + Q(catalog)),
                $"typed: --edges-export with the catalog after it is refused, and the catalog is left alone (exit {exit}, {(File.ReadAllText(catalog) == catalogWas ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");
            if (File.ReadAllText(catalog) != catalogWas) File.WriteAllText(catalog, catalogWas);

            log = Child(dir, $"--no-config --edges-export {Q(store)} --store {Q(store)} --moods {Q(catalog)}", out exit);
            assert(exit == Refused && log.Contains("--edges-export --store " + Q(store)),
                $"typed: --edges-export with the store it reads after it is refused (exit {exit}) {(exit == Refused ? "" : Tail(log))}");

            foreach (var time in new[] { "first", "second" })
            {
                log = Child(dir, $"--no-config --edges-export {Q(edges)} --store {Q(store)} --moods {Q(catalog)}", out exit);
                assert(exit == 0 && File.Exists(edges), $"typed: --edges-export with a file of its own after it writes the edges there, the {time} time (exit {exit}) {(exit == 0 ? "" : Tail(log))}");
            }
        }

        /// <summary>Every flag that writes to a path it is given, against every kind of file it must leave alone.</summary>
        static void Written(Action<bool, string> assert, string dir)
        {
            string P(string name) => Path.Combine(dir, name);
            string xml = P("iTunes Music Library.xml"), catalog = P("mbxmoods.json"), other = P("other.json"), part = P("split.json.1"), edges = P("mbxedges.v1.json"),
                store = P("truedat.db"), store2 = P("second.db"), list = P("list.txt"), sound = P("a.wav");
            const string Track = @"D:\Music\good.wav";
            SafeWriteSelfTest.Put(store, new[] { Track });
            SafeWriteSelfTest.Put(store2, new[] { Track });
            File.WriteAllText(sound, "RIFF");
            WriteLibrary(xml, sound);
            WriteCatalog(catalog, Track); WriteCatalog(other, Track);
            File.WriteAllText(part, "{\"version\":\"1.0\",\"totalTrackCount\":2,\"partIndex\":1,\"tracks\":{" + Tracks(Track) + "},\"trackCount\":1}");
            File.WriteAllText(edges, "{\"contract\":\"" + Edges.EdgeCompanion.Contract + "\",\"trackCount\":1,\"tracks\":{}}");
            File.WriteAllText(list, sound + "\n");
            var files = Directory.GetFiles(dir).ToDictionary(f => f, File.ReadAllBytes);
            string Changed() => string.Join(", ", files.Where(f => !File.Exists(f.Key) || !File.ReadAllBytes(f.Key).SequenceEqual(f.Value)).Select(f => Path.GetFileName(f.Key) + " changed")
                .Concat(Directory.GetFiles(dir).Where(f => !files.ContainsKey(f)).Select(f => Path.GetFileName(f) + " is new")));
            void Restore()
            {
                foreach (var f in Directory.GetFiles(dir)) if (!files.ContainsKey(f)) File.Delete(f);
                foreach (var f in files) if (!File.Exists(f.Key) || !File.ReadAllBytes(f.Key).SequenceEqual(f.Value)) File.WriteAllBytes(f.Key, f.Value);
            }

            var flags = new (string Flag, Func<string, string> Args, string[] Never)[]
            {
                ("--output", to => $"--no-store --hash-only --level stream --file-list {Q(list)} --output {Q(to)}", new[] { xml, catalog, part, edges, store, list }),
                ("--progress", to => $"--no-store -p 1 --file-list {Q(list)} --moods {Q(other)} --progress {Q(to)}", new[] { xml, catalog, other, part, edges, store, list }),
                ("--tag-matrix", to => $"--tag-matrix {Q(to)} --store {Q(store)}", new[] { xml, catalog, part, edges, store, store2 }),
                ("--transcode-out", to => $"--no-store --transcode {Q(sound)} --transcode-out {Q(to)}", new[] { xml, catalog, part, edges, store }),
                ("--store-export", to => $"--store-export {Q(to)} --store {Q(store)}", new[] { xml, part, edges, store, store2 }),
                ("--merge-output", to => $"--no-store --merge-moods --merge-source {Q(catalog)} --merge-source {Q(store)} --merge-output {Q(to)}", new[] { xml, part, edges, store, store2 }),
                ("--prettify", to => $"--no-store --prettify {Q(catalog)} {Q(to)}", new[] { xml, other, part, edges, store }),
                ("--manifest", to => $"--no-store --duplicates --moods {Q(catalog)} --manifest {Q(to)}", new[] { edges, store }),
                ("--snapshot", to => $"--no-store --moods {Q(catalog)} --snapshot {Q(to)}", new[] { edges, store }),
                ("--edges-export", to => $"--moods {Q(catalog)} --store {Q(store)} --edges-export {Q(to)}", new[] { xml, part, store2 }),
            };
            foreach (var (flag, args, never) in flags)
                foreach (var to in never)
                {
                    var log = Child(dir, "--no-config " + args(to), out int exit);
                    var changed = Changed();
                    bool ok = exit == Refused && changed == "" && log.Contains($"Error: {flag} writes to the path typed after it, and {to} is ");
                    assert(ok, $"typed: {flag} never writes over {Path.GetFileName(to)}: refused, and nothing is written (exit {exit}{(changed == "" ? "" : "; " + changed)}) {(ok ? "" : Tail(log))}");
                    Restore();
                }

            // What each of them is for still works: a file of its own, there already or not, and a catalog where a catalog is written.
            string own = P("own.csv");
            foreach (var time in new[] { "first", "second" })
            {
                foreach (var (flag, args) in flags.Where(f => f.Flag == "--output" || f.Flag == "--tag-matrix").Select(f => (f.Flag, f.Args)))
                {
                    var to = own + flag;
                    var log = Child(dir, "--no-config " + args(to), out int exit);
                    assert(File.Exists(to) && exit != Refused, $"typed: {flag} writes a file of its own, the {time} time (exit {exit}) {(exit != Refused ? "" : Tail(log))}");
                }
            }
            Restore();
            foreach (var (flag, args) in flags.Where(f => f.Flag == "--store-export" || f.Flag == "--merge-output").Select(f => (f.Flag, f.Args)))
            {
                var log = Child(dir, "--no-config " + args(catalog), out int exit);
                assert(exit == 0 && Keys(catalog).SequenceEqual(new[] { Track }), $"typed: {flag} still writes the catalog that is there (exit {exit}) {(exit == 0 ? "" : Tail(log))}");
                Restore();
            }
            {
                var log = Child(dir, "--no-config " + flags.First(f => f.Flag == "--prettify").Args(catalog), out int exit);
                assert(exit == 0 && File.ReadAllLines(catalog).Length > 4 && Directory.GetFiles(dir, "mbxmoods.json.bak.*").Length == 1,
                    $"typed: --prettify with its own catalog typed twice still rewrites it in place, with a backup (exit {exit}) {(exit == 0 ? "" : Tail(log))}");
                Restore();
            }
        }

        static void Remap(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            WriteCatalog(catalog, @"D:\Music\a.wav", @"D:\Music2\b.wav");
            var was = Listing(dir);

            // A backslash before the closing quote: Windows hands over one argument that ends in a quote.
            var log = Child(dir, $"--no-config --no-store --fixup --moods {Q(catalog)} --remap \"D:\\Music\\=\\\\nas\\share\\Music\\\"", out int exit);
            assert(exit == Refused && Listing(dir) == was && log.Contains("closing quote"),
                $"typed: a remap prefix that holds a quote is refused, with no backup made, and the cause is named (exit {exit}, {(Listing(dir) == was ? "unchanged" : "CHANGED")}) {Tail(log)}");
            if (Listing(dir) != was) { foreach (var f in Directory.GetFiles(dir)) File.Delete(f); WriteCatalog(catalog, @"D:\Music\a.wav", @"D:\Music2\b.wav"); was = Listing(dir); }

            // The same with the catalog typed after it: the catalog's name ends up inside the prefix.
            log = Child(dir, "--no-config --no-store --fixup --remap \"D:\\Music\\=\\\\nas\\share\\Music\\\" mbxmoods.json", out exit);
            assert(exit == Refused && Listing(dir) == was && log.Contains("closing quote"),
                $"typed: so is one that took the catalog's name with it (exit {exit}, {(Listing(dir) == was ? "unchanged" : "CHANGED")}) {Tail(log)}");

            assert(Program.RemapPrefixProblem(@"D:\Music", @"\\nas\share\Music") == null && Program.RemapPrefixProblem(@"D:\Music\", @"\\nas\share\Music\") == null
                && Program.RemapPrefixProblem("D:\\Music\"", @"E:\Music") != null && Program.RemapPrefixProblem(@"D:\Music", "E:\\Mu|sic") != null,
                "typed: a drive letter and a share name are prefixes a path can hold; a quote or a bar is not");

            // A prefix with no separator at its end is a whole folder name.
            log = Child(dir, $"--no-config --no-store --fixup --moods {Q(catalog)} --remap {Q(@"D:\Music=\\nas\share\Music")}", out exit);
            var keys = File.Exists(catalog) ? Keys(catalog) : new List<string>();
            assert(exit == 0 && keys.SequenceEqual(new[] { @"D:\Music2\b.wav", @"\\nas\share\Music\a.wav" }),
                $"typed: --remap of D:\\Music moves that folder and leaves D:\\Music2 where it is (exit {exit}: {string.Join(", ", keys)}) {(exit == 0 ? "" : Tail(log))}");

            assert(Program.RemapKey(@"D:\Music\x\a.wav", @"D:\Music\", @"E:\M\") == @"E:\M\x\a.wav" && Program.RemapKey(@"d:\music\a.wav", @"D:\Music", @"E:\M") == @"E:\M\a.wav"
                && Program.RemapKey(@"D:\Music\a.wav", @"D:\Music\a.wav", @"D:\Music\sub\a.wav") == @"D:\Music\sub\a.wav"
                && Program.RemapKey(@"D:\Music2\a.wav", @"D:\Music", @"E:\M") == null && Program.RemapKey(@"D:\Music\a.wav.bak", @"D:\Music\a.wav", @"E:\a.wav") == null
                && Program.RemapKey(@"D:/Music/a.wav", @"D:/Music", @"E:/M") == @"E:/M/a.wav" && Program.RemapKey(@"E:\Other\a.wav", @"D:\Music", @"E:\M") == null,
                "typed: a prefix covers the folder or file it names and what is inside it, with or without a separator at its end, and nothing beside it");

            // One prefix typed with a separator at its end and the other without: both name a folder.
            var mixed = Path.Combine(dir, "mixed"); Directory.CreateDirectory(mixed);
            var mixedCatalog = Path.Combine(mixed, "mbxmoods.json");
            WriteCatalog(mixedCatalog, @"D:\Music\a.wav");
            log = Child(mixed, $"--no-config --no-store --fixup --moods {Q(mixedCatalog)} --remap D:\\Music\\=E:\\M", out exit);
            keys = File.Exists(mixedCatalog) ? Keys(mixedCatalog) : new List<string>();
            assert(exit == 0 && keys.SequenceEqual(new[] { @"E:\M\a.wav" }),
                $"typed: --remap with a separator at the end of one prefix only keeps the separator in each key (exit {exit}: {string.Join(", ", keys)}) {(exit == 0 ? "" : Tail(log))}");
            assert(Program.RemapEndsAgree(@"D:\Music\", @"E:\M") == (@"D:\Music", @"E:\M") && Program.RemapEndsAgree(@"D:\Music", @"E:\M\") == (@"D:\Music", @"E:\M")
                && Program.RemapEndsAgree(@"D:\", @"E:\Music") == ("D:", @"E:\Music") && Program.RemapEndsAgree(@"D:\Music\", @"E:\M\") == (@"D:\Music\", @"E:\M\")
                && Program.RemapEndsAgree(@"D:\Music", @"E:\M") == (@"D:\Music", @"E:\M") && Program.RemapEndsAgree(@"D:\Music\", "") == (@"D:\Music\", ""),
                "typed: a separator at the end of one prefix only is taken off, so the two prefixes name folders the same way");

            // With a store: a folder moved into its neighbor, where one file is already there.
            var store = Path.Combine(dir, "neighbor.db");
            string inA = @"D:\Music\a\x.wav", inA2 = @"D:\Music\a2\x.wav";
            SafeWriteSelfTest.Put(store, new[] { inA, inA2 });
            string present = "";
            try
            {
                var now = DateTime.UtcNow.ToString("o");
                using (var os = global::Truedat.Store.OpenStore.Open(store, false, "selftest", now))
                {
                    using (var tx = os.Db.BeginTransaction())
                    {
                        os.Dal.RemapLocations(new Dictionary<string, string>(PathComparer.Instance) { [inA2] = inA }, new[] { inA, inA2 }, @"D:\Music\a", @"D:\Music\a2", os.Machine.ForWrites(os.Dal, false, now), now);
                        tx.Complete();
                    }
                    present = os.Db.ExecScalar("SELECT group_concat(display_path, '|') FROM (SELECT display_path FROM track_location WHERE state = 'present' ORDER BY display_path);") ?? "";
                }
            }
            catch (Exception ex) { present = ex.GetType().Name + ": " + ex.Message; }
            assert(present == inA2, $"typed: the store moves a folder into its neighbor as the catalog does, and the neighbor's own file is not taken for one that moves ({present})");
        }

        static void DryRun(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            WriteCatalog(catalog, Path.Combine(dir, "a.wav"));
            var was = Listing(dir);

            var log = Child(dir, $"--no-config --no-store --compact {Q(catalog)} --prune-excluded --dry-run", out int exit);
            assert(exit == Refused && Listing(dir) == was && log.Contains("--dry-run") && log.Contains("--compact"),
                $"typed: --dry-run beside a verb with no dry run is refused when that verb is the one that runs, and nothing is rewritten (exit {exit}, {(Listing(dir) == was ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");
            if (Listing(dir) != was) { foreach (var f in Directory.GetFiles(dir)) File.Delete(f); WriteCatalog(catalog, Path.Combine(dir, "a.wav")); was = Listing(dir); }

            log = Child(dir, $"--no-config --no-store --stats --prune-excluded --dry-run --moods {Q(catalog)}", out exit);
            assert(exit == Refused && Listing(dir) == was && log.Contains("--stats"),
                $"typed: so is one beside a reading verb, which would run in place of the dry run (exit {exit}) {(exit == Refused ? "" : Tail(log))}");

            log = Child(dir, $"--no-config --no-store --strip-smfm {Q(catalog)} --prune-excluded --dry-run", out exit);
            assert(exit == 0 && Listing(dir) == was, $"typed: two verbs that both have a dry run are taken, and nothing is rewritten (exit {exit}, {(Listing(dir) == was ? "unchanged" : "CHANGED")}) {(exit == 0 ? "" : Tail(log))}");
        }

        static void FlagPosition(Action<bool, string> assert, string dir)
        {
            bool Has(string name, params string[] args) => Program.FlagPositionHas(args, name);
            assert(!Has("config", "--folder", "config", "--moods", "x.json") && !Has("no-config", "--file-list", "no-config") && !Has("reset", "--moods", "reset")
                && !Has("self-test", "--folder", "self-test") && !Has("config", "--store", "config") && !Has("paths", "--config", "stage-dir", "paths"),
                "typed: a word that is a flag's value is not read as a verb");
            assert(Has("config", "config") && Has("config", "/config", "audit", "true") && Has("no-config", "--stats", "-no-config") && Has("reset", "--folder", "x", "reset")
                && Has("config", "--stats", "config") && Has("config", "--folder", "--config") && !Has("reset", "--folder"),
                "typed: a word in a flag's place is still read as that flag, with or without dashes");
            assert(Program.FlagPositionIndex(new[] { "--folder", "config", "--config", "audit", "true" }, "config") == 2, "typed: --config after a value of the same name is found where it is");

            // Through the real command line: a folder named config is scanned.
            Directory.CreateDirectory(Path.Combine(dir, "config"));
            var catalog = Path.Combine(dir, "x.json");
            var log = Child(dir, $"--no-config --no-store --folder config --moods {Q(catalog)}", out int exit);
            var record = Path.Combine(dir, "store-result.json");
            bool scanned = File.Exists(record) && File.ReadAllText(record).Contains("\"folder\"");
            assert(!log.Contains("truedat configuration") && scanned,
                $"typed: --folder config scans the folder named config, and the settings are not listed in its place (exit {exit}, {(scanned ? "scanned" : "NOT scanned")}) {(scanned ? "" : Tail(log))}");
        }

        static void BackfillLevel(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            WriteCatalog(catalog, Path.Combine(dir, "a.wav"));
            var was = Listing(dir);
            var log = Child(dir, $"--no-config --no-store --verify --backfill --backfill-level identty --moods {Q(catalog)}", out int exit);
            assert(exit == Refused && Listing(dir) == was && log.Contains("identity") && log.Contains("features") && log.Contains("fingerprint") && log.Contains("all"),
                $"typed: --backfill-level with a word that is no level is refused, and the levels are named (exit {exit}, {(Listing(dir) == was ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");
            log = Child(dir, $"--no-config --no-store --verify --backfill-level Identity --moods {Q(catalog)}", out exit);
            assert(exit != Refused, $"typed: a level that exists is taken, in any case (exit {exit}) {(exit != Refused ? "" : Tail(log))}");
        }

        static void ConfigWrite(Action<bool, string> assert, string dir)
        {
            var path = Path.Combine(dir, TruedatConfig.FileName);
            bool first = TruedatConfig.TrySet(path, "keep-backups", "3", out var error);
            assert(first && File.Exists(path) && Directory.GetFiles(dir).Length == 1, $"typed: --config writes the file and leaves nothing else beside it ({error})");
            var was = File.Exists(path) ? File.ReadAllText(path) : "";

            // A write that stops part way.
            var real = TruedatConfig.WriteText;
            bool set;
            TruedatConfig.WriteText = (file, text) => { File.WriteAllText(file, text.Substring(0, text.Length / 2)); throw new IOException("stopped part way"); };
            try { set = TruedatConfig.TrySet(path, "keep-backups", "5", out error); }
            finally { TruedatConfig.WriteText = real; }
            var now = File.Exists(path) ? File.ReadAllText(path) : "(gone)";
            assert(!set && now == was && Directory.GetFiles(dir).Length == 1,
                $"typed: a --config write that stops part way leaves the file unchanged, with no part of the new one ({(now == was ? "unchanged" : "CUT: " + now.Replace("\r", "").Replace("\n", " "))}, {Directory.GetFiles(dir).Length} files)");

            bool again = TruedatConfig.TrySet(path, "keep-backups", "5", out error);
            var loaded = TruedatConfig.Load(dir);
            assert(again && loaded.Errors.Count == 0 && loaded.Values.TryGetValue("keep-backups", out var v) && v == "5" && Directory.GetFiles(dir).Length == 1,
                $"typed: the next write replaces it whole ({error})");

            // Through the real command line, in a copy of the program so the setting is this test's own.
            var tool = Path.Combine(dir, "tool"); Directory.CreateDirectory(tool);
            var from = Path.GetDirectoryName(Exe) ?? ".";
            foreach (var f in Directory.GetFiles(from).Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f).StartsWith("truedat.exe", StringComparison.OrdinalIgnoreCase)))
                File.Copy(f, Path.Combine(tool, Path.GetFileName(f)));
            int filesWas = Directory.GetFiles(tool).Length;
            var copy = Path.Combine(tool, Path.GetFileName(Exe));
            ListRecordSelfTest.RunChild(copy, tool, "--config keep-backups 3", out int one);
            var log = ListRecordSelfTest.RunChild(copy, tool, "--config long-track-mins 45", out int two);
            var typed = TruedatConfig.Load(tool);
            assert(one == 0 && two == 0 && typed.Errors.Count == 0 && typed.Values.Count == 2 && Directory.GetFiles(tool).Length == filesWas + 1,
                $"typed: truedat --config <key> <value> keeps the settings already there and leaves one file (exit {one}, {two}; {typed.Values.Count} settings, {Directory.GetFiles(tool).Length - filesWas} new files) {(two == 0 ? "" : Tail(log))}");
        }

        static void Synthesize(Action<bool, string> assert, string dir)
        {
            string source = Path.Combine(dir, "source.jsonl"), real = Path.Combine(dir, "real"), made = Path.Combine(dir, "made");
            Directory.CreateDirectory(real); Directory.CreateDirectory(made);
            File.WriteAllLines(source, new[]
            {
                "{\"mbid\":\"m-1\",\"title\":\"One\",\"artist\":\"Artist\",\"album\":\"Album\",\"genre\":\"Rock\",\"year\":2001,\"track_no\":1,\"total_tracks\":2,\"bpm\":100.5,\"key\":\"C\",\"mode\":\"major\"}",
                "{\"mbid\":\"m-2\",\"title\":\"Two\",\"artist\":\"Artist\",\"album\":\"Album\",\"genre\":\"Rock\",\"year\":2001,\"track_no\":2,\"total_tracks\":2,\"bpm\":90.5,\"key\":\"D\",\"mode\":\"minor\"}",
            });
            var catalog = Path.Combine(real, "mbxmoods.json");
            WriteCatalog(catalog, @"D:\Music\a.wav");
            var was = Listing(real);

            var log = Child(dir, $"--no-config --no-store --synthesize --catalog {Q(source)} --synth-output {Q(real)} --count 2", out int exit);
            assert(exit == Refused && Listing(real) == was && log.Contains("--synth-moods " + Q(catalog)),
                $"typed: --synth-output a folder that holds a catalog of analyzed tracks is refused, nothing is written there, and the way to add to it is given (exit {exit}, {(Listing(real) == was ? "unchanged" : "CHANGED")}) {(exit == Refused ? "" : Tail(log))}");

            foreach (var time in new[] { "first", "second" })
            {
                log = Child(dir, $"--no-config --no-store --synthesize --catalog {Q(source)} --synth-output {Q(made)} --count 2", out exit);
                var own = Path.Combine(made, "mbxmoods.json");
                int n = File.Exists(own) ? Keys(own).Count : -1;
                assert(exit == 0 && n == 2, $"typed: --synth-output a folder of its own writes the catalog there, the {time} time (exit {exit}, {n} entries) {(exit == 0 ? "" : Tail(log))}");
            }
            assert(!SynthesizeCommand.MadeBySynthesize(catalog) && SynthesizeCommand.MadeBySynthesize(Path.Combine(made, "mbxmoods.json")),
                "typed: a catalog --synthesize wrote is told from one a scan wrote");
        }
    }
}
