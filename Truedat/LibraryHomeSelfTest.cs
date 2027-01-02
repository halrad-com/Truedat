using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Truedat
{
    /// <summary>
    /// The commands use the place a library's data is in (<see cref="LibraryHome"/>): the data folder once a library.json says it
    /// is ready, the library folder until then. Each case is a portable MusicBee made of small files, with a copy of truedat in its
    /// storage folder, asked through the command line.
    /// </summary>
    internal static class LibraryHomeSelfTest
    {
        const string Id = "0123456789abcdef";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Library home: a moved library is used from its data folder, every other one from its library folder");
            var root = Path.Combine(SelfTestTemp.Root, "home-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "library home: " + what); }
            try
            {
                Commands(root, Check);
                Scans(root, Check);
                Stops(root, Check);
                Tools(root, Check);
                Named(root, Check);
                Starts(root, Check);
                Backups(root, Check);
            }
            catch (Exception ex) { keep = true; assert(false, "library home: threw " + ex); }
            finally { if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } } }
        }

        /// <summary>A portable MusicBee with one library, its old catalog of one track and, when asked, a data folder with another.</summary>
        internal sealed class Bee
        {
            internal readonly string Folder, Library, Storage, Data, Exe;
            internal string Old => Path.Combine(Library, Program.MoodsFileName);
            internal string Moved => Path.Combine(Data, "truedat", Program.MoodsFileName);

            internal Bee(string root, string name, string? state, bool programInLibrary = false)
            {
                Folder = Path.Combine(root, name);
                Library = Path.Combine(Folder, "Library");
                Storage = Path.Combine(Folder, "AppData");
                Data = Path.Combine(Storage, "waxmatter", "Library");
                var programs = Path.Combine(programInLibrary ? Library : Storage, "truedat");
                foreach (var dir in new[] { Library, Storage, programs }) Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(Folder, "MusicBee.exe"), "");
                File.WriteAllText(Path.Combine(Library, Program.LibraryMarkerName), "");
                Exe = RuntimeCompatibilitySelfTest.CopyHost(programs);
                Catalog(Old, "old.mp3");
                if (state != null) { Note(state); Catalog(Moved, "moved one.mp3", "moved two.mp3"); }
            }

            internal void Note(string state, string folder = "Library") => NoteText(folder, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["version"] = 1, ["library"] = "Library", ["id"] = Id, ["state"] = state,
                ["movedFrom"] = new { library = "Library", store = "Library", startedUtc = "2026-01-01T00:00:00Z" }
            }));

            internal void NoteText(string folder, string text)
            {
                var dir = Path.Combine(Storage, "waxmatter", folder); Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "library.json"), text);
            }

            internal string Run(string args, out int exit, out string stderr, string? cwd = null)
                => SmfmCaptureSelfTest.Child(Exe, cwd ?? Folder, "--no-config " + args, out exit, out string stdout, out stderr) == null ? "" : stdout;

            /// <summary>One path of the --paths report.</summary>
            internal string At(string key, string args, out int exit, out string stderr)
            {
                var text = Run("--paths --json " + args, out exit, out stderr);
                if (exit != 0) return "";
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.GetProperty("paths").GetProperty(key).GetProperty("path").GetString() ?? "";
            }
        }

        /// <summary>--data shows the catalog and store the other commands use, so that it never offers the backups of another store.</summary>
        static void Backups(string root, Action<bool, string> check)
        {
            void Case(string name, string? state, bool inLibrary, bool storeDir, string args = "", string? store = null)
            {
                var bee = new Bee(root, "data " + name, state, inLibrary);
                if (storeDir)
                    File.WriteAllText(Path.Combine(Path.GetDirectoryName(bee.Exe)!, "truedat.config.json"),
                        JsonSerializer.Serialize(new Dictionary<string, object> { ["store-dir"] = Path.Combine(bee.Folder, "Stores") }));
                string Ask(string line, out int code) { SmfmCaptureSelfTest.Child(bee.Exe, bee.Folder, line, out code, out string text, out _); return text; }
                var paths = Ask($"--paths --json --library \"{bee.Library}\"", out int exit);
                using var used = JsonDocument.Parse(paths);
                string At(string key) => used.RootElement.GetProperty("paths").GetProperty(key).GetProperty("path").GetString()!;
                var data = Ask($"--data --library \"{bee.Library}\" --json {args}", out int code);
                using var shown = JsonDocument.Parse(data);
                string? Shown(string key) => shown.RootElement.GetProperty(key).GetString();
                store ??= At("store");
                check(exit == 0 && code == 0 && Same(Shown("catalog"), At("catalog")) && Same(Shown("store"), store) && (state == null || Shown("state") == state),
                    $"--data, {name}: the catalog and store in use (exit {code}, {Shown("state")}, {Shown("store")}; in use {store})");
                if (storeDir && args == "") check(store.Contains(@"\Stores\", StringComparison.OrdinalIgnoreCase), $"--data, {name}: the setting names the store ({store})");
            }
            Case("not moved", null, false, false);
            Case("moved", "ready", false, false);
            Case("moved, truedat in the library folder", "ready", true, false);
            Case("moved, with store-dir", "ready", false, true);
            Case("not moved, with store-dir", null, false, true);
            var named = Path.Combine(root, "named", "truedat.db");
            Case("--store over store-dir", "ready", false, true, $"--store \"{named}\"", named);
        }

        internal static void Catalog(string path, params string[] songs)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tracks = songs.ToDictionary(s => @"X:\music\" + s, _ => new { bpm = 120 });
            File.WriteAllText(path, JsonSerializer.Serialize(new { version = "1.0", trackCount = songs.Length, tracks }));
        }

        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        static void Commands(string root, Action<bool, string> check)
        {
            var moved = new Bee(root, "moved", "ready");
            string store = Path.Combine(moved.Data, "truedat", "truedat.db");
            var at = moved.At("catalog", "", out int exit, out var err);
            check(exit == 0 && Same(at, moved.Moved), $"a bare command finds the moved catalog (exit {exit}, {at}) {err}");
            check(Same(moved.At("store", "", out _, out _), store), "and its store beside it");
            check(Same(moved.At("exclusions", "", out _, out _), Path.Combine(moved.Data, "truedat", "mbxmoods-exclude.json")), "and its exclusion file");
            at = moved.At("reviewDir", "", out _, out _);
            check(Same(at, Path.Combine(moved.Storage, "MBXHub", "review")), $"and the review folder of the hub in the storage folder ({at})");
            var still = new Bee(root, "review", null); at = still.At("reviewDir", "", out _, out _);
            check(Same(at, Path.Combine(still.Storage, "MBXHub", "review")), $"a library with its catalog in the library folder has the same review folder ({at})");
            at = moved.At("catalog", $"--moods \"{moved.Old}\"", out exit, out err);
            check(exit == 0 && Same(at, moved.Moved) && err.Contains(moved.Old, StringComparison.OrdinalIgnoreCase),
                $"--moods with the old catalog is taken to the moved one, and the run says so (exit {exit}, {at}) {err}");
            check(Same(moved.At("catalog", $"--moods \"{moved.Library}\"", out _, out _), moved.Moved), "so is --moods with the library folder");
            check(Same(moved.At("store", $"--store \"{Path.Combine(moved.Library, "truedat.db")}\"", out _, out _), store), "--store with the old store is taken to the moved one");
            var other = Path.Combine(root, "other", Program.MoodsFileName); Catalog(other, "other.mp3");
            check(Same(moved.At("catalog", $"--moods \"{other}\"", out _, out _), other), "--moods with any other catalog is that catalog");
            var alt = Path.Combine(moved.Library, "mbxmoods-alt.json"); Catalog(alt, "alt.mp3");
            check(Same(moved.At("catalog", $"--moods \"{alt}\"", out _, out _), alt), "and so is another file name in the library folder");

            var before = File.ReadAllBytes(moved.Old);
            var stamp = File.GetLastWriteTimeUtc(moved.Moved);
            moved.Run("--prettify", out exit, out err);
            check(exit == 0 && File.ReadAllBytes(moved.Old).SequenceEqual(before) && File.GetLastWriteTimeUtc(moved.Moved) != stamp,
                $"a command that rewrites the catalog rewrites the moved one and leaves the old one as it was (exit {exit}) {err}");

            moved.Run($"\"{moved.Old}\" --fixup --remap \"X:\\music=Y:\\music\"", out exit, out err);
            check(exit == 0 && File.ReadAllBytes(moved.Old).SequenceEqual(before) && File.ReadAllText(moved.Moved).Contains(@"Y:\\music"),
                $"--remap with the old catalog named changes the moved one (exit {exit}) {err}");

            // MusicBee writes its playlists in the library folder.
            var playlist = Path.Combine(moved.Library, "Playlists", "mbxmoods-exclude.m3u8");
            Directory.CreateDirectory(Path.GetDirectoryName(playlist)!); File.WriteAllText(playlist, @"X:\music\moved one.mp3");
            check(Same(moved.At("excludePlaylist", "", out _, out _), playlist), "the exclusion playlist is still found in the library folder");

            var copying = new Bee(root, "copying", "copying");
            at = copying.At("catalog", "", out exit, out err);
            check(exit == 0 && Same(at, copying.Old), $"an unfinished move leaves the old catalog in use (exit {exit}, {at}) {err}");
            check(Same(copying.At("catalog", $"--moods \"{copying.Moved}\"", out _, out _), copying.Old), "even when the unfinished copy is named");
            var another = Path.Combine(Path.GetDirectoryName(copying.Moved)!, "mbxmoods-other.json"); Catalog(another, "other.mp3");
            check(Same(copying.At("catalog", $"--moods \"{another}\"", out exit, out err), copying.Old), $"or another file beside it (exit {exit}) {err}");
            var stray = Path.Combine(copying.Data, Program.MoodsFileName); Catalog(stray, "stray.mp3");
            check(Same(copying.At("catalog", $"--moods \"{stray}\"", out exit, out err), copying.Old), $"or one in the data folder itself (exit {exit}) {err}");
            check(Same(copying.At("store", $"--moods \"{copying.Old}\" --store \"{Path.Combine(copying.Data, "truedat", "other.db")}\"", out exit, out err), Path.Combine(copying.Library, "truedat.db")), $"or another store in it (exit {exit}) {err}");
            Letter(moved, copying, root, check);
            var plain = new Bee(root, "plain", null);
            at = plain.At("catalog", "", out exit, out err);
            check(exit == 0 && Same(at, plain.Old) && !Directory.Exists(Path.Combine(plain.Storage, "waxmatter")),
                $"a library that was not moved is used where it is, and nothing is made (exit {exit}, {at}) {err}");
            var oldProgram = new Bee(root, "oldprogram", "ready", programInLibrary: true);
            at = oldProgram.At("catalog", "", out exit, out err);
            check(exit == 0 && Same(at, oldProgram.Moved), $"a truedat still in the library folder finds the moved catalog (exit {exit}, {at}) {err}");
            File.Delete(oldProgram.Old);
            check(Same(oldProgram.At("catalog", "", out _, out _), oldProgram.Moved), "also when the old catalog is gone");
        }

        /// <summary>A path saved before a portable MusicBee's drive letter changed names the old place of its library.</summary>
        static void Letter(Bee moved, Bee copying, string root, Action<bool, string> check)
        {
            var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
            char free = Enumerable.Range('D', 23).Select(c => (char)c).LastOrDefault(c => !used.Contains(c));
            if (free == 0) { Console.WriteLine("  NOT RUN  library home: no free drive letter"); return; }
            string Before(string path) => free + path[1..];
            var truedat = new Outside(Path.Combine(root, "letter"));
            string store = Path.Combine(moved.Data, "truedat", "truedat.db"), oldStore = Path.Combine(moved.Library, "truedat.db");
            foreach (var (how, ask) in new (string, Func<string, string, (string, int, string)>)[]
            {
                ("its own truedat", (key, args) => (moved.At(key, args, out int e, out var s), e, s)),
                ("the three folders", (key, args) => (truedat.At(key, Outside.Names(moved) + args, out int e, out var s), e, s)),
            })
            {
                var (at, exit, err) = ask("catalog", $"--moods \"{Before(moved.Old)}\"");
                check(exit == 0 && Same(at, moved.Moved), $"{how}: --moods with the old catalog under the letter from before is the moved one (exit {exit}, {at}) {err}");
                (at, exit, err) = ask("store", $"--store \"{Before(oldStore)}\"");
                check(exit == 0 && Same(at, store), $"{how}: so is --store (exit {exit}, {at}) {err}");
                (at, exit, err) = ask("catalog", $"--moods \"{Before(moved.Moved)}\"");
                check(exit == 0 && Same(at, moved.Moved), $"{how}: so is the moved catalog itself under that letter (exit {exit}, {at}) {err}");
                (at, exit, err) = ask("store", $"--store \"{Before(store)}\"");
                check(exit == 0 && Same(at, store), $"{how}: and the moved store (exit {exit}, {at}) {err}");
                (at, exit, err) = ask("catalog", $"--moods \"{Before(Path.Combine(root, "elsewhere", Program.MoodsFileName))}\"");
                check(!Same(at, moved.Moved), $"{how}: another folder under that letter is not (exit {exit}, {at}) {err}");
            }
            check(Same(copying.At("catalog", $"--moods \"{Before(copying.Old)}\"", out int code, out var said), copying.Old), $"while the move is unfinished it is the old one (exit {code}) {said}");
            foreach (var file in new[] { copying.Moved, Path.Combine(Path.GetDirectoryName(copying.Moved)!, "mbxmoods-other.json"), Path.Combine(copying.Data, Program.MoodsFileName) })
                check(Same(copying.At("catalog", $"--moods \"{Before(file)}\"", out code, out said), copying.Old), $"also when {Path.GetRelativePath(copying.Data, file)} of the unfinished copy is named under that letter (exit {code}) {said}");
            var full = new Bee(root, "letter-full", "ready");
            full.NoteText("Library", JsonSerializer.Serialize(new { version = 1, library = "Library", id = Id, state = "ready", movedFrom = new { library = full.Library, startedUtc = "2026-01-01T00:00:00Z" } }));
            check(!Same(full.At("catalog", $"--moods \"{Before(full.Old)}\"", out code, out said), full.Moved), $"an old place saved as a full path is that path only (exit {code}) {said}");
            check(Same(full.At("catalog", $"--moods \"{full.Old}\"", out code, out said), full.Moved), $"and is found by it (exit {code}) {said}");

            bool refused = false;
            try { InstallationLocations.Normalize(@"\??\C:\MusicBee"); } catch (ArgumentException) { refused = true; }
            check(refused, @"a path that starts with \??\ is not a full folder path");
            var app = Path.Combine(root, "letter-app"); Directory.CreateDirectory(Path.Combine(app, "halrad"));
            foreach (var name in new[] { "catalogs.json", "locations.json" })
            {
                foreach (var old in Directory.GetFiles(Path.Combine(app, "halrad"))) File.Delete(old);
                File.WriteAllText(Path.Combine(app, "halrad", name), "{\"version\":1,\"installs\":[],\"catalogFolder\":\"C:/\\ud800\",\"downloads\":\"C:/\\ud800\"}");
                string got;
                try { got = string.Join(" ", InstallationLocations.Resolve(root, null, null, app, app).Warnings); } catch (Exception ex) { got = "threw " + ex.GetType().Name; }
                check(got.Contains(name) && !got.StartsWith("threw"), $"{name} with a broken character in it is a warning that names the file: {got}");
            }
        }

        /// <summary>A scan of a moved library: everything it writes is in the data folder.</summary>
        static void Scans(string root, Action<bool, string> check)
        {
            var bee = new Bee(root, "scan", "ready");
            var here = ExecutableHost.BaseDirectory;
            var extractor = Path.Combine(here, Program.ExtractorExeName);
            if (!File.Exists(extractor)) { Console.WriteLine("  NOT RUN  library home: a scan needs the extractor beside the test binary"); return; }
            File.Copy(extractor, Path.Combine(Path.GetDirectoryName(bee.Exe)!, Program.ExtractorExeName));
            Song(bee);
            string[] Names() => Directory.EnumerateFileSystemEntries(bee.Library).Select(p => Path.GetFileName(p)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var names = Names(); var old = File.ReadAllBytes(bee.Old);
            var text = bee.Run("--store --audit", out int exit, out var err);
            var data = Path.Combine(bee.Data, "truedat");
            check(exit == 0 && File.ReadAllText(bee.Moved).Contains("chord.wav"), $"a library scan writes the moved catalog (exit {exit}) {err}{(exit == 0 ? "" : text)}");
            check(File.Exists(Path.Combine(data, "truedat.db")) && File.Exists(Path.Combine(data, "store-result.json")) && File.Exists(Path.Combine(data, "truedat.log")),
                "with its store, run record and log beside it");
            check(names.SequenceEqual(Names()) && File.ReadAllBytes(bee.Old).SequenceEqual(old),
                "and nothing is written in the library folder: " + string.Join(", ", Names().Except(names)));
        }

        static void Stops(string root, Action<bool, string> check)
        {
            void Refused(string name, Action<Bee> spoil, params string[] says)
            {
                var bee = new Bee(root, name, "ready"); spoil(bee);
                var old = File.ReadAllBytes(bee.Old); var moved = File.ReadAllBytes(bee.Moved);
                foreach (var command in new[] { "--stats", "--prettify", $"--stats --moods \"{bee.Old}\"" })
                {
                    bee.Run(command, out int exit, out var err);
                    check(exit == Failure.RefusedExit && says.All(s => err.Contains(s, StringComparison.OrdinalIgnoreCase)), $"{name}: {command.Split(' ')[0]} is refused and names the files (exit {exit}) {err}");
                }
                check(File.ReadAllBytes(bee.Old).SequenceEqual(old) && File.ReadAllBytes(bee.Moved).SequenceEqual(moved), $"{name}: both catalogs are as they were");
                var other = Path.Combine(root, name + "-other", Program.MoodsFileName); Catalog(other, "other.mp3");
                bee.Run($"--stats --moods \"{other}\"", out int elsewhere, out var why);
                check(elsewhere == 0, $"{name}: a catalog somewhere else is still read (exit {elsewhere}) {why}");
            }
            Refused("unreadable", bee => bee.NoteText("Library", "{"), @"waxmatter\Library\library.json");
            Refused("later version", bee => bee.NoteText("Library", "{\"version\":2}"), @"waxmatter\Library\library.json", "update");
            Refused("two folders", bee => bee.Note("ready", "Library-2"), @"waxmatter\Library", @"waxmatter\Library-2");

            var mixed = new Bee(root, "mixed", "ready"); mixed.NoteText("Broken", "{");
            var at = mixed.At("catalog", "", out int ok, out var note);
            check(ok == 0 && Same(at, mixed.Moved) && note.Contains(@"Broken\library.json"), $"an unreadable library.json beside a ready one is named and does not stop the run (exit {ok}, {at}) {note}");

            var mixedInstall = new InstallationPaths(null, mixed.Storage, null, null, Path.Combine(mixed.Storage, "waxmatter"),
                null, "locations.json", [], [], false, null);
            var resolved = LibraryLocations.ForFolder(mixedInstall, mixed.Library, null, root);
            check(resolved?.State == "ready" && Same(resolved.Catalog, mixed.Moved) &&
                resolved.Warnings.Count(w => w.Contains(@"Broken\library.json")) == 1,
                "folder lookup reports an unreadable sibling once");
            mixed.Note("ready", "Library-2");
            check(LibraryLocations.ForFolder(mixedInstall, mixed.Library, null, root)?.State == "ambiguous",
                "a new lookup sees a second binding created since the previous call");

            // A chosen data folder on a drive that is there and is another one: only the folder above it tells.
            var chosen = Path.Combine(root, "another drive", "data", "waxmatter");
            string? State() => LibraryLocations.ForFolder(new InstallationPaths(null, mixed.Storage, null, null, chosen, null, "locations.json", [], [], false, null), mixed.Library, null, root)?.State;
            check(State() == "unavailable", $"a data folder whose folder above is gone too is not taken for a library that was not moved ({State() ?? "not moved"})");
            Directory.CreateDirectory(Path.GetDirectoryName(chosen)!);
            check(State() == null, $"one that is only not made yet is ({State()})");

            // The store goes by the drive of the data folder, not of MusicBee's settings.
            var split = new Bee(root, "split", null);
            string data = Path.Combine(root, "split data", "waxmatter"), note1 = Path.Combine(data, "Library", "library.json");
            Directory.CreateDirectory(Path.GetDirectoryName(note1)!);
            var here = new InstallationPaths(null, split.Storage, null, null, data, null, "locations.json", [], [], false, null);
            string inData = Path.Combine(data, "Library", "truedat", "truedat.db"), local = Path.Combine(root, "local");
            foreach (var state in new[] { "ready", "copying", "new" })
            {
                if (state == "new") { Directory.Delete(Path.GetDirectoryName(note1)!, true); File.Delete(split.Old); }
                else File.WriteAllText(note1, JsonSerializer.Serialize(new Dictionary<string, object> { ["version"] = 1, ["library"] = split.Library, ["id"] = Id, ["state"] = state }));
                string? Store(string far) => LibraryLocations.Resolve(here, split.Library, null, state == "copying" ? Path.Combine(local, "truedat", Id, "truedat.db") : null, local, p => LibraryLocations.IsIn(p, far)).Store;
                string? settings = Store(split.Storage), chosenData = Store(data);
                if (state == "copying")
                    check(Same(chosenData, Path.Combine(split.Library, "truedat.db")) && !Same(settings, chosenData), $"copying: only with the data on a network drive is the store on this computer the unfinished one ({settings}, {chosenData})");
                else
                    check(Same(settings, inData) && chosenData!.StartsWith(local, StringComparison.OrdinalIgnoreCase), $"{state}: settings on a network drive leave the store in the data folder, and data on one keeps it on this computer ({settings}, {chosenData})");
            }
            check(Same(MoveData.StoreFolder(@"D:\data\waxmatter\Library", Id, local, p => p.StartsWith("D:")), Path.Combine(local, "truedat", Id))
                && Same(MoveData.StoreFolder(@"D:\data\waxmatter\Library", Id, local, p => !p.StartsWith("D:")), @"D:\data\waxmatter\Library\truedat"), "and a move puts it in the same place");
        }

        /// <summary>One short song in the MusicBee's music folder, and the iTunes XML of its library that lists it.</summary>
        static string Song(Bee bee)
        {
            var song = Path.Combine(bee.Folder, "music", "chord.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(song)!);
            KnownAnswerSelfTest.WriteWav(song, KnownAnswerSelfTest.Chord(6, 4, 20));
            File.WriteAllText(Path.Combine(bee.Library, Program.ITunesXmlName), "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>Tracks</key><dict><key>1</key><dict>"
                + "<key>Track ID</key><integer>1</integer><key>Name</key><string>chord</string><key>Artist</key><string>test</string><key>Total Time</key><integer>6000</integer>"
                + "<key>Location</key><string>" + new Uri(song).AbsoluteUri.Replace("file:///", "file://localhost/") + "</string></dict></dict></dict></plist>");
            return song;
        }

        /// <summary>A truedat that is in no MusicBee, told where everything is.</summary>
        sealed class Outside
        {
            internal readonly string Folder, Exe;
            internal Outside(string root) { Folder = Path.Combine(root, "outside"); Directory.CreateDirectory(Folder); Exe = RuntimeCompatibilitySelfTest.CopyHost(Folder); }
            internal static string Names(Bee bee) => $"--musicbee \"{bee.Folder}\" --musicbee-storage \"{bee.Storage}\" --library \"{bee.Library}\" ";
            internal string Run(string args, out int exit, out string stderr)
                => SmfmCaptureSelfTest.Child(Exe, Folder, "--no-config " + args, out exit, out string stdout, out stderr) == null ? "" : stdout;
            internal string At(string key, string args, out int exit, out string said)
            {
                var text = Run("--paths --json " + args, out exit, out said);
                if (exit != 0) return "";
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.GetProperty("paths").GetProperty(key).GetProperty("path").GetString() ?? "";
            }
        }

        static string[] All(string folder) => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToArray();

        /// <summary>--musicbee, --musicbee-storage and --library: the same places as a truedat in that MusicBee finds.</summary>
        static void Named(string root, Action<bool, string> check)
        {
            var truedat = new Outside(root);
            var moved = new Bee(root, "named-moved", "ready");
            string three = Outside.Names(moved);
            var at = truedat.At("catalog", three, out int exit, out var err);
            check(exit == 0 && Same(at, moved.Moved), $"the three folders lead to the moved catalog (exit {exit}, {at}) {err}");
            check(Same(truedat.At("store", three, out _, out _), Path.Combine(moved.Data, "truedat", "truedat.db")), "and to its store");
            check(Same(truedat.At("catalog", three + $"--moods \"{moved.Old}\"", out exit, out err), moved.Moved) && err.Contains(moved.Old, StringComparison.OrdinalIgnoreCase), $"with --moods naming the old catalog it is the moved one still, and the run says so (exit {exit}) {err}");
            var other = Path.Combine(root, "named-other", Program.MoodsFileName); Catalog(other, "other.mp3");
            check(Same(truedat.At("catalog", three + $"--moods \"{other}\"", out _, out _), other), "with --moods naming another catalog it is that one");
            check(Same(truedat.At("catalog", $"--musicbee-storage \"{moved.Storage}\"", out exit, out err), moved.Moved), $"the storage folder alone is enough to find the library in it (exit {exit}) {err}");
            var text = truedat.Run("--stats " + three, out exit, out err);
            check(exit == 0 && text.Contains("2 tracks"), $"--stats reads the moved catalog (exit {exit}) {text} {err}");

            var plain = new Bee(root, "named-plain", null);
            foreach (var names in new[] { Outside.Names(plain), $"--library \"{plain.Library}\" ", $"--library \"{plain.Library.ToUpperInvariant().Replace('\\', '/')}/\" " })
            {
                at = truedat.At("catalog", names, out exit, out err);
                check(exit == 0 && Same(at, plain.Old), $"a library with files in the old place is used there: {names.Split(' ')[0]} (exit {exit}, {at}) {err}");
            }
            check(Same(truedat.At("store", Outside.Names(plain), out _, out _), plain.At("store", $"--moods \"{plain.Old}\"", out _, out _)), "with the store --moods with the old catalog gives");
            truedat.Run("--prettify " + Outside.Names(plain), out exit, out err);
            check(exit == 0 && File.ReadAllText(plain.Old).Contains('\n'), $"a command that rewrites the catalog takes the named library's (exit {exit}) {err}");
            var copying = new Bee(root, "named-copying", "copying");
            check(Same(truedat.At("catalog", Outside.Names(copying), out _, out _), copying.Old), "an unfinished move leaves the old catalog in use");

            var word = plain.Run("--paths --json library --no-store", out exit, out err);
            check(exit == 0 && word.Contains("the library you named"), $"a folder called library can still be named without a dash (exit {exit}) {err}");

            void Refused(string args, int expect, params string[] says)
            {
                truedat.Run("--stats " + args, out int code, out var why);
                check(code == expect && says.All(s => why.Contains(s, StringComparison.OrdinalIgnoreCase)), $"{args.Split(' ')[0]}: exit {expect} and says why (exit {code}) {why}");
            }
            Refused($"--library \"{Path.Combine(root, "nowhere")}\"", 2, "--library", "nowhere");
            Refused($"--musicbee-storage \"{Path.Combine(root, "nowhere")}\" --library \"{plain.Library}\"", 2, "--musicbee-storage", "nowhere");
            Refused($"--musicbee \"{Path.Combine(root, "nowhere")}\"", 2, "--musicbee", "nowhere");
            Refused("--library", 2, "--library");
            var two = new Bee(root, "named-two", "ready"); two.Note("ready", "Library-2");
            Refused(Outside.Names(two), 2, @"waxmatter\Library", "Library-2");
            var broken = new Bee(root, "named-broken", "ready"); broken.NoteText("Library", "{");
            Refused(Outside.Names(broken), 2, @"waxmatter\Library\library.json");
            check(truedat.Run("--help all", out _, out _).Contains("--musicbee-storage"), "--help all names --musicbee-storage, which tells the hub that scans take the three folders");
        }

        /// <summary>A library with no files yet gets its data folder from the first run that writes, and only from that.</summary>
        static void Starts(string root, Action<bool, string> check)
        {
            var truedat = new Outside(Path.Combine(root, "starts"));
            Bee Empty(string name) { var bee = new Bee(root, name, null); File.Delete(bee.Old); return bee; }
            string Waxmatter(Bee bee) => Path.Combine(bee.Storage, "waxmatter");

            var asked = Empty("asked"); var before = All(asked.Folder);
            var at = truedat.At("catalog", Outside.Names(asked), out int exit, out var err);
            check(exit == 0 && Same(at, asked.Moved), $"a library with no files anywhere gets a place in the storage folder (exit {exit}, {at}) {err}");
            check(Same(truedat.At("store", Outside.Names(asked), out _, out _), Path.Combine(asked.Data, "truedat", "truedat.db")), "its store too");
            foreach (var reading in new[] { "--stats", "--stats --audit", "--list-review", "--verify --quick", "--duplicates", "--store-info", "--verify-coverage" })
            {
                truedat.Run($"{reading} {Outside.Names(asked)}", out exit, out err);
                check(exit is 0 or Failure.RefusedExit or Program.VerifyFoundExit, $"{reading} on it is no crash (exit {exit}) {err}");
            }
            truedat.Run($"--store {Outside.Names(asked)}", out exit, out err);
            check(exit == 2 && err.Contains(Path.Combine(asked.Library, Program.ITunesXmlName), StringComparison.OrdinalIgnoreCase), $"a library scan with no iTunes XML in the named folder is refused, and no other library is taken (exit {exit}) {err}");
            check(All(asked.Folder).SequenceEqual(before), "and none of these makes anything: " + string.Join(", ", All(asked.Folder).Except(before)));

            var rules = Empty("rules");
            var delta = Path.Combine(root, "decisions.json");
            File.WriteAllText(delta, "{\"schemaVersion\":1,\"kind\":\"exclusion-decisions\",\"add\":[{\"kind\":\"folder\",\"pattern\":\"\\\\talk\\\\**\",\"action\":\"exclude\"}]}");
            truedat.Run($"--apply-exclusions \"{delta}\" {Outside.Names(rules)}", out exit, out err);
            check(exit == 0 && File.Exists(Path.Combine(rules.Data, "truedat", "mbxmoods-exclude.json")) && File.Exists(Path.Combine(rules.Data, "library.json"))
                && Same(truedat.At("exclusions", Outside.Names(rules), out _, out _), Path.Combine(rules.Data, "truedat", "mbxmoods-exclude.json")), $"exclusion rules saved first start the data folder too (exit {exit}) {err}");

            var race = Empty("race"); var ends = new int[4]; var words = new string[4];
            System.Threading.Tasks.Parallel.For(0, 4, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 }, i => { truedat.Run($"--apply-exclusions \"{delta}\" {Outside.Names(race)}", out ends[i], out words[i]); });
            check(ends.Contains(0) && Directory.GetFileSystemEntries(Waxmatter(race)).Length == 1 && Same(truedat.At("catalog", Outside.Names(race), out _, out _), race.Moved),
                $"four runs at once make one data folder ({string.Join(", ", ends)}) {string.Join(" ", words)}");

            var extractor = Path.Combine(ExecutableHost.BaseDirectory, Program.ExtractorExeName);
            if (!File.Exists(extractor)) { Console.WriteLine("  NOT RUN  library home: a new library needs the extractor beside the test binary"); return; }
            File.Copy(extractor, Path.Combine(truedat.Folder, Program.ExtractorExeName));

            var bee = Empty("first"); var song = Song(bee); var library = All(bee.Library);
            var text = truedat.Run($"--store --fixup-after-scan {Outside.Names(bee)}", out exit, out err);
            var data = Path.Combine(bee.Data, "truedat");
            check(exit == 0 && File.Exists(bee.Moved) && File.ReadAllText(bee.Moved).Contains("chord.wav") && File.Exists(Path.Combine(data, "truedat.db")) && text.Contains("Post-scan fixup"),
                $"the first scan writes in the data folder (exit {exit}) {err}{(exit == 0 ? "" : text)}");
            check(All(bee.Library).SequenceEqual(library), "and nothing in the library folder, the fixup after it included: " + string.Join(", ", All(bee.Library).Except(library)));
            using (var note = JsonDocument.Parse(File.ReadAllText(Path.Combine(bee.Data, "library.json"))))
            {
                var json = note.RootElement;
                check(json.GetProperty("version").GetInt32() == 1 && json.GetProperty("state").GetString() == "ready" && json.GetProperty("library").GetString() == "Library"
                    && json.GetProperty("id").GetString() == global::Truedat.Store.StoreLocation.LibraryId(bee.Library) && !json.TryGetProperty("movedFrom", out _) && !json.TryGetProperty("files", out _),
                    "library.json says ready, with the library folder and its id: " + json.GetRawText());
            }
            check(!All(bee.Storage).Any(p => p.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".starting", StringComparison.OrdinalIgnoreCase)), "and no temporary file is left");
            text = truedat.Run($"--store {Outside.Names(bee)}", out exit, out err);
            check(exit == 0 && text.Split('\n').Any(l => l.TrimStart().StartsWith("Cached:") && l.TrimEnd().EndsWith(" 1")), $"the next scan finds it there and analyzes nothing (exit {exit}) {err}{text}");
            check(Same(bee.At("catalog", "", out _, out _), bee.Moved), "and so does the truedat in the storage folder with no folders named");

            var second = new Bee(root, "first-second", null); File.Delete(second.Old);
            var there = Path.Combine(bee.Folder, "More", "Library"); Directory.CreateDirectory(there);
            truedat.Run($"--folder \"{Path.GetDirectoryName(song)}\" --musicbee-storage \"{bee.Storage}\" --library \"{there}\"", out exit, out err);
            check(exit == 0 && File.Exists(Path.Combine(Waxmatter(bee), "Library-2", "truedat", Program.MoodsFileName)) && All(there).Length == 0, $"a second library of the same name gets a folder of its own, from a --folder scan (exit {exit}) {err}");
            truedat.Run($"--analyze-file \"{song}\" {Outside.Names(second)}", out exit, out err);
            check(exit == 0 && File.Exists(second.Moved) && File.ReadAllText(second.Moved).Contains("chord.wav"), $"--analyze-file with the library named saves to its catalog (exit {exit}) {err}");
            var far = Path.Combine(root, "far", Program.MoodsFileName); Directory.CreateDirectory(Path.GetDirectoryName(far)!);
            truedat.Run($"{Outside.Names(bee)} --moods \"{far}\"", out exit, out err);
            check(exit == 0 && File.Exists(far), $"a library scan with the library and another --moods writes that catalog (exit {exit}) {err}");
            truedat.Run($"--clear --imeanit {Outside.Names(bee)}", out exit, out err);
            check(exit == 0 && File.ReadAllText(bee.Moved).Contains("chord.wav") && All(bee.Library).SequenceEqual(library), $"--clear takes the three folders (exit {exit}) {err}");

            // No folders named: the truedat in the storage folder starts a MusicBee library there, and one named with --moods stays where it says.
            var alone = Empty("alone"); Song(alone); library = All(alone.Library);
            File.Copy(extractor, Path.Combine(Path.GetDirectoryName(alone.Exe)!, Program.ExtractorExeName));
            at = alone.At("catalog", "", out exit, out err);
            check(exit == 0 && Same(at, alone.Moved) && !Directory.Exists(Waxmatter(alone)), $"with no folders named --paths shows the new place and makes nothing (exit {exit}, {at}) {err}");
            alone.Run("", out exit, out err);
            check(exit == 0 && File.Exists(alone.Moved) && All(alone.Library).SequenceEqual(library), $"and a scan starts there (exit {exit}) {err}");
            var kept = Empty("kept"); song = Song(kept);
            File.Copy(extractor, Path.Combine(Path.GetDirectoryName(kept.Exe)!, Program.ExtractorExeName));
            kept.Run($"--folder \"{Path.GetDirectoryName(song)}\" --moods \"{kept.Old}\"", out exit, out err);
            check(exit == 0 && File.Exists(kept.Old) && !Directory.Exists(Waxmatter(kept)), $"--moods with a file in the library folder is that file (exit {exit}) {err}");

            var blocked = Empty("blocked"); song = Song(blocked); File.WriteAllText(Waxmatter(blocked), "in the way"); before = All(blocked.Folder);
            truedat.Run($"--folder \"{Path.GetDirectoryName(song)}\" {Outside.Names(blocked)}", out exit, out err);
            check(exit is 2 or 5 && err.Contains("waxmatter") && All(blocked.Folder).SequenceEqual(before), $"when the data folder cannot be made nothing is analyzed or written anywhere else (exit {exit}) {err}");

            var hub = Empty("hub"); var hubs = Path.Combine(hub.Storage, "MBXHub", Program.MoodsFileName); Catalog(hubs, "hub.mp3");
            check(Same(truedat.At("catalog", Outside.Names(hub), out exit, out err), hubs), $"a catalog in MBXHub's folder is used when the library folder has none (exit {exit}) {err}");
        }

        /// <summary>The order of the places a program is looked for in.</summary>
        static void Tools(string root, Action<bool, string> check)
        {
            string Make(string name) { var dir = Path.Combine(root, "places", name); Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "tool.exe"), ""); return dir; }
            var bee = Make("bee"); var named = Make("named"); var tools = Make("tools"); var exe = Make("exe"); var path = Make("path");
            string? Find() => Path.GetFileName(Path.GetDirectoryName(Program.FindToolIn("tool.exe", exe, path, root, bee, named, tools)));
            foreach (var dir in new[] { bee, named, tools, exe, path })
            {
                check(Find() == Path.GetFileName(dir), $"a tool is taken from {Path.GetFileName(dir)} when no earlier place has it (got {Find()})");
                File.Delete(Path.Combine(dir, "tool.exe"));
            }
            check(Find() == null, "and from nowhere else");

            var install = new Bee(root, "tools", null);
            var ffmpeg = Path.Combine(ExecutableHost.BaseDirectory, "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  library home: the tools folder needs ffmpeg beside the test binary"); return; }
            var folder = Path.Combine(install.Storage, "tools"); Directory.CreateDirectory(folder);
            File.Copy(ffmpeg, Path.Combine(folder, "ffmpeg.exe"));
            var text = install.Run("--version", out int exit, out _);
            check(exit == 0 && text.Contains(Path.Combine(folder, "ffmpeg.exe"), StringComparison.OrdinalIgnoreCase), $"--version names the ffmpeg in the storage folder's tools folder (exit {exit}) {text}");
        }
    }
}
