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

        /// <summary>A scan of a moved library: everything it writes is in the data folder.</summary>
        static void Scans(string root, Action<bool, string> check)
        {
            var bee = new Bee(root, "scan", "ready");
            var here = ExecutableHost.BaseDirectory;
            var extractor = Path.Combine(here, Program.ExtractorExeName);
            if (!File.Exists(extractor)) { Console.WriteLine("  NOT RUN  library home: a scan needs the extractor beside the test binary"); return; }
            File.Copy(extractor, Path.Combine(Path.GetDirectoryName(bee.Exe)!, Program.ExtractorExeName));
            var song = Path.Combine(bee.Folder, "music", "chord.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(song)!);
            KnownAnswerSelfTest.WriteWav(song, KnownAnswerSelfTest.Chord(6, 4, 20));
            File.WriteAllText(Path.Combine(bee.Library, Program.ITunesXmlName), "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>Tracks</key><dict><key>1</key><dict>"
                + "<key>Track ID</key><integer>1</integer><key>Name</key><string>chord</string><key>Artist</key><string>test</string><key>Total Time</key><integer>6000</integer>"
                + "<key>Location</key><string>" + new Uri(song).AbsoluteUri.Replace("file:///", "file://localhost/") + "</string></dict></dict></dict></plist>");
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
