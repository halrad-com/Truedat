using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Truedat
{
    /// <summary>The scan loops: what a stop leaves in the progress file, how a run ended by its budget is reported, what a
    /// scan reads from a file that did not change, and what it does not do twice: wait for a held report file, list a walked
    /// folder, copy a track its length rules out. Also the review list's silent conclusion and a staged file's recorded time.</summary>
    internal static class ScanLoopSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Scan loops: a stop leaves the progress file final, a spent budget is a stopped run, an unchanged file is not opened");
            Guard(assert, "silent", SilentIsTheExtractorsWord);
            Guard(assert, "held", HeldReportFileIsWaitedForOnce);
            Guard(assert, "staged", StagedTimeIsFromBeforeTheCopy);
            Guard(assert, "stop", StopLeavesProgressFinal);
            Guard(assert, "break", BreakLeavesProgressStopped);
            Guard(assert, "budget", BudgetStopIsAStoppedRun);
            Guard(assert, "length", LengthSkipComesBeforeTheCopy);
            Guard(assert, "unchanged", UnchangedFileIsNotOpened);
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>> test)
        {
            try { test(assert); }
            catch (Exception ex) { assert(false, $"scan loops ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static string NewDir(string label)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "scanloop-" + label + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static string Q(string s) => "\"" + s + "\"";

        static bool HasExtractor => File.Exists(Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? ".", "essentia_streaming_extractor_music.exe"));

        static void Tone(string path, double hz, int seconds)
        {
            const int rate = 44100;
            int n = rate * seconds;
            using var w = new BinaryWriter(File.Create(path));
            w.Write(0x46464952); w.Write(36 + n * 2); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(0x61746164); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(6000 * Math.Sin(2 * Math.PI * hz * i / rate) * (i % 22050 < 11025 ? 1 : 0.4)));
        }

        /// <summary>The progress file's state word, or null while the file is not there or is being replaced.</summary>
        static string? ProgressState(string path, out long done)
        {
            done = -1;
            try
            {
                if (!File.Exists(path)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                done = doc.RootElement.GetProperty("done").GetInt64();
                return doc.RootElement.GetProperty("state").GetString();
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException) { return null; }
        }

        // ---- a stop that ends the process: the progress file's last line

        /// <summary>Runs one stop with a progress file in force and returns the state the file is left in, read after a wait
        /// longer than the heartbeat's period.</summary>
        static string? StateAfterStop(string dir, string name, Action stop)
        {
            var path = Path.Combine(dir, name + ".json");
            var progress = ScanProgress.Start(path, DateTime.UtcNow.ToString("o"),
                () => new ScanProgress.Snapshot { Phase = "analyzing", State = ScanProgress.State.Running, Done = 1, Total = 3 }, 0.2)
                ?? throw new InvalidOperationException("the progress file could not be started");
            var previous = Program._progressActive;
            Program._progressActive = progress;
            try
            {
                stop();
                Thread.Sleep(900);
                return ProgressState(path, out _);
            }
            finally { Program._progressActive = previous; progress.Dispose(); ScanStop.EndFinal(); }
        }

        static void StopLeavesProgressFinal(Action<bool, string> assert)
        {
            var dir = NewDir("stop");
            try
            {
                var saved = StateAfterStop(dir, "saved", () =>
                {
                    ScanStop.Arm(_ => "saved", handleCtrlC: false);
                    ScanStop.Fire(null);
                });
                assert(saved == "stopped", $"scan loops: a stop that saved leaves the progress file saying stopped ({saved})");

                var threw = StateAfterStop(dir, "threw", () =>
                {
                    ScanStop.Arm(_ => throw new IOException("the catalog is held open"), handleCtrlC: false);
                    ScanStop.Fire(130);
                });
                assert(threw == "failed", $"scan loops: a stop whose save threw leaves the progress file saying failed ({threw})");

                var notDurable = StateAfterStop(dir, "not-durable", () =>
                {
                    var save = new PeriodicSave(Stopwatch.StartNew(), 3600, _ => { }, retryDelaySecs: 0);
                    ScanStop.Arm(code => ScanStop.SaveNow(save, () => CheckpointOutcome.Failed("catalog", new IOException("the catalog is held open")), code, null), handleCtrlC: false);
                    ScanStop.Fire(130);
                });
                assert(notDurable == "failed", $"scan loops: a stop whose checkpoint failed leaves the progress file saying failed ({notDurable})");

                var joined = StateAfterStop(dir, "joined", () =>
                {
                    ScanStop.Arm(_ => "not expected", handleCtrlC: false);
                    ScanStop.BeginFinal();
                    var stop = Task.Run(() => ScanStop.Fire(null));
                    stop.Wait(200);
                    ScanStop.EndFinal();
                    stop.Wait(5000);
                });
                assert(joined == "stopped", $"scan loops: a stop during the final writes leaves the progress file saying stopped ({joined})");

                var joinedFailed = StateAfterStop(dir, "joined-failed", () =>
                {
                    ScanStop.Arm(_ => "not expected", handleCtrlC: false);
                    ScanStop.BeginFinal();
                    var stop = Task.Run(() => ScanStop.Fire(null));
                    stop.Wait(200);
                    ScanStop.EndFinal(null, saveFailed: true);
                    stop.Wait(5000);
                });
                assert(joinedFailed == "failed", $"scan loops: a stop during final writes that failed leaves the progress file saying failed ({joinedFailed})");

                var after = StateAfterStop(dir, "after", () =>
                {
                    ScanStop.Arm(_ => "not expected", handleCtrlC: false);
                    ScanStop.BeginFinal();
                    ScanStop.EndFinal();
                    ScanStop.Fire(130);
                });
                assert(after == "stopped", $"scan loops: a stop after the final writes, before the scan's own last line, leaves the progress file saying stopped ({after})");
            }
            finally
            {
                global::Truedat.Store.StoreResult.ResetScanForTest();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // ---- --budget: a run its budget ended with tracks left is a stopped run

        /// <summary>A library XML that lists <paramref name="files"/>, each with the length given.</summary>
        static string LibraryXml(string lib, string[] files, int[] seconds)
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n");
            for (int i = 0; i < files.Length; i++)
            {
                sb.Append("\t\t<key>").Append(i + 1).Append("</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>").Append(i + 1).Append("</integer>\n")
                  .Append("\t\t\t<key>Name</key><string>").Append(Path.GetFileNameWithoutExtension(files[i])).Append("</string>\n")
                  .Append("\t\t\t<key>Artist</key><string>Fixture</string>\n\t\t\t<key>Total Time</key><integer>").Append(seconds[i] * 1000L).Append("</integer>\n")
                  .Append("\t\t\t<key>Location</key><string>").Append(new Uri(files[i]).AbsoluteUri).Append("</string>\n\t\t</dict>\n");
            }
            sb.Append("\t</dict>\n</dict>\n</plist>\n");
            var xml = Path.Combine(lib, "iTunes Music Library.xml");
            File.WriteAllText(xml, sb.ToString());
            return xml;
        }

        /// <summary>The outcome word of the run record a scan left under <paramref name="lib"/>, or a note that none is there.</summary>
        static string RecordOutcome(string lib)
        {
            var record = Directory.GetFiles(lib, "store-result.json", SearchOption.AllDirectories).FirstOrDefault();
            if (record == null) return "no run record";
            using var doc = JsonDocument.Parse(File.ReadAllText(record));
            return doc.RootElement.GetProperty("outcome").GetString() ?? "";
        }

        static void BudgetStopIsAStoppedRun(Action<bool, string> assert)
        {
            if (!HasExtractor)
            {
                Console.WriteLine("  NOT RUN  --budget through a real scan: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            var root = NewDir("budget");
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "scan loops: " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var lib = Path.Combine(root, "Library"); var music = Path.Combine(root, "music"); var stage = Path.Combine(root, "stage");
                Directory.CreateDirectory(lib); Directory.CreateDirectory(music); Directory.CreateDirectory(stage);
                var files = new string[4]; var seconds = new[] { 90, 80, 70, 60 };
                for (int i = 0; i < files.Length; i++) { files[i] = Path.Combine(music, "t" + i + ".wav"); Tone(files[i], 220 + 110 * i, seconds[i]); }
                var xml = LibraryXml(lib, files, seconds);
                var exe = typeof(Program).Assembly.Location;
                string common = "--no-config " + Q(xml) + " --no-store --stage-dir " + Q(stage) + " -p 1 --fixup-after-scan";

                var progress = Path.Combine(root, "progress.json");
                var log = ListRecordSelfTest.RunChild(exe, lib, common + " --budget 1s --progress " + Q(progress), out int exit);
                File.WriteAllText(Path.Combine(root, "budget.log"), log);
                var state = ProgressState(progress, out long done);
                Check(log.Contains("Budget reached") && done < 4, $"(fixture) the budget ends the run with tracks left ({done} of 4)");
                Check(state == "stopped", $"a run its budget ended with tracks left leaves the progress file saying stopped ({state})");
                var outcome = RecordOutcome(lib);
                Check(outcome == "interrupted", $"its run record says interrupted, as a stop asked for through the control file does ({outcome})");
                Check(log.Contains("Skipping post-scan fixup: this scan did not finish") && !log.Contains("=== Post-scan fixup ==="),
                    "no fixup runs after the budget is spent");
                Check(exit == 0, $"the exit code is the one a stop asked for gives ({exit})");

                var progress2 = Path.Combine(root, "progress2.json");
                var log2 = ListRecordSelfTest.RunChild(exe, lib, common + " --budget 30m --progress " + Q(progress2), out int exit2);
                File.WriteAllText(Path.Combine(root, "finish.log"), log2);
                var state2 = ProgressState(progress2, out long done2);
                var outcome2 = RecordOutcome(lib);
                Check(state2 == "finished" && done2 == 4 && outcome2 == "completed" && exit2 == 0,
                    $"a run that ends inside its budget is a finished scan (state {state2}, {done2} of 4, record {outcome2}, exit {exit2})");
                Check(log2.Contains("=== Post-scan fixup ==="), "the fixup runs after a scan that finished inside its budget");
            }
            finally
            {
                if (!keep) { try { Directory.Delete(root, true); } catch { } }
            }
        }

        // ---- a track its length rules out is skipped before anything of it is copied or hashed

        static void LengthSkipComesBeforeTheCopy(Action<bool, string> assert)
        {
            if (!HasExtractor)
            {
                Console.WriteLine("  NOT RUN  length skips through a real scan: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            var root = NewDir("length");
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "scan loops: " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var lib = Path.Combine(root, "Library"); var music = Path.Combine(root, "music"); var stage = Path.Combine(root, "stage");
                Directory.CreateDirectory(lib); Directory.CreateDirectory(music); Directory.CreateDirectory(stage);
                // Names outside ASCII: each file is copied to the stage folder before anything reads its audio.
                var files = new[] { Path.Combine(music, "long \u00e9.wav"), Path.Combine(music, "short \u00e9.wav"), Path.Combine(music, "kept \u00e9.wav") };
                var seconds = new[] { 700, 2, 6 };   // the lengths the library gives: past the ceiling, under the minimum, analyzed
                Tone(files[0], 220, 6); Tone(files[1], 330, 6); Tone(files[2], 440, 6);
                var xml = LibraryXml(lib, files, seconds);
                var exe = typeof(Program).Assembly.Location;
                var log = ListRecordSelfTest.RunChild(exe, lib, "--no-config " + Q(xml) + " --no-store --stage-dir " + Q(stage) + " -p 1 --audit --max-duration 600", out int exit);
                File.WriteAllText(Path.Combine(root, "scan.log"), log);

                var skippedFile = Path.Combine(lib, "mbxmoods-skipped.csv");
                var rows = File.Exists(skippedFile) ? File.ReadAllLines(skippedFile) : new string[0];
                string over = Program.OverLengthSkipReason(700, 600)!, tooShort = Program.ShortFileSkipReason(2, false, Program.ShortFileMaxSecs)!;
                bool overRow = rows.Count(r => r.Contains("long \u00e9.wav") && r.Contains(over)) == 1;
                bool shortRow = rows.Count(r => r.Contains("short \u00e9.wav") && r.Contains(tooShort)) == 1;
                Check(overRow, $"a track past --max-duration is skipped with its reason in the skip list (exit {exit}, {rows.Length} line(s))");
                Check(shortRow, $"a track under the minimum length is skipped with its reason in the skip list (exit {exit}, {rows.Length} line(s))");
                int staged = System.Text.RegularExpressions.Regex.Matches(log, "STAGE: ").Count;
                Check(staged == 1, $"a track its length rules out is not copied to the stage folder; the one analyzed is ({staged} STAGE line(s) for 3 tracks)");
                var catalog = Path.Combine(lib, "mbxmoods.json");
                Check(exit == 0 && File.Exists(catalog) && CatalogText(catalog, "kept \u00e9.wav", "title") == "kept \u00e9",
                    $"(fixture) the track of an allowed length is analyzed (exit {exit})");
            }
            finally
            {
                if (!keep) { try { Directory.Delete(root, true); } catch { } }
            }
        }

        // ---- a file whose time and size did not change is not opened by a --folder or --analyze-file scan

        /// <summary>One text field of the catalog entry whose path ends with <paramref name="fileName"/>, or a note that it is not there.</summary>
        static string CatalogText(string catalog, string fileName, string field)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(catalog));
            foreach (var t in doc.RootElement.GetProperty("tracks").EnumerateObject())
                if (t.Name.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
                    return t.Value.TryGetProperty(field, out var v) ? v.GetString() ?? "" : "";
            return "no entry";
        }

        /// <summary>Replaces <paramref name="from"/> with <paramref name="to"/> (the same length) wherever the file holds it as
        /// one-byte or two-byte text, and returns how many places changed. The file's size does not change.</summary>
        static int PatchText(string path, string from, string to)
        {
            var bytes = File.ReadAllBytes(path);
            int changed = 0;
            foreach (var encoding in new[] { Encoding.ASCII, Encoding.Unicode })
            {
                byte[] a = encoding.GetBytes(from), b = encoding.GetBytes(to);
                for (int i = 0; i + a.Length <= bytes.Length; i++)
                {
                    int k = 0;
                    while (k < a.Length && bytes[i + k] == a[k]) k++;
                    if (k < a.Length) continue;
                    Buffer.BlockCopy(b, 0, bytes, i, b.Length);
                    changed++; i += a.Length - 1;
                }
            }
            File.WriteAllBytes(path, bytes);
            return changed;
        }

        static void UnchangedFileIsNotOpened(Action<bool, string> assert)
        {
            if (!HasExtractor)
            {
                Console.WriteLine("  NOT RUN  an unchanged file through a real scan: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            var root = NewDir("unchanged");
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "scan loops: " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var music = Path.Combine(root, "music"); var stage = Path.Combine(root, "stage");
                Directory.CreateDirectory(music); Directory.CreateDirectory(stage);
                var song = Path.Combine(music, "a.wav");
                Tone(song, 330, 30);
                using (var tagged = TagLib.File.Create(song))
                {
                    tagged.Tag.Title = "Title One"; tagged.Tag.Performers = new[] { "Artist One" }; tagged.Tag.Genres = new[] { "Rock" };
                    tagged.Save();
                }
                var catalog = Path.Combine(root, "mbxmoods.json");
                var exe = typeof(Program).Assembly.Location;
                string folderScan = "--no-config --folder " + Q(music) + " --moods " + Q(catalog) + " --no-store --stage-dir " + Q(stage) + " -p 1";

                var first = ListRecordSelfTest.RunChild(exe, root, folderScan, out int exit);
                File.WriteAllText(Path.Combine(root, "first.log"), first);
                Check(exit == 0 && CatalogText(catalog, "a.wav", "title") == "Title One" && CatalogText(catalog, "a.wav", "genre") == "Rock",
                    $"(fixture) the first scan analyzes the file and records its tags (exit {exit}, title {CatalogText(catalog, "a.wav", "title")})");

                // Other tag text, the same size and the same modified time: nothing a scan sees without opening the file.
                var stamp = File.GetLastWriteTimeUtc(song);
                int patched = PatchText(song, "Title One", "Title Two");
                File.SetLastWriteTimeUtc(song, stamp);
                Check(patched > 0, $"(fixture) the title in the file is rewritten in place ({patched} places)");

                var second = ListRecordSelfTest.RunChild(exe, root, folderScan, out exit);
                File.WriteAllText(Path.Combine(root, "second.log"), second);
                var kept = CatalogText(catalog, "a.wav", "title");
                Check(exit == 0 && second.Contains("[CACHED] a.wav") && kept == "Title One",
                    $"a --folder scan does not read the tags of a file whose time and size did not change, and keeps the stored text (exit {exit}, title {kept})");

                var one = ListRecordSelfTest.RunChild(exe, root, "--no-config --analyze-file " + Q(song) + " --moods " + Q(catalog) + " --no-store --stage-dir " + Q(stage), out exit);
                File.WriteAllText(Path.Combine(root, "one.log"), one);
                kept = CatalogText(catalog, "a.wav", "title");
                Check(exit == 0 && kept == "Title One", $"--analyze-file does not read them either (exit {exit}, title {kept})");

                // Held open with no sharing, the file cannot be opened by anything: the scan still calls it current, and a genre
                // rule is answered from the stored genre.
                var rules = Path.Combine(root, "rules.json");
                File.WriteAllText(rules, "{\"schemaVersion\":1,\"rules\":[{\"kind\":\"genre\",\"action\":\"exclude\",\"value\":\"Rock\"}]}");
                using (new FileStream(song, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var held = ListRecordSelfTest.RunChild(exe, root, folderScan, out exit);
                    File.WriteAllText(Path.Combine(root, "held.log"), held);
                    Check(exit == 0 && held.Contains("[CACHED] a.wav"), $"a file held open by another program is still reported current (exit {exit})");

                    var ruled = ListRecordSelfTest.RunChild(exe, root, folderScan + " --exclusions " + Q(rules), out exit);
                    File.WriteAllText(Path.Combine(root, "ruled.log"), ruled);
                    Check(exit == 0 && ruled.Contains("[skipped excluded"), $"a genre rule uses the stored genre of a file that did not change (exit {exit})");
                }

                // A later modified time: the file changed, so its tags are read.
                File.SetLastWriteTimeUtc(song, stamp.AddSeconds(10));
                var third = ListRecordSelfTest.RunChild(exe, root, folderScan, out exit);
                File.WriteAllText(Path.Combine(root, "third.log"), third);
                var read = CatalogText(catalog, "a.wav", "title");
                Check(exit == 0 && third.Contains("[CACHED") && read == "Title Two",
                    $"a file whose modified time changed has its tags read (exit {exit}, title {read})");
            }
            finally
            {
                if (!keep) { try { Directory.Delete(root, true); } catch { } }
            }
        }

        // ---- a failed file is called silent only on the extractor's own words, never on words in its path

        static void SilentIsTheExtractorsWord(Action<bool, string> assert)
        {
            ReviewRecord After(string path, string reason)
            {
                var list = new ReviewLedger();
                return list.Upsert(new ReviewRecord { Path = path, Disposition = ReviewDisposition.Failed, Reason = reason, SizeMb = 8 }, DateTime.UtcNow, false);
            }

            const string song = @"D:\Music\Carols\Silent Night.mp3";
            var named = After(song, "AudioLoader: Could not open file \"" + song + "\", error = Permission denied");
            assert(named.State == ReviewState.Review && !ReviewLedgerRules.StopsAttempt(named, retryErrors: true),
                $"scan loops: a failure that names a file called Silent Night is not recorded as silent content, and --retry-errors tries it again ({named.State}: {named.StateReason})");

            var folder = After(@"D:\Music\The Silent Album\01.flac", @"Exception: The process cannot access the file 'D:\Music\The Silent Album\01.flac' because it is being used by another process.");
            assert(folder.State == ReviewState.Review, $"scan loops: a folder called Silent in the failure text is not silence either ({folder.State}: {folder.StateReason})");

            var listed = After("01.flac", @"File not found: D:\Music\silent\01.flac");
            assert(listed.State == ReviewState.Review, $"scan loops: a path the failure text gives in full, listed by its name alone, is not silence ({listed.State}: {listed.StateReason})");

            const string sentence = "File looks like a completely silent file... Aborting...";
            var silent = After(@"D:\Music\Carols\Silent Night.mp3", sentence);
            assert(silent.State == ReviewState.Auto && (silent.StateReason ?? "").Contains("silent") && ReviewLedgerRules.StopsAttempt(silent, retryErrors: false),
                $"scan loops: the extractor's own sentence for a file with no signal is still recorded as silent content ({silent.State}: {silent.StateReason})");

            const string odd = @"D:\Music\a completely silent file\01.flac";
            var fooled = After(odd, "AudioLoader: Could not open file \"" + odd + "\", error = No such file or directory");
            assert(fooled.State == ReviewState.Review, $"scan loops: a folder named with the extractor's own words does not make its files silent ({fooled.State}: {fooled.StateReason})");
        }

        // ---- a skip list or errors file another program holds open is waited for once in a run

        static void HeldReportFileIsWaitedForOnce(Action<bool, string> assert)
        {
            var dir = NewDir("held");
            TextWriter wasOut = Console.Out, wasError = Console.Error;
            try
            {
                foreach (var kind in new[] { "skipped", "errors" })
                {
                    var file = Path.Combine(dir, "mbxmoods-" + kind + ".csv");
                    // No path in the row: the review list and its counters are left alone.
                    void Append(string to)
                    {
                        if (kind == "skipped") Program.AppendSkipped(to, "", ".mp3", "not found");
                        else Program.AppendError(to, "", "Artist", "Title", "Exit code 1", 1.0, 10.0, "essentia", new object());
                    }
                    File.WriteAllText(file, "");
                    long first, second;
                    var printed = new StringWriter();
                    Console.SetOut(printed); Console.SetError(printed);
                    try
                    {
                        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                            var sw = Stopwatch.StartNew();
                            Append(file); first = sw.ElapsedMilliseconds;
                            sw.Restart();
                            Append(file); second = sw.ElapsedMilliseconds;
                        }
                        Append(file);
                    }
                    finally { Console.SetOut(wasOut); Console.SetError(wasError); }
                    int warnings = printed.ToString().Split('\n').Count(l => l.Contains("Warning"));
                    assert(first >= 1500 && second < 500,
                        $"scan loops: the {kind} file held open by another program is waited for once, not for every row (first {first} ms, second {second} ms)");
                    assert(warnings == 1 && printed.ToString().Contains(file) && printed.ToString().Contains("not written"),
                        $"scan loops: one line names the held {kind} file and says rows are not written while it is held ({warnings} warning lines)");
                    assert(File.ReadAllLines(file).Length == 2, $"scan loops: a row goes to the {kind} file again once the other program lets go of it ({File.ReadAllLines(file).Length} lines)");

                    var other = Path.Combine(dir, "other-" + kind + ".csv");
                    Append(other);
                    assert(File.Exists(other) && File.ReadAllLines(other).Length == 2, $"scan loops: another {kind} file is still written");
                }
            }
            finally
            {
                Console.SetOut(wasOut); Console.SetError(wasError);
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // ---- a staged file is recorded with the modified time it had before the copy

        static void StagedTimeIsFromBeforeTheCopy(Action<bool, string> assert)
        {
            var root = NewDir("staged");
            var previous = Program.AfterStageCopyForTest;
            try
            {
                // A name outside ASCII is staged even on a local drive.
                var song = Path.Combine(root, "caf\u00e9.wav");
                File.WriteAllText(song, "the bytes before the write");
                var before = new DateTime(DateTime.UtcNow.AddDays(-2).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                var after = before.AddHours(1);
                File.SetLastWriteTimeUtc(song, before);
                // Another program writes the file while the scan has its copy in hand.
                Program.AfterStageCopyForTest = source =>
                {
                    File.WriteAllText(source, "the bytes after the write!");
                    File.SetLastWriteTimeUtc(source, after);
                };
                var options = new Program.StageOptions { StageDir = Path.Combine(root, "stage") };
                using (var handle = Program.OpenStagedSource(song, options))
                {
                    bool staged = handle.Method.StartsWith("staged", StringComparison.Ordinal) && File.ReadAllText(handle.Path) == "the bytes before the write";
                    assert(staged, $"scan loops: (fixture) the file is staged, and its copy holds the bytes from before the write ({handle.Method})");
                    assert(handle.SourceLastWriteUtc == before,
                        $"scan loops: a file written while it is copied is recorded with the time its copied bytes had, so the next scan sees it changed (recorded {(handle.SourceLastWriteUtc == after ? "the time after the write" : handle.SourceLastWriteUtc == before ? "the time before the write" : "another time")})");
                }
            }
            finally
            {
                Program.AfterStageCopyForTest = previous;
                try { Directory.Delete(root, true); } catch { }
            }
        }

        // ---- the real command line: Ctrl+Break in a --folder run, the stop a console sends

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct StartupInfo
        {
            public int cb; public string? lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
            uint flags, IntPtr environment, string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        const uint CreateNewProcessGroup = 0x200, CtrlBreakEvent = 1;
        const int StartfUseStdHandles = 0x100;

        static void BreakLeavesProgressStopped(Action<bool, string> assert)
        {
            if (!HasExtractor)
            {
                Console.WriteLine("  NOT RUN  Ctrl+Break through a real scan: needs essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            // The event goes to a process group on the console this process is attached to.
            if (GetConsoleProcessList(new uint[1], 1) == 0)
            {
                Console.WriteLine("  NOT RUN  Ctrl+Break through a real scan: this process has no console to send the event on");
                return;
            }

            CheckBreakCheckpoint(assert, listWithStore: false);
            CheckBreakCheckpoint(assert, listWithStore: true);
        }

        static void CheckBreakCheckpoint(Action<bool, string> assert, bool listWithStore)
        {
            var mode = listWithStore ? "--file-list with store" : "--folder without store";
            var root = NewDir(listWithStore ? "break-list" : "break");
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "scan loops: " + mode + " " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }
            var pi = new ProcessInformation();
            try
            {
                var music = Path.Combine(root, "music");
                Directory.CreateDirectory(music); Directory.CreateDirectory(Path.Combine(root, "stage"));
                var hz = new[] { 220.0, 330.0, 440.0, 550.0 };
                for (int i = 0; i < hz.Length; i++) Tone(Path.Combine(music, "t" + i + ".wav"), hz[i], 150 - 10 * i);
                var files = Directory.GetFiles(music, "*.wav");
                var store = Path.Combine(root, "truedat.db");
                var moods = Path.Combine(root, "mbxmoods.json");
                var progress = Path.Combine(root, "progress.json");
                var input = " --folder " + Q(music) + " --no-store";
                if (listWithStore)
                {
                    var list = Path.Combine(root, "list.txt");
                    File.WriteAllLines(list, files);
                    input = " --file-list " + Q(list) + " --store " + Q(store);
                }
                var exe = typeof(Program).Assembly.Location;
                var args = "--no-config" + input + " --moods " + Q(moods) + " --stage-dir " + Q(Path.Combine(root, "stage")) + " -p 1";
                var command = new StringBuilder(Q(exe) + " " + args + " --progress " + Q(progress));

                using (var log = new FileStream(Path.Combine(root, "scan.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Inheritable))
                using (var nul = new FileStream(Path.Combine(root, "empty.in"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Inheritable))
                {
                    var si = new StartupInfo { dwFlags = StartfUseStdHandles };
                    si.cb = Marshal.SizeOf(si);
                    si.hStdInput = nul.SafeFileHandle.DangerousGetHandle();
                    si.hStdOutput = si.hStdError = log.SafeFileHandle.DangerousGetHandle();
                    // Its own process group: the event reaches the scan and nothing else on this console.
                    if (!CreateProcess(null, command, IntPtr.Zero, IntPtr.Zero, true, CreateNewProcessGroup, IntPtr.Zero, root, ref si, out pi))
                        throw new InvalidOperationException("could not start the scan (error " + Marshal.GetLastWin32Error() + ")");
                }

                long done = -1; string? state = null;
                var waited = Stopwatch.StartNew();
                while (waited.Elapsed < TimeSpan.FromSeconds(90) && WaitForSingleObject(pi.hProcess, 0) != 0)
                {
                    state = ProgressState(progress, out done);
                    if (done >= 1) break;
                    Thread.Sleep(200);
                }
                Check(done >= 1 && done < 4 && state == "running", $"(fixture) the scan is part way through when it is stopped (done {done}, state {state})");

                bool sent = GenerateConsoleCtrlEvent(CtrlBreakEvent, (uint)pi.dwProcessId);
                Check(sent, "(fixture) Ctrl+Break is sent to the scan" + (sent ? "" : " (error " + Marshal.GetLastWin32Error() + ")"));
                bool exited = WaitForSingleObject(pi.hProcess, 60000) == 0;
                Check(exited, "the scan ends after Ctrl+Break");
                if (!sent || !exited) return;

                var end = ProgressState(progress, out long endDone);
                Check(end == "stopped", $"Ctrl+Break leaves the progress file saying stopped ({end})");
                Check(endDone >= 1 && endDone < 4, $"the progress file keeps the count the scan reached ({endDone} of 4)");
                int entries = 0;
                if (File.Exists(moods))
                    using (var cat = JsonDocument.Parse(File.ReadAllText(moods)))
                        entries = cat.RootElement.GetProperty("tracks").EnumerateObject().Count();
                Check(entries >= 1 && entries < files.Length, $"the interrupted catalog holds part of the library ({entries} entries)");
                // The extractor the stop left behind can hold the log open a moment longer than the scan does.
                string output;
                using (var reader = new StreamReader(Store.StoreResult.OpenSnapshot(Path.Combine(root, "scan.log"))))
                    output = reader.ReadToEnd();
                Check(output.Contains("[Checkpoint saved in ") && !output.Contains("[Saved "),
                    "the checkpoint reports elapsed time without claiming a live track count");
                // A worker may add one more track after the stop captures the pending count.
                Check(Enumerable.Range(1, entries).Any(n => output.Contains($"Ctrl+Break: saved {n} completed analyses")),
                    $"the stop reports a positive count no greater than the {entries} tracks in the fresh catalog");
                if (end != "stopped" || entries == 0 || entries >= files.Length) return;

                // Progress may include a track that finished after the checkpoint snapshot.
                // Only the tracks that made it to disk can be cache hits on restart.
                if (listWithStore)
                {
                    using var db = Store.SqliteDb.OpenReadOnly(store);
                    var present = db.ExecScalar("SELECT count(*) FROM track_location WHERE state = 'present';");
                    Check(present == entries.ToString(), $"the store and catalog agree before restart ({present} vs {entries})");
                }

                var restart = Path.Combine(root, "restart.json");
                var logAfter = ListRecordSelfTest.RunChild(exe, root, args + " --progress " + Q(restart), out int exit);
                File.WriteAllText(Path.Combine(root, "restart.log"), logAfter);
                Check(exit == 0, $"restart exits successfully (exit {exit})");
                if (exit != 0) return;
                using var report = JsonDocument.Parse(File.ReadAllText(restart));
                var result = report.RootElement;
                var cached = result.GetProperty("cached").GetInt32();
                var analyzed = result.GetProperty("analyzed").GetInt32();
                Check(result.GetProperty("state").GetString() == "finished" && result.GetProperty("done").GetInt32() == files.Length
                    && result.GetProperty("failed").GetInt32() == 0, "restart finishes every track without failures");
                Check(cached == entries && analyzed == files.Length - entries,
                    $"restart reuses the {entries} saved tracks and analyzes only the rest ({cached} cached, {analyzed} analyzed)");
                using var catalog = JsonDocument.Parse(File.ReadAllText(moods));
                var keys = catalog.RootElement.GetProperty("tracks").EnumerateObject().Select(t => t.Name).ToArray();
                Check(keys.Length == files.Length && files.All(f => keys.Contains(f, StringComparer.OrdinalIgnoreCase)),
                    "the restarted catalog contains each original file exactly once");
            }
            finally
            {
                if (pi.hProcess != IntPtr.Zero)
                {
                    if (WaitForSingleObject(pi.hProcess, 0) != 0) { TerminateProcess(pi.hProcess, 1); WaitForSingleObject(pi.hProcess, 5000); }
                    CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
                }
                if (!keep)
                {
                    // The extractor the scan started can outlive it by a moment and holds its files until it ends.
                    for (int i = 0; i < 20 && Directory.Exists(root); i++)
                    {
                        try { Directory.Delete(root, true); } catch { Thread.Sleep(500); }
                    }
                }
            }
        }
    }
}
