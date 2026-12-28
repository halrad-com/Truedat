using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Truedat.Store;

namespace Truedat
{
    /// <summary>The verbs outside a scan: each reads a catalog kept as numbered parts, ends with the exit code of what went wrong,
    /// and takes the store of the catalog it acts on.</summary>
    internal static class VerbExitSelfTest
    {
        static readonly string Exe = ExecutableHost.CurrentExecutablePath;
        static readonly int CannotWrite = Failure.ExitFor(Failure.Kind.CannotWrite), Refused = Failure.ExitFor(Failure.Kind.Refused);

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Verbs outside a scan: numbered catalogs, exit codes, one store for one catalog");
            var root = Path.Combine(SelfTestTemp.Root, "verb-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var (name, test) in new (string, Action<Action<bool, string>, string>)[]
                {
                    ("numbered", Numbered), ("numbered-read", NumberedRead), ("numbered-scan", NumberedScan), ("held", Held), ("review", Review), ("store", StoreVerbs), ("adopt", Adopt), ("clear", Clear),
                    ("ladder", Ladder), ("convert", Convert), ("transcode", Transcode), ("downmix", Downmix), ("small", Small), ("strays", Strays),
                })
                {
                    var dir = Path.Combine(root, name);
                    Directory.CreateDirectory(dir);
                    try { test(assert, dir); }
                    catch (Exception ex) { assert(false, $"verb ({name}): threw {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static string Q(string s) => "\"" + s + "\"";

        static string Tracks(params string[] paths)
            => string.Join(",", paths.Select(p => JsonSerializer.Serialize(p) + ":{\"bpm\":100.5,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"2026-05-01T00:00:00Z\"}"));

        static void WriteParts(string catalog, string a, string b)
        {
            string Part(int n, string path) => "{\"version\":\"1.0\",\"totalTrackCount\":2,\"partIndex\":" + n + ",\"tracks\":{" + Tracks(path) + "},\"trackCount\":1}";
            File.WriteAllText(catalog + ".1", Part(1, a));
            File.WriteAllText(catalog + ".2", Part(2, b));
        }

        static void WriteCatalog(string catalog, params string[] paths)
            => File.WriteAllText(catalog, "{\"version\":\"1.0\",\"trackCount\":" + paths.Length + ",\"tracks\":{" + Tracks(paths) + "}}");

        /// <summary>The track count a catalog's header gives, and the tracks it lists.</summary>
        static (int Header, int Listed, bool PartFields) Counts(Stream s)
        {
            using var doc = JsonDocument.Parse(s);
            var r = doc.RootElement;
            return (r.GetProperty("trackCount").GetInt32(), r.GetProperty("tracks").EnumerateObject().Count(),
                r.TryGetProperty("partIndex", out _) || r.TryGetProperty("totalTrackCount", out _));
        }

        static void Numbered(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            string a = Path.Combine(dir, "a.wav"), b = Path.Combine(dir, "b.wav"), zip = Path.Combine(dir, "snap.zip"), pretty = Path.Combine(dir, "pretty.json");
            WriteParts(catalog, a, b);

            var log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --snapshot {Q(zip)} --moods {Q(catalog)}", out int exit);
            assert(exit == 0 && File.Exists(zip), $"verb: --snapshot takes a catalog kept as numbered parts (exit {exit}) {(exit == 0 ? "" : log)}");
            if (File.Exists(zip))
                using (var z = ZipFile.OpenRead(zip))
                {
                    (int, int, bool) got; int manifest;
                    using (var s = z.GetEntry("mbxmoods.json")!.Open()) got = Counts(s);
                    using (var s = z.GetEntry("manifest.json")!.Open()) using (var d = JsonDocument.Parse(s)) manifest = d.RootElement.GetProperty("trackCount").GetInt32();
                    assert(got == (2, 2, false) && manifest == 2, $"verb: it holds them as one whole catalog ({got}, manifest {manifest})");
                }

            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --verify --moods {Q(catalog)}", out exit);
            assert(exit == Program.VerifyFoundExit && log.Contains("Loaded 2 entries"), $"verb: --verify checks one (exit {exit}) {(exit == Program.VerifyFoundExit ? "" : log)}");

            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --prettify {Q(catalog)} {Q(pretty)}", out exit);
            if (exit != 0 || !File.Exists(pretty)) assert(false, $"verb: --prettify writes one as a single file (exit {exit}) {log}");
            else using (var s = File.OpenRead(pretty)) { var got = Counts(s); assert(got == (2, 2, false), $"verb: --prettify writes one as a single file ({got})"); }

            File.WriteAllText(catalog + ".2", File.ReadAllText(catalog + ".2").Replace("{", "{ \n "));
            long before = new FileInfo(catalog + ".2").Length;
            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --compact {Q(catalog)}", out exit);
            var loaded = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            int n = File.Exists(catalog + ".2") ? Program.LoadExistingMoods(catalog, loaded) : -1;
            assert(exit == 0 && !File.Exists(catalog) && n == 2 && new FileInfo(catalog + ".2").Length < before, $"verb: --compact rewrites each part in its place (exit {exit}, {n} tracks) {(exit == 0 ? "" : log)}");

            File.Move(catalog + ".2", catalog + ".kept");
            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --snapshot {Q(zip + "2")} --moods {Q(catalog)}", out exit);
            assert(exit == Refused && !File.Exists(zip + "2"), $"verb: a set with a part missing is not snapshotted as if it were whole (exit {exit}) {(exit == Refused ? "" : log)}");
        }

        /// <summary>The reports read a catalog kept as numbered parts, and leave it as it is.</summary>
        static void NumberedRead(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            WriteParts(catalog, Path.Combine(dir, "a.wav"), Path.Combine(dir, "b.wav"));
            string one = File.ReadAllText(catalog + ".1"), two = File.ReadAllText(catalog + ".2");
            foreach (var (verb, says) in new[] { ("--stats", "(2 tracks)"), ("--stats --stats-detail 1", "mbxmoods.json (2 parts)"), ("--list-speech", ""), ("--list-missing-smfm", "2 "), ("--list-smfm", ""), ("--list-formats", "2 ") })
            {
                var log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store {verb} --moods {Q(catalog)}", out int exit);
                assert(exit == 0 && log.Contains(says), $"verb: {verb} reads a catalog kept as numbered parts (exit {exit}) {log}");
            }
            assert(!File.Exists(catalog) && File.ReadAllText(catalog + ".1") == one && File.ReadAllText(catalog + ".2") == two, "verb: the reports change no part");

            // The work plan counts what the parts hold.
            var library = Path.Combine(dir, "iTunes Music Library.xml");
            CatalogWriteSelfTest.WriteLibrary(library, Path.Combine(dir, "a.wav"));
            var plan = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --preview {Q(Path.Combine(dir, "preview.json"))} {Q(library)}", out int planExit);
            assert(planExit == 0 && plan.Contains("Existing moods: 2"), $"verb: --preview reads the parts (exit {planExit}) {plan}");
        }

        /// <summary>A scan of single files into a catalog kept as numbered parts keeps every track the parts hold.</summary>
        static void NumberedScan(Action<bool, string> assert, string dir)
        {
            foreach (var mode in new[] { "--analyze-file", "--file-list", "--folder" })
            {
                string at = Path.Combine(dir, mode.Trim('-')), music = Path.Combine(at, "music"), song = Path.Combine(music, "tone.wav"), list = Path.Combine(at, "list.txt"), catalog = Path.Combine(at, "mbxmoods.json");
                Directory.CreateDirectory(music);
                SafeWriteSelfTest.WriteTone(song);
                File.WriteAllText(list, song);
                string a = Path.Combine(at, "a.wav"), b = Path.Combine(at, "b.wav");
                WriteParts(catalog, a, b);
                var log = ListRecordSelfTest.RunChild(Exe, at, $"--no-config --no-store {mode} {Q(mode == "--folder" ? music : mode == "--file-list" ? list : song)} --moods {Q(catalog)}", out int exit);
                var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoods(catalog, held);
                assert(exit == 0 && held.Count == 3 && held.ContainsKey(a) && held.ContainsKey(b) && held.ContainsKey(song),
                    $"verb: {mode} adds its track to a catalog kept as numbered parts and keeps the others (exit {exit}, {held.Count} tracks) {log}");

                // With a part missing the others are not saved as if they were everything.
                File.Delete(catalog);
                WriteParts(catalog, a, b); File.Delete(catalog + ".2");
                string left = File.ReadAllText(catalog + ".1");
                log = ListRecordSelfTest.RunChild(Exe, at, $"--no-config --no-store {mode} {Q(mode == "--folder" ? music : mode == "--file-list" ? list : song)} --moods {Q(catalog)}", out exit);
                assert(exit == Refused && !File.Exists(catalog) && File.ReadAllText(catalog + ".1") == left, $"verb: {mode} is refused when a part is missing, and the other part stays (exit {exit}) {log}");
            }
        }

        static void Held(Action<bool, string> assert, string dir)
        {
            string catalog = Path.Combine(dir, "mbxmoods.json"), zip = Path.Combine(dir, "snap.zip");
            WriteCatalog(catalog, Path.Combine(dir, "a.wav"));
            var was = File.ReadAllText(catalog);
            File.WriteAllText(zip, "open elsewhere");
            string log; int exit;
            using (new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read))
                log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --snapshot {Q(zip)} --moods {Q(catalog)}", out exit);
            assert(exit == CannotWrite && !File.Exists(zip + ".tmp"), $"verb: --snapshot onto a file open in another program ends with exit {CannotWrite} (exit {exit}) {(exit == CannotWrite ? "" : log)}");
            using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
                log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --compact {Q(catalog)}", out exit);
            assert(exit == CannotWrite && File.ReadAllText(catalog) == was, $"verb: so does --compact of a catalog open there, and the catalog is untouched (exit {exit}) {(exit == CannotWrite ? "" : log)}");
            File.WriteAllText(catalog, was.Substring(0, was.Length - 5));
            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --compact {Q(catalog)}", out exit);
            assert(exit == Refused, $"verb: --compact refuses a catalog that is cut short (exit {exit}) {(exit == Refused ? "" : log)}");
        }

        static void Review(Action<bool, string> assert, string dir)
        {
            string catalog = Path.Combine(dir, "mbxmoods.json"), list = Path.Combine(dir, ReviewLedger.FileName), file = Path.Combine(dir, "a.wav");
            WriteCatalog(catalog, file);
            var ledger = new ReviewLedger();
            ledger.Upsert(new ReviewRecord { Path = file, Disposition = ReviewDisposition.Failed, Reason = "decode failed" }, DateTime.UtcNow, false);
            Program.SaveReviewLedger(ledger, list, out _);
            string log; int exit;
            using (new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.Read))
                log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --review-ignore {Q(file)} --moods {Q(catalog)}", out exit);
            assert(exit == CannotWrite, $"verb: --review-ignore with the list open in another program ends with exit {CannotWrite} (exit {exit}) {(exit == CannotWrite ? "" : log)}");
            File.WriteAllText(list, "{ not a list");
            log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --review-ignore {Q(file)} --moods {Q(catalog)}", out exit);
            assert(exit == Refused && File.ReadAllText(list) == "{ not a list", $"verb: a list it cannot read is refused and left alone (exit {exit}) {(exit == Refused ? "" : log)}");
        }

        static void StoreVerbs(Action<bool, string> assert, string dir)
        {
            string catalog = Path.Combine(dir, "mbxmoods.json"), store = Path.Combine(dir, "truedat.db");
            SafeWriteSelfTest.Put(store, new[] { @"D:\Music\good.wav" });
            WriteCatalog(catalog, @"D:\Music\good.wav");
            string log; int exit;
            using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
                log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --store-export {Q(catalog)} --store {Q(store)}", out exit);
            bool read = StoreResult.TryRead(StoreResult.PathFor(store), out var rec);
            var note = read ? rec.Messages.FirstOrDefault(m => m.Id.StartsWith(Failure.Family, StringComparison.Ordinal)) : null;
            assert(exit == CannotWrite && read && rec.ExitCode == exit && note?.Id == Failure.IdFor(Failure.Kind.CannotWrite) && note.Text.Length > 0,
                $"verb: --store-export onto a catalog open in another program ends with exit {CannotWrite}, and its record names the failure (exit {exit}, {note?.Id ?? "no message"}) {(exit == CannotWrite ? "" : log)}");

            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            using (var tx = os.Db.BeginTransaction())
                log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --store-vacuum --store {Q(store)}", out exit);
            assert(exit == CannotWrite, $"verb: --store-vacuum of a store in use ends with exit {CannotWrite} (exit {exit}) {(exit == CannotWrite ? "" : log)}");
            assert(StoreExitCodes.StoreUnavailable == Failure.ExitFor(Failure.Kind.StoreUnusable), $"verb: no usable SQLite has the store's exit code, not a full disk's ({StoreExitCodes.StoreUnavailable})");
        }

        static void Adopt(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            foreach (var dry in new[] { "", " --dry-run" })
            {
                var log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --adopt-store {Q(Path.Combine(dir, "none.db"))} --moods {Q(catalog)}{dry}", out int exit);
                assert(exit == Refused, $"verb: --adopt-store{dry} of a store that is not there is refused (exit {exit}) {(exit == Refused ? "" : log)}");
            }
        }

        static void Clear(Action<bool, string> assert, string dir)
        {
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(Exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            { Console.WriteLine("  NOT RUN  verb: --clear with a file held needs essentia_streaming_extractor_music.exe beside the test binary"); return; }
            string xml = Path.Combine(dir, "iTunes Music Library.xml"), catalog = Path.Combine(dir, "mbxmoods.json"), track = Path.Combine(dir, "a.wav");
            SafeWriteSelfTest.WriteTone(track);
            WriteCatalog(catalog, track);
            File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>Tracks</key><dict><key>1</key><dict><key>Track ID</key><integer>1</integer>"
                + "<key>Name</key><string>a</string><key>Location</key><string>file://localhost/" + track.Replace('\\', '/') + "</string></dict></dict></dict></plist>");
            string log; int exit;
            using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
                log = ListRecordSelfTest.RunChild(Exe, dir, $"{Q(xml)} --no-config --no-store --clear --imeanit", out exit);
            assert(exit == CannotWrite && log.Contains("is open in another program") && File.Exists(catalog), $"verb: --clear with a file open in another program ends with exit {CannotWrite} (exit {exit}) {(exit == CannotWrite ? "" : log)}");
        }

        /// <summary>truedat installed inside one library folder, a catalog in the instance's AppData, and another library with a store of its own.</summary>
        static void Ladder(Action<bool, string> assert, string dir)
        {
            string tool = Path.Combine(dir, "Library", "truedat"), data = Path.Combine(dir, "AppData", "MBXHub"), other = Path.Combine(dir, "Remote");
            foreach (var d in new[] { tool, data, other }) Directory.CreateDirectory(d);
            var copy = RuntimeCompatibilitySelfTest.CopyHost(tool);
            string mine = Path.Combine(data, "mbxmoods.json"), theirs = Path.Combine(other, "mbxmoods.json"), store = Path.Combine(other, "truedat.db"), kept = Path.Combine(dir, "kept.json");
            WriteCatalog(mine, @"D:\Music\old.wav");
            WriteCatalog(theirs, @"D:\Music\good.wav");
            WriteCatalog(kept, @"D:\Music\a.wav", @"D:\Music\b.wav");
            File.WriteAllText(Path.Combine(other, Program.LibraryMarkerName), "");
            SafeWriteSelfTest.Put(store, new[] { @"D:\Music\good.wav" });
            // Nothing is run unless the program would act on this fixture and not on a library of this computer.
            if (Program.ProbeCatalogBesideExe(tool, includeMarkerScan: false) != mine) { assert(false, "verb: (precondition) a rewriting verb finds the AppData catalog"); return; }
            var theirsWas = File.ReadAllText(theirs);
            var log = ListRecordSelfTest.RunChild(copy, dir, $"--no-config --restore {Q(kept)}", out int exit);
            (int, int, bool) got; using (var s = File.OpenRead(mine)) got = Counts(s);
            assert(exit == 0 && got == (2, 2, false), $"verb: --restore uses the store of the catalog it restores, not another library's (exit {exit}, {got}) {(exit == 0 ? "" : log)}");
            assert(File.ReadAllText(theirs) == theirsWas && !File.Exists(StoreResult.PathFor(store)), "verb: and writes nothing in the other library");
        }

        static void Convert(Action<bool, string> assert, string dir)
        {
            var bin = Path.GetDirectoryName(Exe) ?? ".";
            string ffmpeg = Path.Combine(bin, "ffmpeg.exe");
            if (!File.Exists(ffmpeg) || !File.Exists(Path.Combine(bin, "ffprobe.exe")))
            { Console.WriteLine("  NOT RUN  verb: --convert-dir needs ffmpeg.exe and ffprobe.exe beside the test binary"); return; }
            SafeWriteSelfTest.WriteTone(Path.Combine(dir, "a.wav"));
            ListRecordSelfTest.RunChild(ffmpeg, dir, "-v error -i a.wav -y a.aiff", out _);
            foreach (var dry in new[] { " --dry-run", "", "" })
            {
                var log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --convert-dir {Q(dir)}{dry}", out int exit);
                var lines = log.Split('\n').Where(l => l.Contains("[not converted]")).ToList();
                assert(exit == 0 && lines.Count == 1 && log.Contains("1 not converted"), $"verb: of two files that would become one FLAC, the second is named as not converted{dry} (exit {exit}, {lines.Count} named) {(lines.Count == 1 ? "" : log)}");
            }
        }

        static void Transcode(Action<bool, string> assert, string dir)
        {
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(Exe) ?? ".", "ffmpeg.exe")))
            { Console.WriteLine("  NOT RUN  verb: --transcode needs ffmpeg.exe beside the test binary"); return; }
            string input = Path.Combine(dir, "in.wav"), output = Path.Combine(dir, "out.flac");
            SafeWriteSelfTest.WriteTone(input);
            string Run(string args, out int code) => ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --transcode {Q(input)} {args}", out code);

