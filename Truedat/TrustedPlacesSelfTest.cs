using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Truedat
{
    /// <summary>Where truedat takes a program or a library from, and which files its sweeps may delete. A tool is looked for
    /// beside truedat.exe and then in the folders of PATH, never in the current folder, the catalog's folder or the audio
    /// file's folder. SQLite is loaded from the Windows system folder or from beside the exe. The sweeps of the link folder
    /// and the stage folder delete only files with the names truedat gives its own.</summary>
    internal static class TrustedPlacesSelfTest
    {
        const string Extractor = "essentia_streaming_extractor_music.exe", Ffmpeg = "ffmpeg.exe", Ffprobe = "ffprobe.exe";
        const string Sqlite = global::Truedat.Store.SqliteNative.Lib;

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Tools, SQLite and the sweeps keep to places truedat can trust");
            var dir = Path.Combine(SelfTestTemp.Root, "trusted-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Step(assert, "tool lookup", () => Lookup(assert, Path.Combine(dir, "lookup")));
                Step(assert, "tool lookup, command line", () => LookupCommandLine(assert, Path.Combine(dir, "cli")));
                Step(assert, "sqlite import", () => SqliteImport(assert, Path.Combine(dir, "sqlite")));
                Step(assert, "link sweep", () => LinkSweep(assert, Path.Combine(dir, "links")));
                Step(assert, "stage sweep", () => StageSweep(assert, Path.Combine(dir, "stage")));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void Step(Action<bool, string> assert, string what, Action body)
        {
            try { body(); }
            catch (Exception ex) { assert(false, $"{what}: threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static string Folder(string root, string name)
        {
            var p = Path.Combine(root, name);
            Directory.CreateDirectory(p);
            return p;
        }

        /// <summary>A file that only has a tool's name. Nothing in it can run.</summary>
        static string Plant(string folder, string name)
        {
            var p = Path.Combine(folder, name);
            File.WriteAllText(p, "not a program");
            return p;
        }

        static string Old(string folder, string name)
        {
            var p = Path.Combine(folder, name);
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-2));
            return p;
        }

        static string NewId() => Guid.NewGuid().ToString("N");

        // ---- the rule itself ----

        static void Lookup(Action<bool, string> assert, string root)
        {
            string exeDir = Folder(root, "app"), cwd = Folder(root, "cwd"), first = Folder(root, "path one"), second = Folder(root, "path-two"), sub = Folder(cwd, "sub");
            string Find(string name, string? path) => Program.FindToolIn(name, exeDir, path, cwd) ?? "(none)";

            Plant(cwd, "in-cwd.exe");
            assert(Find("in-cwd.exe", first + ";" + second) == "(none)", $"tool lookup: a file with the tool's name in the current folder is not found ({Find("in-cwd.exe", first + ";" + second)})");
            assert(Find("in-cwd.exe", ".") == "(none)", $"tool lookup: a PATH entry of . does not bring the current folder back ({Find("in-cwd.exe", ".")})");
            assert(Find("in-cwd.exe", cwd) == "(none)" && Find("in-cwd.exe", cwd + "\\") == "(none)" && Find("in-cwd.exe", cwd.ToUpperInvariant()) == "(none)",
                $"tool lookup: a PATH entry that is the current folder is passed over ({Find("in-cwd.exe", cwd)})");
            Plant(sub, "in-sub.exe");
            // Without its drive, and with a drive and no root: both are read against the current folder or drive.
            string noDrive = cwd[1] == ':' ? cwd.Substring(2) + "\\sub" : "sub", noRoot = cwd[1] == ':' ? cwd.Substring(0, 2) + "sub" : "sub";
            var partial = new[] { "sub", ".\\sub", noDrive, noRoot }.Where(e => Find("in-sub.exe", e) != "(none)").ToList();
            assert(partial.Count == 0, $"tool lookup: a PATH entry that is not a full path is passed over ({string.Join(", ", partial)} searched)");
            assert(Find("in-sub.exe", sub) == Path.Combine(sub, "in-sub.exe"), $"tool lookup: a folder below the current one, given in full on PATH, is searched ({Find("in-sub.exe", sub)})");

            string beside = Plant(exeDir, "tool.exe");
            assert(Find("tool.exe", null) == beside && Find("tool.exe", "") == beside, $"tool lookup: a tool beside the exe is found with no PATH at all ({Find("tool.exe", null)})");
            string onFirst = Plant(first, "on-path.exe"), onSecond = Plant(second, "on-path.exe");
            assert(Find("on-path.exe", first + ";" + second) == onFirst && Find("on-path.exe", second + ";" + first) == onSecond,
                $"tool lookup: a tool on PATH is found, the first folder that has it ({Find("on-path.exe", first + ";" + second)})");
            assert(Find("on-path.exe", ";;" + " ;" + "\"" + first + "\";") == onFirst, $"tool lookup: empty entries are passed over and a quoted entry is read ({Find("on-path.exe", ";;" + " ;" + "\"" + first + "\";")})");
            assert(Find("on-path.exe", "D:\\no|such<folder;" + second) == onSecond, $"tool lookup: an entry that is not a folder name does not stop the search ({Find("on-path.exe", "D:\\no|such<folder;" + second)})");
            Plant(first, "tool.exe");
            assert(Find("tool.exe", first) == beside, $"tool lookup: beside the exe wins over PATH ({Find("tool.exe", first)})");
            assert(Find("nowhere.exe", first + ";" + second) == "(none)", "tool lookup: a tool that is in none of them is not found");

            // fpcalc: also from the MusicBee folder truedat is installed under.
            string player = Folder(root, "player"), tools = Folder(player, "Library\\truedat"), fpcalc = Fpcalc.ExeName;
            string onPath = Plant(first, fpcalc);
            string? Fp() => Program.FindToolIn(fpcalc, tools, first, cwd, Program.MusicBeeFolderAbove(tools));
            string inPlayer = Plant(player, fpcalc);
            assert(Program.MusicBeeFolderAbove(tools) != player && Fp() == onPath, $"fpcalc lookup: a folder above truedat without MusicBee in it is not searched ({Fp()})");
            Plant(player, "MusicBee.exe");
            assert(Program.MusicBeeFolderAbove(tools) == player && Fp() == inPlayer, $"fpcalc lookup: the MusicBee folder truedat is under is searched before PATH ({Fp()})");
            string besideTools = Plant(tools, fpcalc);
            assert(Fp() == inPlayer, $"fpcalc lookup: the one in the MusicBee folder wins over the one beside truedat ({Fp()})");
            File.Delete(inPlayer);
            assert(Fp() == besideTools, $"fpcalc lookup: with none in the MusicBee folder, the one beside truedat wins over PATH ({Fp()})");
        }

        // ---- the same through the command line ----

        /// <summary>A copy of this build with no tool beside it.</summary>
        static string BareInstall(string root)
        {
            var install = Folder(root, "install");
            return RuntimeCompatibilitySelfTest.CopyHost(install, "truedat.exe");
        }
        static string Child(string exe, string cwd, string path, string args, out int exit)
        {
            var start = new ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = cwd, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            start.EnvironmentVariables["PATH"] = path;
            using var child = Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
            child.StandardInput.Close();
            var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(180000)) { try { child.Kill(); } catch { } throw new TimeoutException("the child did not exit within 180 seconds"); }
            exit = child.ExitCode;
            return stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        }

        /// <summary>The lines of the --version table that belong to one row: its own and the path line under it.</summary>
        static string Row(string output, string name)
        {
            var lines = output.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
                if (lines[i].StartsWith("  " + name.PadRight(10) + " ", StringComparison.Ordinal))
                    return lines[i].Trim() + (i + 1 < lines.Length && lines[i + 1].StartsWith("  " + "".PadRight(10) + " ", StringComparison.Ordinal) ? " | " + lines[i + 1].Trim() : "");
            return "(no " + name + " row)";
        }

        static void LookupCommandLine(Action<bool, string> assert, string root)
        {
            string exe = BareInstall(root), system = Environment.SystemDirectory;
            string cwd = Folder(root, "album"), onPath = Folder(root, "on path"), empty = Folder(root, "empty");
            string Q(string s) => "\"" + s + "\"";

            // The current folder holds files with the tools' names, and one named where.exe.
            foreach (var n in new[] { Extractor, Ffmpeg, Ffprobe, Fpcalc.ExeName, "where.exe" }) Plant(cwd, n);
            string v = Child(exe, cwd, system, "--no-config --version", out int exit);
            string ex = Row(v, "extractor"), ff = Row(v, "ffmpeg"), fp = Row(v, "ffprobe");
            assert(exit == 0 && ex.Contains("NOT FOUND") && ff.Contains("not found") && fp.Contains("not found") && !v.Contains(cwd),
                $"tool lookup: --version run from a folder holding files named as the tools finds none of them (exit {exit}; {ex}; {ff}; {fp})");

            v = Child(exe, cwd, "." + ";" + cwd + ";" + system, "--no-config --version", out exit);
            ex = Row(v, "extractor"); ff = Row(v, "ffmpeg"); fp = Row(v, "ffprobe");
            assert(exit == 0 && ex.Contains("NOT FOUND") && ff.Contains("not found") && fp.Contains("not found") && !v.Contains(cwd),
                $"tool lookup: nor with . and that folder on PATH (exit {exit}; {ex}; {ff}; {fp})");

            // A folder on PATH holds them. The where.exe in the current folder is never started.
            foreach (var n in new[] { Extractor, Ffmpeg, Ffprobe, Fpcalc.ExeName }) Plant(onPath, n);
            v = Child(exe, cwd, system + ";;" + onPath, "--no-config --version", out exit);
            ex = Row(v, "extractor"); ff = Row(v, "ffmpeg"); fp = Row(v, "ffprobe");
            assert(exit == 0 && ex.Contains(Path.Combine(onPath, Extractor)) && ff.Contains(Path.Combine(onPath, Ffmpeg)) && fp.Contains(Path.Combine(onPath, Ffprobe)),
                $"tool lookup: --version finds each tool in a folder of PATH (exit {exit}; {ex}; {ff}; {fp})");

            // The catalog's folder, and the current folder, for the features listing.
            string lib = Folder(root, "library"), catalog = Path.Combine(lib, "mbxmoods.json");
            File.WriteAllText(catalog, "{\"version\":\"1.0\",\"trackCount\":0,\"tracks\":{}}");
            Plant(lib, Extractor); Plant(lib, Fpcalc.ExeName);
            string paths = Child(exe, lib, system, $"--no-config --paths --json --moods {Q(catalog)}", out exit);
            assert(exit == 0 && paths.Contains("essentia_streaming_extractor_music.exe) was not found") && paths.Contains("fpcalc.exe was not found"),
                $"tool lookup: --paths --json finds no extractor and no fpcalc in the catalog's folder, also when run from it (exit {exit}; extractor missing {paths.Contains("essentia_streaming_extractor_music.exe) was not found")}, fpcalc missing {paths.Contains("fpcalc.exe was not found")})");
            paths = Child(exe, empty, onPath, $"--no-config --paths --json --moods {Q(catalog)}", out exit);
            assert(exit == 0 && !paths.Contains("fpcalc.exe was not found") && !paths.Contains("essentia_streaming_extractor_music.exe) was not found"),
                $"tool lookup: --paths --json finds both in a folder of PATH (exit {exit})");

            // The audio file's folder, for --analyze-file.
            string music = Folder(root, "music"), sound = Path.Combine(music, "a.wav"), musicCatalog = Path.Combine(Folder(root, "music-catalog"), "mbxmoods.json");
            File.WriteAllText(sound, "RIFF");
            Plant(music, Extractor);
            string analyze = Child(exe, empty, system, $"--no-config --no-store --analyze-file {Q(sound)} --moods {Q(musicCatalog)}", out exit);
            assert(exit == Failure.RefusedExit && analyze.Contains(Extractor + " not found"),
                $"tool lookup: --analyze-file does not take the extractor from the audio file's folder (exit {exit}; {Tail(analyze)})");

            // Beside the exe wins over PATH.
            var install = Path.GetDirectoryName(exe)!;
            foreach (var n in new[] { Extractor, Ffmpeg, Ffprobe }) Plant(install, n);
            v = Child(exe, cwd, onPath + ";" + system, "--no-config --version", out exit);
            ex = Row(v, "extractor"); ff = Row(v, "ffmpeg"); fp = Row(v, "ffprobe");
            assert(exit == 0 && ex.Contains(Path.Combine(install, Extractor)) && ff.Contains(Path.Combine(install, Ffmpeg)) && fp.Contains(Path.Combine(install, Ffprobe)),
                $"tool lookup: a tool beside the exe wins over one on PATH (exit {exit}; {ex}; {ff}; {fp})");
        }

        static string Tail(string log)
        {
            log = log.Trim().Replace("\r", "").Replace("\n", " | ");
            return log.Length > 300 ? log.Substring(log.Length - 300) : log;
        }

        // ---- SQLite ----

        static void SqliteImport(Action<bool, string> assert, string root)
        {
            const DllImportSearchPath Wanted = DllImportSearchPath.System32 | DllImportSearchPath.AssemblyDirectory;
            var imports = typeof(global::Truedat.Store.SqliteNative).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => (m.Attributes & MethodAttributes.PinvokeImpl) != 0).ToList();
            var open = imports.Where(m => m.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths != Wanted).Select(m => m.Name).ToList();
            assert(imports.Count > 0 && open.Count == 0,
                $"sqlite import: every import of {Sqlite} is limited to the Windows system folder and the exe's folder ({imports.Count} imports, {open.Count} not limited{(open.Count > 0 ? ": " + string.Join(", ", open.Take(3)) + (open.Count > 3 ? ", ..." : "") : "")})");

            // A file with the library's name in the current folder and in a folder of PATH is not what gets loaded.
            string cwd = Folder(root, "cwd"), onPath = Folder(root, "on path");
            Plant(cwd, Sqlite); Plant(onPath, Sqlite);
            string v = Child(ExecutableHost.CurrentExecutablePath, cwd, onPath + ";" + Environment.SystemDirectory, "--no-config --version", out int exit);
            string row = Row(v, "SQLite");
            assert(exit == 0 && row.Contains("(Windows winsqlite3)") && !row.Contains("NOT USABLE"), $"sqlite import: --version still prints the SQLite version ({row})");
        }

        // ---- the link folder ----

        static bool MakeJunction(string link, string target)
        {
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"), Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var child = Process.Start(start);
            if (child == null) return false;
            child.StandardOutput.ReadToEnd(); child.StandardError.ReadToEnd();
            child.WaitForExit(30000);
            return Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
        }

        static void LinkSweep(Action<bool, string> assert, string root)
        {
            Directory.CreateDirectory(root);
            string id = NewId();
            assert(Program.IsLinkFileName(id + ".flac") && Program.IsLinkFileName(id) && Program.IsLinkFileName(id + ".m4a"),
                "link sweep: a link's name is a new GUID with the source's extension, or with none");
            var notLinks = new[] { "notes.txt", "leftover.flac", id.ToUpperInvariant() + ".flac", id + ".flac.bak", id + "-copy.flac", "x" + id + ".flac", id.Substring(1) + ".flac",
                "0123456789abcdef0123456789abcdef.flac", "d41d8cd98f00b204e9800998ecf8427e.jpg", "essentia-" + id + ".json", "" };
            assert(!notLinks.Any(Program.IsLinkFileName), $"link sweep: no other name is a link's ({string.Join(", ", notLinks.Where(Program.IsLinkFileName))} taken for one)");
            int unknown = Enumerable.Range(0, 2000).Count(_ => !Program.IsLinkFileName(NewId() + ".flac"));
            assert(unknown == 0, $"link sweep: every new GUID on this computer has the form the name test expects ({unknown} of 2000 do not)");

            // The sweep at a scan's start.
            var dir = Folder(root, "at-start");
            var mine = new[] { Old(dir, NewId() + ".flac"), Old(dir, NewId()) };
            var theirs = new[] { Old(dir, "notes.txt"), Old(dir, "d41d8cd98f00b204e9800998ecf8427e.jpg"), Old(dir, "0123456789abcdef0123456789abcdef.flac"), Old(dir, NewId() + ".flac.bak") };
            Program.SweepLinkFolderAtStart(dir);
            assert(theirs.All(File.Exists), $"link sweep: an old file with a name truedat does not give a link stays ({string.Join(", ", theirs.Where(t => !File.Exists(t)).Select(Path.GetFileName))} gone)");
            assert(!mine.Any(File.Exists), $"link sweep: an old file with a link's name is removed ({mine.Count(File.Exists)} left)");
            var emptied = Folder(root, "emptied");
            Old(emptied, NewId() + ".mp3");
            Program.SweepLinkFolderAtStart(emptied);
            assert(!Directory.Exists(emptied), "link sweep: a folder the sweep emptied is removed");

            // The sweep when a run first uses a folder.
            var used = Folder(root, "first-use");
            string usedMine = Old(used, NewId() + ".flac"), usedTheirs = Old(used, "leftover.flac");
            try
            {
                Program.SweepLinkFolderOnFirstUse(used, _ => false, () => 0);
                assert(!File.Exists(usedMine) && File.Exists(usedTheirs), $"link sweep: the first use of a folder removes an old link and leaves a file with another name (link gone {!File.Exists(usedMine)}, other file there {File.Exists(usedTheirs)})");
            }
            finally { Program.ForgetLinkFolderForTest(used); }

            // A folder that is a link to another folder is not swept.
            string target = Folder(root, "elsewhere"), junction = Path.Combine(root, "junction");
            string victim = Old(target, NewId() + ".flac");
            if (!MakeJunction(junction, target)) { Console.WriteLine("  NOT RUN  link sweep: a folder that is a link to another folder (mklink /J did not make one here)"); return; }
            try
            {
                assert(Program.IsLinkToAnotherFolder(junction) && Program.IsLinkToAnotherFolder(junction + "\\") && !Program.IsLinkToAnotherFolder(target) && !Program.IsLinkToAnotherFolder(target + "\\"),
                    "link sweep: a junction is known as a link to another folder, with or without a separator at its end, and a plain folder is not");
                Program.SweepLinkFolderAtStart(junction);
                assert(File.Exists(victim) && Directory.Exists(junction), $"link sweep: a link folder that is a junction is left alone at a scan's start (file there {File.Exists(victim)}, junction there {Directory.Exists(junction)})");
                try
                {
                    Program.SweepLinkFolderOnFirstUse(junction, _ => false, () => 0);
                    assert(File.Exists(victim), "link sweep: and when a run first uses it");
                }
                finally { Program.ForgetLinkFolderForTest(junction); }
            }
            finally { try { Directory.Delete(junction); } catch { } }
        }

        // ---- the stage folder ----

        static void StageSweep(Action<bool, string> assert, string root)
        {
            var stage = Folder(root, "shared");
            string id = NewId();
            // Every name truedat writes into the stage folder.
            var ours = new[] { id + ".flac", NewId() + ".bin", NewId() + ".m4a", "truedat_stereo_" + id + ".wav", "truedat_44k_" + id + ".wav",
                "essentia-" + id + ".json", "essentia-" + id + ".profile.yaml", "essentia-" + id + ".frames.bin", ".truedat-write-probe-" + id };
            // Names another program could give a file, each starting as one of truedat's does.
            var theirs = new[] { "d41d8cd98f00b204e9800998ecf8427e.jpg", "0123456789abcdef0123456789abcdef.txt", id, id + "-backup.zip", id + ".tar.gz", id + ".flac.bak", id + " (1).flac",
                NewId().ToUpperInvariant() + ".flac", "truedat_stereo_" + id + ".mp3", "truedat_44k_" + id + ".wav.bak", "essentia-" + id + ".txt", "essentia-" + id + ".json.bak",
                ".truedat-write-probe-" + id + ".txt", "my-notes.txt" };
            foreach (var n in ours.Concat(theirs)) Old(stage, n);
            Program.SweepStageFolder(stage, "file(s)");
            var left = new HashSet<string>(Directory.GetFiles(stage).Select(path => Path.GetFileName(path)), StringComparer.Ordinal);
            assert(theirs.All(left.Contains), $"stage sweep: an old file whose name only starts as truedat's do stays ({string.Join(", ", theirs.Where(t => !left.Contains(t)))} gone)");
            assert(!ours.Any(left.Contains), $"stage sweep: every name truedat writes there is removed ({string.Join(", ", ours.Where(left.Contains))} left)");
        }
    }
}
