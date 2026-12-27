using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Truedat
{
    /// <summary>
    /// <c>--folder music</c> means the user's Music folder. A launcher that can only pass fixed
    /// arguments (no shell, so no <c>%USERPROFILE%</c>) can then name the folder without knowing
    /// the user's profile path.
    ///
    /// A real folder of that name always wins: the word is only read as the Music folder when it
    /// is not a folder that exists, which is a case that was an error before.
    /// </summary>
    internal static class FolderArgumentSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("--folder: the word 'music' is the user's Music folder");
            string music = @"C:\Media\Music";
            string Special(Environment.SpecialFolder f) => f == Environment.SpecialFolder.MyMusic ? music : "";
            string Resolve(string value, Func<string, bool> exists, out string? note)
                => Program.ResolveFolderArgument(value, exists, Special, out note);

            var got = Resolve("music", _ => false, out var said);
            assert(got == music, $"folder-arg: 'music' is the Music folder ({got})");
            assert(said != null && said.Contains(music) && said.Contains("music"), $"folder-arg: and the run says which folder that turned out to be ({said})");
            assert(Resolve("Music", _ => false, out _) == music && Resolve("MUSIC", _ => false, out _) == music, "folder-arg: whatever the case");
            assert(Resolve("mymusic", _ => false, out _) == music && Resolve("MyMusic", _ => false, out _) == music, "folder-arg: 'MyMusic', the name Windows gives it, is read the same way");

            got = Resolve("music", p => p == "music", out said);
            assert(got == "music" && said == null, $"folder-arg: a folder that really is called music wins, and nothing is said ({got})");

            string real = @"D:\Music";
            got = Resolve(real, _ => true, out said);
            assert(got == real && said == null, "folder-arg: a path is left exactly as typed");
            got = Resolve(real, _ => false, out said);
            assert(got == real && said == null, "folder-arg: a path that does not exist is left for the not-found message, never guessed at");

            got = Program.ResolveFolderArgument("music", _ => false, _ => "", out said);
            assert(got == "music" && said == null, "folder-arg: where Windows reports no Music folder, the word is left as typed");
            got = Resolve("videos", _ => false, out said);
            assert(got == "videos" && said == null, "folder-arg: no other word is given a meaning");

            // ---- --moods library: the catalog beside the library, so the command needs no path of its own
            string drive = "D:" + Path.DirectorySeparatorChar;   // rooted: "D:" alone would be relative to that drive's current folder
            string xml = Path.Combine(drive, "MusicBee", "Library", "iTunes Music Library.xml");
            string beside = Path.Combine(drive, "MusicBee", "Library", Program.MoodsFileName);
            string? M(string? value, Func<string, bool> exists, string? library, out string? note, out string? error)
                => Program.ResolveMoodsArgument(value, exists, library, out note, out error);

            var cat = M("library", _ => false, xml, out var mNote, out var mErr);
            assert(cat == beside && mErr == null, $"moods-arg: 'library' is the catalog beside the library ({cat}; {mErr})");
            assert(mNote != null && mNote.Contains(beside), $"moods-arg: and the run says which file that is ({mNote})");
            assert(M("LIBRARY", _ => false, xml, out _, out _) == beside, "moods-arg: whatever the case");

            cat = M("library", p => p == "library", xml, out mNote, out mErr);
            assert(cat == "library" && mNote == null && mErr == null, "moods-arg: a file that really is called library wins");

            string typed = Path.Combine("D:", "x", "mbxmoods.json");
            cat = M(typed, _ => false, xml, out mNote, out mErr);
            assert(cat == typed && mNote == null && mErr == null, "moods-arg: a path is left exactly as typed, existing or not");
            cat = M(null, _ => false, xml, out mNote, out mErr);
            assert(cat == null && mNote == null && mErr == null, "moods-arg: no --moods stays no --moods; nothing is assumed");

            cat = M("library", _ => false, null, out mNote, out mErr);
            assert(mErr != null && mErr.Contains("library"), $"moods-arg: with no library found the word is an error, never a new file called library ({cat}; {mErr})");

            // The Hub passes one --folder per selection, including drive roots and shares.
            var videos = @"C:\Media\Videos\";
            var batch = Program.ResolveScanFolders(new[] { "music", videos, "MyMusic" },
                p => p == music || p == videos, Special, _ => { }, out _, out var missing);
            assert(missing == null && batch.SequenceEqual(new[] { music, videos }),
                "folder-arg: aliases resolve independently and overlapping selections walk once");

            var shares = new[] { @"\\server\music\.38 Special\", @"\\server\music\2 Cellos\",
                @"\\server\music\2 Live Crew\", @"\\server\music\2NE1\",
                @"\\server\music\3 Doors Down\", @"\\server\music\3OH!3\" };
            batch = Program.ResolveScanFolders(shares, _ => true, Special, _ => { }, out _, out missing);
            assert(missing == null && batch.SequenceEqual(shares),
                "folder-arg: all six network folders are kept without walking the whole share");

            batch = Program.ResolveScanFolders(new[] { @"D:\Music\Jazz", real, @"d:/music/", @"D:\Music\Live",
                @"D:\Music2", @"E:\Music", @"E:\" }, _ => true, Special, _ => { }, out var selected, out missing);
            assert(missing == null && batch.SequenceEqual(new[] { @"D:\Music\Jazz", real, @"D:\Music\Live", @"D:\Music2", @"E:\Music", @"E:\" }),
                "folder-arg: keep each selection once, including a drive root and a sibling with a similar name");
            assert(selected.Contains(global::Truedat.Store.CanonicalPath.Root(@"d:\music\live\"))
                && !selected.Contains(global::Truedat.Store.CanonicalPath.Root(@"D:\Music\Other")),
                "folder-arg: a nested selection is known as selected in any spelling, so its parent's walk leaves it to its own");

            batch = Program.ResolveScanFolders(new[] { real, @"D:\Music\Offline" }, p => p == real,
                Special, _ => { }, out _, out missing);
            assert(batch.Count == 0 && missing == @"D:\Music\Offline",
                "folder-arg: a missing selection refuses the whole batch before any walk, even under a selected parent");
            assert(Program.TryValidateArgValues(new[] { "--folder", real, "/folder", videos, "-folder", "music" }, 0, out _)
                && !Program.TryValidateArgValues(new[] { "--folder", real, "--folder" }, 0, out _),
                "folder-arg: each --folder, /folder or -folder takes its own argument");

            // What the walk passes over, from an entry's attributes and name alone.
            const FileAttributes dir = FileAttributes.Directory;
            const FileAttributes hs = FileAttributes.Hidden | FileAttributes.System;
            assert(Program.PassOverReason("System Volume Information", dir | hs, true) == "system folder"
                && Program.PassOverReason("$RECYCLE.BIN", dir | hs, true) == "system folder"
                && Program.PassOverReason("My Music", dir | hs | FileAttributes.ReparsePoint, true) == "system folder",
                "folder-walk: a system folder is passed over, link or not, the one at every drive root included");
            assert(Program.PassOverReason(".cache", dir | FileAttributes.Hidden, true) == "hidden folder"
                && Program.PassOverReason("desktop.ini", hs | FileAttributes.Archive, false) == "system file"
                && Program.PassOverReason("old.mp3", FileAttributes.Hidden | FileAttributes.Archive, false) == "hidden file",
                "folder-walk: so is anything hidden, folder or file");
            assert(Program.PassOverReason("._track.mp3", FileAttributes.Archive, false) == "macOS resource file"
                && Program.PassOverReason("._Live", dir, true) == null,
                "folder-walk: a macOS resource file carries its track's extension and holds no audio; a folder of that name is a folder");
            assert(Program.PassOverReason("Jazz", dir, true) == null
                && Program.PassOverReason("Linked", dir | FileAttributes.ReparsePoint, true) == null
                && Program.PassOverReason("track.mp3", FileAttributes.Archive | FileAttributes.ReadOnly, false) == null,
                "folder-walk: an ordinary folder, an ordinary link and a read-only track are taken");

            TestWalk(assert);

            // A selection that is not there: out of reach when its drive or share does not answer, refused when it does.
            var gone = new DirectoryNotFoundException("gone");
            assert(Program.AbsentKind(@"D:\Music\Offline", _ => false, gone) == Failure.Kind.SourceUnreachable,
                "folder-arg: a folder on a drive or share that does not answer is out of reach");
            assert(Program.AbsentKind(@"D:\Music\Typo", _ => true, gone) == Failure.Kind.Refused
                && Program.AbsentKind(@"D:\Music\Typo", _ => true, new FileNotFoundException("gone")) == Failure.Kind.Refused
                && Program.AbsentKind(@"D:\Music\a-file.mp3", _ => true, null) == Failure.Kind.Refused,
                "folder-arg: a folder that is not there, on a drive that answers, is refused");
            assert(Program.AbsentKind(@"D:\Music\Locked", _ => true, new UnauthorizedAccessException("denied")) == Failure.Kind.SourceUnreachable
                && Program.AbsentKind(@"\\server\music\x", _ => true, new IOException("the network name cannot be found")) == Failure.Kind.SourceUnreachable,
                "folder-arg: a folder that is there and cannot be read is out of reach, never called missing");
            var unreachable = Program.MissingFolderSentence(@"D:\Music\Offline", Failure.Kind.SourceUnreachable, "The device is not ready");
            assert(unreachable == @"Error: Could not reach folder D:\Music\Offline. The device is not ready. Nothing was scanned.",
                $"folder-arg: out of reach is said with the folder and the reason ({unreachable})");
            var notThere = Program.MissingFolderSentence(@"D:\Music\Typo", Failure.Kind.Refused, null);
            assert(notThere == @"Error: Folder not found: D:\Music\Typo. Nothing was scanned.", $"folder-arg: not there is said plainly ({notThere})");
            TestMissingFolderRuns(assert);

            // The real thing, on whatever machine runs this: Windows either has a Music folder or reports none.
            string here = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            got = Program.ResolveFolderArgument("music", _ => false, Environment.GetFolderPath, out _);
            assert(got == (string.IsNullOrEmpty(here) ? "music" : here), $"folder-arg: on this machine it reads what Windows reports ({got})");
        }

        /// <summary>Through the command line: a selection that is not there ends the run before anything is read or written.</summary>
        static void TestMissingFolderRuns(Action<bool, string> assert)
        {
            var root = Path.Combine(SelfTestTemp.Root, "folder-missing-" + Guid.NewGuid().ToString("N"));
            try
            {
                var lib = Directory.CreateDirectory(Path.Combine(root, "lib")).FullName;
                var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
                File.WriteAllBytes(Path.Combine(music, "a.mp3"), new byte[] { 1, 2, 3 });
                var catalog = Path.Combine(lib, Program.MoodsFileName);
                File.WriteAllText(catalog, "{\"tracks\":{}}");
                string before = File.ReadAllText(catalog);
                string exe = ExecutableHost.CurrentExecutablePath;
                string Q(string v) => "\"" + v + "\"";
                string Run(string folders, out int exit)
                {
                    SmfmCaptureSelfTest.Child(exe, lib, "--no-config --no-store --moods " + Q(catalog) + " " + folders, out exit, out var err);
                    return err;
                }
                string Left() => string.Join(",", Directory.GetFiles(lib).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));

                var typo = Path.Combine(root, "nope");
                var said = Run("--folder " + Q(music) + " --folder " + Q(typo), out int code);
                assert(code == 2 && said.Contains("Folder not found: " + typo) && !said.Contains("Walking folder"),
                    $"folder-arg: a run with a folder that is not there is refused before any walk (exit {code}: {said.Trim()})");
                assert(File.ReadAllText(catalog) == before && Left() == Program.MoodsFileName,
                    $"folder-arg: and it leaves the library as it was ({Left()})");

                var offline = Enumerable.Range('A', 26).Select(i => (char)i + @":\")
                    .FirstOrDefault(r => !Environment.GetLogicalDrives().Contains(r, StringComparer.OrdinalIgnoreCase));
                if (offline == null) { Console.WriteLine("  NOT RUN  folder-arg: a folder on a drive that is not there (every drive letter is in use)"); return; }
                said = Run("--folder " + Q(music) + " --folder " + Q(offline + "Music"), out code);
                assert(code == 3 && said.Contains("Could not reach folder " + offline + "Music") && !said.Contains("Walking folder"),
                    $"folder-arg: a run with a folder on a drive that does not answer ends as source unreachable (exit {code}: {said.Trim()})");
                assert(File.ReadAllText(catalog) == before && Left() == Program.MoodsFileName,
                    $"folder-arg: and it too leaves the library as it was ({Left()})");
            }
            catch (Exception ex) { assert(false, "folder-arg: the missing-folder runs threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        /// <summary>A real walk over a tree that holds a hidden folder, a system file, a hidden track, a macOS resource
        /// file, a nested selection and a folder this user may not list.</summary>
        static void TestWalk(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "walk-" + Guid.NewGuid().ToString("N"));
            string? locked = null;
            FileSystemAccessRule? deny = null;
            try
            {
                string Dir(string rel) => Directory.CreateDirectory(Path.Combine(root, rel)).FullName;
                string Touch(string rel, FileAttributes add = 0)
                {
                    var p = Path.Combine(root, rel);
                    File.WriteAllText(p, "");
                    if (add != 0) File.SetAttributes(p, File.GetAttributes(p) | add);
                    return p;
                }
                var music = Dir("Music");
                var jazz = Dir(@"Music\Jazz");
                Dir(@"Music\Rock");
                var cache = Dir(@"Music\.cache");
                new DirectoryInfo(cache).Attributes |= FileAttributes.Hidden;
                Touch(@"Music\.cache\inside.mp3");
                var song = Touch(@"Music\Rock\song.mp3");
                var tune = Touch(@"Music\Jazz\tune.flac");
                var fork = Touch(@"Music\Rock\._song.mp3");
                var hidden = Touch(@"Music\Rock\old.mp3", FileAttributes.Hidden);
                var ini = Touch(@"Music\desktop.ini", FileAttributes.Hidden | FileAttributes.System);
                locked = Dir(@"Music\Locked");
                Touch(@"Music\Locked\x.mp3");
                var me = WindowsIdentity.GetCurrent().User!;
                deny = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);
                var acl = new DirectoryInfo(locked).GetAccessControl();
                acl.AddAccessRule(deny);
                new DirectoryInfo(locked).SetAccessControl(acl);

                var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { global::Truedat.Store.CanonicalPath.Root(music), global::Truedat.Store.CanonicalPath.Root(jazz) };
                var passed = new List<(string Path, bool Folder, string Reason)>();
                var taken = Program.WalkScanFolder(music, selected, (p, f, r) => passed.Add((p, f, r)), _ => true).ToList();
                assert(taken.Count == 1 && taken[0] == song,
                    $"folder-walk: only the ordinary track is taken; the nested selection is left to its own walk ({string.Join(" | ", taken)})");
                bool Has(string p, bool f, string r) => passed.Exists(x => x.Path == p && x.Folder == f && x.Reason.StartsWith(r, StringComparison.Ordinal));
                assert(Has(cache, true, "hidden folder") && Has(fork, false, "macOS resource file") && Has(hidden, false, "hidden file") && Has(ini, false, "system file"),
                    $"folder-walk: each item passed over is named with its reason ({string.Join(" | ", passed.Select(x => x.Reason + ": " + x.Path))})");
                assert(Has(locked, true, "folder could not be read"),
                    "folder-walk: a folder that refuses listing is named and passed over, and the walk goes on");
                assert(passed.Count == 5 && !passed.Exists(x => x.Path.EndsWith("inside.mp3", StringComparison.Ordinal) || x.Path == jazz),
                    $"folder-walk: nothing inside a passed-over folder is listed, and a selection is never called passed over ({passed.Count})");
                assert(Program.WalkScanFolder(jazz, selected, (_, _, _) => { }, _ => true).SequenceEqual(new[] { tune }),
                    "folder-walk: the nested selection's own walk takes its track");

                bool Throws(Func<string, bool> answers, string folder)
                {
                    try { Program.WalkScanFolder(folder, selected, (_, _, _) => { }, answers).ToList(); return false; }
                    catch (UnauthorizedAccessException) { return true; }
                }
                assert(Throws(_ => false, music), "folder-walk: once the drive or share stops answering, a folder that cannot be read ends the walk");
                assert(Throws(_ => true, locked), "folder-walk: a selected folder that cannot be read is never passed over");
            }
            catch (Exception ex) { assert(false, "folder-walk: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                if (locked != null && deny != null)
                {
                    try { var acl = new DirectoryInfo(locked).GetAccessControl(); acl.RemoveAccessRule(deny); new DirectoryInfo(locked).SetAccessControl(acl); } catch { }
                }
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
