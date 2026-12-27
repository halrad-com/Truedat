using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Scanning from a list of paths (<c>--file-list</c>): the entry a launcher uses to hand truedat
    /// the tracks it knows about, without the library XML.
    ///
    /// Three things had to hold for that to be usable as the normal way new tracks arrive: a path
    /// listed twice is analyzed once; several lists on one command line are all read; and a later
    /// library scan does not put an older XML's text over what a list scan read from the file.
    /// </summary>
    internal static class ListScanSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("List scans: each path once, every list read, and an older XML does not win");
            TestDedupe(assert);
            TestXmlText(assert);
            TestAbsolute(assert);
            TestCli(assert);
        }

        static void TestDedupe(Action<bool, string> assert)
        {
            string a = Path.Combine("D:" + Path.DirectorySeparatorChar, "Music", "a.flac");
            string b = Path.Combine("D:" + Path.DirectorySeparatorChar, "Music", "b.flac");
            var unique = Program.DedupePaths(new[] { a, b, a, a.ToUpperInvariant(), a.Replace(Path.DirectorySeparatorChar, '/'), b }, out int repeated);
            assert(unique.Count == 2 && repeated == 4, $"list-dedupe: one path in several spellings, several times, is one path ({unique.Count} kept, {repeated} repeats)");
            assert(unique.Count == 2 && unique[0] == a && unique[1] == b, "list-dedupe: the first spelling and the listed order are kept");
            var none = Program.DedupePaths(new[] { a, b }, out repeated);
            assert(none.Count == 2 && repeated == 0, "list-dedupe: a list with no repeats is returned as it is");
            assert(Program.DedupePaths(new string[0], out repeated).Count == 0 && repeated == 0, "list-dedupe: an empty list is an empty list");
        }

        /// <summary>A library scan takes a track's title, artist, album and genre from the XML. That is right when the XML
        /// is the newer of the two. A file written after the XML was written has text the XML cannot know about, and a
        /// list scan may already have read it from the file's tags.</summary>
        static void TestXmlText(Action<bool, string> assert)
        {
            var xmlWritten = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
            assert(!Program.XmlTextIsOlderThanFile(xmlWritten.AddHours(-1), xmlWritten), "list-xml: a file last written before the XML: the XML's text is current");
            assert(Program.XmlTextIsOlderThanFile(xmlWritten.AddHours(1), xmlWritten), "list-xml: a file written after the XML: the XML's text may be behind the file's");
            assert(!Program.XmlTextIsOlderThanFile(xmlWritten, xmlWritten), "list-xml: the same second is not 'after'");
            assert(!Program.XmlTextIsOlderThanFile(xmlWritten.AddHours(1), default(DateTime)), "list-xml: with no XML time known, the XML is used as before");

            var saved = Program.LibraryXmlWrittenUtc;
            try
            {
                Program.LibraryXmlWrittenUtc = xmlWritten;
                var held = new TrackEntry
                {
                    Features = new TrackFeatures { Artist = "Tag artist", Title = "Tag title", Album = "Tag album", Genre = "Tag genre", Bpm = 120 },
                    LastModified = xmlWritten.AddHours(1),
                };
                var listed = new ITunesTrack { TrackId = 7, Artist = "XML artist", Name = "XML title", Album = "XML album", Genre = "XML genre", Location = "x" };

                var newer = Program.RebuildCacheEntry(held, listed, xmlWritten.AddHours(1), null, null);
                assert(newer.Features.Title == "Tag title" && newer.Features.Artist == "Tag artist" && newer.Features.Album == "Tag album" && newer.Features.Genre == "Tag genre",
                    $"list-xml: a cached track whose file is newer than the XML keeps the text it already has ({newer.Features.Artist} - {newer.Features.Title})");
                assert(newer.Features.Bpm == 120 && newer.Features.TrackId == 7, "list-xml: and everything else about the cache hit is as before");

                var older = Program.RebuildCacheEntry(held, listed, xmlWritten.AddHours(-1), null, null);
                assert(older.Features.Title == "XML title" && older.Features.Artist == "XML artist",
                    $"list-xml: a cached track whose file is older than the XML takes the XML's text, as before ({older.Features.Artist} - {older.Features.Title})");

                var blank = new TrackEntry { Features = new TrackFeatures { Artist = "", Title = "", Album = "", Genre = "" } };
                var filled = Program.RebuildCacheEntry(blank, listed, xmlWritten.AddHours(1), null, null);
                assert(filled.Features.Title == "XML title" && filled.Features.Artist == "XML artist", "list-xml: an entry holding no text takes the XML's rather than staying empty");
            }
            finally { Program.LibraryXmlWrittenUtc = saved; }
        }

        /// <summary>A track is recorded under its full path. A path typed relative to the working folder is made full
        /// first: a bare file name would fail its identity check (the name the fingerprint records needs a folder), and
        /// a relative folder would write relative keys into the catalog.</summary>
        static void TestAbsolute(Action<bool, string> assert)
        {
            string cwd = Path.Combine("D:" + Path.DirectorySeparatorChar, "work");
            string rooted = Path.Combine("E:" + Path.DirectorySeparatorChar, "Music", "a.flac");
            assert(Program.AbsoluteScanPath("a.flac", cwd) == Path.Combine(cwd, "a.flac"), $"scan-path: a bare file name is the file of that name in the working folder ({Program.AbsoluteScanPath("a.flac", cwd)})");
            assert(Program.AbsoluteScanPath(Path.Combine("sub", "a.flac"), cwd) == Path.Combine(cwd, "sub", "a.flac"), "scan-path: a relative path is taken from the working folder");
            assert(Program.AbsoluteScanPath(".", cwd) == cwd, $"scan-path: a dot is the working folder itself ({Program.AbsoluteScanPath(".", cwd)})");
            assert(Program.AbsoluteScanPath(rooted, cwd) == rooted, "scan-path: a full path is left exactly as typed");
            string share = new string(Path.DirectorySeparatorChar, 2) + "server" + Path.DirectorySeparatorChar + "share" + Path.DirectorySeparatorChar + "a.flac";
            assert(Program.AbsoluteScanPath(share, cwd) == share, "scan-path: so is a network path");
            assert(Program.AbsoluteScanPath("https://example.invalid/a.mp3", cwd) == "https://example.invalid/a.mp3", "scan-path: a stream address is not a file path and is not turned into one");
            assert(Program.AbsoluteScanPath("", cwd) == "", "scan-path: nothing stays nothing");
        }

        /// <summary>Two lists on one command line, overlapping and each repeating a path. The paths do not exist, so
        /// nothing is analyzed; what is being read is how many the scan set out to process.</summary>
        static void TestCli(Action<bool, string> assert)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")))
            {
                Console.WriteLine("  NOT RUN  list scan through the command line: a scan refuses to start without essentia_streaming_extractor_music.exe beside the test binary");
                return;
            }
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "list-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            try
            {
                Directory.CreateDirectory(root);
                string P(string name) => Path.Combine(root, "music", name);
                var first = Path.Combine(root, "first.txt");
                var second = Path.Combine(root, "second.txt");
                // The last list alone holds two paths; both lists together hold three. A run that kept only the last list
                // would say two.
                File.WriteAllLines(first, new[] { P("a.flac"), P("b.flac"), P("a.flac"), P("A.FLAC") });
                File.WriteAllLines(second, new[] { P("b.flac"), P("c.flac") });
                var catalog = Path.Combine(root, "mbxmoods.json");
                string Q(string v) => "\"" + v + "\"";

                var output = RunChild(exe, root, "--no-config --no-store --file-list " + Q(first) + " --file-list " + Q(second) + " --moods " + Q(catalog) + " -p 1", out int exit);
                File.WriteAllText(Path.Combine(root, "run.log"), output);
                void Check(bool cond, string msg) { if (!cond) keep = true; assert(cond, msg + (cond ? "" : "  [fixture kept: " + root + "]")); }
                Check(output.Contains("Processing 3 files"), "list-cli: two lists holding a, b, a, A and b, c are three files to process");
                Check(output.Contains("more than once"), "list-cli: and the run says some paths were listed more than once");
                Check(exit == 0, $"list-cli: listed files that are not on disk are skipped, not an error for the run (exit {exit})");

                // ---- a file named relative to the working folder is analyzed, and recorded under its full path
                var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
                if (!File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  relative paths through a scan: needs ffmpeg.exe beside the test binary to make a track"); return; }
                var work = Path.Combine(root, "work"); Directory.CreateDirectory(Path.Combine(work, "sub"));
                RunChild(ffmpeg, work, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y tone.flac", out _);
                RunChild(ffmpeg, work, "-v error -f lavfi -i sine=frequency=550:duration=25 -ac 2 -ar 44100 -y " + Q(Path.Combine("sub", "other.flac")), out _);
                var relCatalog = Path.Combine(root, "rel", "mbxmoods.json"); Directory.CreateDirectory(Path.Combine(root, "rel"));
                var one = RunChild(exe, work, "--no-config --no-store --analyze-file tone.flac --moods " + Q(relCatalog), out int oneExit);
                File.WriteAllText(Path.Combine(root, "relative-file.log"), one);
                Check(oneExit == 0 && !one.Contains("analysis incomplete"), $"scan-path: --analyze-file with a bare file name analyzes the file (exit {oneExit})");
                var folder = RunChild(exe, work, "--no-config --no-store --folder . --moods " + Q(relCatalog) + " -p 1", out int folderExit);
                File.WriteAllText(Path.Combine(root, "relative-folder.log"), folder);
                Check(folderExit == 0, $"scan-path: --folder with a relative folder runs (exit {folderExit})");
                var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                if (File.Exists(relCatalog)) Program.LoadExistingMoodsForStore(relCatalog, held);
                var keys = string.Join(" | ", held.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
                Check(held.Count == 2 && held.Keys.All(Path.IsPathRooted), $"scan-path: both tracks are in the catalog under full paths, and the one named twice is one entry ({keys})");
                Check(folder.Contains("1 cached") || folder.Contains("(1 cached"), "scan-path: the folder scan found the file the single-file scan had recorded, by the same path");

                // The last folder has no audio. A last-argument-only parser would miss both tracks.
                var extra = Directory.CreateDirectory(Path.Combine(root, "extra folder")).FullName;
                File.WriteAllText(Path.Combine(extra, "sample.dsf"), "");
                var batch = RunChild(exe, work, "--no-config --no-store --folder . --folder sub --folder " + Q(extra)
                    + " --moods " + Q(relCatalog) + " -p 1", out int batchExit);
                File.WriteAllText(Path.Combine(root, "multiple-folders.log"), batch);
                Check(batchExit == 0 && batch.Contains("Found 2 audio file(s)") && batch.Contains("sample.dsf"),
                    $"scan-path: a parent, its child and a sibling are one walk per path (exit {batchExit})");

                var record = Path.Combine(root, "rel", StoreResultFile.FileName);
                Check(StoreResult.TryRead(record, out var multi) && multi.Verb == "scan" && multi.List == null
                    && multi.Folder != null && multi.Folder.Roots.Length == 3 && multi.Folder.Found == 3
                    && multi.Folder.Current == 2 && multi.Folder.Skipped == 1 && multi.Folder.NotExamined == 0
                    && multi.Folder.Outcomes.Exists(o => o.Path == Path.Combine(extra, "sample.dsf") && o.Outcome == "skipped" && o.Reason.Length > 0),
                    "folder-record: two cached tracks and one named walk skip across overlapping selections");

                var before = File.ReadAllBytes(relCatalog);
                RunChild(exe, work, "--no-config --no-store --folder " + Q(extra) + " --moods " + Q(relCatalog), out int skipExit);
                Check(skipExit == 0 && StoreResult.TryRead(record, out var skips) && skips.Folder != null
                    && skips.Folder.Found == 1 && skips.Folder.Skipped == 1 && skips.Folder.Analyzed == 0,
                    "folder-record: a walk with only a DSD file records its skip without starting an analysis");
                var empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
                RunChild(exe, work, "--no-config --no-store --folder " + Q(empty) + " --moods " + Q(relCatalog), out int emptyExit);
                Check(emptyExit == 0 && StoreResult.TryRead(record, out var none) && none.Folder != null
                    && none.Folder.Found == 0 && none.Folder.Skipped == 0 && none.Folder.Outcomes.Count == 0
                    && before.SequenceEqual(File.ReadAllBytes(relCatalog)),
                    "folder-record: an empty walk replaces the previous result and leaves the catalog alone");

                // Cruft is passed over and named, other files are counted by extension, and none of it starts an analysis.
                var cruft = Directory.CreateDirectory(Path.Combine(root, "cruft")).FullName;
                var hiddenDir = Directory.CreateDirectory(Path.Combine(cruft, ".hidden")).FullName;
                new DirectoryInfo(hiddenDir).Attributes |= FileAttributes.Hidden;
                File.WriteAllText(Path.Combine(hiddenDir, "inside.mp3"), "");
                File.WriteAllText(Path.Combine(cruft, "._song.mp3"), "");
                var ini = Path.Combine(cruft, "desktop.ini");
                File.WriteAllText(ini, "");
                File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
                File.WriteAllText(Path.Combine(cruft, "cover.jpg"), "");
                File.WriteAllText(Path.Combine(cruft, "old.mpa"), "");
                var cruftRun = RunChild(exe, work, "--no-config --no-store --folder " + Q(cruft) + " --moods " + Q(relCatalog), out int cruftExit);
                File.WriteAllText(Path.Combine(root, "cruft.log"), cruftRun);
                Check(cruftExit == 0 && cruftRun.Contains("passed over 3"),
                    $"folder-walk-cli: the run passes over three items and says so in one line (exit {cruftExit})");
                Check(StoreResult.TryRead(record, out var cr) && cr.Folder != null && cr.Folder.Found == 0 && cr.Folder.Analyzed == 0
                    && cr.Folder.NeverScanned.Count == 3
                    && cr.Folder.NeverScanned.Exists(o => o.Path == hiddenDir && o.Kind == "folder" && o.Reason == "hidden folder")
                    && cr.Folder.NeverScanned.Exists(o => o.Path == Path.Combine(cruft, "._song.mp3") && o.Reason == "macOS resource file")
                    && cr.Folder.NeverScanned.Exists(o => o.Path == ini && o.Reason == "system file")
                    && cr.Folder.OtherFiles.TryGetValue(".jpg", out var jpg) && jpg == 1
                    && cr.Folder.OtherFiles.TryGetValue(".mpa", out var mpa) && mpa == 1,
                    "folder-walk-cli: the record names what was passed over and counts the other files by extension");

                var refused = RunChild(exe, work, "--no-config --no-store --folder absent --folder . --moods " + Q(relCatalog), out int refusedExit);
                Check(refusedExit != 0 && refused.Contains("Folder not found: absent") && !refused.Contains("Walking folder:"),
                    "scan-path: an absent first folder stops the run before the second is walked");

                var paths = RunChild(exe, work, "--no-config --paths --json --moods " + Q(relCatalog), out int pathsExit);
                var published = new List<string>();
                using (var doc = System.Text.Json.JsonDocument.Parse(paths))
                    foreach (var e in doc.RootElement.GetProperty("analysis").GetProperty("neverAnalyzed").EnumerateArray())
                        published.Add(e.GetString() ?? "");
                Check(pathsExit == 0 && published.SequenceEqual(Program.NeverAnalyzedExtensions()),
                    $"paths-json: analysis.neverAnalyzed lists the extensions a scan refuses by name (exit {pathsExit}, {published.Count} listed)");
            }
            catch (Exception ex) { keep = true; assert(false, "list-cli: threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }
        }

        static string RunChild(string exe, string cwd, string args, out int exitCode)
        {
            var start = new ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = cwd, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            using var child = Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
            child.StandardInput.Close();
            var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(120000)) { try { child.Kill(); } catch { } throw new TimeoutException("the child did not exit within 120 seconds"); }
            exitCode = child.ExitCode;
            return stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        }
    }
}
