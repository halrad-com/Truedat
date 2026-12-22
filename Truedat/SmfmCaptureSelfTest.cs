using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Schema 8: a copy's SMFM payload is kept block by block, every byte, when SMFM is read and a store is in force — the
    /// blocks the catalog decodes and the ones not yet understood alike, so they can be studied without reading the files again.
    /// </summary>
    internal static class SmfmCaptureSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: the SMFM payload is kept block by block, byte for byte");
            TestSplit(assert);
            TestStore(assert);
            TestCapture(assert);
            TestAnalysisView(assert);
            TestReadFailure(assert);
            TestBackfillScope(assert);
            TestAdoptedPrimary(assert);
            TestBadLength(assert);
            TestTagHeaders(assert);
            TestCachedFolderCli(assert);
            TestEveryHitRule(assert);
            TestHitKeepsDecodedValues(assert);
            TestOneReadPerHit(assert);
            TestNonFiniteTempo(assert);
            TestLibraryScanSmfm(assert, store: true);
            TestLibraryScanSmfm(assert, store: false);
            TestCrossCopySmfm(assert, store: true);
            TestCrossCopySmfm(assert, store: false);
            TestTypedSmfmCli(assert, store: true);
            TestTypedSmfmCli(assert, store: false);
            TestAnalyzeFileSmfm(assert, store: true);
            TestAnalyzeFileSmfm(assert, store: false);
            TestInspect(assert);
        }

        /// <summary>A typed --smfm on a library that holds no SMFM reads the files scanned before too; once the library holds
        /// some, only new and changed files are read, unless --refresh-smfm asks for all of them.</summary>
        static void TestEveryHitRule(Action<bool, string> assert)
        {
            assert(Program.SmfmReadsEveryHit(asked: true, refresh: false, held: false), "smfm: asked for a library that holds none reads unchanged files too");
            assert(!Program.SmfmReadsEveryHit(asked: true, refresh: false, held: true), "smfm: asked for a library that holds some reads only new and changed files");
            assert(!Program.SmfmReadsEveryHit(asked: false, refresh: false, held: false), "smfm: not asked reads nothing on unchanged files");
            assert(Program.SmfmReadsEveryHit(asked: true, refresh: true, held: true), "smfm: --refresh-smfm reads unchanged files whatever the library holds");
        }

        /// <summary>A cache hit that reads the payload for the store keeps the decoded values from the same read.</summary>
        static void TestHitKeepsDecodedValues(Action<bool, string> assert)
        {
            bool wasOff = Program._noSmfm;
            try
            {
                var payload = Payload();
                var decoded = SmfmReader.Decode(payload);
                Program._noSmfm = false;
                var e = new TrackEntry { Features = new TrackFeatures(), SmfmPayload = payload, SmfmRead = true };
                Program.ApplySmfmPayload(e);
                assert(decoded != null && e.Features.SmfmScores != null && e.Features.SmfmScores.SequenceEqual(decoded.Value.Scores) && e.Features.SmfmBpm == 120.5,
                    "smfm hit: the payload read for the store gives the catalog its values too");
                Program._noSmfm = true;
                var off = new TrackEntry { Features = new TrackFeatures(), SmfmPayload = payload };
                Program.ApplySmfmPayload(off);
                assert(off.Features.SmfmScores == null, "smfm hit: with SMFM off nothing is decoded");
                Program._noSmfm = false;
                var odd = new TrackEntry { Features = new TrackFeatures { SmfmScores = new[] { 1, 2 } }, SmfmPayload = new byte[] { 1, 2, 3 } };
                Program.ApplySmfmPayload(odd);
                assert(odd.Features.SmfmScores != null && odd.Features.SmfmScores.Length == 2, "smfm hit: a payload that does not decode leaves the values as they were");
            }
            catch (Exception ex) { assert(false, "smfm hit: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Program._noSmfm = wasOff; }
        }

        /// <summary>The listing gives --smfm as the way to turn SMFM on; on a library scanned before, it must reach the files the
        /// scan finds unchanged.</summary>
        static void TestTypedSmfmCli(Action<bool, string> assert, bool store)
        {
            var exe = typeof(Program).Assembly.Location;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")) || !File.Exists(ffmpeg))
            {
                Console.WriteLine("  NOT RUN  --smfm on a scanned library: needs essentia_streaming_extractor_music.exe and ffmpeg.exe beside the test binary");
                return;
            }
            var root = NewDir();
            bool keep = false;
            try
            {
                var music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                var tone = Path.Combine(music, "tone.flac");
                var later = Path.Combine(music, "later.flac");
                Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y tone.flac", out _, out _);
                Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=660:duration=25 -ac 2 -ar 44100 -y later.flac", out _, out _);
                Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=550:duration=25 -ac 2 -ar 44100 -y early.flac", out _, out _);
                var early = Path.Combine(music, "early.flac");
                File.WriteAllBytes(early, WithSmfm(File.ReadAllBytes(early), Payload()));   // tagged before the library was ever scanned
                string Q(string v) => "\"" + v + "\"";
                var catalog = Path.Combine(root, "mbxmoods.json");
                var storePath = Path.Combine(root, "truedat.db");
                string args = "--no-config --folder " + Q(music) + " --moods " + Q(catalog) + (store ? " --store " + Q(storePath) : " --no-store") + " -p 1";
                string Copies() { if (!store) return "-"; using var db = SqliteDb.OpenReadOnly(storePath); return db.ExecScalar("SELECT count(*) FROM smfm_copy;") ?? ""; }
                string mode = store ? "" : " (no store)";
                var first = Child(exe, root, args, out int firstExit, out _);
                File.WriteAllText(Path.Combine(root, "first.log"), first);
                var stamp = File.GetLastWriteTimeUtc(tone);
                File.WriteAllBytes(tone, WithSmfm(File.ReadAllBytes(tone), Payload()));
                File.SetLastWriteTimeUtc(tone, stamp);   // unchanged to the scan: a cached hit
                var second = Child(exe, root, args + " --smfm", out int secondExit, out _);
                File.WriteAllText(Path.Combine(root, "second.log"), second);
                string held = Copies();
                int Scores() => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(catalog), "\"smfmScores\"").Count;
                int afterTyped = Scores();
                bool ok = firstExit == 0 && secondExit == 0 && second.Contains("CACHED") && (held == "2" || !store) && afterTyped == 2;
                if (!ok) keep = true;
                assert(ok, $"smfm typed{mode}: --smfm on a scanned library reads a cached track's SMFM (exits {firstExit}/{secondExit}, cached {second.Contains("CACHED")}, copies {held}, catalog scores {afterTyped})" + (ok ? "" : "  [fixture kept: " + root + "]"));
                // A file tagged later, on a library that now holds SMFM: no flag, and its audio is unchanged, so it is a cache hit.
                stamp = File.GetLastWriteTimeUtc(later);
                File.WriteAllBytes(later, WithSmfm(File.ReadAllBytes(later), Payload()));
                File.SetLastWriteTimeUtc(later, stamp);
                var third = Child(exe, root, args, out int thirdExit, out _);
                File.WriteAllText(Path.Combine(root, "third.log"), third);
                held = Copies();
                int afterLater = Scores();
                bool okLater = thirdExit == 0 && (held == "3" || !store) && afterLater == 3;
                if (!okLater) keep = true;
                assert(okLater, $"smfm typed{mode}: a file tagged later gets its values with its blocks (exit {thirdExit}, copies {held}, catalog scores {afterLater})" + (okLater ? "" : "  [fixture kept: " + root + "]"));
            }
            catch (Exception ex) { keep = true; assert(false, "smfm typed" + (store ? "" : " (no store)") + ": threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }
        }

        /// <summary>A cache hit opens the file for SMFM once: with a store, the blocks and the values come from that one read, and a
        /// read that fails leaves both as they were and is not tried again in the same hit.</summary>
        static void TestOneReadPerHit(Action<bool, string> assert)
        {
            bool wasOff = Program._noSmfm;
            var wasStore = Program._storePath;
            var dir = NewDir();
            try
            {
                var file = Path.Combine(dir, "hit.flac");
                File.WriteAllBytes(file, WithSmfm(PlainFlac(), Payload()));
                Program._noSmfm = false;
                Program._storePath = Path.Combine(dir, "truedat.db");

                var e = new TrackEntry { Features = new TrackFeatures() };
                int start = SmfmReader.PayloadReads;
                bool added = Program.ReadSmfmOnHit(e, file, null);
                Program.ReadSmfmInto(e, file);   // what the store's record of the hit does next
                Program.ApplySmfmPayload(e);
                int reads = SmfmReader.PayloadReads - start;
                var decoded = e.SmfmPayload != null ? SmfmReader.Decode(e.SmfmPayload) : null;
                assert(added && reads == 1 && e.SmfmRead && decoded != null && e.Features.SmfmScores != null && e.Features.SmfmScores.SequenceEqual(decoded.Value.Scores),
                    $"smfm one read: with a store, a hit opens the file once and the blocks and values share it (reads {reads}, added {added})");

                var prior = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
                var f = new TrackEntry { Features = new TrackFeatures { SmfmScores = prior } };
                var gone = Path.Combine(dir, "gone.flac");
                start = SmfmReader.PayloadReads;
                bool addedGone = Program.ReadSmfmOnHit(f, gone, prior);
                Program.ReadSmfmInto(f, gone);
                reads = SmfmReader.PayloadReads - start;
                assert(!addedGone && reads == 1 && !f.SmfmRead && ReferenceEquals(f.Features.SmfmScores, prior),
                    $"smfm one read: a failed read keeps the values and the store's blocks, and is not tried twice (reads {reads})");

                Program._storePath = null;
                var g = new TrackEntry { Features = new TrackFeatures() };
                start = SmfmReader.PayloadReads;
                bool addedNoStore = Program.ReadSmfmOnHit(g, file, null);
                reads = SmfmReader.PayloadReads - start;
                assert(addedNoStore && reads == 1 && g.Features.SmfmScores != null, $"smfm one read: with no store, the values from one read (reads {reads})");
            }
            catch (Exception ex) { assert(false, "smfm one read: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Program._noSmfm = wasOff; Program._storePath = wasStore; try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A file with the same audio as one already scanned, at another path, reuses that analysis and takes its own SMFM: read
        /// once (the --audit trace names each read), the donor's values left behind, and the store's blocks from the same read.</summary>
        static void TestCrossCopySmfm(Action<bool, string> assert, bool store)
        {
            var exe = typeof(Program).Assembly.Location;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")) || !File.Exists(ffmpeg))
            {
                Console.WriteLine("  NOT RUN  SMFM on a copy of a scanned file: needs essentia_streaming_extractor_music.exe and ffmpeg.exe beside the test binary");
                return;
            }
            var root = NewDir();
            bool keep = false;
            string mode = store ? "" : " (no store)";
            void Check(bool cond, string msg) { if (!cond) keep = true; assert(cond, "smfm copy" + mode + ": " + msg + (cond ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
                var copies = Directory.CreateDirectory(Path.Combine(music, "copies")).FullName;
                string Q(string v) => "\"" + v + "\"";
                Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y a.flac", out _, out _);
                var a = Path.Combine(music, "a.flac");
                var plain = File.ReadAllBytes(a);
                var first = Payload();
                var own = Payload(bpm: 98.5f, stmoSeed: 11);
                File.WriteAllBytes(a, WithSmfm(plain, first));
                var catalog = Path.Combine(root, "mbxmoods.json");
                var storePath = Path.Combine(root, "truedat.db");
                string args = "--no-config --folder " + Q(music) + " --moods " + Q(catalog) + (store ? " --store " + Q(storePath) : " --no-store") + " -p 1 --smfm";
                var log1 = Child(exe, root, args, out int e1, out _);
                File.WriteAllText(Path.Combine(root, "1-scan.log"), log1);
                Check(e1 == 0, $"the first scan works (exit {e1})");

                var b = Path.Combine(copies, "b.flac");
                File.WriteAllBytes(b, WithSmfm(plain, own));   // the same audio at another path, with its own SMFM
                var log2 = Child(exe, root, args + " --audit", out int e2, out _);
                File.WriteAllText(Path.Combine(root, "2-copy.log"), log2);
                bool crossHit = log2.Split('\n').Any(l => l.Contains("CACHED") && l.Contains("sha") && l.TrimEnd().EndsWith("b.flac", StringComparison.OrdinalIgnoreCase));
                int reads = log2.Split('\n').Count(l => l.Contains("smfm payload read: ") && l.TrimEnd().EndsWith("b.flac", StringComparison.OrdinalIgnoreCase));
                var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, held);
                var byName = held.ToDictionary(kv => Path.GetFileName(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                var ownScores = SmfmReader.Decode(own)!.Value.Scores;
                var firstScores = SmfmReader.Decode(first)!.Value.Scores;
                Check(e2 == 0 && crossHit && reads == 1,
                    $"the copy reuses the analysis and its SMFM is read once (exit {e2}, cross-copy hit {crossHit}, reads {reads})");
                Check(byName.TryGetValue("b.flac", out var be) && be.Features.SmfmScores?.SequenceEqual(ownScores) == true && be.Features.SmfmBpm == 98.5
                    && byName.TryGetValue("a.flac", out var ae) && ae.Features.SmfmScores?.SequenceEqual(firstScores) == true,
                    "the copy has its own values and the first file keeps its own");
                if (store)
                {
                    string blocks;
                    using (var db = SqliteDb.OpenReadOnly(storePath)) blocks = db.ExecScalar("SELECT count(*) FROM smfm_copy;") ?? "";
                    Check(blocks == "2", $"the store holds each copy's blocks (copies {blocks})");
                }
            }
            catch (Exception ex) { keep = true; assert(false, "smfm copy" + mode + ": threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }
        }

        /// <summary>--analyze-file on a file scanned before: a changed file's SMFM is read, never carried from the catalog, and an
        /// unchanged one's under --refresh-smfm. The JSON it prints and the values it saves are the new ones, from one read.</summary>
        static void TestAnalyzeFileSmfm(Action<bool, string> assert, bool store)
        {
            var exe = typeof(Program).Assembly.Location;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")) || !File.Exists(ffmpeg))
            {
                Console.WriteLine("  NOT RUN  SMFM on --analyze-file of a scanned file: needs essentia_streaming_extractor_music.exe and ffmpeg.exe beside the test binary");
                return;
            }
            var root = NewDir();
            bool keep = false;
            string mode = store ? "" : " (no store)";
            void Check(bool cond, string msg) { if (!cond) keep = true; assert(cond, "smfm analyze-file" + mode + ": " + msg + (cond ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
                string Q(string v) => "\"" + v + "\"";
                Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y a.flac", out _, out _);
                var a = Path.Combine(music, "a.flac");
                var plain = File.ReadAllBytes(a);
                File.WriteAllBytes(a, WithSmfm(plain, Payload()));
                var catalog = Path.Combine(root, "mbxmoods.json");
                var storePath = Path.Combine(root, "truedat.db");
                string args = "--no-config --analyze-file " + Q(a) + " --moods " + Q(catalog) + (store ? " --store " + Q(storePath) : " --no-store")
                    + " --smfm --json-output --audit";
                var log1 = Child(exe, root, args, out int e1, out _);
                File.WriteAllText(Path.Combine(root, "1-first.log"), log1);
                Check(e1 == 0, $"the first analysis works (exit {e1})");

                // One run and what it said: the tempo in the JSON, the tempo and scores saved, and how many times it read the payload.
                (int exit, double? json, double? saved, int[]? scores, int reads) Run(string extra, string name)
                {
                    var log = Child(exe, root, args + extra, out int exit, out string stdout, out _);
                    File.WriteAllText(Path.Combine(root, name + ".log"), log);
                    double? json = null;
                    try { using var doc = System.Text.Json.JsonDocument.Parse(stdout); json = FindNumber(doc.RootElement, "smfmBpm"); } catch (System.Text.Json.JsonException) { }
                    var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    Program.LoadExistingMoodsForStore(catalog, held);
                    var e = held.Values.FirstOrDefault();
                    int reads = log.Split('\n').Count(l => l.Contains("smfm payload read: ") && l.TrimEnd().EndsWith("a.flac", StringComparison.OrdinalIgnoreCase));
                    return (exit, json, e?.Features.SmfmBpm, e?.Features.SmfmScores, reads);
                }

                // Only the SMFM changes: the audio is the same, so the analysis is reused, and the file's time moves.
                var changed = Payload(bpm: 98.5f, stmoSeed: 11);
                File.WriteAllBytes(a, WithSmfm(plain, changed));
                File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddMinutes(1));
                var r2 = Run("", "2-changed");
                Check(r2.exit == 0 && r2.json == 98.5 && r2.saved == 98.5 && r2.scores?.SequenceEqual(SmfmReader.Decode(changed)!.Value.Scores) == true && r2.reads == 1,
                    $"a changed file's SMFM is the new one in the JSON and the catalog, from one read (exit {r2.exit}, JSON {r2.json}, saved {r2.saved}, reads {r2.reads})");

                // Changed again, its time and size kept: unchanged to the scan, so only --refresh-smfm reads it.
                var stamp = File.GetLastWriteTimeUtc(a);
                var refreshed = Payload(bpm: 77.5f, stmoSeed: 5);
                File.WriteAllBytes(a, WithSmfm(plain, refreshed));
                File.SetLastWriteTimeUtc(a, stamp);
                var r3 = Run(" --refresh-smfm", "3-refresh");
                Check(r3.exit == 0 && r3.json == 77.5 && r3.saved == 77.5 && r3.scores?.SequenceEqual(SmfmReader.Decode(refreshed)!.Value.Scores) == true && r3.reads == 1,
                    $"--refresh-smfm on an unchanged file gives its SMFM in the JSON and the catalog, from one read (exit {r3.exit}, JSON {r3.json}, saved {r3.saved}, reads {r3.reads})");
            }
            catch (Exception ex) { keep = true; assert(false, "smfm analyze-file" + mode + ": threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }

            static double? FindNumber(System.Text.Json.JsonElement el, string name)
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
                    foreach (var p in el.EnumerateObject())
                    {
                        if (p.NameEquals(name) && p.Value.ValueKind == System.Text.Json.JsonValueKind.Number) return p.Value.GetDouble();
                        var inner = FindNumber(p.Value, name);
                        if (inner != null) return inner;
                    }
                return null;
            }
        }

        /// <summary>A GBPM that is not a finite number is no tempo: the scan takes no values from it, and --inspect leaves it out
        /// and still shows the STMO scores.</summary>
        static void TestNonFiniteTempo(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                foreach (var bad in new[] { float.PositiveInfinity, float.NaN })
                {
                    var payload = Payload(bpm: bad);
                    assert(SmfmReader.Decode(payload) == null, $"smfm tempo: a GBPM of {bad} gives the scan no values");
                    var file = Path.Combine(dir, "odd.flac");
                    File.WriteAllBytes(file, WithSmfm(PlainFlac(), payload));
                    var d = SmfmReader.Describe(file);
                    assert(d != null && d.Bpm == null && d.Scores != null && d.Scores.Length == 10, $"smfm tempo: --inspect leaves out a GBPM of {bad} and keeps the scores");
                    var r = FileInspect.Read(file);
                    using var doc = System.Text.Json.JsonDocument.Parse(FileInspect.ToJson(r));
                    var m = doc.RootElement.GetProperty("smfm");
                    assert(m.GetProperty("gbpm").ValueKind == System.Text.Json.JsonValueKind.Null && m.GetProperty("stmo").GetArrayLength() == 10,
                        $"smfm tempo: the inspect JSON says gbpm null and lists stmo for {bad}");
                }
            }
            catch (Exception ex) { assert(false, "smfm tempo: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A library scan: files tagged before the first scan are read once SMFM is asked for, and a file whose SMFM alone
        /// changes later gets the new values with the new blocks, while the others keep theirs.</summary>
        static void TestLibraryScanSmfm(Action<bool, string> assert, bool store)
        {
            var exe = typeof(Program).Assembly.Location;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")) || !File.Exists(ffmpeg))
            {
                Console.WriteLine("  NOT RUN  SMFM through a library scan: needs essentia_streaming_extractor_music.exe and ffmpeg.exe beside the test binary");
                return;
            }
            var root = NewDir();
            bool keep = false;
            string mode = store ? "" : " (no store)";
            void Check(bool cond, string msg) { if (!cond) keep = true; assert(cond, msg.Replace("smfm library:", "smfm library" + mode + ":") + (cond ? "" : "  [fixture kept: " + root + "]")); }
            try
            {
                var lib = Directory.CreateDirectory(Path.Combine(root, "Library")).FullName;
                var music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
                var stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
                Directory.CreateDirectory(Path.Combine(root, "AppData", "MBXHub", "review"));
                string Q(string v) => "\"" + v + "\"";
                var names = new[] { "a", "b", "c" };
                var hz = new[] { 440, 550, 660 };
                var plain = new Dictionary<string, byte[]>();
                var first = Payload();
                var changed = Payload(bpm: 98.5f, stmoSeed: 11);
                var firstScores = SmfmReader.Decode(first)!.Value.Scores;
                var changedScores = SmfmReader.Decode(changed)!.Value.Scores;
                Check(!firstScores.SequenceEqual(changedScores), "smfm library: the two payloads decode to different scores");
                var xml = new System.Text.StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n");
                for (int i = 0; i < names.Length; i++)
                {
                    var f = Path.Combine(music, names[i] + ".flac");
                    Child(ffmpeg, music, $"-v error -f lavfi -i sine=frequency={hz[i]}:duration=25 -ac 2 -ar 44100 -y {names[i]}.flac", out _, out _);
                    plain[names[i]] = File.ReadAllBytes(f);
                    File.WriteAllBytes(f, WithSmfm(plain[names[i]], first));   // tagged before the library was ever scanned
                    xml.Append($"\t\t<key>{i + 1}</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>{i + 1}</integer>\n\t\t\t<key>Name</key><string>{names[i]}</string>\n")
                       .Append("\t\t\t<key>Artist</key><string>Fixture</string>\n\t\t\t<key>Total Time</key><integer>25000</integer>\n")
                       .Append($"\t\t\t<key>Location</key><string>{new Uri(f).AbsoluteUri}</string>\n\t\t</dict>\n");
                }
                xml.Append("\t</dict>\n</dict>\n</plist>\n");
                var xmlPath = Path.Combine(lib, "iTunes Music Library.xml");
                File.WriteAllText(xmlPath, xml.ToString());
                var catalog = Path.Combine(lib, Program.MoodsFileName);
                var storePath = Path.Combine(lib, "truedat.db");
                string args = "--no-config " + Q(xmlPath) + (store ? " --store " + Q(storePath) : " --no-store") + " --stage-dir " + Q(stage) + " -p 1";
                Dictionary<string, TrackEntry> Held()
                {
                    var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    Program.LoadExistingMoodsForStore(catalog, held);
                    return held.ToDictionary(kv => Path.GetFileNameWithoutExtension(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                }
                bool NoneAnalyzed(string log) => System.Text.RegularExpressions.Regex.IsMatch(log, @"Analyzed:\s+0\b");
                string Copies() { if (!store) return "-"; using var db = SqliteDb.OpenReadOnly(storePath); return db.ExecScalar("SELECT count(*) FROM smfm_copy;") ?? ""; }

                var log1 = Child(exe, lib, args, out int e1, out _);
                File.WriteAllText(Path.Combine(root, "1-scan.log"), log1);
                Check(e1 == 0 && Held().Values.All(t => t.Features.SmfmScores == null), $"smfm library: a first scan without SMFM asked reads none (exit {e1})");

                var log2 = Child(exe, lib, args + " --smfm", out int e2, out _);
                File.WriteAllText(Path.Combine(root, "2-smfm.log"), log2);
                var h2 = Held();
                Check(e2 == 0 && NoneAnalyzed(log2) && (!store || Copies() == "3") && names.All(n => h2[n].Features.SmfmScores?.SequenceEqual(firstScores) == true),
                    $"smfm library: --smfm reads the files unchanged since the first scan (exit {e2}, copies {Copies()}, with values {h2.Values.Count(t => t.Features.SmfmScores != null)})");

                var b = Path.Combine(music, "b.flac");
                File.WriteAllBytes(b, WithSmfm(plain["b"], changed));   // only its SMFM changes; the file's time moves as a tagger's write does
                var log3 = Child(exe, lib, args, out int e3, out _);
                File.WriteAllText(Path.Combine(root, "3-changed.log"), log3);
                var h3 = Held();
                string blocks = Copies();
                Check(e3 == 0 && NoneAnalyzed(log3) && h3["b"].Features.SmfmScores?.SequenceEqual(changedScores) == true && h3["b"].Features.SmfmBpm == 98.5,
                    $"smfm library: a file whose SMFM alone changed gets the new values (exit {e3}, bpm {h3["b"].Features.SmfmBpm})");
                Check(h3["a"].Features.SmfmScores?.SequenceEqual(firstScores) == true && h3["c"].Features.SmfmScores?.SequenceEqual(firstScores) == true && (!store || blocks == "3"),
                    "smfm library: the other files keep theirs");
            }
            catch (Exception ex) { keep = true; assert(false, "smfm library" + mode + ": threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }
        }

        /// <summary>--inspect lists a file's SMFM payload: the carrier, its size, its blocks, and GBPM and STMO decoded as a scan
        /// decodes them.</summary>
        static void TestInspect(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var payload = Payload();
                var with = Path.Combine(dir, "with.flac");
                var without = Path.Combine(dir, "without.flac");
                File.WriteAllBytes(with, WithSmfm(PlainFlac(), payload));
                File.WriteAllBytes(without, PlainFlac());
                var r = FileInspect.Read(with);
                var s = r.Smfm;
                var scan = SmfmReader.TryRead(with);
                assert(s != null && s.Carrier == "flac" && s.Bytes == payload.Length && !s.ReadFailed,
                    $"inspect smfm: the carrier and the payload's size ({s?.Carrier}, {s?.Bytes} of {payload.Length})");
                assert(s != null && string.Join(",", s.Blocks.Select(b => b.Key + ":" + b.Value)) == "GBPM:4,STMO:160,STBF:36,STHF:160,STSA:8,STMM:3000,STMM:4",
                    "inspect smfm: every block in file order with its size (" + (s == null ? "" : string.Join(",", s.Blocks.Select(b => b.Key + ":" + b.Value))) + ")");
                assert(s != null && scan != null && s.Bpm == 120.5f && s.Scores != null && s.Scores.SequenceEqual(scan.Value.Scores),
                    "inspect smfm: GBPM and STMO decode to what a scan reads");
                var lines = FileInspect.Render(r, false);
                assert(lines.Any(l => l.StartsWith("--- SMFM")) && lines.Any(l => l.Contains("GBPM") && l.Contains("120.5")) && lines.Any(l => l.Contains("STMO") && l.Contains("decoded")),
                    "inspect smfm: the report prints the payload: " + string.Join(" | ", lines.Where(l => l.Contains("SMFM") || l.Contains("GBPM") || l.Contains("STMO"))));
                using (var doc = System.Text.Json.JsonDocument.Parse(FileInspect.ToJson(r)))
                {
                    var j = doc.RootElement.GetProperty("smfm");
                    assert(j.ValueKind == System.Text.Json.JsonValueKind.Object && j.GetProperty("carrier").GetString() == "flac"
                        && j.GetProperty("bytes").GetInt32() == payload.Length && j.GetProperty("blocks").GetArrayLength() == 7
                        && Math.Abs(j.GetProperty("gbpm").GetDouble() - 120.5) < 1e-6 && j.GetProperty("stmo").GetArrayLength() == 10,
                        "inspect smfm: --json carries the same payload facts");
                }
                var plain = FileInspect.Read(without);
                assert(plain.Smfm == null && !FileInspect.Render(plain, false).Any(l => l.Contains("SMFM")), "inspect smfm: a file with no payload has no SMFM section");
                using (var doc = System.Text.Json.JsonDocument.Parse(FileInspect.ToJson(plain)))
                    assert(doc.RootElement.GetProperty("smfm").ValueKind == System.Text.Json.JsonValueKind.Null, "inspect smfm: --json says null for a file with none");
            }
            catch (Exception ex) { assert(false, "inspect smfm: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The analysis view gives each present copy its media's values as plain numbers: what was imported comes back,
        /// so every divisor in the view matches the scale the store wrote at.</summary>
        static void TestAnalysisView(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                var e = Entry(false, null);
                var f = e.Features;
                f.Bpm = 112.7; f.Tempo = 155; f.TempoAgreement = 0.1556; f.TempoHalf = 78; f.TempoHalfStrength = 0.4321; f.TempoDouble = 226; f.TempoDoubleStrength = 1.2345;
                f.Key = "A"; f.Mode = "minor"; f.Loudness = -9.87; f.Danceability = 1.2345; f.ChromaFold = 5;
                Import(store, e);
                using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                string row = os.Db.ExecScalar("SELECT tempo || '|' || tempoAgreement || '|' || tempoHalf || '|' || tempoHalfStrength || '|' || tempoDouble || '|' || tempoDoubleStrength || '|' || bpm || '|' || key || '|' || mode || '|' || loudness || '|' || danceability || '|' || chromaFold FROM analysis;") ?? "";
                assert(row == "155.0|0.1556|78.0|0.4321|226.0|1.2345|112.7|A|minor|-9.87|1.2345|5", $"analysis view: each value as imported, at its own scale ({row})");
                assert(os.Db.ExecScalar("SELECT count(*) FROM analysis;") == "1", "analysis view: one row per present copy");
            }
            catch (Exception ex) { assert(false, "analysis view: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static readonly byte[] Magic = Encoding.ASCII.GetBytes("STAEMMLW");

        static byte[] Block(string tag, byte[] data, byte unknown = 7)
        {
            var b = new List<byte>(Encoding.ASCII.GetBytes(tag));
            b.AddRange(Magic);
            b.AddRange(new byte[] { 0, 0, 0, unknown });
            int n = data.Length;
            b.AddRange(new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n });
            b.AddRange(data);
            return b.ToArray();
        }

        static byte[] Bytes(int n, int seed) => Enumerable.Range(0, n).Select(i => (byte)(i * 31 + seed)).ToArray();

        /// <summary>A payload in the shape a tagger writes: GBPM, STMO, the blocks not decoded, a tag given twice, and a tail.</summary>
        internal static byte[] Payload(byte[]? tail = null, float bpm = 120.5f, int stmoSeed = 3)
        {
            var gbpm = BitConverter.GetBytes(bpm); Array.Reverse(gbpm);
            var p = new List<byte>();
            p.AddRange(Block("GBPM", gbpm));
            p.AddRange(Block("STMO", Bytes(160, stmoSeed)));
            p.AddRange(Block("STBF", Bytes(36, 5)));
            p.AddRange(Block("STHF", Bytes(160, 9)));
            p.AddRange(Block("STSA", Bytes(8, 1)));
            p.AddRange(Block("STMM", Bytes(3000, 2)));
            p.AddRange(Block("STMM", Bytes(4, 4), unknown: 9));
            if (tail != null) p.AddRange(tail);
            return p.ToArray();
        }

        static void TestSplit(Action<bool, string> assert)
        {
            var payload = Payload(tail: new byte[] { 1, 2, 3 });
            var blocks = SmfmReader.SplitBlocks(payload);
            assert(string.Join(",", blocks.Select(b => b.Tag)) == "GBPM,STMO,STBF,STHF,STSA,STMM,STMM,", $"smfm: every block in file order, a tag given twice kept twice, an unreadable tail last ({string.Join(",", blocks.Select(b => b.Tag))})");
            assert(SmfmReader.JoinBlocks(blocks).SequenceEqual(payload), "smfm: the blocks join back to the payload byte for byte");
            assert(blocks[6].Head[11] == 9 && blocks[5].Head[11] == 7, "smfm: each block keeps the bytes between its tag and its length");
            var odd = new byte[] { (byte)'X', (byte)'X', 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 };
            var oddBlocks = SmfmReader.SplitBlocks(odd);
            assert(oddBlocks.Count == 1 && oddBlocks[0].Tag == "" && SmfmReader.JoinBlocks(oddBlocks).SequenceEqual(odd), "smfm: a payload with an unknown writer is kept whole as one part");
            var cut = Payload().Take(Payload().Length - 10).ToArray();
            assert(SmfmReader.JoinBlocks(SmfmReader.SplitBlocks(cut)).SequenceEqual(cut), "smfm: a block whose length runs past the end is kept as data, nothing lost");
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "smfm-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        static TrackEntry Entry(bool read, byte[]? payload) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = "t", Bpm = 120 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('c', 64),
            SmfmRead = read, SmfmPayload = payload, SmfmCarrier = payload != null ? "flac" : null,
        };

        static void Import(string store, TrackEntry e) => ImportCommand.ExecuteEntries(store,
            new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = e }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

        static void TestStore(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                var payload = Payload(tail: new byte[] { 9, 9 });
                Import(store, Entry(true, payload));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    long loc = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location LIMIT 1;") ?? "0");
                    string tags = os.Db.ExecScalar("SELECT group_concat(tag, ',') FROM (SELECT tag FROM smfm WHERE location_id = " + loc + " ORDER BY seq);") ?? "";
                    assert(tags == "GBPM,STMO,STBF,STHF,STSA,STMM,STMM,", $"smfm store: the view lists every block in order ({tags})");
                    assert(os.Db.ExecScalar("SELECT bytes FROM smfm WHERE location_id = " + loc + " AND tag = 'STMM' ORDER BY seq LIMIT 1;") == "3000", "smfm store: the view gives each block's size");
                    assert(os.Db.ExecScalar("SELECT carrier || ' ' || bytes FROM smfm_copy WHERE location_id = " + loc + ";") == "flac " + payload.Length, "smfm store: the carrier and the payload's length per copy");
                    var held = SmfmStore.Held(os.Dal, loc, out var carrier);
                    assert(held != null && held.SequenceEqual(payload) && carrier == "flac", "smfm store: the rows give the payload back byte for byte");
                    bool same;
                    using (var tx = os.Db.BeginTransaction()) { same = SmfmStore.Write(os.Dal, loc, payload, "flac", "t"); tx.Complete(); }
                    assert(!same, "smfm store: the same payload again writes nothing");
                }
                var changed = Payload();
                Import(store, Entry(true, changed));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(SmfmStore.Held(os.Dal, long.Parse(os.Db.ExecScalar("SELECT id FROM track_location LIMIT 1;") ?? "0"), out _)?.SequenceEqual(changed) == true, "smfm store: a changed payload replaces the copy's blocks whole");
                Import(store, Entry(false, null));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Db.ExecScalar("SELECT count(*) FROM smfm;") == "7", "smfm store: a copy not read this run keeps its blocks");
                Import(store, Entry(true, null));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Db.ExecScalar("SELECT count(*) FROM smfm;") == "0" && os.Db.ExecScalar("SELECT count(*) FROM smfm_copy;") == "0", "smfm store: a read that finds none removes them");
            }
            catch (Exception ex) { assert(false, "smfm store: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A FLAC carrying the payload in an APPLICATION block, as Sony's tagger writes it.</summary>
        static byte[] Flac(byte[] payload)
        {
            var f = new List<byte>(Encoding.ASCII.GetBytes("fLaC"));
            f.AddRange(new byte[] { 0, 0, 0, 34 }); f.AddRange(new byte[34]);                 // STREAMINFO
            int n = payload.Length + 4;
            f.AddRange(new byte[] { 0x80 | 2, (byte)(n >> 16), (byte)(n >> 8), (byte)n });  // last block: APPLICATION
            f.AddRange(Encoding.ASCII.GetBytes("SMFM"));
            f.AddRange(payload);
            return f.ToArray();
        }

        static void TestCapture(Action<bool, string> assert)
        {
            var dir = NewDir();
            bool wasOff = Program._noSmfm;
            try
            {
                var payload = Payload();
                var path = Path.Combine(dir, "a.flac");
                File.WriteAllBytes(path, Flac(payload));
                var read = SmfmReader.ReadPayload(path, out var carrier);
                assert(read != null && read.SequenceEqual(payload) && carrier == "flac", "smfm capture: the payload is read from a FLAC exactly");
                assert(SmfmReader.TryRead(path)?.Bpm == 120.5f, "smfm capture: the catalog's tempo read is unchanged");

                Program._noSmfm = true;
                var off = new TrackEntry();
                Program.ReadSmfmInto(off, path);
                assert(!off.SmfmRead && off.SmfmPayload == null, "smfm capture: SMFM off reads nothing, so the store keeps what it holds");
                Program._noSmfm = false;
                var on = new TrackEntry();
                Program.ReadSmfmInto(on, path);
                assert(on.SmfmRead && on.SmfmPayload?.SequenceEqual(payload) == true && on.SmfmCarrier == "flac", "smfm capture: SMFM on reads the payload for the store");
                var none = new TrackEntry();
                var plainPath = Path.Combine(dir, "none.flac"); File.WriteAllBytes(plainPath, PlainFlac());
                Program.ReadSmfmInto(none, plainPath);
                assert(none.SmfmRead && none.SmfmPayload == null, "smfm capture: a file with no payload is read as having none");
            }
            catch (Exception ex) { assert(false, "smfm capture: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Program._noSmfm = wasOff; try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>N1: a read that fails is not a read that found none. A failed SMFM read leaves the store's blocks; only a read
        /// that opened the file and found no payload removes them. Scan and backfill alike.</summary>
        static void TestReadFailure(Action<bool, string> assert)
        {
            var dir = NewDir();
            bool wasOff = Program._noSmfm;
            var wasStore = Program._storePath;
            try
            {
                Program._noSmfm = false;
                var payload = Payload();
                var path = Path.Combine(dir, "held.flac");
                File.WriteAllBytes(path, Flac(payload));
                var plain = Path.Combine(dir, "plain.flac");
                File.WriteAllBytes(plain, PlainFlac());
                var store = Path.Combine(dir, "truedat.db");
                Import(store, Entry(true, payload));

                var failed = new TrackEntry();
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var none = SmfmReader.ReadPayload(path, out _, out bool didFail);
                    assert(none == null && didFail, "smfm read: a file another program holds is a failed read, not a file with none");
                    Program.ReadSmfmInto(failed, path);
                    Program._storePath = store;
                    Program.ApplyBackfillSmfm(path);
                    Program._storePath = wasStore;
                }
                assert(!failed.SmfmRead, "smfm read: a failed read is not marked read, so the store keeps what it holds");
                assert(!Program._smfmBackfilled.ContainsKey(path), "smfm backfill: a failed read is not written to the store");
                Import(store, failed);
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Db.ExecScalar("SELECT count(*) FROM smfm;") == "7", "smfm store: after a failed read the copy keeps its blocks");

                var absent = new TrackEntry();
                Program.ReadSmfmInto(absent, plain);
                assert(absent.SmfmRead && absent.SmfmPayload == null, "smfm read: a FLAC that opens and holds no payload is read as having none");
                Import(store, absent);
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Db.ExecScalar("SELECT count(*) FROM smfm_copy;") == "0", "smfm store: a read that found none removes the copy's blocks");
            }
            catch (Exception ex) { assert(false, "smfm read failure: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Program._noSmfm = wasOff; Program._storePath = wasStore; Program._smfmBackfilled.Clear(); try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A FLAC with STREAMINFO only: it opens and holds no SMFM payload.</summary>
        static byte[] PlainFlac()
        {
            var f = new List<byte>(Encoding.ASCII.GetBytes("fLaC"));
            f.AddRange(new byte[] { 0x80, 0, 0, 34 }); f.AddRange(new byte[34]);
            return f.ToArray();
        }

        /// <summary>N2: the backfill writes to this computer's copy of a path, never to another machine's copy at the same path,
        /// whichever row the store lists last.</summary>
        static void TestBackfillScope(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                foreach (bool remove in new[] { false, true })
                {
                    string root = Path.Combine(dir, remove ? "r" : "w");
                    string music = Path.Combine(root, "m"); Directory.CreateDirectory(music);
                    string file = Path.Combine(music, "x.flac");
                    string store = Path.Combine(root, "truedat.db");
                    var mine = Payload(); var theirs = Payload(tail: new byte[] { 4, 4, 4 }); var fresh = Payload(tail: new byte[] { 6 });
                    var e = Entry(true, mine);
                    ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [file] = e },
                        music, "primary", true, "essentia", "x", "fixture", null, null);
                    long local, foreign;
                    string now = DateTime.UtcNow.ToString("o");
                    using (var os = OpenStore.Open(store, false, "selftest", now))
                    using (var tx = os.Db.BeginTransaction())
                    {
                        var dal = os.Dal;
                        string other = Uuid7.New();
                        dal.InsertMachine(other, "OTHER-HOST", now);
                        long otherRoot = dal.EnsureRoot(other, music, "mirror", now);
                        using (var st = os.Db.Prepare("SELECT id FROM track_location;")) { st.Step(); local = st.GetInt64(0); }
                        var cols = new List<string>();
                        using (var st = os.Db.Prepare("PRAGMA table_info(track_location);")) while (st.Step()) cols.Add(st.GetString(1)!);
                        string copy = string.Join(", ", cols.Where(c => c != "id"));
                        string pick = string.Join(", ", cols.Where(c => c != "id").Select(c => c == "root_id" ? otherRoot.ToString() : c));
                        os.Db.Exec($"INSERT INTO track_location({copy}) SELECT {pick} FROM track_location WHERE id = {local};");
                        using (var st = os.Db.Prepare("SELECT max(id) FROM track_location;")) { st.Step(); foreign = st.GetInt64(0); }
                        SmfmStore.Write(dal, foreign, theirs, "flac", now);
                        tx.Complete();
                    }
                    var write = new Dictionary<string, (byte[]? Payload, string? Carrier)>(PathComparer.Instance) { [file] = remove ? (null, null) : (fresh, "flac") };
                    int changed = SmfmStore.WriteByPath(store, write);
                    using (var os = OpenStore.Open(store, false, "selftest", now))
                    {
                        var l = SmfmStore.Held(os.Dal, local, out _);
                        var f = SmfmStore.Held(os.Dal, foreign, out _);
                        string what = remove ? "a read that found none" : "a new payload";
                        assert(changed == 1 && (remove ? l == null : l?.SequenceEqual(fresh) == true), $"smfm backfill: {what} reaches this computer's copy");
                        assert(f?.SequenceEqual(theirs) == true, $"smfm backfill: {what} leaves another machine's copy at the same path as it was");
                    }
                }
            }
            catch (Exception ex) { assert(false, "smfm backfill scope: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>N4: a block whose stated length runs past the end of the payload, however large, is kept as the opaque tail
        /// and never sized from that length; a store batch holding it commits its other entries too.</summary>
        static void TestBadLength(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var gbpm = BitConverter.GetBytes(120.5f); Array.Reverse(gbpm);
                var bad = new List<byte>(Block("GBPM", gbpm));
                var huge = Block("STMM", new byte[3]);
                huge[16] = 0x7f; huge[17] = 0xff; huge[18] = 0xff; huge[19] = 0xff;
                bad.AddRange(huge);
                var payload = bad.ToArray();
                List<SmfmReader.Block>? blocks = null;
                try { blocks = SmfmReader.SplitBlocks(payload); } catch (Exception ex) { assert(false, "smfm: a stated length past the end threw " + ex.GetType().Name); }
                if (blocks != null)
                    assert(blocks.Count == 2 && blocks[0].Tag == "GBPM" && blocks[1].Tag == "" && SmfmReader.JoinBlocks(blocks).SequenceEqual(payload),
                        $"smfm: a block whose length is past the end is the opaque tail, nothing lost ({string.Join(",", blocks.Select(b => b.Tag))})");
                var store = Path.Combine(dir, "truedat.db");
                var good = Entry(true, Payload());
                var odd = Entry(true, payload); odd.AudioStreamSha256 = new string('d', 64);
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = good, [@"D:\music\b.flac"] = odd },
                    @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                assert(os.Db.ExecScalar("SELECT count(*) FROM smfm_copy;") == "2", "smfm store: a batch with a malformed payload commits both copies' blocks");
            }
            catch (Exception ex) { assert(false, "smfm bad length: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The payload is found behind the optional parts of an ID3v2 tag: a whole tag in front of a FLAC, and the
        /// extended header of an MP3's tag. A block with a stated length near 2^31 does not hide the blocks before it.</summary>
        static void TestTagHeaders(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var payload = Payload();
                byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
                byte[] Synch(int n) => new[] { (byte)((n >> 21) & 0x7F), (byte)((n >> 14) & 0x7F), (byte)((n >> 7) & 0x7F), (byte)(n & 0x7F) };
                byte[] Plain(int n) => new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n };
                byte[] Tag(byte version, byte flags, byte[] body) => Join(Encoding.ASCII.GetBytes("ID3"), new byte[] { version, 0, flags }, Synch(body.Length), body);
                void Reads(string name, byte[] file, string what)
                {
                    var path = Path.Combine(dir, name);
                    File.WriteAllBytes(path, file);
                    var got = SmfmReader.ReadPayload(path, out _, out bool failed);
                    assert(got != null && got.SequenceEqual(payload), $"smfm: the payload is read from {what} ({(failed ? "read failed" : got == null ? "none found" : got.Length + " bytes")})");
                }
                Reads("prefix.flac", Join(Tag(4, 0, new byte[300]), Flac(payload)), "a FLAC with an ID3v2 tag in front");
                Reads("footer.flac", Join(Tag(4, 0x10, new byte[300]), new byte[10], Flac(payload)), "a FLAC with an ID3v2 tag that has a footer in front");

                var content = Join(new byte[] { 0 }, Encoding.ASCII.GetBytes("application/SMFMF"), new byte[] { 0, 0, 0 }, payload);
                byte[] Frame(byte[] size) => Join(Encoding.ASCII.GetBytes("GEOB"), size, new byte[2], content);
                Reads("plain3.mp3", Tag(3, 0, Frame(Plain(content.Length))), "an MP3 with no extended header");
                Reads("ext3.mp3", Tag(3, 0x40, Join(Plain(6), new byte[6], Frame(Plain(content.Length)))), "an MP3 with an ID3v2.3 extended header");
                Reads("ext4.mp3", Tag(4, 0x40, Join(Synch(6), new byte[] { 1, 0 }, Frame(Synch(content.Length)))), "an MP3 with an ID3v2.4 extended header");

                var gbpm = BitConverter.GetBytes(120.5f); Array.Reverse(gbpm);
                var huge = Block("STMM", new byte[3]);
                huge[16] = 0x7f; huge[17] = 0xff; huge[18] = 0xff; huge[19] = 0xff;
                assert(SmfmReader.Decode(Join(Block("GBPM", gbpm), Block("STMO", Bytes(160, 3)), huge))?.Bpm == 120.5f, "smfm: a stated length past the end does not hide the blocks before it");
            }
            catch (Exception ex) { assert(false, "smfm tag headers: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>N3: a cached --folder run with SMFM read and --refresh-smfm fills the store's blocks, through the real
        /// command line, not only the catalog's fields.</summary>
        static void TestCachedFolderCli(Action<bool, string> assert)
        {
            var exe = typeof(Program).Assembly.Location;
            var exeDir = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            if (!File.Exists(Path.Combine(exeDir, "essentia_streaming_extractor_music.exe")) || !File.Exists(ffmpeg))
            {
                Console.WriteLine("  NOT RUN  SMFM on a cached folder scan: needs essentia_streaming_extractor_music.exe and ffmpeg.exe beside the test binary");
                return;
            }
            var root = NewDir();
            bool keep = false;
            try
            {
                var music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                var tone = Path.Combine(music, "tone.flac");
                Child(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y tone.flac", out _, out _);
                string Q(string v) => "\"" + v + "\"";
                var catalog = Path.Combine(root, "mbxmoods.json");
                var store = Path.Combine(root, "truedat.db");
                string args = "--no-config --folder " + Q(music) + " --moods " + Q(catalog) + " --store " + Q(store) + " -p 1";
                var first = Child(exe, root, args, out int firstExit, out _);
                File.WriteAllText(Path.Combine(root, "first.log"), first);
                var stamp = File.GetLastWriteTimeUtc(tone);
                File.WriteAllBytes(tone, WithSmfm(File.ReadAllBytes(tone), Payload()));
                File.SetLastWriteTimeUtc(tone, stamp);   // unchanged to the scan: a cached hit
                var second = Child(exe, root, args + " --smfm --refresh-smfm", out int secondExit, out _);
                File.WriteAllText(Path.Combine(root, "second.log"), second);
                string held;
                using (var db = SqliteDb.OpenReadOnly(store)) held = db.ExecScalar("SELECT count(*) FROM smfm_copy;") ?? "";
                bool ok = firstExit == 0 && secondExit == 0 && second.Contains("CACHED") && held == "1";
                if (!ok) keep = true;
                assert(ok, $"smfm cached folder: --refresh-smfm on a cached track fills the store's blocks (exits {firstExit}/{secondExit}, cached {second.Contains("CACHED")}, copies {held})" + (ok ? "" : "  [fixture kept: " + root + "]"));
            }
            catch (Exception ex) { keep = true; assert(false, "smfm cached folder: threw " + ex.GetType().Name + ": " + ex.Message + "  [fixture kept: " + root + "]"); }
            finally { if (!keep) { try { Directory.Delete(root, true); } catch { } } }
        }

        /// <summary>The FLAC with an SMFM APPLICATION block added as its last metadata block, audio untouched.</summary>
        internal static byte[] WithSmfm(byte[] flac, byte[] payload)
        {
            var o = new List<byte>(flac.Take(4));
            int p = 4;
            while (true)
            {
                bool last = (flac[p] & 0x80) != 0;
                int len = (flac[p + 1] << 16) | (flac[p + 2] << 8) | flac[p + 3];
                o.Add((byte)(flac[p] & 0x7f)); o.AddRange(flac.Skip(p + 1).Take(3 + len));
                p += 4 + len;
                if (last) break;
            }
            int n = payload.Length + 4;
            o.AddRange(new byte[] { 0x80 | 2, (byte)(n >> 16), (byte)(n >> 8), (byte)n });
            o.AddRange(Encoding.ASCII.GetBytes("SMFM")); o.AddRange(payload);
            o.AddRange(flac.Skip(p));
            return o.ToArray();
        }

        internal static string Child(string exe, string cwd, string args, out int exitCode, out string stderrText) => Child(exe, cwd, args, out exitCode, out _, out stderrText);

        internal static string Child(string exe, string cwd, string args, out int exitCode, out string stdoutText, out string stderrText)
        {
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = cwd, Arguments = args, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("could not start the child");
            child.StandardInput.Close();
            var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(180000)) { try { child.Kill(); } catch { } throw new TimeoutException("the child did not exit within 180 seconds"); }
            exitCode = child.ExitCode;
            stderrText = stderr.GetAwaiter().GetResult();
            stdoutText = stdout.GetAwaiter().GetResult();
            return stdoutText + stderrText;
        }

        /// <summary>R1: a library moved to this computer can still hold its primary folder under the old machine, with this
        /// computer's mirror at the same path. The path's library copy is that primary, whichever machine recorded it: the SMFM,
        /// tag and library-length writers reach it, and the mirror stays as it was.</summary>
        static void TestAdoptedPrimary(Action<bool, string> assert)
        {
            var dir = NewDir();
            try
            {
                var store = Path.Combine(dir, "truedat.db"); var now = DateTime.UtcNow.ToString("o");
                const string song = @"X:\music\song.flac";
                var primaryPayload = Payload(); var mirrorPayload = Payload(tail: new byte[] { 4, 4 }); var fresh = Payload(tail: new byte[] { 6 });
                var e = Entry(true, primaryPayload);
                using (StoreLog.Quiet())
                    ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [song] = e }, @"X:\music", "primary", true, "essentia", "x", "fixture", null, null);
                long primary, mirror;
                using (StoreLog.Quiet())
                using (var os = OpenStore.Open(store, false, "selftest", now))
                using (var tx = os.Db.BeginTransaction())
                {
                    const string old = "f0f0f0f0-0000-0000-0000-000000000002";
                    os.Dal.InsertMachine(old, "selftest-old", now);
                    os.Db.Exec($"UPDATE library_root SET machine_id = '{old}';");   // the library's primary stays the old machine's
                    primary = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location;") ?? "0");
                    long mirrorRoot = os.Dal.EnsureRoot(os.Machine.Id, @"X:\music", "mirror", now);   // this computer holds the path as a mirror
                    CanonicalPath.Split(@"X:\music", song, out var rel, out var canon);
                    var entity = EntityResolver.Resolve(os.Dal, e.AudioStreamSha256, FacetKinds.ShaFrames, mirrorRoot, canon, "fixture", now);
                    mirror = os.Dal.UpsertLocation(entity.EntityId, mirrorRoot, rel, canon, song, now, now);
                    os.Dal.UpsertCopy(mirror, null, TrackEntryMapper.ToRow(e), now);
                    SmfmStore.Write(os.Dal, mirror, mirrorPayload, "flac", now);
                    tx.Complete();
                }
                var smfm = new Dictionary<string, (byte[]? Payload, string? Carrier)>(PathComparer.Instance) { [song] = (fresh, "flac") };
                int replaced = SmfmStore.WriteByPath(store, smfm);
                byte[]? P(long loc) { using var os = OpenStore.Open(store, false, "selftest", now); return SmfmStore.Held(os.Dal, loc, out _); }
                assert(replaced == 1 && P(primary)?.SequenceEqual(fresh) == true && P(mirror)?.SequenceEqual(mirrorPayload) == true,
                    "adopted primary: an SMFM backfill reaches the library's primary held under the old machine, and the mirror keeps its blocks");
                smfm[song] = (null, null);
                int removed = SmfmStore.WriteByPath(store, smfm);
                assert(removed == 1 && P(primary) == null && P(mirror)?.SequenceEqual(mirrorPayload) == true,
                    "adopted primary: a read that found none removes the primary's blocks, and the mirror keeps its own");

                var read = new TagFacts.TagRead();
                read.Facts.Add(new TagFacts.Fact { Name = "isrc", Value = "USABC1234567", Source = "fixture" });
                int tagged = TagFactStore.WriteByPath(store, new Dictionary<string, TagFacts.TagRead>(PathComparer.Instance) { [song] = read });
                var lengths = DurationStore.WriteLibrary(store, new Dictionary<string, int>(PathComparer.Instance) { [song] = 183000 });
                using (var os = OpenStore.Open(store, false, "selftest", now))
                {
                    string? Q(string sql) => os.Db.ExecScalar(sql);
                    assert(tagged == 1 && Q($"SELECT count(*) FROM tag_fact WHERE location_id = {primary};") == "1" && Q($"SELECT count(*) FROM tag_fact WHERE location_id = {mirror};") == "0",
                        "adopted primary: a tag backfill reaches the primary, not the mirror");
                    assert(lengths.Written == 1 && Q($"SELECT ms FROM track_duration WHERE location_id = {primary} AND source = 'library';") == "183000" && Q($"SELECT count(*) FROM track_duration WHERE location_id = {mirror};") == "0",
                        "adopted primary: the library's length lands on the primary, not the mirror");
                }
            }
            catch (Exception ex) { assert(false, "adopted primary: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
