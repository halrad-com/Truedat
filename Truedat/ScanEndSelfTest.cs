using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>How a scan ends and what it leaves behind: a track the scan stopped on is not a failed track, a link that leads
    /// back up is walked once, and the fixup after a scan works on the same library under the same settings.</summary>
    internal static class ScanEndSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Scan end: a stopped track is not a failure, a looping link is not followed, a rename keeps its entry");
            Guard(assert, "verdict", Verdict);
            Guard(assert, "loop", Loop);
            Guard(assert, "rename", Rename);
            Guard(assert, "fixup", Fixup);
            Guard(assert, "settings", Settings);
            Guard(assert, "seeding", Seeding);
        }

        static void Seeding(Action<bool, string> assert)
        {
            foreach (bool empty in new[] { true, false })
            {
                var root = Path.Combine(SelfTestTemp.Root, "seeding-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path.Combine(root, "music"));
                try
                {
                    // A track with no folder gives a store no library root, so a store cannot be seeded from this catalog.
                    File.WriteAllText(Path.Combine(root, "mbxmoods.json"), empty ? "{\"trackCount\":0,\"tracks\":{}}"
                        : "{\"trackCount\":1,\"tracks\":{\"a.wav\":{\"bpm\":100,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"2026-05-01T00:00:00Z\"}}}");
                    // A file that is not audio: it fails, and a failure is something a store in use would record.
                    if (!empty) File.WriteAllText(Path.Combine(root, "music", "b.wav"), "not audio");
                    var log = ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, root, "--no-config --folder music --moods mbxmoods.json --store truedat.db --no-edges", out int exit);
                    bool made = File.Exists(Path.Combine(root, "truedat.db"));
                    if (empty) assert(exit == 0 && !log.Contains("seeding did not complete") && log.Contains("this scan creates"), $"scan end: a new store over a catalog that lists nothing starts empty (exit {exit}) {(exit == 0 ? "" : log)}");
                    else assert(exit == 6 && !made && log.Contains("runs without a store"), $"scan end: a store that cannot be seeded leaves a scan that runs without one, as it says (exit {exit}, store made {made}) {(exit == 6 ? "" : log)}");
                }
                finally { try { Directory.Delete(root, true); } catch { } }
            }
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>> test)
        {
            try { test(assert); }
            catch (Exception ex) { assert(false, $"scan end ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static void Verdict(Action<bool, string> assert)
        {
            const string path = @"X:\Music\a.flac";
            var probed = new List<string>();
            (bool, string) Up(string root) { probed.Add(root); return (true, ""); }
            assert(Program.JudgeFailure(false, path, Up, out _) == Program.TrackFailure.Failed && probed.SequenceEqual(new[] { @"X:\" }),
                $"scan end: a track that fails while its drive answers is a failure (probed {string.Join(",", probed)})");
            assert(Program.JudgeFailure(true, path, Up, out _) == Program.TrackFailure.Stopped, "scan end: a track cut short by a stop is not a failure");
            assert(Program.JudgeFailure(false, path, _ => (false, "device not ready"), out var why) == Program.TrackFailure.SourceLost && why == "device not ready",
                $"scan end: a track that fails once its drive has gone is not a failure ({why})");
        }

        static void Loop(Action<bool, string> assert)
        {
            var root = Path.Combine(SelfTestTemp.Root, "loop-" + Guid.NewGuid().ToString("N"));
            var music = Path.Combine(root, "music"); var album = Path.Combine(music, "album"); var elsewhere = Path.Combine(root, "elsewhere");
            Directory.CreateDirectory(album); Directory.CreateDirectory(elsewhere);
            var song = Path.Combine(album, "a.mp3"); File.WriteAllText(song, "x");
            File.WriteAllText(Path.Combine(elsewhere, "b.mp3"), "x");
            var back = Path.Combine(album, "back"); var side = Path.Combine(music, "side");
            try
            {
                Link(back, music); Link(side, elsewhere);
                assert(File.Exists(Path.Combine(back, "album", "a.mp3")) && File.Exists(Path.Combine(side, "b.mp3")), "scan end: (fixture) both links work");
                var passed = new List<(string Path, string Reason)>();
                var taken = Program.WalkScanFolder(music, new HashSet<string>(StringComparer.OrdinalIgnoreCase), (p, _, r) => passed.Add((p, r)), _ => true).ToList();
                assert(taken.Count == 2 && taken.Contains(song) && taken.Contains(Path.Combine(side, "b.mp3")),
                    $"scan end: a link back to a folder above it is not followed, and a link to another folder is ({taken.Count} files)");
                assert(passed.Count == 1 && passed[0].Path == back && passed[0].Reason.Contains("link"), $"scan end: the link that was not followed is named ({string.Join(" | ", passed.Select(p => p.Reason))})");
            }
            finally
            {
                foreach (var l in new[] { back, side }) try { Directory.Delete(l); } catch { }   // the links, before what they point at
                try { Directory.Delete(root, true); } catch { }
            }
        }

        static void Link(string link, string target)
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            p.WaitForExit();
        }

        static void Rename(Action<bool, string> assert)
        {
            const string root = @"D:\Music", one = root + "\\caf\u00e9.wav", two = root + "\\cafe\u0301.wav", moved = root + "\\b.wav";
            var dir = Path.Combine(SelfTestTemp.Root, "rename-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var store = Path.Combine(dir, "truedat.db");
                void Put(string path, params string[] gone)
                {
                    var d = new Dictionary<string, TrackEntry>(PathComparer.Instance)
                    {
                        [path] = new TrackEntry { AudioStreamSha256 = new string('a', 64), LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), Features = new TrackFeatures { Title = "T", Bpm = 100 } },
                    };
                    global::Truedat.Store.ImportCommand.ExecuteEntries(store, d, root, "primary", true, "essentia", "output-x64.5", "scan", null, null, retirePaths: gone);
                }
                string Present()
                {
                    using var os = global::Truedat.Store.OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o"));
                    return os.Db.ExecScalar("SELECT group_concat(display_path, '|') FROM track_location WHERE state = 'present';") ?? "";
                }
                Put(one);
                Put(two, one);
                assert(Present() == two, $"scan end: a file renamed to another spelling of the same name keeps its entry ({Present().Length} characters)");
                Put(moved, two);
                assert(Present() == moved, $"scan end: a file that moved leaves its old path ({Present()})");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void Fixup(Action<bool, string> assert)
        {
            assert(Program.DecidePostScanFixup(0, @"C:\lib\lib.xml", finished: false) == Program.PostScanFixup.SkipUnfinished,
                "scan end: no fixup after a scan that was stopped, lost its music or could not save");
            var plain = Program.PostScanFixupArguments(@"C:\my lib\lib.xml", @"C:\lib\m.json", null, false, false, false, false, 1);
            assert(plain.SequenceEqual(new[] { "--fixup", @"C:\my lib\lib.xml", "--moods", @"C:\lib\m.json", "--keep-backups", "1" }),
                "scan end: the fixup names the library and catalog in separate arguments");
            var all = Program.PostScanFixupArguments("x", "m", @"C:\s\t.db", false, true, true, true, 3);
            assert(all.SequenceEqual(new[] { "--no-config", "--fixup", "x", "--moods", "m", "--store", @"C:\s\t.db", "--no-publish", "--file-md5", "--keep-backups", "3" }),
                "scan end: the fixup uses the scan's store and settings");
            var none = Program.PostScanFixupArguments("x", "m", null, true, false, false, false, 1);
            assert(none.Contains("--no-store") && !none.Contains("--store"), "scan end: a scan told to use no store has a fixup that uses none");
            assert(Program.ExitAfterFixup(0, 3) == 3 && Program.ExitAfterFixup(6, 0) == 6 && Program.ExitAfterFixup(6, 3) == 6, "scan end: the scan's own failure stays the exit code");
        }

        static void Settings(Action<bool, string> assert)
        {
            assert(Program.ConfigForbidsNewStore(configStoreOff: true, storeNamed: false) && !Program.ConfigForbidsNewStore(true, true) && !Program.ConfigForbidsNewStore(false, false),
                "scan end: --store on the command line makes a store even where the config says store false");
            var max = TruedatConfig.Find("max-duration")!;
            assert(!TruedatConfig.TryParseRaw(max, "0", out _, out _) && TruedatConfig.TryParseRaw(max, "1", out _, out _), "scan end: --config refuses a max-duration that every run would refuse");
            var lyrics = TruedatConfig.Find("lyrics-files")!;
            assert(!TruedatConfig.TryParseRaw(lyrics, "l*rc", out _, out _) && TruedatConfig.TryParseRaw(lyrics, "lrc,txt", out _, out _), "scan end: --config refuses a lyrics-files value that every run would refuse");
        }
    }
}
