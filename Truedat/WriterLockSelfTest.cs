using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Truedat
{
    /// <summary>One writer of a library at a time: what the lock is, what the second one is told, and what it does NOT do (write
    /// anything, or release a lock it does not hold). The last tests drive the real command line: every writing command is started
    /// against a library a scan is holding, and a scan against one another command is holding.</summary>
    internal static class WriterLockSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Writer lock self-test (one writer of a library at a time)");
            TestNaming(assert);
            TestMessage(assert);
            TestTakeAndRelease(assert);
            TestSecondScanRefused(assert);
        }

        static string NewDir()
        {
            var d = Path.Combine(SelfTestTemp.Root, "writerlock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        static void TestNaming(Action<bool, string> assert)
        {
            var plain = WriterLock.PathFor(@"C:\lib\mbxmoods.json");
            assert(plain == @"C:\lib\mbxmoods.json.writer.lock",
                "writer lock: it sits beside the catalog it locks (" + plain + ")");
            var shard = WriterLock.PathFor(@"C:\lib\mbxmoods.BOXA.json");
            assert(shard == @"C:\lib\mbxmoods.BOXA.json.writer.lock",
                "writer lock: another machine's --chunk shard writes its own catalog, so it has its own lock (" + shard + ")");
            assert(WriterLock.PathFor(@"C:\lib\mbxmoods.json") != WriterLock.PathFor(@"C:\other\mbxmoods.json"),
                "writer lock: two libraries scan at the same time");
            assert(!WorkFolder.IsWorkingFile("mbxmoods.json.writer.lock", "mbxmoods.json", "mbxmoods.mbxs", "mbxedges.v1.json", "truedat.db")
                   && Program.ClassifySideFile("mbxmoods.json.writer.lock", "mbxmoods.json", "mbxmoods.mbxs", "mbxedges.v1.json", "truedat.db") == Program.SideFile.None,
                "writer lock: it is a runtime artifact, not one of the library's files — no archive carries it, and --clear and --reset do not see it");
        }

        static void TestMessage(Action<bool, string> assert)
        {
            var holder = new WriterLock.Holder { Doing = "--fixup", Pid = 4242, StartedUtc = "2026-12-12T19:30:00.0000000Z", Truedat = "1.0.0.0-vX" };
            var msg = WriterLock.BusyMessage(@"C:\lib\mbxmoods.json", holder);
            assert(msg.Contains("--fixup, process 4242"), "writer lock: the refusal names what is already running, and its process (" + msg.Replace("\n", " | ") + ")");
            assert(msg.Contains("started " + new DateTime(2026, 12, 12, 19, 30, 0, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")), "writer lock: and when it started, in this machine's time");
            assert(msg.Contains(@"C:\lib\mbxmoods.json"), "writer lock: and which library");
            assert(msg.IndexOf("truedat --help", StringComparison.OrdinalIgnoreCase) < 0 && msg.Split('\n').Length <= 4,
                "writer lock: a headline and what to do about it, nothing more (" + msg.Split('\n').Length + " lines)");

            var unknown = WriterLock.BusyMessage(@"C:\lib\mbxmoods.json", null);
            assert(unknown.Contains(@"C:\lib\mbxmoods.json") && unknown.Length > 0,
                "writer lock: a lock whose holder cannot be read still refuses, and says so");
        }

        static void TestTakeAndRelease(Action<bool, string> assert)
        {
            var dir = NewDir();
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var lockPath = WriterLock.PathFor(catalog);

            var first = WriterLock.TryTake(catalog, "a scan", "2026-12-12T19:30:00.0000000Z", out var o1, out var h1, out var why1);
            assert(first != null && o1 == WriterLock.Outcome.Held && why1 == null, $"writer lock: the first scan takes it ({o1}, {why1})");
            assert(File.Exists(lockPath), "writer lock: the file is there while it is held");
            var self = WriterLock.ReadHolder(lockPath);
            assert(self != null && self!.Pid == System.Diagnostics.Process.GetCurrentProcess().Id && self.StartedUtc == "2026-12-12T19:30:00.0000000Z",
                "writer lock: it records who holds it and since when, and stays readable while held");

            var second = WriterLock.TryTake(catalog, "a scan", "2026-12-12T19:40:00.0000000Z", out var o2, out var h2, out _);
            assert(second == null && o2 == WriterLock.Outcome.Busy, $"writer lock: a second scan of the same catalog does not get it ({o2})");
            assert(h2 != null && h2!.Pid == System.Diagnostics.Process.GetCurrentProcess().Id,
                "writer lock: and is told who has it");
            assert(WriterLock.ReadHolder(lockPath)!.StartedUtc == "2026-12-12T19:30:00.0000000Z",
                "writer lock: the refused scan writes nothing — the holder's own record is untouched");

            // A shard of the same library writes another catalog: its own lock, taken at the same time.
            var shardCatalog = Path.Combine(dir, "mbxmoods.BOXA.json");
            var shard = WriterLock.TryTake(shardCatalog, "a scan", "2026-12-12T19:41:00.0000000Z", out var o3, out _, out _);
            assert(shard != null && o3 == WriterLock.Outcome.Held, $"writer lock: another machine's --chunk shard scans beside it ({o3})");
            shard?.Dispose();

            first!.Dispose();
            assert(!File.Exists(lockPath), "writer lock: releasing it removes the file");
            var third = WriterLock.TryTake(catalog, "a scan", "x", out var o4, out _, out _);
            assert(third != null && o4 == WriterLock.Outcome.Held, $"writer lock: the next scan takes it ({o4})");
            third!.Dispose();

            // What a run that died leaves: the content, with no handle. The OS released the lock, so there is nothing to clean up.
            File.WriteAllText(lockPath, WriterLock.Content("a scan", 999999, "2026-01-01T00:00:00.0000000Z", "an older build"));
            var after = WriterLock.TryTake(catalog, "a scan", "2026-12-12T20:00:00.0000000Z", out var o5, out _, out _);
            assert(after != null && o5 == WriterLock.Outcome.Held,
                $"writer lock: a lock file a dead run left behind is not a lock — the handle was the lock ({o5})");
            assert(WriterLock.ReadHolder(lockPath)!.Pid == System.Diagnostics.Process.GetCurrentProcess().Id,
                "writer lock: and the stale content is replaced by this run's");
            after!.Dispose();

            // Releasing must never remove a lock this run does not hold.
            var held = WriterLock.TryTake(catalog, "a scan", "a", out _, out _, out _);
            var refused = WriterLock.TryTake(catalog, "a scan", "b", out _, out _, out _);
            refused?.Dispose();
            assert(File.Exists(lockPath), "writer lock: a refused scan's cleanup does not remove the holder's lock");
            held!.Dispose();

            // A path that cannot hold a lock is a note, never a refusal: the scan is the work.
            var bad = WriterLock.TryTake(Path.Combine(dir, "nope", "deeper", "mbxmoods.json"), "a scan", "c", out var o6, out _, out var why6);
            assert(bad == null && o6 == WriterLock.Outcome.Unavailable && !string.IsNullOrEmpty(why6),
                $"writer lock: where one cannot be taken the scan goes on, with a note ({o6}, {why6})");
        }

        // ---- the real command line: a second scan while the first is running

        static string Q(string s) => "\"" + s + "\"";

        static void TestSecondScanRefused(Action<bool, string> assert)
        {
            var exe = typeof(Program).Assembly.Location;
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            {
                Console.WriteLine("  NOT RUN  a second scan through the real command line: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }

            var root = NewDir();
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "second scan: " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var lib = Path.Combine(root, "Library");
                var music = Path.Combine(root, "music");
                Directory.CreateDirectory(lib); Directory.CreateDirectory(music); Directory.CreateDirectory(Path.Combine(root, "stage"));
                var hz = new[] { 220.0, 330.0, 440.0, 550.0 };
                var secs = new[] { 150, 140, 130, 120 };
                var sb = new System.Text.StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n");
                for (int i = 0; i < hz.Length; i++)
                {
                    var f = Path.Combine(music, "t" + i + ".wav");
                    Tone(f, hz[i], secs[i]);
                    sb.Append("\t\t<key>").Append(i + 1).Append("</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>").Append(i + 1).Append("</integer>\n")
                      .Append("\t\t\t<key>Name</key><string>t").Append(i).Append("</string>\n")
                      .Append("\t\t\t<key>Artist</key><string>Fixture</string>\n\t\t\t<key>Total Time</key><integer>").Append(secs[i] * 1000).Append("</integer>\n")
                      .Append("\t\t\t<key>Location</key><string>").Append(new Uri(f).AbsoluteUri).Append("</string>\n\t\t</dict>\n");
                }
                sb.Append("\t</dict>\n</dict>\n</plist>\n");
                var xml = Path.Combine(lib, "iTunes Music Library.xml");
                File.WriteAllText(xml, sb.ToString());
                File.WriteAllText(Path.Combine(lib, "mbxmoods.json"), "{\"trackCount\":0,\"tracks\":{}}");   // scanned before: there is a catalog to change

                var progress = Path.Combine(root, "progress.json");
                var control = Path.Combine(root, "control");
                var common = " --store " + Q(Path.Combine(lib, "truedat.db")) + " --no-edges --stage-dir " + Q(Path.Combine(root, "stage")) + " -p 1";
                var start = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exe, WorkingDirectory = lib, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                    Arguments = "--no-config " + Q(xml) + common + " --progress " + Q(progress) + " --control " + Q(control),
                };
                using var first = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("could not start the first scan");
                first.StandardInput.Close();
                var outT = first.StandardOutput.ReadToEndAsync(); var errT = first.StandardError.ReadToEndAsync();
                try
                {
                    // Wait until it is really scanning (its progress file says so), so the second one meets a live lock.
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    long done = -1;
                    while (waited.Elapsed < TimeSpan.FromSeconds(90) && !first.HasExited)
                    {
                        if (File.Exists(progress))
                        {
                            try { done = JsonDocument.Parse(File.ReadAllText(progress)).RootElement.GetProperty("done").GetInt64(); }
                            catch (Exception) { }
                        }
                        if (done >= 1) break;
                        Thread.Sleep(200);
                    }
                    Check(done >= 1 && !first.HasExited, $"the first scan is running (done {done}, exited {first.HasExited})");
                    // Paused, so it cannot finish under the test and nothing it writes can be taken for the second scan's.
                    File.WriteAllText(control, "pause");
                    string? state = null;
                    for (waited.Restart(); waited.Elapsed < TimeSpan.FromSeconds(60) && state != "paused" && !first.HasExited; Thread.Sleep(200))
                        try { state = JsonDocument.Parse(File.ReadAllText(progress)).RootElement.GetProperty("state").GetString(); } catch (Exception) { }
                    Check(state == "paused", $"and is held paused for the test ({state})");

                    var lockPath = WriterLock.PathFor(Path.Combine(lib, "mbxmoods.json"));
                    var holder = WriterLock.ReadHolder(lockPath);
                    Check(holder != null && holder!.Pid == first.Id, $"it holds the lock beside its catalog (pid {holder?.Pid}, scan {first.Id})");
                    Check(File.Exists(Path.Combine(lib, "store-result.json")), "and its run record is there to be overwritten");

                    var list = Path.Combine(root, "list.txt");
                    File.WriteAllText(list, Path.Combine(music, "t3.wav"));
                    string moodsArg = " --moods " + Q(Path.Combine(lib, "mbxmoods.json"));
                    string catalog = Path.Combine(lib, "mbxmoods.json"), store = Path.Combine(lib, "truedat.db");
                    string named = " --moods " + Q(catalog) + " --store " + Q(store), elsewhere = Path.Combine(root, "elsewhere.json");
                    File.WriteAllText(Path.Combine(lib, "a.json"), "{}");
                    foreach (var (name, args) in new[]
                    {
                        ("a library scan", Q(xml) + common),
                        ("--clear", Q(xml) + " --clear --imeanit" + common),
                        ("--file-list", "--file-list " + Q(list) + moodsArg + common),
                        ("--analyze-file", "--analyze-file " + Q(Path.Combine(music, "t3.wav")) + moodsArg + common),
                        // two catalogs, one store
                        ("--analyze-file into another catalog with the same store", "--analyze-file " + Q(Path.Combine(music, "t3.wav")) + " --moods " + Q(elsewhere) + common),
                        ("--fixup", Q(xml) + " --fixup --store " + Q(store)),
                        ("--fixup --remap", "--fixup --remap " + Q(music + "=" + root) + named),
                        ("--migrate", Q(xml) + " --migrate --store " + Q(store)),
                        ("--verify --backfill", "--verify --backfill" + named),
                        ("--strip-smfm", "--strip-smfm" + named),
                        ("--prune-entry", "--prune-entry " + Q(Path.Combine(music, "t0.wav")) + named),
                        ("--prune-excluded", "--prune-excluded" + named),
                        ("--merge-moods", "--merge-moods --merge-source " + Q(catalog) + " --merge-source " + Q(Path.Combine(lib, "a.json")) + " --merge-output " + Q(catalog) + " --store " + Q(store)),
                        ("--restore", "--restore " + Q(Path.Combine(lib, "a.json")) + named),
                        ("--adopt-store", "--adopt-store " + Q(elsewhere) + named),
                        ("--compact", "--compact" + named),
                        ("--prettify", "--prettify" + named),
                        ("--review-ignore", "--review-ignore " + Q(Path.Combine(music, "t0.wav")) + named),
                        ("--review-corrupt", "--review-corrupt " + Q(Path.Combine(music, "t0.wav")) + named),
                        ("--review-removed", "--review-removed " + Q(Path.Combine(music, "gone.wav")) + named),
                        ("--resolve-conflicts", "--resolve-conflicts --review-unignore " + Q(Path.Combine(music, "t0.wav")) + named),
                        ("--store-import", "--store-import" + named),
                        ("--store-export", "--store-export " + Q(elsewhere) + " --store " + Q(store)),
                        ("--store-vacuum", "--store-vacuum --store " + Q(store)),
                        ("--edges-export", "--edges-export" + named),
                        ("--edge-arrays-drop", "--edge-arrays-drop" + named),
                    })
                    {
                        var before = Contents(lib);
                        var said = RunChild(exe, lib, "--no-config " + args, out int exit);
                        var tail = said.Trim(); if (tail.Length > 300) tail = tail.Substring(tail.Length - 300);
                        Check(exit == WriterLock.BusyExit && said.Contains("a scan, process " + first.Id),
                            $"{name} is refused with exit {WriterLock.BusyExit} and names the running scan (exit {exit})" + (exit == WriterLock.BusyExit ? "" : ": " + tail));
                        var after = Contents(lib);
                        Check(before == after, $"{name}: refused, it changes no file beside the catalog" + (before == after ? "" : "\n--- before\n" + before + "\n--- after\n" + after));
                    }
                    Check(!File.Exists(elsewhere), "and nothing was written elsewhere either");

                    // A read-only verb is not refused while a scan runs.
                    RunChild(exe, lib, "--no-config --paths", out int pathsExit);
                    Check(pathsExit == 0, $"a read-only verb is not refused while a scan runs (--paths exited {pathsExit})");
                }
                finally
                {
                    File.WriteAllText(control, "stop");
                    if (!first.WaitForExit(120000)) { try { first.Kill(); } catch { } }
                }
                var firstLog = outT.GetAwaiter().GetResult() + errT.GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(root, "first.log"), firstLog);
                Check(!File.Exists(WriterLock.PathFor(Path.Combine(lib, "mbxmoods.json"))),
                    "the lock is gone once the scan has ended");
                Check(!Directory.GetFiles(lib, "*" + WriterLock.Suffix).Any(), "and so is the store's");

                // The other way round: a scan meets another writer.
                using (WriterLock.TryTake(Path.Combine(lib, "mbxmoods.json"), "--fixup", DateTime.UtcNow.ToString("o"), out _, out _, out _))
                {
                    var said = RunChild(exe, lib, "--no-config " + Q(xml) + common, out int exit);
                    Check(exit == WriterLock.BusyExit && said.Contains("--fixup, process " + System.Diagnostics.Process.GetCurrentProcess().Id),
                        $"a scan is refused while --fixup is running, and is told so (exit {exit})");
                }

                // A scan asked to run --fixup after itself starts it as another process, which needs the library the scan was holding.
                var chained = RunChild(exe, lib, "--no-config " + Q(xml) + common + " --fixup-after-scan", out int chainedExit);
                File.WriteAllText(Path.Combine(root, "chained.log"), chained);
                Check(chained.Contains("Post-scan fixup") && !chained.Contains("already working on this library") && chainedExit == 0,
                    $"--fixup-after-scan is not refused by its own scan (exit {chainedExit})");
            }
            finally
            {
                if (!keep) { try { Directory.Delete(root, true); } catch { } }
            }
        }

        /// <summary>Every file in the folder with its bytes' hash. SQLite's shared-memory file is left out: any open of the store touches it.</summary>
        static string Contents(string dir) => string.Join("\n", Directory.GetFiles(dir).Where(f => !f.EndsWith("-shm")).OrderBy(f => f, StringComparer.Ordinal).Select(f =>
        {
            using var h = System.Security.Cryptography.SHA256.Create();
            using var r = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Path.GetFileName(f) + " " + BitConverter.ToString(h.ComputeHash(r));
        }));

        static void Tone(string path, double hz, int seconds)
        {
            const int rate = 44100;
            int n = rate * seconds;
            using var w = new BinaryWriter(File.Create(path));
            w.Write(0x46464952); w.Write(36 + n * 2); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(0x61746164); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(6000 * Math.Sin(2 * Math.PI * hz * i / rate) * (i % 22050 < 11025 ? 1 : 0.4)));
        }

        static string RunChild(string exe, string cwd, string args, out int exitCode)
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = cwd, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
            child.StandardInput.Close();
            var so = child.StandardOutput.ReadToEndAsync(); var se = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(120000)) { try { child.Kill(); } catch { } throw new TimeoutException("the child did not exit within 120 seconds"); }
            exitCode = child.ExitCode;
            return so.GetAwaiter().GetResult() + se.GetAwaiter().GetResult();
        }
    }
}
