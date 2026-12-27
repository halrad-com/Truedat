using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Truedat
{
    internal static class QuickVerifySelfTest
    {
        static void RankingOrder(Action<bool, string> assert)
        {
            TrackEntry Copy(string codec, int bitrate, int rate, int depth) => new TrackEntry
                { Features = new TrackFeatures(), FingerprintV1 = new Program.FingerprintV1 { Codec = codec, Bitrate = bitrate, SampleRate = rate, BitDepth = depth } };
            string Winner(TrackEntry a, TrackEntry b, out string rule)
            {
                var (order, why) = DuplicateRanking.Compare("a", "b", p => p == "a" ? a : b, 0);
                rule = why;
                return order > 0 ? "a" : "b";
            }
            var won = Winner(Copy("mp3", 320, 44100, 0), Copy("mp3", 128, 48000, 0), out var by);
            assert(won == "a" && by == "bitrate", $"ranking: of two lossy copies the higher bitrate is kept, whatever the sample rate ({won} by {by})");
            won = Winner(Copy("mp3", 320, 44100, 0), Copy("aac", 128, 44100, 16), out by);
            assert(won == "a" && by == "bitrate", $"ranking: a bit depth stated for a lossy copy does not beat a higher bitrate ({won} by {by})");
            won = Winner(Copy("mp3", 192, 44100, 0), Copy("mp3", 192, 48000, 0), out by);
            assert(won == "b" && by == "sampleRate", $"ranking: at the same bitrate the sample rate decides ({won} by {by})");
            won = Winner(Copy("flac", 700, 48000, 16), Copy("flac", 900, 44100, 16), out by);
            assert(won == "a" && by == "sampleRate", $"ranking: of two lossless copies the sample rate still comes before the bitrate ({won} by {by})");
            won = Winner(Copy("ape", 700, 44100, 16), Copy("mp3", 320, 48000, 0), out by);
            assert(won == "a" && by == "lossless", $"ranking: an APE file is lossless ({won} by {by})");
        }

        internal static void Run(Action<bool, string> assert)
        {
            ReportWriteFailures(assert);
            RankingOrder(assert);
            var dir = Path.Combine(SelfTestTemp.Root, "quick-cli-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string At(string name) => Path.Combine(dir, name);
            string catalog = At("mbxmoods.json"), report = At("mbxmoods-verify-quick.csv");
            string Q(string path) => "\"" + path + "\"";
            string Child(string flags, out int exit) => ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath,
                dir, "--no-config --no-store --moods " + Q(catalog) + " " + flags, out exit);
            const string quick = "--verify --quick";
            foreach (var invalid in new[] { "--quick", quick + " --backfill", quick + " --duplicates", quick + " --chunk 1/2" })
            {
                Child(invalid, out int refused);
                assert(refused == 2, "quick: incompatible options refused " + invalid);
            }
            string said = Child(quick, out int code);
            assert(code == 2 && !File.Exists(report), "quick: missing catalog refused");
            assert(said.Contains("--moods <path>"), "quick: a catalog that is not there says how to name one");
            said = Child("--verify", out code);
            assert(code == 2 && said.Contains("--moods <path>"), "quick: so does the full check");
            string first = At("first,track.mp3"), second = At("second.mp3");
            File.WriteAllBytes(first, new byte[] { 1, 2 });
            File.WriteAllBytes(second, new byte[] { 3, 4 });
            var stamp = File.GetLastWriteTimeUtc(first);
            File.SetLastWriteTimeUtc(second, stamp);
            var truncated = new DateTime(stamp.Ticks - stamp.Ticks % TimeSpan.TicksPerSecond);
            string date = truncated.ToString("s", CultureInfo.InvariantCulture);
            Dictionary<string, object> Entry(long bytes) => new Dictionary<string, object> {
                ["lastModified"] = date, ["audioStreamSha256"] = new string('a', 64),
                ["fingerprint.v1"] = new { fileSize = bytes }
            };
            string Part(string path, int count) => JsonSerializer.Serialize(new {
                totalTrackCount = count, trackCount = 1, tracks = new Dictionary<string, object> { [path] = Entry(2) }
            });
            File.WriteAllText(catalog + ".1", Part(first, 2));
            Child(quick, out code);
            assert(code == 2 && !File.Exists(report), "quick: incomplete catalog refused");
            File.WriteAllText(catalog + ".3", Part(second, 2));
            Child(quick, out code);
            assert(code == 2 && !File.Exists(report), "quick: gap in numbered parts refused");
            File.Move(catalog + ".3", catalog + ".2");
            string output = Child(quick + " --audit", out code);
            assert(code == 0 && File.ReadAllLines(report).Length == 3 && output.Contains(catalog),
                "quick: numbered parts and zoneless times, prints the resolved catalog");
            assert(File.Exists(At("truedat.log")) && File.ReadAllText(At("truedat.log")).Contains("matched: 2"),
                "quick: audit records counts");
            assert(output.Contains("Log:") && output.Contains(At("truedat.log")), "quick: an audit run names its log");
            if (File.Exists(report))
            {
                using (File.Open(report, FileMode.Open, FileAccess.Read, FileShare.None))
                    output = Child(quick, out code);
                assert(code == 5 && output.Contains("matched: 2"), "quick: locked report exits cannot-write after counts");
            }
            var check = new QuickVerify();
            assert(check.Check(first, stamp, 2) == QuickVerify.Matched &&
                File.ReadAllText(report).Contains(Program.CsvEscape(first)), "quick: matching metadata and quoted paths");
            assert(check.Check(first, stamp, 3) == QuickVerify.Updated &&
                check.Check(first, stamp.AddSeconds(-1), 2) == QuickVerify.Updated, "quick: either size or time can change");
            assert(check.Check(first, default, 2) == QuickVerify.Unknown && check.Check(first, stamp, 0) == QuickVerify.Unknown,
                "quick: incomplete metadata cannot certify a match");
            var entry = new TrackEntry { LastModified = stamp, FingerprintV1 = new Program.FingerprintV1 { FileSize = 2 } };
            assert(Program.SameFileMetadata(entry, stamp, 2) && !Program.SameFileMetadata(entry, stamp, 3),
                "quick: a size change with a preserved timestamp cannot use the scan's first cache tier");
            assert(check.Check(first, truncated.AddMilliseconds(999), 2) == QuickVerify.Matched,
                "quick: scan and quick ignore subsecond differences and never shift zoneless ticks");
            assert(!new Program.DupGroup().Eligible(first), "quick: unchecked copies cannot be keepers");
            File.WriteAllText(catalog, Part(first, 1).Replace("\"trackCount\":1", "\"trackCount\":2"));
            Child(quick, out code);
            assert(code == 2, "quick: wrong track count refused");
            File.WriteAllText(catalog, Part(first + "\0", 1));
            Child(quick, out code);
            assert(code == Program.VerifyFoundExit && File.ReadAllLines(report).Last().StartsWith("ERROR,"),
                "quick: invalid file path is a finding, not a lost drive");
            var offline = Enumerable.Range('A', 26).Select(i => (char)i + @":\")
                .FirstOrDefault(root => !Environment.GetLogicalDrives().Contains(root, StringComparer.OrdinalIgnoreCase));
            if (offline != null)
            {
                File.WriteAllText(catalog, Part(offline + "missing.mp3", 1));
                Child(quick, out code);
                assert(code == 3 && File.ReadAllLines(report).Last().StartsWith("UNAVAILABLE,"),
                    "quick: unreachable root exits source-unreachable");
                string away = "--no-config --no-store --moods " + Q(offline + @"lib\mbxmoods.json") + " ";
                string exe = ExecutableHost.CurrentExecutablePath;
                ListRecordSelfTest.RunChild(exe, dir, away + quick, out int quickAway);
                ListRecordSelfTest.RunChild(exe, dir, away + "--verify", out int fullAway);
                assert(quickAway == 3 && fullAway == 3,
                    $"quick: a catalog on a drive that does not answer is source unreachable for both checks (quick {quickAway}, full {fullAway})");
            }

            // Give the updated copy a usable fingerprint. The other has only a recorded size.
            var favorite = Entry(3);
            favorite["fingerprint.v1"] = new { fileSize = 3, audioHead64kMd5 = new string('a', 32) };
            var tracks = new Dictionary<string, object> { [first] = favorite, [second] = Entry(2) };
            string manifest = At("dupes.json"), playlist = At("extras.m3u8");
            string dup = "--duplicates --manifest " + Q(manifest) + " --losers-m3u " + Q(playlist);
            File.WriteAllText(catalog, JsonSerializer.Serialize(new { tracks }));
            output = Child(dup, out code);
            assert(code == 0 && output.Contains("[updated]") && !output.Contains("[matched]"),
                "quick: only exceptions are marked on duplicate console rows");
            assert(output.Contains("Files checked against the catalog"), "quick: the duplicate report says what its file counts are");
            // A row whose file could not be checked says why.
            assert(Program.FileStateTag(QuickVerify.Matched, null) == "" && Program.FileStateTag(QuickVerify.Missing, null) == " [missing]"
                && Program.FileStateTag(QuickVerify.Updated, "") == " [updated]",
                "quick: a matched copy carries no mark, and a state with no reason is the state alone");
            assert(Program.FileStateTag(QuickVerify.Error, "Access to the path is denied.") == " [error: Access to the path is denied.]"
                && Program.FileStateTag(QuickVerify.Unavailable, "The device is not ready.") == " [unavailable: The device is not ready.]",
                "quick: a copy that could not be checked shows why on its duplicate row");
            assert(File.ReadAllLines(At("mbxmoods-duplicates.csv")).Any(line => line.Contains(",updated,updated,")),
                "quick: duplicate CSV includes file state");
            using (var doc = JsonDocument.Parse(File.ReadAllText(manifest)))
            {
                var rows = doc.RootElement.GetProperty("classes")[0].GetProperty("rows");
                assert(rows[0].GetProperty("fileState").GetString() == "updated" &&
                    !rows[0].GetProperty("keeper").GetBoolean() && rows[1].GetProperty("keeper").GetBoolean(),
                    "quick: manifest protects the only matched copy");
            }
            assert(File.ReadAllLines(playlist).Length == 1, "quick: removal playlist excludes the updated copy and survivor");
            string machine = At("mbxmoods-duplicates.json");
            using (var doc = JsonDocument.Parse(File.ReadAllText(machine)))
            {
                var copies = doc.RootElement.GetProperty("groups")[0].GetProperty("members");
                assert(copies[0].TryGetProperty("decisionReason", out var why) && why.GetString() == "updated" &&
                    copies[1].GetProperty("decisionReason").GetString() == "onlyMatch" &&
                    !copies.EnumerateArray().Any(m => m.TryGetProperty("provisionalRank", out _)),
                    "duplicates: default explains exclusions and the sole match without provisional ranks");
            }
            Child("--provisional-rank", out code);
            assert(code == 2, "duplicates: provisional ranking requires --duplicates");
            string provisional = dup + " --provisional-rank";
            output = Child(provisional, out code);
            assert(code == 0 && output.Contains("provisional #1") && output.Contains("file size"),
                "duplicates: opt-in catalog ranking is clearly labeled and explained");
            if (code == 0)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(machine));
                var copies = doc.RootElement.GetProperty("groups")[0].GetProperty("members");
                assert(copies[0].GetProperty("provisionalRank").GetInt32() == 1 &&
                    copies[0].GetProperty("provisionalReason").GetString() == "fileSize" &&
                    !copies[0].TryGetProperty("keeper", out _) && copies[1].GetProperty("keeper").GetBoolean() &&
                    copies[1].GetProperty("provisionalRank").GetInt32() == 2 && File.ReadAllLines(playlist).Length == 1,
                    "duplicates: stale catalog favorite cannot replace the only match");
                using var hub = JsonDocument.Parse(File.ReadAllText(manifest));
                var cls = hub.RootElement.GetProperty("classes")[0];
                var row = cls.GetProperty("rows")[0];
                assert(cls.GetProperty("columns").EnumerateArray().Any(c => c.GetProperty("label").GetString() == "Provisional rank") &&
                    row.GetProperty("provisionalRank").GetInt32() == 1 && !row.GetProperty("keeper").GetBoolean() &&
                    row.GetProperty("decisionReason").GetString() == "updated",
                    "duplicates: review manifest separates the catalog rank from the keeper");
                assert(File.ReadLines(At("mbxmoods-duplicates.csv")).First().Contains("provisionalRank,provisionalReason") &&
                    File.ReadAllText(At("dupes.html")).Contains("\"provisionalRank\":1"),
                    "duplicates: CSV and offline review preserve provisional evidence");
            }
            // With two real choices, a higher-ranked stale copy still cannot change the playlist.
            string third = At("third.mp3");
            File.Copy(second, third);
            tracks[third] = Entry(2);
            File.WriteAllText(catalog, JsonSerializer.Serialize(new { tracks }));
            Child(dup, out code);
            var baseline = File.ReadAllLines(playlist);
            Child(provisional, out code);
            assert(code == 0 && baseline.Length == 2 && baseline[1] == second &&
                File.ReadAllLines(playlist).SequenceEqual(baseline),
                "duplicates: provisional ranking leaves the actual removal playlist unchanged");
            // A new search must never point the Hub at the prior interactive page.
            string companion = At("dupes.html");
            string previousPage = File.ReadAllText(companion);
            File.AppendAllText(second, "changed");
            using (File.Open(companion, FileMode.Open, FileAccess.Read, FileShare.Read))
                output = Child(dup, out code);
            using (var hub = JsonDocument.Parse(File.ReadAllText(manifest)))
            {
                var fresh = hub.RootElement;
                var row = fresh.GetProperty("classes")[0].GetProperty("rows")[1];
                assert(code == 5 && output.Contains("dupes.html") && !output.Contains("Interactive page:") &&
                    File.ReadAllText(companion) == previousPage && row.GetProperty("fileState").GetString() == "updated" &&
                    !fresh.GetProperty("source").TryGetProperty("reviewHtml", out _),
                    "duplicates: a locked companion fails the run and the fresh manifest has no stale link");
            }
            // A stale playlist must not be reported as a successful export.
            File.WriteAllLines(playlist, new[] { "#EXTM3U", second });
            using (File.Open(playlist, FileMode.Open, FileAccess.Read, FileShare.Read))
                output = Child(dup, out code);
            assert(code == 5 && output.Contains("extras.m3u8") && !output.Contains("Losers playlist:") &&
                File.ReadAllLines(playlist).Last() == second,
                "duplicates: a locked removal playlist fails the run and preserves its old contents");
            using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
                output = Child(dup, out code);
            assert(code == 5 && output.Contains("dupes.json") && !output.Contains("Review manifest:"),
                "duplicates: a locked manifest cannot be reported as a successful publication");
            Child(dup, out code);
            using (var hub = JsonDocument.Parse(File.ReadAllText(manifest)))
                assert(code == 0 && hub.RootElement.GetProperty("source").GetProperty("reviewHtml").GetString() == "dupes.html" &&
                    File.ReadAllText(companion) != previousPage && File.ReadAllLines(playlist).Length == 1 &&
                    !Directory.EnumerateFiles(dir, "*.tmp").Any(),
                    "duplicates: a retry restores the link, refreshes the playlist and leaves no temporary reports");

            tracks.Remove(third);
            File.WriteAllText(catalog, JsonSerializer.Serialize(new { tracks }));
            File.Delete(second);
            var original = File.ReadAllText(catalog);
            Child(quick, out code);
            assert(code == Program.VerifyFoundExit && File.ReadAllText(report).Contains("MISSING,") &&
                File.ReadAllText(catalog) == original && !File.Exists(At("mbxmoods-verify.csv")),
                "quick: findings replace the quick report alone, never the catalog or full verification");
            Child(dup, out code);
            using var reportJson = JsonDocument.Parse(File.ReadAllText(At("mbxmoods-duplicates.json")));
            var members = reportJson.RootElement.GetProperty("groups")[0].GetProperty("members");
            assert(members.EnumerateArray().All(m => !m.TryGetProperty("keeper", out _)) &&
                members[1].GetProperty("fileState").GetString() == "missing" && File.ReadAllLines(playlist).Length == 1,
                "quick: all flagged means no keeper or removal candidates");
            Child(provisional, out code);
            using var offlineReport = JsonDocument.Parse(File.ReadAllText(machine));
            var ranked = offlineReport.RootElement.GetProperty("groups")[0].GetProperty("members");
            assert(code == 0 && ranked.EnumerateArray().All(m => m.TryGetProperty("provisionalRank", out _) &&
                !m.TryGetProperty("keeper", out _)) && File.ReadAllLines(playlist).Length == 1,
                "duplicates: an offline group can be ranked without any keeper or removal candidates");
            TestScanRefreshesSize(assert);
        }

        /// <summary>Through each kind of scan: a file whose size changed while its time was kept is not taken as unchanged, and
        /// the scan records the size it has now.</summary>
        static void TestScanRefreshesSize(Action<bool, string> assert)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            { Console.WriteLine("  NOT RUN  quick: a size change through a scan: needs essentia_streaming_extractor_music.exe beside the test binary"); return; }
            var root = Path.Combine(SelfTestTemp.Root, "quick-scan-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            try
            {
                var lib = Directory.CreateDirectory(Path.Combine(root, "Library")).FullName;
                var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
                var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
                var track = Path.Combine(music, "tone.wav");
                DeferPublishSelfTest.Tone(track, 440);
                var catalog = Path.Combine(lib, Program.MoodsFileName);
                var xml = Path.Combine(lib, "iTunes Music Library.xml");
                File.WriteAllText(xml,
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n"
                    + "\t\t<key>1</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>1</integer>\n\t\t\t<key>Name</key><string>tone</string>\n"
                    + "\t\t\t<key>Artist</key><string>Fixture</string>\n\t\t\t<key>Total Time</key><integer>40000</integer>\n"
                    + "\t\t\t<key>Location</key><string>" + new Uri(track).AbsoluteUri + "</string>\n\t\t</dict>\n\t</dict>\n</dict>\n</plist>\n");
                string Q(string v) => "\"" + v + "\"";
                string common = "--no-config --no-store --stage-dir " + Q(stage) + " -p 1 ";
                string Scan(string how) => SmfmCaptureSelfTest.Child(exe, lib, common + how, out _, out _);
                long Recorded()
                {
                    var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    Program.LoadExistingMoodsForStore(catalog, held);
                    return held.Values.FirstOrDefault()?.FingerprintV1?.FileSize ?? -1;
                }
                // A chunk a player skips, added after the audio, with the file's time put back: what a tag editor that keeps times does.
                void Grow()
                {
                    var stamp = File.GetLastWriteTimeUtc(track);
                    using (var f = new FileStream(track, FileMode.Open, FileAccess.ReadWrite))
                    {
                        var pad = new byte[8 + 64];
                        pad[0] = (byte)'J'; pad[1] = (byte)'U'; pad[2] = (byte)'N'; pad[3] = (byte)'K'; pad[4] = 64;
                        f.Seek(0, SeekOrigin.End);
                        f.Write(pad, 0, pad.Length);
                        int riff = (int)(f.Length - 8);
                        f.Seek(4, SeekOrigin.Begin);
                        f.Write(BitConverter.GetBytes(riff), 0, 4);
                    }
                    File.SetLastWriteTimeUtc(track, stamp);
                }
                void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "quick: " + what + (ok ? "" : "  [fixture kept: " + root + "]")); }

                string one = "--analyze-file " + Q(track) + " --moods " + Q(catalog);
                var first = Scan(one);
                Check(Recorded() == new FileInfo(track).Length, $"a first analysis records the file's size ({Recorded()}; {first.Trim()})");
                foreach (var kind in new[] { new[] { "a one-file run", one }, new[] { "a folder scan", "--folder " + Q(music) + " --moods " + Q(catalog) }, new[] { "a library scan", Q(xml) } })
                {
                    Grow();
                    long now = new FileInfo(track).Length;
                    var told = Scan(kind[1]);
                    Check(Recorded() == now, $"{kind[0]} of a file that grew with its time kept records the size it has now ({Recorded()} of {now}; {told.Trim()})");
                }
            }
            catch (Exception ex) { keep = true; assert(false, "quick: the scans over a size change threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { if (!keep) try { Directory.Delete(root, true); } catch { } }
        }

        // A report write that fails is a full disk or a file that cannot be written only when the error says so;
        // any other error is a bug in truedat, exit 1, and must not tell the person to close a file.
        static void ReportWriteFailures(Action<bool, string> assert)
        {
            var bug = new NullReferenceException("boom");
            var held = new IOException("in use", unchecked((int)0x80070020));
            var full = new IOException("no room", unchecked((int)0x80070070));
            var plain = new IOException("plain");
            var denied = new UnauthorizedAccessException("denied");
            assert(Program.ReportWriteFailureKind(bug) == Failure.Kind.Crash && Failure.ExitFor(Failure.Kind.Crash) == 1,
                "duplicates: an error that is not about writing is a bug, exit 1");
            assert(Program.ReportWriteFailureKind(held) == Failure.Kind.CannotWrite, "duplicates: a file held open cannot be written");
            assert(Program.ReportWriteFailureKind(denied) == Failure.Kind.CannotWrite, "duplicates: a denied file cannot be written");
            assert(Program.ReportWriteFailureKind(plain) == Failure.Kind.CannotWrite, "duplicates: any other I/O error cannot be written");
            assert(Program.ReportWriteFailureKind(full) == Failure.Kind.OutOfSpace, "duplicates: a full disk is out of space");
            string path = Path.Combine(Path.GetTempPath(), "dupes.json");
            string log = Path.Combine(Path.GetTempPath(), "truedat.log");
            string withLog = Program.ReportWriteFailureSentence(Failure.Kind.Crash, path, bug, log);
            assert(withLog.Contains(path) && withLog.Contains("bug in truedat") && withLog.Contains("The details are in " + log),
                "duplicates: a bug names the report and where its details went: " + withLog);
            string noLog = Program.ReportWriteFailureSentence(Failure.Kind.Crash, path, bug, null);
            assert(noLog.Contains("bug in truedat") && noLog.Contains("NullReferenceException") && noLog.Contains("boom"),
                "duplicates: a bug with no log names the error: " + noLog);
            string disk = Program.ReportWriteFailureSentence(Failure.Kind.OutOfSpace, path, full, null);
            assert(disk.Contains(path) && disk.Contains("disk is full"), "duplicates: a full disk says so: " + disk);
            string locked = Program.ReportWriteFailureSentence(Failure.Kind.CannotWrite, path, held, null);
            assert(locked.Contains(path) && locked.Contains("in use") && !locked.Contains("bug"),
                "duplicates: a held file names the report and the error: " + locked);
        }
    }
}
