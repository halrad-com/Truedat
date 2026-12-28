using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

namespace Truedat.Store
{
    /// <summary>Real Main regressions, isolated from the global suite's scan statics and console handlers.
    /// Each case runs in a private copy of the current process, never an audio extractor.</summary>
    internal static class StoreStopCliSelfTest
    {
        const int GuardMs = 5000;
        const string Rejected = "Invalid private self-test child request.";
        const string FixturePrefix = "stop-cli-";
        const string CrashFixture = "TRUEDAT_SELFTEST_CRASH_FIXTURE";
        const string CrashReason = "self-test exception while reading the file list";
        static readonly string[] Modes = { "unarmed", "exception", "persistent", "cache-close" };

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store-stop CLI self-test (unarmed scan, throwing final write, persistent failure handoff)");
            try { CheckDispatch(assert); }
            catch (Exception ex) { assert(false, $"StoreStop.Cli.Dispatch: {ex.Message}"); }
            foreach (var mode in Modes)
            {
                try { RunCase(assert, mode); }
                catch (Exception ex) { assert(false, $"StoreStop.Cli.{mode}: fixture threw {ex.GetType().Name}: {ex.Message}"); }
            }
            // Deliberate process crashes belong only in the disposable migration test environment.
            if (Environment.GetEnvironmentVariable("TRUEDAT_SELFTEST_VERIFY_CRASH") == "1")
            {
                try { RunCase(assert, "persistent", crash: true); }
                catch (Exception ex) { assert(false, $"StoreStop.Cli.Crash: {ex.Message}"); }
            }
        }

        static ProcessStartInfo ChildStart(string dir, params string[] args)
        {
            var start = ExecutableHost.CreateStartInfo(args, dir);
            start.CreateNoWindow = true;
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(dir, "temp");
            return start;
        }