            File.WriteAllText(output, "the file from before");
            var log = Run($"--transcode-out {Q(output)} --bit-depth 16 --sample-rate 2000000", out int exit);   // a rate FLAC cannot hold
            assert(exit != 0 && File.ReadAllText(output) == "the file from before" && Directory.GetFiles(dir).Length == 2,
                $"verb: a --transcode that fails leaves the file already there, and no part of its own (exit {exit}, {new FileInfo(output).Length} bytes, {Directory.GetFiles(dir).Length} files)");

            log = Run($"--transcode-out {Q(output)} --bit-depth 16", out exit);
            var head = File.ReadAllBytes(output);
            assert(exit == 0 && head.Length > 4 && head[0] == 'f' && head[1] == 'L' && Directory.GetFiles(dir).Length == 2, $"verb: one that works replaces it (exit {exit}, {Directory.GetFiles(dir).Length} files) {(exit == 0 ? "" : log)}");

            var before = File.ReadAllBytes(input);
            log = Run($"--transcode-out {Q(Path.Combine(dir, "IN.wav"))} --bit-depth 16", out exit);
            assert(exit == Refused && File.ReadAllBytes(input).SequenceEqual(before), $"verb: --transcode onto its own source is refused (exit {exit})");
        }

        static void Downmix(Action<bool, string> assert, string dir)
        {
            var tone = Path.Combine(dir, "tone.wav");
            SafeWriteSelfTest.WriteTone(tone);
            var made = Program.DownmixToStereo(tone, System.Threading.CancellationToken.None);
            if (made == null) { Console.WriteLine("  NOT RUN  verb: stopping a downmix needs ffmpeg.exe beside the test binary"); return; }
            File.Delete(made);
            made = Program.DownmixToStereo(tone, new System.Threading.CancellationToken(true));
            assert(made == null, "verb: a downmix does not run on once the scan is stopped");
            if (made != null) File.Delete(made);

            // A file neither the extractor nor ffmpeg can read: the error says what ffmpeg said, not its version.
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(Exe) ?? ".", Program.ExtractorExeName)))
            { Console.WriteLine("  NOT RUN  verb: a file nothing can read needs the extractor beside the test binary"); return; }
            var junk = Path.Combine(dir, "junk.opus");
            File.WriteAllBytes(junk, Enumerable.Range(0, 40000).Select(i => (byte)(i * 7919 >> 3)).ToArray());
            var said = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --analyze-file {Q(junk)}", out int exit);
            var line = said.Split('\n').FirstOrDefault(l => l.StartsWith("Error:", StringComparison.Ordinal))?.Trim() ?? "";
            assert(exit != 0 && line.Contains("ffmpeg could not read it either: ") && line.EndsWith("Invalid data found when processing input") && !said.Contains("ffmpeg version"),
                $"verb: a file neither decoder can read says what ffmpeg said (exit {exit}) {said}");
        }

        /// <summary>A run with no catalog leaves no list behind, in the music folder or in the folder it was started from. One with a
        /// catalog keeps its list beside the catalog.</summary>
        static void Strays(Action<bool, string> assert, string dir)
        {
            string music = Path.Combine(dir, "music"), start = Path.Combine(dir, "start"), lib = Path.Combine(dir, "lib");
            foreach (var d in new[] { music, start, lib }) Directory.CreateDirectory(d);
            string film = Path.Combine(music, "film.mp4"), gone = Path.Combine(music, "gone.flac"), list = Path.Combine(dir, "list.txt");
            File.WriteAllText(film, "x"); File.WriteAllLines(list, new[] { film, gone });
            string Lists() => string.Join(", ", Directory.EnumerateFiles(dir, "mbxmoods-*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f)));

            foreach (var (what, args) in new[]
            {
                ("--folder", $"--folder {Q(music)}"), ("--file-list", $"--file-list {Q(list)}"),
                ("--analyze-file of a video", $"--analyze-file {Q(film)}"), ("--analyze-file of a missing file", $"--analyze-file {Q(gone)}"),
            })
            {
                var log = ListRecordSelfTest.RunChild(Exe, start, $"--no-config --no-store {args}", out int exit);
                assert(exit == 0 && log.Contains("[skipped ") && Lists() == "", $"verb: {what} with no catalog names what it skipped and leaves no file (exit {exit}, {Lists()}) {(exit == 0 ? "" : log)}");
            }

            var kept = ListRecordSelfTest.RunChild(Exe, start, $"--no-config --no-store --file-list {Q(list)} --moods {Q(Path.Combine(lib, "mbxmoods.json"))}", out int keptExit);
            var csv = Path.Combine(lib, "mbxmoods-skipped.csv");
            assert(keptExit == 0 && File.Exists(csv) && File.ReadAllLines(csv).Length == 3 && !Lists().Contains("start") && !Lists().Contains("music"),
                $"verb: with one, the list is beside the catalog (exit {keptExit}, {Lists()}) {(keptExit == 0 ? "" : kept)}");

            var paths = ListRecordSelfTest.RunChild(Exe, start, $"--no-config --no-store --paths --json --moods {Q(Path.Combine(lib, "mbxmoods.json"))}", out _);
            using var doc = JsonDocument.Parse(paths);
            var row = doc.RootElement.GetProperty("paths").GetProperty("skipped");
            assert(row.GetProperty("path").GetString() == csv && row.GetProperty("present").GetBoolean(), $"verb: --paths names that list as the scan wrote it ({row})");
        }

        static void Small(Action<bool, string> assert, string dir)
        {
            var culture = System.Threading.Thread.CurrentThread.CurrentCulture;
            try
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                var line = Program.ErrorsCsvRow("bad file", "A", "T", @"D:\a.wav", 1.5, 2.25, "essentia");
                assert(line.Split(',').Length == 7 && line.Contains(",1.5,"), $"verb: a row of the errors file has seven fields whatever the computer's number format ({line})");
            }
            finally { System.Threading.Thread.CurrentThread.CurrentCulture = culture; }

            var row = Program.HashErrorRow(@"D:\a.wav", "Illegal characters.\r\nParameter name: path\tx");
            assert(row == "D:\\a.wav\tIllegal characters. Parameter name: path x", $"verb: an error over several lines is one row of the --hash-only error table ({row.Replace("\n", "\\n")})");

            var printed = new StringWriter();
            using (var counter = new SelfTestTemp.NotRunCounter(printed))
            {
                counter.WriteLine("  PASS  one"); counter.WriteLine("  NOT RUN  two: needs a file"); counter.Write("a"); counter.Write('b'); counter.WriteLine();
                assert(counter.Count == 1 && printed.ToString() == "  PASS  one" + Environment.NewLine + "  NOT RUN  two: needs a file" + Environment.NewLine + "ab" + Environment.NewLine,
                    $"verb: the self-test counts the checks it did not run, and prints everything ({counter.Count})");
            }
            assert(SelfTestTemp.Ending(0, 0) == "All self-tests passed." && SelfTestTemp.Ending(0, 2).Contains("2 did not run") && SelfTestTemp.Ending(1, 2).Contains("1 self-test(s) FAILED") && SelfTestTemp.Ending(1, 2).Contains("2 did not run"),
                $"verb: its last line says how many ({SelfTestTemp.Ending(0, 2)})");
        }
    }
}
