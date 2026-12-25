using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Truedat
{
    /// <summary>`--progress` and `--control`: what a scan reports to a caller that cannot see its console, and how that
    /// caller pauses, continues and stops it. The last test drives the real command line: a library scan is stopped from
    /// outside while it runs, and what it had finished is in the catalog with nothing recorded as a failure.</summary>
    internal static class ScanProgressSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Scan progress and control self-test (--progress, --control)");
            Program.TestScanEta(assert);
            TestJson(assert);
            TestWrites(assert);
            TestControlParse(assert);
            TestControlFile(assert);
            TestControlWrittenWhileStarting(assert);
            TestGate(assert);
            TestAdmission(assert);
            TestEnding(assert);
            TestScanStoppedFromOutside(assert);
            TestSaveThatFails(assert);
        }

        static string NewDir()
        {
            var d = Path.Combine(SelfTestTemp.Root, "progress-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        // ---- the document the caller reads

        static void TestJson(Action<bool, string> assert)
        {
            var s = new ScanProgress.Snapshot
            {
                Phase = "analyzing", State = ScanProgress.State.Running,
                Done = 412, Total = 1580, Analyzed = 120, Cached = 290, Failed = 2, EtaSeconds = 2100.4,
            };
            var text = ScanProgress.Json(s, "2026-12-12T19:30:00.0000000Z", "2026-12-12T19:41:03.0000000Z", 4242);
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            assert(r.GetProperty("state").GetString() == "running", "progress json: state is one lower-case word (running)");
            assert(r.GetProperty("phase").GetString() == "analyzing", "progress json: phase is the scan's own words");
            assert(r.GetProperty("done").GetInt64() == 412 && r.GetProperty("total").GetInt64() == 1580,
                "progress json: done and total are the counts the console shows");
            assert(r.GetProperty("analyzed").GetInt64() == 120 && r.GetProperty("cached").GetInt64() == 290 && r.GetProperty("failed").GetInt64() == 2,
                "progress json: analyzed, cached and failed are carried");
            assert(r.GetProperty("etaSeconds").GetInt64() == 2100, "progress json: etaSeconds is whole seconds");
            assert(r.GetProperty("pid").GetInt32() == 4242, "progress json: the process id is named");
            assert(r.GetProperty("startedUtc").GetString() == "2026-12-12T19:30:00.0000000Z"
                && r.GetProperty("updatedUtc").GetString() == "2026-12-12T19:41:03.0000000Z",
                "progress json: when the scan started and when the line was written");
            assert(r.GetProperty("truedat").GetString() == VersionInfo.Display,
                "progress json: the build is named, so a caller can tell a truedat that knows these flags from one that does not");

            var none = ScanProgress.Json(new ScanProgress.Snapshot { Phase = "preparing", State = ScanProgress.State.Pausing }, "a", "b", 1);
            using var doc2 = JsonDocument.Parse(none);
            assert(doc2.RootElement.GetProperty("etaSeconds").ValueKind == JsonValueKind.Null,
                "progress json: no honest estimate yet is null, never a guessed zero");
            assert(doc2.RootElement.GetProperty("state").GetString() == "pausing", "progress json: every state is one lower-case word");

            // A phase with a quote or a backslash must not break the document a caller parses.
            var odd = ScanProgress.Json(new ScanProgress.Snapshot { Phase = "a\"b\\c", State = ScanProgress.State.Failed }, "a", "b", 1);
            using var doc3 = JsonDocument.Parse(odd);
            assert(doc3.RootElement.GetProperty("phase").GetString() == "a\"b\\c", "progress json: the phase text is escaped");

            assert(!ScanProgress.DueForWrite(new DateTime(2026, 12, 12, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 12, 19, 0, 1, DateTimeKind.Utc), 2.0),
                "progress: a second write inside the period is not due");
            assert(ScanProgress.DueForWrite(new DateTime(2026, 12, 12, 19, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 12, 19, 0, 2, DateTimeKind.Utc), 2.0),
                "progress: a write at the period is due");
        }

        static void TestWrites(Action<bool, string> assert)
        {
            var dir = NewDir();
            var path = Path.Combine(dir, "progress.json");
            long done = 0;
            var state = ScanProgress.State.Running;
            using (var p = ScanProgress.Start(path, "2026-12-12T19:30:00.0000000Z",
                () => new ScanProgress.Snapshot { Phase = "analyzing", State = state, Done = Volatile.Read(ref done), Total = 4 }, periodSeconds: 60.0))
            {
                assert(p != null, "progress: a path starts a reporter");
                assert(File.Exists(path), "progress: the first line is written at once, so a caller never waits to learn a scan started");
                assert(Read(path).GetProperty("done").GetInt64() == 0, "progress: the first line carries the scan's counters");

                Volatile.Write(ref done, 2);
                state = ScanProgress.State.Paused;
                p!.Nudge();
                var mid = Read(path);
                assert(mid.GetProperty("done").GetInt64() == 2 && mid.GetProperty("state").GetString() == "paused",
                    "progress: a state change is written at once, not at the next period");
                var updated = mid.GetProperty("updatedUtc").GetString();

                Thread.Sleep(1100);
                p.Nudge();
                assert(Read(path).GetProperty("updatedUtc").GetString() != updated,
                    "progress: updatedUtc moves while paused, so a caller can tell a paused scan from a dead one");

                p.Final(ScanProgress.State.Stopped, "stopped");
                var fin = Read(path);
                assert(fin.GetProperty("state").GetString() == "stopped" && fin.GetProperty("phase").GetString() == "stopped",
                    "progress: the file is left in a final state on exit");
                Volatile.Write(ref done, 3);
                p.Nudge();
                assert(Read(path).GetProperty("done").GetInt64() == 2 && Read(path).GetProperty("state").GetString() == "stopped",
                    "progress: nothing writes over the final state");
            }
            // The heartbeat: nobody calls Nudge per track, so a caller's "done" moves only because the reporter's own
            // thread writes a line every period. Without it the file would sit at the last state change.
            var beatPath = Path.Combine(dir, "beat.json");
            long beatDone = 0;
            using (var b = ScanProgress.Start(beatPath, "x", () => new ScanProgress.Snapshot { Phase = "analyzing", Done = Volatile.Read(ref beatDone), Total = 9 }, periodSeconds: 0.5))
            {
                Volatile.Write(ref beatDone, 7);
                long seen = -1;
                var w = System.Diagnostics.Stopwatch.StartNew();
                while (w.Elapsed < TimeSpan.FromSeconds(10))
                {
                    seen = Read(beatPath).GetProperty("done").GetInt64();
                    if (seen == 7) break;
                    Thread.Sleep(100);
                }
                assert(seen == 7, $"progress: the counters are written on their own every period, with nobody asking (saw {seen})");
            }

            var left = Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToList();
            assert(left.Count == 2 && left[0] == "beat.json" && left[1] == "progress.json",
                "progress: the write is a temp file renamed into place and leaves nothing beside it (" + string.Join(", ", left) + ")");

            // A path whose folder does not exist must not end the scan.
            var bad = ScanProgress.Start(Path.Combine(dir, "nope", "deeper", "p.json"), "x", () => new ScanProgress.Snapshot());
            assert(bad == null, "progress: a path that cannot be written is a note, never a refusal — the scan is the work, the file is the report");
        }

        static JsonElement Read(string path)
        {
            for (int i = 0; ; i++)
            {
                try { return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone(); }
                catch (IOException) when (i < 20) { Thread.Sleep(25); }
            }
        }

        // ---- the word the caller writes

        static void TestControlParse(Action<bool, string> assert)
        {
            assert(ScanControl.Parse("pause") == ScanControl.Command.Pause, "control: pause");
            assert(ScanControl.Parse(" PAUSE \r\n") == ScanControl.Command.Pause, "control: the word is trimmed and case does not matter");
            assert(ScanControl.Parse("continue") == ScanControl.Command.Continue, "control: continue");
            assert(ScanControl.Parse("stop\n") == ScanControl.Command.Stop, "control: stop");
            assert(ScanControl.Parse("") == ScanControl.Command.None, "control: an empty file asks for nothing");
            assert(ScanControl.Parse("   ") == ScanControl.Command.None, "control: whitespace asks for nothing");
            assert(ScanControl.Parse(null) == ScanControl.Command.None, "control: no file asks for nothing");
            assert(ScanControl.Parse("halt") == ScanControl.Command.None, "control: a word that is not one of the three asks for nothing");
        }

        static void TestControlFile(Action<bool, string> assert)
        {
            var dir = NewDir();
            var path = Path.Combine(dir, "control");

            // A word left by an earlier run is the baseline: a stale "stop" must not end this scan before it starts.
            File.WriteAllText(path, "stop");
            using (var c = ScanControl.Start(path, _ => { }, periodSeconds: 3600, startedUtc: DateTime.UtcNow.AddMinutes(1)))
            {
                assert(c != null, "control: a path starts a watcher");
                assert(c!.Poll() == ScanControl.Command.None,
                    "control: the word already in the file when the scan started is not acted on — a stale stop cannot end the next scan");
                assert(File.Exists(path), "control: a word that was not acted on is left alone");

                File.WriteAllText(path, "pause");
                assert(c.Poll() == ScanControl.Command.Pause, "control: a word written during the scan is acted on");
                assert(!File.Exists(path), "control: the file is not needed after it has been read — the caller may write and leave at once");

                File.WriteAllText(path, "continue");
                assert(c.Poll() == ScanControl.Command.Continue, "control: continue after a pause");
                File.WriteAllText(path, "continue");
                assert(c.Poll() == ScanControl.Command.Continue, "control: the same word again is a second ask, not an echo of the first");
                assert(c.Poll() == ScanControl.Command.None, "control: with no file there is nothing to act on");
            }

            // The stale baseline is content AND time: the caller writing the same word again is a fresh ask.
            var dir2 = NewDir();
            var path2 = Path.Combine(dir2, "control");
            File.WriteAllText(path2, "stop");
            using (var c2 = ScanControl.Start(path2, _ => { }, periodSeconds: 3600, startedUtc: DateTime.UtcNow.AddMinutes(1)))
            {
                assert(c2!.Poll() == ScanControl.Command.None, "control: stale stop ignored");
                Thread.Sleep(1100);
                File.WriteAllText(path2, "stop");
                assert(c2.Poll() == ScanControl.Command.Stop,
                    "control: the same word written again is acted on — the baseline is what the file said AND when, not the word alone");
            }
        }

        // restfulbee 2026-12-12: the watcher starts after the catalog has loaded, which is long after the run did. A stop written in
        // between was taken for an earlier run's and never acted on.
        static void TestControlWrittenWhileStarting(Action<bool, string> assert)
        {
            var path = Path.Combine(NewDir(), "control");
            File.WriteAllText(path, "stop");
            using (var c = ScanControl.Start(path, _ => { }, periodSeconds: 3600, startedUtc: DateTime.UtcNow.AddMinutes(-5)))
                assert(c!.Poll() == ScanControl.Command.Stop, "control: a stop written after the run began, before it was watching, is acted on");
            File.WriteAllText(path, "stop");
            File.SetLastWriteTimeUtc(path, System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().AddMinutes(-1));
            using (var c = ScanControl.Start(path, _ => { }, periodSeconds: 3600))
                assert(c!.Poll() == ScanControl.Command.None, "control: a word older than this process is an earlier run's");
            File.WriteAllText(path, "stop");
            using (var c = ScanControl.Start(path, _ => { }, periodSeconds: 3600))
                assert(c!.Poll() == ScanControl.Command.Stop, "control: and one written since this process began is this run's");
        }

        // ---- what pause, continue and stop do to a running scan

        static void TestGate(Action<bool, string> assert)
        {
            var log = new List<string>();
            int inFlight = 2;
            var hooks = new ScanGate.Hooks
            {
                Park = () => log.Add("park"),
                Resume = () => log.Add("resume"),
                Cancel = () => log.Add("cancel@" + inFlight),   // what was still running when it cancelled: the whole point
                InFlight = () => inFlight,
                Report = st => log.Add("state:" + st.ToString().ToLowerInvariant()),
                Wait = () => { if (inFlight > 0) inFlight--; },
            };
            bool paused = false, stopped = false;

            ScanGate.Apply(ScanControl.Command.Pause, hooks, ref paused, ref stopped);
            assert(paused && !stopped, "gate: pause parks the scan without stopping it");
            assert(log[0] == "park" && log.Contains("state:pausing") && log.Last() == "state:paused",
                "gate: pause stops new tracks starting, then reports paused once the in-flight ones have finished (" + string.Join(",", log) + ")");
            assert(!log.Any(x => x.StartsWith("cancel")), "gate: pause never cancels — a cancelled analysis is recorded as a failure and skipped by later scans");
            assert(inFlight == 0, "gate: pause waits for the in-flight tracks");

            log.Clear();
            ScanGate.Apply(ScanControl.Command.Pause, hooks, ref paused, ref stopped);
            assert(log.Count == 0, "gate: pause while paused does nothing");

            log.Clear();
            ScanGate.Apply(ScanControl.Command.Continue, hooks, ref paused, ref stopped);
            assert(!paused && log.SequenceEqual(new[] { "resume", "state:running" }), "gate: continue resumes (" + string.Join(",", log) + ")");

            log.Clear();
            inFlight = 1;
            ScanGate.Apply(ScanControl.Command.Stop, hooks, ref paused, ref stopped);
            assert(stopped, "gate: stop stops the scan");
            assert(log[0] == "park" && log.Contains("state:stopping") && log.Count(x => x.StartsWith("cancel@")) == 1,
                "gate: stop parks, drains and then cancels exactly once (" + string.Join(",", log) + ")");
            assert(log.Contains("cancel@0") && inFlight == 0,
                "gate: nothing is cancelled while a track is still being analyzed — a killed extractor is a track recorded as failed ("
                + string.Join(",", log) + ")");
            assert(log.Last() == "resume",
                "gate: the parked workers are released after the cancel, so they see it and the scan ends instead of waiting");

            log.Clear();
            ScanGate.Apply(ScanControl.Command.Stop, hooks, ref paused, ref stopped);
            assert(log.Count == 0, "gate: a second stop does nothing");

            log.Clear();
            ScanGate.Apply(ScanControl.Command.None, hooks, ref paused, ref stopped);
            assert(log.Count == 0, "gate: no word, no change");
        }

        // Review 2026-12-12, TD-CONTROL-1: a worker past the door but not yet counted was cancelled mid-analysis. Many workers and
        // many stops, with the word applied by the scan's own gate: nobody may be working when a pause reports paused or a stop cancels.
        static void TestAdmission(Action<bool, string> assert)
        {
            int workedWhilePaused = 0, cancelledAtWork = 0, stillInside = 0, rounds = 60;
            for (int round = 0; round < rounds; round++)
            {
                var door = new ScanAdmission();
                int working = 0; bool cancelled = false;
                var workers = Enumerable.Range(0, 6).Select(_ => new Thread(() =>
                {
                    while (true)
                    {
                        door.Enter();
                        try
                        {
                            if (Volatile.Read(ref cancelled)) return;
                            Interlocked.Increment(ref working);
                            Thread.Sleep(1);
                            if (Volatile.Read(ref cancelled)) Interlocked.Increment(ref cancelledAtWork);
                            Interlocked.Decrement(ref working);
                        }
                        finally { door.Leave(); }
                    }
                }) { IsBackground = true }).ToList();
                var hooks = new ScanGate.Hooks
                {
                    Park = door.Shut, Resume = door.Open, Cancel = () => Volatile.Write(ref cancelled, true), InFlight = () => door.Inside, Wait = () => Thread.Sleep(0),
                    Report = st => { if (st == ScanProgress.State.Paused) { Thread.Sleep(3); if (Volatile.Read(ref working) > 0) Interlocked.Increment(ref workedWhilePaused); } },
                };
                bool paused = false, stopped = false;
                workers.ForEach(w => w.Start());
                Thread.Sleep(2);
                ScanGate.Apply(ScanControl.Command.Pause, hooks, ref paused, ref stopped);
                ScanGate.Apply(ScanControl.Command.Continue, hooks, ref paused, ref stopped);
                Thread.Sleep(2);
                ScanGate.Apply(ScanControl.Command.Stop, hooks, ref paused, ref stopped);
                foreach (var w in workers) if (!w.Join(10000)) stillInside++;
                if (door.Inside != 0) stillInside++;
            }
            assert(workedWhilePaused == 0, $"admission: once a pause says paused nothing is being worked on ({workedWhilePaused} of {rounds} pauses found work)");
            assert(cancelledAtWork == 0, $"admission: a stop never cancels under a track that was let in ({cancelledAtWork} cancelled at work in {rounds} stops)");
            assert(stillInside == 0, $"admission: after a stop every worker leaves and the count is back to nothing ({stillInside})");
        }

        // Review 2026-12-12, TD-PROGRESS-1: the file must not say finished for a run that could not save.
        static void TestEnding(Action<bool, string> assert)
        {
            assert(ScanProgress.Ending(false, false, 0, false) == ScanProgress.State.Finished, "ending: everything done and saved is finished");
            assert(ScanProgress.Ending(true, false, 0, false) == ScanProgress.State.Stopped, "ending: a stop that saved is stopped");
            assert(ScanProgress.Ending(false, true, 0, false) == ScanProgress.State.Failed && ScanProgress.Ending(false, false, 2, false) == ScanProgress.State.Failed,
                "ending: a lost source and failed tracks are failed");
            assert(ScanProgress.Ending(false, false, 0, true) == ScanProgress.State.Failed, "ending: every track analyzed but the save failed is failed");
            assert(ScanProgress.Ending(true, false, 0, true) == ScanProgress.State.Failed, "ending: a stop whose save failed is failed, not stopped");
            assert(Program.SaveFailed(new Program.FinalWrites { Store = Program.FinalWrite.Failed, Catalog = Program.FinalWrite.Skipped }, null), "ending: a failed store write is a save that failed");
            assert(Program.SaveFailed(new Program.FinalWrites { Store = Program.FinalWrite.Written, Catalog = Program.FinalWrite.Failed }, null), "ending: a failed publication is a save that failed");
            assert(!Program.SaveFailed(new Program.FinalWrites { Store = Program.FinalWrite.Written, Catalog = Program.FinalWrite.Written }, null)
                && !Program.SaveFailed(new Program.FinalWrites(), null), "ending: both written, or nothing to write, is not");
        }

        // The same through the real command line: a list scan analyzes its one file, and the catalog cannot be replaced because
        // this process holds it open. The process exits 5; the progress file must say so too.
        static void TestSaveThatFails(Action<bool, string> assert)
        {
            var exe = typeof(Program).Assembly.Location;
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            {
                Console.WriteLine("  NOT RUN  progress after a save that fails: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            foreach (var (store, seeded) in new[] { (false, false), (true, false), (true, true) })
            {
                var root = NewDir();
                string label = !store ? "progress, catalog write that fails"
                    : seeded ? "progress, publication over an older store catalog" : "progress, publication over a catalog without an origin";
                try
                {
                    var lib = Path.Combine(root, "Library"); var music = Path.Combine(root, "music");
                    Directory.CreateDirectory(lib); Directory.CreateDirectory(music); Directory.CreateDirectory(Path.Combine(root, "stage"));
                    var wav = Path.Combine(music, "a.wav"); Tone(wav, 440, 30);
                    var list = Path.Combine(root, "list.txt"); File.WriteAllText(list, wav + "\r\n");
                    var catalog = Path.Combine(lib, "mbxmoods.json"); File.WriteAllText(catalog, "{\"trackCount\":0,\"tracks\":{}}");
                    var progress = Path.Combine(root, "progress.json");
                    var libraryArgs = " --moods " + Q(catalog) + (store ? " --store " + Q(Path.Combine(lib, "truedat.db")) : " --no-store");
                    var start = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = exe, WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                        Arguments = "--file-list " + Q(list) + libraryArgs
                            + " --no-config --no-edges --stage-dir " + Q(Path.Combine(root, "stage")) + " -p 1 --progress " + Q(progress),
                    };
                    (int Exit, string Log) RunScan()
                    {
                        using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
                        child.StandardInput.Close();
                        var o = child.StandardOutput.ReadToEndAsync(); var e = child.StandardError.ReadToEndAsync();
                        if (!child.WaitForExit(180000)) { try { child.Kill(); } catch { } throw new TimeoutException("the scan did not exit within 180 seconds"); }
                        return (child.ExitCode, o.GetAwaiter().GetResult() + e.GetAwaiter().GetResult());
                    }
                    if (seeded)
                    {
                        var seed = RunScan();
                        if (seed.Exit != 0) throw new InvalidOperationException("could not publish the first track: " + seed.Log);
                        var second = Path.Combine(music, "b.wav"); Tone(second, 550, 31);
                        File.AppendAllText(list, second + "\r\n");
                    }
                    var original = File.ReadAllBytes(catalog);
                    int exit; string log;
                    using (File.OpenRead(catalog))   // readable by everyone, replaceable by nobody
                        (exit, log) = RunScan();
                    assert(original.SequenceEqual(File.ReadAllBytes(catalog)), $"{label}: the original catalog survives the failed write");
                    var end = Read(progress);
                    // A publication that cannot write ends with the code that says so (5), not a bare 1 (operator, 2026-12-15);
                    // without a store a catalog that cannot be replaced ends with the same code.
                    bool ok = exit == Failure.ExitFor(Failure.Kind.CannotWrite)
                              && end.GetProperty("failed").GetInt64() == 0 && end.GetProperty("analyzed").GetInt64() == 1;
                    assert(ok, $"{label}: one new track is analyzed and the run ends with exit {Failure.ExitFor(Failure.Kind.CannotWrite)} (exit {exit}, failed {end.GetProperty("failed").GetInt64()}){(ok ? "" : " " + log)}");
                    assert(end.GetProperty("state").GetString() == "failed", $"{label}: the file says failed, not {end.GetProperty("state").GetString()}");
                    if (!store) continue;

                    var receipt = Path.Combine(lib, "store-result.json");
                    assert(Store.StoreResult.TryRead(receipt, out var failed) && failed.ExitCode == 5 && !failed.Export.Performed
                        && failed.Messages.Any(m => m.Id == "publish-failed" && m.Action == null
                            && m.Text.Contains("--store-info") && m.Text.Contains("disagree"))
                        && log.Contains("--store-info") && log.Contains("disagree"),
                        $"{label}: the receipt and console explain how to check for a conflict before retrying");

                    var infoLog = ListRecordSelfTest.RunChild(exe, root, "--no-config --store-info" + libraryArgs, out int infoExit);
                    if (infoExit != 0) throw new InvalidOperationException($"--store-info exited {infoExit}: {infoLog}");
                    var state = Read(Path.Combine(lib, Store.StoreInfoCommand.ResultFileName)).GetProperty("state");
                    var files = state.GetProperty("files").GetString();
                    var next = state.GetProperty("nextCommand").GetString() ?? "";
                    assert(seeded
                        ? files == "behind" && next.StartsWith("truedat", StringComparison.Ordinal) && next.Contains("scan publishes")
                        : files == "legacy-disagree" && next.StartsWith("none until reconciled", StringComparison.Ordinal),
                        $"{label}: --store-info distinguishes a rescan from a conflict ({files}, {next})");
                    assert(original.SequenceEqual(File.ReadAllBytes(catalog)), $"{label}: --store-info leaves the catalog unchanged");

                    var retry = RunScan();
                    if (seeded)
                    {
                        var after = Read(progress);
                        assert(retry.Exit == 0 && after.GetProperty("cached").GetInt64() == 2 && after.GetProperty("analyzed").GetInt64() == 0
                            && Read(catalog).GetProperty("tracks").EnumerateObject().Count() == 2
                            && Store.StoreResult.TryRead(receipt, out var done) && done.ExitCode == 0 && done.Export.Performed,
                            $"{label}: retry republishes both tracks from the store without analysis (exit {retry.Exit})");
                    }
                    else
                    {
                        assert(retry.Exit == Failure.ExitFor(Failure.Kind.Refused) && retry.Log.Contains("catalog and the store disagree")
                            && original.SequenceEqual(File.ReadAllBytes(catalog))
                            && Store.StoreResult.TryRead(receipt, out var refused) && refused.ExitCode == 2 && !refused.Export.Performed,
                            $"{label}: retry refuses the conflict and preserves the original catalog (exit {retry.Exit})");
                    }
                }
                catch (Exception ex) { assert(false, label + ": " + ex.GetType().Name + ": " + ex.Message); }
                finally { try { Directory.Delete(root, true); } catch { } }
            }
        }

        // ---- the real command line: a library scan stopped from outside while it runs

        static void Tone(string path, double hz, int seconds)
        {
            const int rate = 44100;
            int n = rate * seconds;
            using var w = new BinaryWriter(File.Create(path));
            w.Write(0x46464952); w.Write(36 + n * 2); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(0x61746164); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(6000 * Math.Sin(2 * Math.PI * hz * i / rate) * (i % 22050 < 11025 ? 1 : 0.4)));
        }

        static string Q(string s) => "\"" + s + "\"";


        /// <summary>Starts a scan with both files, waits until it reports one finished track, writes stop, and returns what it
        /// left behind. The same thing a caller with no console does.</summary>
        static (JsonElement Final, string Log, long SeenDone, string? SeenState) RunAndStop(string exe, string cwd, string args, string progress, string control)
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = cwd, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
            child.StandardInput.Close();
            var outT = child.StandardOutput.ReadToEndAsync(); var errT = child.StandardError.ReadToEndAsync();
            long done = -1; string? state = null;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromSeconds(90))
            {
                if (File.Exists(progress))
                {
                    try { var r = Read(progress); done = r.GetProperty("done").GetInt64(); state = r.GetProperty("state").GetString(); }
                    catch (JsonException) { }
                }
                if (done >= 1) break;
                if (child.HasExited) break;
                Thread.Sleep(200);
            }
            File.WriteAllText(control, "stop");
            if (!child.WaitForExit(120000)) { try { child.Kill(); } catch { } throw new TimeoutException("the stopped scan did not exit within 120 seconds"); }
            var log = outT.GetAwaiter().GetResult() + errT.GetAwaiter().GetResult();
            return (Read(progress), log, done, state);
        }

        static void TestScanStoppedFromOutside(Action<bool, string> assert)
        {
            var exe = typeof(Program).Assembly.Location;
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            {
                Console.WriteLine("  NOT RUN  control stop through a real scan: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }

            var root = NewDir();
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "control scan: " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }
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

                var progress = Path.Combine(root, "progress.json");
                var control = Path.Combine(root, "control");
                var run = RunAndStop(exe, lib,
                    "--no-config " + Q(xml) + " --no-store --stage-dir " + Q(Path.Combine(root, "stage"))
                    + " -p 1 --progress " + Q(progress) + " --control " + Q(control),
                    progress, control);
                var log = run.Log;
                File.WriteAllText(Path.Combine(root, "scan.log"), log);
                Check(run.SeenDone >= 1 && run.SeenState == "running",
                    $"the progress file reports a running scan and its finished count while it runs (done {run.SeenDone}, state {run.SeenState})");

                var fin = run.Final;
                Check(fin.GetProperty("state").GetString() == "stopped",
                    "the progress file is left saying stopped (" + fin.GetProperty("state").GetString() + ")");
                var finDone = fin.GetProperty("done").GetInt64();
                Check(finDone >= 1 && finDone < 4, $"the scan stopped part way through ({finDone} of 4)");
                Check(fin.GetProperty("failed").GetInt64() == 0,
                    "nothing is recorded as a failure: the stop drains, so no track needs --retry-errors to be looked at again");

                var moods = Path.Combine(lib, "mbxmoods.json");
                Check(File.Exists(moods), "the catalog is written");
                using var cat = JsonDocument.Parse(File.ReadAllText(moods));
                var tracks = cat.RootElement.GetProperty("tracks");
                int entries = tracks.EnumerateObject().Count();
                Check(entries >= 1, $"what the scan had finished is in the catalog ({entries} entries)");
                var errors = Path.Combine(lib, "mbxmoods-errors.csv");
                Check(!File.Exists(errors) || File.ReadAllLines(errors).Length <= 1,
                    "no error is recorded for a track the stop did not reach");
                Check(!File.Exists(control), "the control file is read and removed");
                Check(log.Contains("stopped on request") || log.Contains("Stopping"),
                    "the console says why it stopped");

                // The other shape a caller starts: a list of files with a catalog to write (what the hub pipes for an
                // automatic scan). Its own catalog, so nothing here is a cache hit from the run above.
                var lib2 = Path.Combine(root, "Library2");
                Directory.CreateDirectory(lib2);
                var listFile = Path.Combine(root, "files.txt");
                File.WriteAllLines(listFile, Directory.GetFiles(music, "*.wav").OrderBy(f => f, StringComparer.Ordinal));
                var moods2 = Path.Combine(lib2, "mbxmoods.json");
                var progress2 = Path.Combine(root, "progress2.json");
                var control2 = Path.Combine(root, "control2");
                var run2 = RunAndStop(exe, lib2,
                    "--no-config --file-list " + Q(listFile) + " --moods " + Q(moods2) + " --no-store --stage-dir " + Q(Path.Combine(root, "stage"))
                    + " -p 1 --progress " + Q(progress2) + " --control " + Q(control2),
                    progress2, control2);
                File.WriteAllText(Path.Combine(root, "list.log"), run2.Log);
                Check(run2.SeenDone >= 1 && run2.SeenState == "running",
                    $"a list run reports the same way while it runs (done {run2.SeenDone}, state {run2.SeenState})");
                Check(run2.Final.GetProperty("state").GetString() == "stopped",
                    "a list run stopped from outside leaves the progress file saying stopped (" + run2.Final.GetProperty("state").GetString() + ")");
                var listDone = run2.Final.GetProperty("done").GetInt64();
                Check(listDone >= 1 && listDone < 4, $"the list run stopped part way through ({listDone} of 4)");
                Check(run2.Final.GetProperty("failed").GetInt64() == 0, "a stopped list run records no failure either");
                Check(File.Exists(moods2), "the list run's catalog is written");
                using (var cat2 = JsonDocument.Parse(File.ReadAllText(moods2)))
                    Check(cat2.RootElement.GetProperty("tracks").EnumerateObject().Count() >= 1,
                        "what the list run had finished is in its catalog");
                Check(!File.Exists(control2), "the list run reads and removes the control file too");
            }
            finally
            {
                if (!keep) { try { Directory.Delete(root, true); } catch { } }
            }
        }
    }
}