        static void CheckDispatch(Action<bool, string> assert)
        {
            string dir = Path.Combine(SelfTestTemp.Root, FixturePrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "temp"));
            bool keep = false;
            try
            {
                // A normal startup would honor --version or try to open a library. Neither is allowed here.
                foreach (string[] args in new string[][]
                {
                    ["--self-test-child"],
                    ["--self-test-child", "--version"],
                    ["--self-test-child", "idle-guard", "extra"],
                    ["--self-test-child", "store-stop", "unknown", dir],
                    ["--self-test-child", "store-stop", "persistent", "."],
                    ["--self-test-child", "store-stop", "exception", Path.Combine(dir, "temp")],
                })
                {
                    using var child = Process.Start(ChildStart(dir, args)) ?? throw new InvalidOperationException("Could not start the dispatch test.");
                    child.StandardInput.Close();
                    var stdout = child.StandardOutput.ReadToEndAsync();
                    var stderr = child.StandardError.ReadToEndAsync();
                    if (!child.WaitForExit(GuardMs))
                    {
                        keep = true;
                        assert(false, $"StoreStop.Cli.Dispatch: rejection timed out. Fixture retained at {dir}");
                        return;
                    }
                    assert(child.ExitCode == Failure.RefusedExit && stdout.GetAwaiter().GetResult() == ""
                        && stderr.GetAwaiter().GetResult().Trim() == Rejected
                        && Directory.EnumerateFileSystemEntries(dir).SequenceEqual([Path.Combine(dir, "temp")]),
                        $"StoreStop.Cli.Dispatch: refused '{string.Join(" ", args)}' before normal startup (exit {child.ExitCode})");
                }
            }
            finally { if (!keep) try { Directory.Delete(dir, true); } catch { } }
        }

        static void RunCase(Action<bool, string> assert, string mode, bool crash = false)
        {
            string dir = Path.Combine(SelfTestTemp.Root, FixturePrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "temp"));
            bool keep = false;
            try
            {
                var start = ChildStart(dir, "--self-test-child", "store-stop", mode, dir);
                start.Environment["PATH"] = Path.Combine(dir, "tools") + ";" + Environment.GetEnvironmentVariable("PATH");
                if (crash) start.Environment[CrashFixture] = dir;
                using (var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start stop CLI test child."))
                {
                    child.StandardInput.Close();
                    var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
                    if (!child.WaitForExit(30000))
                    {
                        keep = true;
                        assert(false, $"StoreStop.Cli.{mode}: child did not exit in 30 seconds; fixture retained at {dir}");
                        return; // Never kill a process or delete files it may still be using.
                    }
                    string output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
                    string resultPath = StoreResult.PathFor(Path.Combine(dir, "truedat.db"));
                    if (crash)
                    {
                        bool found = StoreResult.TryRead(resultPath, out var failed);
                        assert(found && failed.Outcome == StoreResult.OutcomeFailed && failed.Reason?.Contains(CrashReason) == true
                            && child.ExitCode != 0 && failed.ExitCode == child.ExitCode,
                            $"StoreStop.Cli.Crash: unhandled process exit {child.ExitCode} matches the failed scan record ({failed?.ExitCode}, {failed?.Reason})");
                        return;
                    }
                    int expected = mode is "exception" or "persistent" ? 130 : 0;
                    assert(child.ExitCode == expected, $"StoreStop.Cli.{mode}: child exits {expected} (got {child.ExitCode})"
                        + (child.ExitCode == expected ? "" : ": " + output.Substring(0, Math.Min(800, output.Length))));
                    if (!File.Exists(Path.Combine(dir, "probe.txt"))) { assert(false, $"StoreStop.Cli.{mode}: missing child report"); return; }
                    var report = File.ReadAllLines(Path.Combine(dir, "probe.txt"))
                        .Select(line => line.Split(new[] { '=' }, 2)).ToDictionary(p => p[0], p => p.Length == 2 ? p[1] : "");
                    bool Flag(string key) => report.TryGetValue(key, out var value) && value == "True";
                    string Detail(string key) => report.TryGetValue(key, out var value) ? value : "missing";
                    assert(Flag("guardExited"), $"StoreStop.Cli.{mode}: idle sibling remained until stdin EOF and exited cleanly");
                    assert(!report.ContainsKey("probeError"), $"StoreStop.Cli.{mode}: actual Main fixture ran ({Detail("probeError")})");
                    if (report.ContainsKey("probeError")) return;
                    if (expected == 130)
                        assert(StoreResult.TryRead(resultPath, out var record)
                            && record.ExitCode == child.ExitCode && record.Outcome == StoreResult.OutcomeFailed,
                            $"StoreStop.Cli.{mode}: the on-disk failure record matches the actual stop exit");
                    if (mode == "unarmed")
                    {
                        assert(Flag("exit") && output.Contains("[skipped missing]") && !File.Exists(Path.Combine(dir, "mbxmoods-skipped.csv")),
                            "StoreStop.Cli.Unarmed: real Main without moods reaches the missing-file skip and exits 0");
                        assert(!output.Contains("saved by the stop"),
                            "StoreStop.Cli.Unarmed: a scan with no armed session and no stop never claims a stop saved completed work");
                    }
                    else if (mode == "exception")
                    {
                        assert(Flag("fault") && Flag("joined") && Flag("caught"),
                            "StoreStop.Cli.Exception: a stop joins the real final catalog write, and its sharing violation ends Main with the code for a file that could not be written (" + Detail("error") + ")");
                        assert(Flag("returned") && !Flag("claimedSaved"),
                            "StoreStop.Cli.Exception: the throwing production final-write path releases the stop without claiming a successful save (" + Detail("stop") + ")");
                        assert(Flag("unchanged"), "StoreStop.Cli.Exception: failed replacement preserves the original catalog bytes");
                    }
                    else if (mode == "cache-close")
                    {
                        assert(Flag("cached") && Flag("zeroPending"),
                            "StoreStop.Cli.NoStoreCacheClose: real Main reaches a tag-refresh cache hit with zero new analyses and no earlier checkpoint");
                        assert(Flag("handled") && Flag("savedAtReturn"),
                            "StoreStop.Cli.NoStoreCacheClose: directly invoked close handler saves refreshed catalog tags before it returns");
                        assert(Flag("preserved"),
                            "StoreStop.Cli.NoStoreCacheClose: the saved cache update preserves prior audio identity and MFCC values");
                        assert(Flag("oneAttempt") && Flag("unchangedAfterMain") && Flag("noStore"),
                            "StoreStop.Cli.NoStoreCacheClose: repeated close and Main cleanup do not write again or create a store (" + Detail("details") + ")");
                    }
                    else
                    {
                        assert(Flag("injected") && Flag("joined") && Flag("snapshot"),
                            "StoreStop.Cli.Persistent: actual Main checkpoint rolls back, final publication runs, and the waiting stop reads its record before Main cleanup (" + Detail("setup") + ")");
                        assert(Flag("failed") && Flag("cause") && Flag("exit"),
                            "StoreStop.Cli.Persistent: final-owned stop preserves failed outcome, real checkpoint cause, and exit 130 (" + Detail("result") + ")");
                        assert(Flag("pending") && Flag("oneAttempt") && Flag("committed") && Flag("original"),
                            "StoreStop.Cli.Persistent: finalization does not retry the failed store stage; pending work and original committed data remain (" + Detail("durability") + ")");
                        assert(Flag("publishedFacts"),
                            "StoreStop.Cli.Persistent: the stop record carries the actual committed generation and final publication hash (" + Detail("publicationDetails") + ")");
                    }
                }
            }
            finally { if (!keep) try { Directory.Delete(dir, true); } catch { } }
        }

        static TrackEntry Entry(string title) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Stop CLI", Title = title, Bpm = 120, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string('a', 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        // Private dispatch runs before normal startup. Never let a command line turn an existing library into a test fixture.
        internal static int RunChild(string[] args)
        {
            if (args is ["--self-test-child", "idle-guard"])
            {
                Console.WriteLine("ready");
                while (Console.In.Read() != -1) { }
                return 0;
            }
            if (args is ["--self-test-child", "store-stop", var mode, var dir] && Modes.Contains(mode) && IsFixture(dir))
                return RunChildProbe(mode, dir);
            Console.Error.WriteLine(Rejected);
            return Failure.RefusedExit;
        }

        static bool IsFixture(string dir)
        {
            if (!Path.IsPathFullyQualified(dir) || !dir.Equals(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase)) return false;
            string leaf = Path.GetFileName(dir);
            if (!leaf.StartsWith(FixturePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(leaf.AsSpan(FixturePrefix.Length), "N", out _)) return false;
            string temp = Path.Combine(dir, "temp");
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetTempPath()).Equals(temp, StringComparison.OrdinalIgnoreCase)
                    && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0
                    && Directory.Exists(temp) && (File.GetAttributes(temp) & FileAttributes.ReparsePoint) == 0
                    && Directory.EnumerateFileSystemEntries(dir).SequenceEqual([temp]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        static int RunChildProbe(string mode, string dir)
        {
            // FindTool checks existence. Inputs are absent or proven cache hits. This sentinel must NEVER execute.
            string tools = Directory.CreateDirectory(Path.Combine(dir, "tools")).FullName;
            File.WriteAllText(Path.Combine(tools, "essentia_streaming_extractor_music.exe"), "self-test sentinel; must never execute");
            var report = new Dictionary<string, string>();
            bool crash = mode == "persistent" && Environment.GetEnvironmentVariable(CrashFixture) == dir;
            ExceptionDispatchInfo? unhandled = null;
            // CleanupOrphanedFiles checks same-name processes. This idle, stdin-held host guarantees its sibling guard
            // even when a focused test was launched from a non-truedat process; no shared orphan directory is swept.
            var guardStart = ChildStart(dir, "--self-test-child", "idle-guard");
            using (var sibling = Process.Start(guardStart) ?? throw new InvalidOperationException("Could not start the orphan-sweep guard."))
            {
                try
                {
                    string? ready = sibling.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(GuardMs)).GetAwaiter().GetResult();
                    if (ready != "ready" || sibling.HasExited || Program.CountSiblingTruedatProcesses() == 0)
                        throw new InvalidOperationException("The child cannot prove its orphan-sweep sibling guard; refusing to run Main.");
                    if (mode == "unarmed")
                    {
                        Console.SetIn(new OnePathReader(Path.Combine(dir, "absent.flac")));
                        InvokeMain(dir, null);
                        report["exit"] = (Environment.ExitCode == 0).ToString();
                    }
                    else if (mode == "exception") ExceptionProbe(dir, report);
                    else if (mode == "persistent") PersistentProbe(dir, report, crash);
                    else if (mode == "cache-close") NoStoreCacheCloseProbe(dir, report);
                    else throw new ArgumentException("Unknown stop CLI probe: " + mode);
                }
                catch (InvalidOperationException ex) when (crash && ex.Message == CrashReason)
                {
                    // Let the runtime choose the real process exit, after releasing the guard even on a crash.
                    unhandled = ExceptionDispatchInfo.Capture(ex);
                }
                catch (Exception ex) { report["probeError"] = ex.ToString(); }
                finally
                {
                    bool waiting = !sibling.HasExited;
                    sibling.StandardInput.Close(); // EOF releases only this test's idle child, without process termination.
                    report["guardExited"] = (sibling.WaitForExit(GuardMs) && waiting && sibling.ExitCode == 0).ToString();
                }
            }
            File.WriteAllLines(Path.Combine(dir, "probe.txt"), report.Select(p => p.Key + "=" + p.Value.Replace('\r', ' ').Replace('\n', ' ')));
            unhandled?.Throw();
            return report.ContainsKey("probeError") ? 1 : Environment.ExitCode;
        }

        static void InvokeMain(string dir, string? catalog, string? store = null)
        {
            var args = new List<string> { "--no-config", "--no-edges", "--allow-sleep", "--file-list", "-", "--stage-dir", Path.Combine(dir, "stage") };
            if (catalog != null) { args.Add("--moods"); args.Add(catalog); }
            if (store == null) args.Add("--no-store"); else { args.Add("--store"); args.Add(store); }
            Program.Main(args.ToArray());
        }

        sealed class OnePathReader : TextReader
        {
            readonly string _path; readonly Action? _atRead; bool _read;
            internal OnePathReader(string path, Action? atRead = null) { _path = path; _atRead = atRead; }
            public override string? ReadLine() { if (_read) return null; _read = true; _atRead?.Invoke(); return _path; }
        }

        sealed class LineHook : TextWriter
        {
            readonly TextWriter _inner; readonly Action<string> _line;
            internal LineHook(TextWriter inner, Action<string> line) { _inner = inner; _line = line; }
            public override Encoding Encoding => _inner.Encoding;
            public override void Write(char value) => _inner.Write(value);
            public override void Write(string? value) => _inner.Write(value);
            public override void WriteLine(string? value) { _line(value ?? ""); _inner.WriteLine(value); }
            public override void WriteLine() => WriteLine("");
        }

        sealed class StopWaiter : IDisposable
        {
            readonly ManualResetEventSlim _returned = new ManualResetEventSlim(false);
            Thread? _thread;
            internal bool Joined;
            internal string? Result, Error;
            internal void Start(Action? afterReturn = null)
            {
                _thread = new Thread(() =>
                {
                    try { Result = ScanStop.Fire(130); afterReturn?.Invoke(); }
                    catch (Exception ex) { Error = ex.Message; }
                    finally { _returned.Set(); }
                }) { IsBackground = true };
                _thread.Start();
                bool reached = SpinWait.SpinUntil(() => _returned.IsSet || (_thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, GuardMs);
                Joined = reached && !_returned.IsSet;
            }
            internal bool Wait() => _returned.Wait(GuardMs);
            internal bool FinishCtrlC()
            {
                if (!Wait() || Error != null) return false;
                // The Ctrl+C caller exits 130 after Fire(130). Defer that exit until the probe has observed Main's own result.
                Environment.ExitCode = 130;
                return true;
            }
            public void Dispose()
            {
                ScanStop.EndFinal(); // Cleanup only, AFTER observations; cannot turn a failed assertion green.
                if (_thread == null || _thread.Join(GuardMs)) _returned.Dispose();
            }
        }

        static void ExceptionProbe(string dir, Dictionary<string, string> report)
        {
            string catalog = Path.Combine(dir, "mbxmoods.json"), path = Path.Combine(dir, "absent.flac");
            Program.SaveResultsForStore(catalog, new ConcurrentDictionary<string, TrackEntry>(new[] { new KeyValuePair<string, TrackEntry>(path, Entry("Original")) }));
            string original = File.ReadAllText(catalog);
            using (var stop = new StopWaiter())
            using (var held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int fault = 0;
                EventHandler<FirstChanceExceptionEventArgs> onException = (_, e) =>
                {
                    if (!(e.Exception is IOException) || (e.Exception.HResult & 0xffff) != 32
                        || !new StackTrace().ToString().Contains("RunFinalWrites") || Interlocked.Exchange(ref fault, 1) != 0) return;
                    stop.Start(); // Join while the REAL final owner remains on the stack, before it unwinds.
                };
                AppDomain.CurrentDomain.FirstChanceException += onException;
                Console.SetIn(new OnePathReader(path));
                bool caught = false;
                try
                {
                    InvokeMain(dir, catalog);
                    // The sharing violation is reported, not thrown: Main returns with the code for a file that could not be written.
                    caught = Environment.ExitCode == Failure.ExitFor(Failure.Kind.CannotWrite);
                    report["error"] = "exit " + Environment.ExitCode;
                }
                finally { AppDomain.CurrentDomain.FirstChanceException -= onException; }
                report["fault"] = (fault == 1).ToString(); report["joined"] = stop.Joined.ToString(); report["caught"] = caught.ToString();
                report["returned"] = stop.FinishCtrlC().ToString();
                string stopReport = (stop.Result ?? "").ToLowerInvariant();
                report["claimedSaved"] = (stopReport.Contains("saved") && !stopReport.Contains("not saved") && !stopReport.Contains("failed")).ToString();
                report["stop"] = stop.Result ?? stop.Error ?? "still waiting before cleanup";
                report["unchanged"] = (File.ReadAllText(catalog) == original).ToString();
            }
        }

        // Invoke only the handler method, not an OS event: actual Windows close delivery remains a separate integration check.
        static void NoStoreCacheCloseProbe(string dir, Dictionary<string, string> report)
        {
            string path = Path.Combine(dir, "cached.mp3"), catalog = Path.Combine(dir, "mbxmoods.json");
            string resource = typeof(Program).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("stub.mp3", StringComparison.Ordinal));
            using (var input = typeof(Program).Assembly.GetManifestResourceStream(resource)!)
            using (var output = File.Create(path)) input.CopyTo(output);
            using (var audio = TagLib.File.Create(path))
            {
                audio.Tag.Title = "Refreshed cached title"; audio.Tag.Performers = new[] { "Cache fixture" }; audio.Save();
            }
            var entry = Entry("Prior cached title");
            entry.Features!.DynamicRange = 1; entry.Features.LoudnessMomentary = -14;
            // The file was retagged after the catalog recorded it: a later time over the same audio, which is the hit that
            // reads the file's tags again. A file whose time and size did not change is not opened.
            entry.FingerprintV1 = Program.ComputeFingerprintV1(path, new FileInfo(path).Length, path, out _);
            entry.LastModified = File.GetLastWriteTimeUtc(path).AddMinutes(-5);
            Program.SaveResultsForStore(catalog, new ConcurrentDictionary<string, TrackEntry>(new[] { new KeyValuePair<string, TrackEntry>(path, entry) }));
            PeriodicSave? periodic = null; string? stoppedHash = null; FileStream? heldCatalog = null; int observed = 0;
            void Observe(string line)
            {
                if (!line.StartsWith("[CACHED", StringComparison.Ordinal) || Interlocked.Exchange(ref observed, 1) != 0) return;
                report["cached"] = true.ToString();
                var save = (Delegate?)typeof(ScanStop).GetField("_save", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
                var target = save?.Target ?? throw new InvalidOperationException("Main did not arm the no-store checkpoint.");
                periodic = target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Select(f => f.GetValue(target)).OfType<PeriodicSave>().Single();
                report["zeroPending"] = (periodic.SinceDurable == 0 && periodic.Attempts == 0).ToString();
                var onCtrl = typeof(ScanStop).GetMethod("OnCtrl", BindingFlags.Static | BindingFlags.NonPublic)!;
                report["handled"] = ((bool)onCtrl.Invoke(null, new object[] { 2 })!).ToString(); // CTRL_CLOSE_EVENT handler only
                var loaded = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, loaded);
                bool found = loaded.TryGetValue(path, out var saved);
                report["savedAtReturn"] = (found && saved!.Features?.Title == "Refreshed cached title").ToString();
                report["preserved"] = (found && saved!.AudioStreamSha256 == entry.AudioStreamSha256
                    && saved.Features?.Mfcc?.SequenceEqual(entry.Features.Mfcc!) == true).ToString();
                stoppedHash = Publication.Sha256Hex(catalog);
                // Deny replacement until Main returns: even a byte-identical second write must fail the fixture.
                heldCatalog = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read);
                onCtrl.Invoke(null, new object[] { 2 }); // another handler call must join the already settled save
            }
            Console.SetIn(new OnePathReader(path, () => Console.SetError(new LineHook(Console.Error, Observe))));
            try { InvokeMain(dir, catalog); }
            finally { heldCatalog?.Dispose(); }
            report["oneAttempt"] = (periodic?.Attempts == 1 && periodic.LastAttemptPending == 0).ToString();
            report["unchangedAfterMain"] = (stoppedHash != null && Publication.Sha256Hex(catalog) == stoppedHash).ToString();
            report["noStore"] = (typeof(Program).GetField("_storePath", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null) == null
                && Directory.GetFiles(dir, "*.db", SearchOption.AllDirectories).Length == 0).ToString();
            report["details"] = $"attempts={periodic?.Attempts}, pending={periodic?.LastAttemptPending}, exit={Environment.ExitCode}";
        }

        static void PersistentProbe(string dir, Dictionary<string, string> report, bool crash)
        {
            string catalog = Path.Combine(dir, "mbxmoods.json"), store = Path.Combine(dir, "truedat.db"), path = Path.Combine(dir, "absent.flac");
            using (StoreLog.Quiet())
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = Entry("Original") },
                    dir, "primary", true, "essentia", "stop-cli", "fixture", null, null);
                var publishError = StoreScan.Publish(store, catalog, out _);
                if (publishError != null) throw publishError;
            }
            long before;
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) before = os.Dal.Generation();
            PeriodicSave? periodic = null;
            StoreResultFile? snapshot = null;
            bool injected = false, startedStop = false, snapshotBeforeCleanup = false;
            using (var stop = new StopWaiter())
            {
                void Observe(string line)
                {
                    if (!injected && line.StartsWith("[skipped missing]", StringComparison.Ordinal))
                    {
                        injected = true;
                        // Read the callback's real closure; never manufacture a PeriodicSave or mutate its private fields.
                        var save = (Delegate?)typeof(ScanStop).GetField("_save", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
                        var target = save?.Target ?? throw new InvalidOperationException("The actual Main scan did not arm its stop callback.");
                        var values = target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Select(f => f.GetValue(target)).ToArray();
                        periodic = values.OfType<PeriodicSave>().SingleOrDefault()
                            ?? throw new InvalidOperationException("The armed Main callback no longer exposes one PeriodicSave; update read-only fixture discovery.");
                        var checkpoint = values.OfType<Func<CheckpointOutcome>>().SingleOrDefault()
                            ?? throw new InvalidOperationException("The armed Main callback no longer exposes one checkpoint; update read-only fixture discovery.");
                        ScanSink.Record(path, Entry("Pending update"));
                        bool previousFault = ImportCommand.FailRunOutcomeForTest;
                        try { ImportCommand.FailRunOutcomeForTest = true; periodic.SaveNow(checkpoint, force: true); }
                        finally { ImportCommand.FailRunOutcomeForTest = previousFault; }
                        report["injected"] = (periodic.PersistentFailure != null && ScanSink.Total.CheckpointFailures == 1 && ScanSink.Pending == 1).ToString();
                    }
                    else if (injected && !startedStop && line.Contains("[published from the store:"))
                    {
                        startedStop = true;
                        stop.Start(() => { if (StoreResult.TryRead(StoreResult.PathFor(store), out var record)) snapshot = record; });
                    }
                    else if (startedStop)
                    {
                        // First post-publication output is after EndFinal, before Main's outcome/report cleanup.
                        snapshotBeforeCleanup = stop.Wait();
                    }
                }
                // Main sets OutputEncoding before stdin, which can reset Console.Out/Error. Install hooks AFTER that.
                Console.SetIn(new OnePathReader(path, () =>
                {
                    if (crash) throw new InvalidOperationException(CrashReason);
                    Console.SetOut(new LineHook(Console.Out, Observe));
                    Console.SetError(new LineHook(Console.Error, Observe));
                }));
                InvokeMain(dir, catalog, store);
                if (startedStop) stop.FinishCtrlC();
                report["joined"] = stop.Joined.ToString();
                report["snapshot"] = (snapshotBeforeCleanup && snapshot != null && stop.Error == null).ToString();
                report["failed"] = (snapshot?.Outcome == StoreResult.OutcomeFailed).ToString();
                report["cause"] = (snapshot?.Reason?.Contains("fail-run-outcome") == true).ToString();
                report["exit"] = (snapshot?.ExitCode == 130).ToString();
                report["result"] = $"{snapshot?.Outcome}; exit {snapshot?.ExitCode}; {snapshot?.Reason}";
                report["pending"] = (ScanSink.Pending == 1).ToString();
                report["oneAttempt"] = (periodic?.Attempts == 1 && ScanSink.Total.CheckpointFailures == 1).ToString();
                long committed;
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) committed = os.Dal.Generation();
                report["committed"] = (committed == before).ToString();
                string publishedHash = Publication.Sha256Hex(catalog);
                report["publishedFacts"] = (snapshot?.Store.Generation == committed && snapshot?.Export.Generation == committed
                    && snapshot?.Export.Performed == true && snapshot?.Export.Catalog?.Sha256 == publishedHash).ToString();
                report["publicationDetails"] = $"store={snapshot?.Store.Generation}, exported={snapshot?.Export.Generation}, committed={committed}, performed={snapshot?.Export.Performed}, catalog hash={snapshot?.Export.Catalog?.Sha256}, actual hash={publishedHash}";
                var entries = StoreTransfer.ReadEntries(store);
                report["original"] = (entries.TryGetValue(path, out var entry) && entry.Features?.Title == "Original").ToString();
                report["durability"] = $"pending={ScanSink.Pending}, attempts={periodic?.Attempts}, checkpoint failures={ScanSink.Total.CheckpointFailures}, generation={before}->{committed}, title={entry?.Features?.Title}";
                report["setup"] = $"injected={injected}, final publication={startedStop}, joined={stop.Joined}, snapshot={snapshotBeforeCleanup}, stop error={stop.Error}";
            }
        }
    }
}

