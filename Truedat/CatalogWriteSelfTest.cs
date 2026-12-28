using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Truedat.Store;

namespace Truedat
{
    /// <summary>A catalog that cannot be written or read: the run ends with the exit code that says so and one sentence, the catalog
    /// stays as it was, and nothing is left beside it. Through the real command line, with the catalog open in this process, marked
    /// read-only, or cut short.</summary>
    internal static class CatalogWriteSelfTest
    {
        static readonly string Exe = ExecutableHost.CurrentExecutablePath;
        static readonly int CannotWrite = Failure.ExitFor(Failure.Kind.CannotWrite), Refused = Failure.ExitFor(Failure.Kind.Refused);

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("A catalog that cannot be written: exit 5, one sentence, the catalog as it was");
            var root = Path.Combine(SelfTestTemp.Root, "catalog-write-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var (name, test) in new (string, Action<Action<bool, string>, string>)[]
                {
                    ("verbs", Verbs), ("damaged", Damaged), ("store", StoreVerb), ("copies", Copies), ("last save", LastSave),
                })
                {
                    var dir = Path.Combine(root, name.Replace(' ', '-'));
                    Directory.CreateDirectory(dir);
                    try { test(assert, dir); }
                    catch (Exception ex) { assert(false, $"catalog write ({name}): threw {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static string Q(string s) => "\"" + s + "\"";

        static string Tail(string log)
        {
            log = log.Trim().Replace("\r", "").Replace("\n", " | ");
            return log.Length > 400 ? log.Substring(log.Length - 400) : log;
        }

        /// <summary>Whether the run ended as a program that fell over: the runtime's own text or code.</summary>
        static bool Crashed(string log, int exit) => exit == unchecked((int)0xE0434352) || log.Contains("Unhandled Exception") || log.Contains("unexpected error");

        static string[] Backups(string catalog)
            => Directory.GetFiles(Path.GetDirectoryName(catalog)!, Path.GetFileName(catalog) + ".bak.*.zip").OrderBy(f => f, StringComparer.Ordinal).ToArray();

        /// <summary>An entry every one of the verbs has something to change in: legacy keys, SMFM, a codec labeled 'other'.</summary>
        static JsonObject Entry() => new JsonObject
        {
            ["artist"] = "Fixture", ["title"] = "t", ["bpm"] = 100.5, ["valence"] = 0.5, ["arousal"] = 0.5,
            ["smfmScores"] = new JsonArray(1, 2, 3, 4, 5, 6, 7, 8, 9, 10), ["lastModified"] = "2026-05-01T00:00:00Z",
            ["fingerprint.v1"] = new JsonObject
            {
                ["audioHead64kMd5"] = new string('0', 32), ["fileSize"] = 1000, ["pathTail"] = "x", ["durationMs"] = 200000,
                ["sampleRate"] = 44100, ["channels"] = 2, ["codec"] = "other", ["codecRaw"] = "taglib/asf", ["bitrate"] = 320,
            },
        };

        static string Catalog(params string[] paths)
        {
            var tracks = new JsonObject();
            foreach (var p in paths) tracks[p] = Entry();
            return new JsonObject { ["version"] = "1.0", ["trackCount"] = paths.Length, ["tracks"] = tracks }.ToJsonString();
        }

        internal static void WriteLibrary(string xml, params string[] files)
        {
            string Track(int id, string location) =>
                "\t\t<key>" + id + "</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>" + id + "</integer>\n"
                + "\t\t\t<key>Name</key><string>t" + id + "</string>\n\t\t\t<key>Total Time</key><integer>200000</integer>\n"
                + "\t\t\t<key>Location</key><string>" + new Uri(location).AbsoluteUri + "</string>\n\t\t</dict>\n";
            File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n"
                + string.Concat(files.Select((f, i) => Track(i + 1, f))) + "\t</dict>\n</dict>\n</plist>\n");
        }

        /// <summary>The seven verbs that rewrite a catalog, each run while another handle has the catalog open.</summary>
        static void Verbs(Action<bool, string> assert, string dir)
        {
            string lib = Path.Combine(dir, "Library"), music = Path.Combine(dir, "music"), src = Path.Combine(dir, "src");
            foreach (var d in new[] { lib, music, src }) Directory.CreateDirectory(d);
            string a = Path.Combine(music, "a.asf"), b = Path.Combine(music, "b.asf"), c = Path.Combine(music, "c.asf");
            foreach (var f in new[] { a, b, c }) File.WriteAllBytes(f, new byte[16]);
            string xml = Path.Combine(lib, "iTunes Music Library.xml"), catalog = Path.Combine(lib, "mbxmoods.json"), rules = Path.Combine(lib, "mbxmoods-exclude.json");
            WriteLibrary(xml, a, b, c);
            File.WriteAllText(catalog, Catalog(a, b, c));
            string one = Path.Combine(src, "one.json"), two = Path.Combine(src, "two.json");
            File.WriteAllText(one, Catalog(a)); File.WriteAllText(two, Catalog(b));
            string moods = $"--no-config --no-store --moods {Q(catalog)}";

            // One backup from a verb that worked: the only way back to the catalog as it stood before that verb.
            var log = ListRecordSelfTest.RunChild(Exe, lib, $"{moods} --prune-entry {Q(c)}", out int exit);
            var first = Backups(catalog);
            if (exit != 0 || first.Length != 1) { assert(false, $"catalog write: (fixture) a verb that works leaves one backup (exit {exit}, {first.Length} backups) {Tail(log)}"); return; }
            var was = File.ReadAllText(catalog);

            var verbs = new (string Flag, string Args)[]
            {
                ("--strip-smfm", $"{moods} --strip-smfm"),
                ("--prune-entry", $"{moods} --prune-entry {Q(a)}"),
                ("--prune-excluded", $"{moods} --prune-excluded"),
                ("--fixup --remap", $"{moods} --fixup --remap {Q(music + "=" + Path.Combine(dir, "moved"))}"),
                ("--migrate", $"--no-config --no-store --migrate {Q(xml)}"),
                ("--fixup", $"--no-config --no-store --fixup {Q(xml)}"),
                ("--merge-moods", $"--no-config --no-store --merge-moods --merge-source {Q(one)} --merge-source {Q(two)} --merge-output {Q(catalog)}"),
            };
            foreach (var (flag, args) in verbs)
            {
                if (flag == "--prune-excluded")
                    File.WriteAllText(rules, new JsonObject { ["schemaVersion"] = 1, ["rules"] = new JsonArray(new JsonObject { ["kind"] = "file", ["action"] = "exclude", ["path"] = a }) }.ToJsonString());
                using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))   // readable by everyone, replaceable by nobody
                    log = ListRecordSelfTest.RunChild(Exe, lib, args, out exit);
                if (flag == "--prune-excluded") File.Delete(rules);
                bool ok = exit == CannotWrite && !Crashed(log, exit) && log.Contains(catalog);
                assert(ok, $"catalog write: {flag} of a catalog open in another program ends with exit {CannotWrite} and names the file (exit {exit}){(ok ? "" : " " + Tail(log))}");
                assert(File.ReadAllText(catalog) == was && !File.Exists(catalog + ".tmp"),
                    $"catalog write: {flag} leaves the catalog as it was and no temp file beside it (temp file there: {File.Exists(catalog + ".tmp")})");
                assert(File.Exists(first[0]), $"catalog write: {flag} keeps the backup an earlier verb made ({Backups(catalog).Length} backups there)");
                try { File.Delete(catalog + ".tmp"); } catch { }
                if (!File.Exists(first[0])) { var left = Backups(catalog); if (left.Length > 0) File.Copy(left[0], first[0]); }
            }

            File.SetAttributes(catalog, FileAttributes.ReadOnly);
            try { log = ListRecordSelfTest.RunChild(Exe, lib, $"{moods} --strip-smfm", out exit); }
            finally { File.SetAttributes(catalog, FileAttributes.Normal); }
            bool denied = exit == CannotWrite && !Crashed(log, exit) && log.Contains(catalog) && File.ReadAllText(catalog) == was && !File.Exists(catalog + ".tmp");
            assert(denied, $"catalog write: --strip-smfm of a read-only catalog ends the same way (exit {exit}, temp file there: {File.Exists(catalog + ".tmp")}){(denied ? "" : " " + Tail(log))}");
            try { File.Delete(catalog + ".tmp"); } catch { }

            log = ListRecordSelfTest.RunChild(Exe, lib, $"{moods} --strip-smfm", out exit);
            var kept = Backups(catalog);
            assert(exit == 0 && !File.ReadAllText(catalog).Contains("smfmScores") && kept.Length == 1 && !File.Exists(first[0]),
                $"catalog write: once the catalog is free the verb works, and only then are the older backups removed (exit {exit}, {kept.Length} backups){(exit == 0 ? "" : " " + Tail(log))}");
        }

        /// <summary>A catalog cut short, given to the two verbs that read it as a document with no other check before.</summary>
        static void Damaged(Action<bool, string> assert, string dir)
        {
            string music = Path.Combine(dir, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.asf"); File.WriteAllBytes(a, new byte[16]);
            string xml = Path.Combine(dir, "iTunes Music Library.xml"), catalog = Path.Combine(dir, "mbxmoods.json");
            WriteLibrary(xml, a);
            var whole = Catalog(a);
            var cut = whole.Substring(0, whole.Length - 40);
            foreach (var verb in new[] { "--migrate", "--fixup" })
            {
                File.WriteAllText(catalog, cut);
                var log = ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store {verb} {Q(xml)}", out int exit);
                bool ok = exit == Refused && !Crashed(log, exit) && log.Contains(catalog) && File.ReadAllText(catalog) == cut;
                assert(ok, $"catalog write: {verb} of a catalog that is cut short is refused with exit {Refused}, and the file is left alone (exit {exit}){(ok ? "" : " " + Tail(log))}");
            }
        }

        /// <summary>With a store, a verb whose own write fails still ends inside the store's write path: the files are published
        /// again and the run record is written. The catalog is taken by another handle after the store's state is published,
        /// which a command line cannot time, so the verb is started here.</summary>
        static void StoreVerb(Action<bool, string> assert, string dir)
        {
            string store = Path.Combine(dir, "truedat.db"), catalog = Path.Combine(dir, "mbxmoods.json");
            const string track = @"D:\Music\t.flac";
            var entry = new TrackEntry
            {
                Features = new TrackFeatures { Artist = "A", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 }, SmfmScores = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, SmfmChannel = 9, SmfmBpm = 120 },
                LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('c', 64),
            };
            using (StoreLog.Quiet())
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [track] = entry }, @"D:\Music", "primary", true, "essentia", "x", "fixture", null, null);

            var savedStore = Program._storePath; int savedExit = Environment.ExitCode;
            TextWriter savedOut = Console.Out, savedErr = Console.Error;
            var printed = new StringWriter();
            int exit = -1; Exception? thrown = null;
            try
            {
                Program._storePath = store;
                Environment.ExitCode = 0;
                Console.SetOut(printed); Console.SetError(printed);
                using (StoreLog.Quiet())
                    exit = Program.RunStoreBackedVerb("strip", "--strip-smfm", catalog, () =>
                    {
                        using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read)) Program.RunStripSmfm(catalog, false);
                        return Environment.ExitCode;
                    });
            }
            catch (Exception ex) { thrown = ex; }
            finally { Console.SetOut(savedOut); Console.SetError(savedErr); Program._storePath = savedStore; Environment.ExitCode = savedExit; }

            bool read = StoreResult.TryRead(StoreResult.PathFor(store), out var rec);
            var note = read ? rec.Messages.FirstOrDefault(m => m.Id.StartsWith(Failure.Family, StringComparison.Ordinal)) : null;
            bool ok = thrown == null && exit == CannotWrite && read && rec.Verb == "strip" && rec.ExitCode == CannotWrite && note?.Id == Failure.IdFor(Failure.Kind.CannotWrite);
            assert(ok, $"catalog write: with a store, --strip-smfm of a catalog open in another program ends with exit {CannotWrite} and its record says so "
                + $"(exit {exit}, record {(read ? rec.Verb + " " + rec.ExitCode : "not written")}, {note?.Id ?? "no message"}{(thrown == null ? "" : ", threw " + thrown.GetType().Name + ": " + thrown.Message)}){(ok ? "" : " " + Tail(printed.ToString()))}");
            int[]? smfm = null;
            using (StoreLog.Quiet())
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
                foreach (var (_, back) in os.Dal.ReadEntries(os.Dal.LibraryRoots().Select(x => x.Id))) smfm = back.Features.SmfmScores;
            assert(smfm != null && File.Exists(catalog) && File.ReadAllText(catalog).Contains("smfmScores") && !File.Exists(catalog + ".tmp"),
                $"catalog write: the store and the published catalog still hold what the verb did not write, and no temp file is left (store SMFM {(smfm == null ? "gone" : "kept")}, temp file there: {File.Exists(catalog + ".tmp")})");
        }

        /// <summary>A catalog that does not parse is kept aside once, however many runs load it.</summary>
        static void Copies(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var whole = Catalog(@"D:\Music\a.wav", @"D:\Music\b.wav");
            string[] Kept() => Directory.GetFiles(dir, "mbxmoods.json.corrupt.*");
            string Verify(out int code) => ListRecordSelfTest.RunChild(Exe, dir, $"--no-config --no-store --verify --moods {Q(catalog)}", out code);

            File.WriteAllText(catalog, whole.Substring(0, whole.Length - 40));
            var log = Verify(out int exit);
            var one = Kept();
            assert(exit == Refused && one.Length == 1, $"catalog write: a catalog that does not parse is refused and kept aside (exit {exit}, {one.Length} copies){(exit == Refused ? "" : " " + Tail(log))}");
            Thread.Sleep(1100);   // a copy is named to the second
            log = Verify(out exit);
            var two = Kept();
            bool same = exit == Refused && two.Length == 1 && one.Length == 1 && log.Contains(Path.GetFileName(one[0]));
            assert(same, $"catalog write: a second run on the same file makes no second copy, and names the one that holds it (exit {exit}, {two.Length} copies){(same ? "" : " " + Tail(log))}");
            File.WriteAllText(catalog, whole.Substring(0, whole.Length - 80));
            Thread.Sleep(1100);
            log = Verify(out exit);
            assert(exit == Refused && Kept().Length == 2, $"catalog write: a file damaged another way is kept aside too (exit {exit}, {Kept().Length} copies)");
        }

        /// <summary>The last save of a scan with no store, while another handle has the catalog open.</summary>
        static void LastSave(Action<bool, string> assert, string dir)
        {
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(Exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            { Console.WriteLine("  NOT RUN  catalog write: a scan's last save needs essentia_streaming_extractor_music.exe beside the test binary"); return; }
            const string Empty = "{\"version\":\"1.0\",\"trackCount\":0,\"tracks\":{}}";
            (bool Read, StoreResultFile Rec, StoreResultMessage? Note) Record(string lib)
            {
                bool read = StoreResult.TryRead(Path.Combine(lib, StoreResultFile.FileName), out var rec);
                return (read, rec, read ? rec.Messages.FirstOrDefault(m => m.Id == Failure.IdFor(Failure.Kind.CannotWrite)) : null);
            }

            // One file, held to the end.
            {
                string lib = Path.Combine(dir, "one"); Directory.CreateDirectory(lib);
                string catalog = Path.Combine(lib, "mbxmoods.json"), tone = Path.Combine(lib, "a.wav");
                File.WriteAllText(catalog, Empty); SafeWriteSelfTest.WriteTone(tone);
                string log; int exit;
                using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
                    log = ListRecordSelfTest.RunChild(Exe, lib, $"--no-config --no-store --analyze-file {Q(tone)} --moods {Q(catalog)}", out exit);
                var (read, rec, note) = Record(lib);
                bool ok = exit == CannotWrite && !Crashed(log, exit) && log.Contains(catalog) && log.Contains("another program") && !log.Contains("Saved to:");
                assert(ok, $"catalog write: --analyze-file with the catalog open in another program ends with exit {CannotWrite} and says which file (exit {exit}){(ok ? "" : " " + Tail(log))}");
                assert(File.ReadAllText(catalog) == Empty && !File.Exists(catalog + ".tmp"), $"catalog write: the catalog is as it was, with no temp file beside it (temp file there: {File.Exists(catalog + ".tmp")})");
                assert(read && rec.ExitCode == CannotWrite && note != null && note.Text.Contains(catalog),
                    $"catalog write: the run record names the failure and the file (record {(read ? "exit " + rec.ExitCode : "not written")}, {note?.Id ?? "no message"})");
            }

            // A list of two, one of them not audio, held to the end: what does not depend on the catalog is still written.
            {
                string lib = Path.Combine(dir, "list"); Directory.CreateDirectory(lib);
                string catalog = Path.Combine(lib, "mbxmoods.json"), tone = Path.Combine(lib, "a.wav"), bad = Path.Combine(lib, "bad.wav");
                string list = Path.Combine(lib, "list.txt"), progress = Path.Combine(lib, "progress.json"), review = Path.Combine(lib, ReviewLedger.FileName);
                File.WriteAllText(catalog, Empty); SafeWriteSelfTest.WriteTone(tone); File.WriteAllText(bad, "not audio");
                File.WriteAllText(list, tone + "\r\n" + bad + "\r\n");
                string log; int exit;
                using (new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
                    log = ListRecordSelfTest.RunChild(Exe, lib, $"--no-config --no-store -p 1 --file-list {Q(list)} --moods {Q(catalog)} --progress {Q(progress)}", out exit);
                var (read, rec, note) = Record(lib);
                bool ok = exit == CannotWrite && !Crashed(log, exit) && log.Contains(catalog) && File.ReadAllText(catalog) == Empty && !File.Exists(catalog + ".tmp");
                assert(ok, $"catalog write: --file-list with the catalog open in another program ends with exit {CannotWrite}, the catalog as it was (exit {exit}){(ok ? "" : " " + Tail(log))}");
                string state = "none";
                try { using var doc = JsonDocument.Parse(File.ReadAllText(progress)); state = doc.RootElement.GetProperty("state").GetString() ?? "none"; } catch { }
                bool listed = File.Exists(review) && File.ReadAllText(review).Contains("bad.wav");
                assert(state == "failed" && listed && read && rec.ExitCode == CannotWrite && note != null,
                    $"catalog write: the progress file says failed, the review list holds the file that did not analyze, and the record names the failure (state {state}, review list {(listed ? "written" : "not written")}, {note?.Id ?? "no message"})");
            }

            // A library scan, with the catalog let go while the save waits for it.
            {
                string lib = Path.Combine(dir, "library"); Directory.CreateDirectory(lib);
                string catalog = Path.Combine(lib, "mbxmoods.json"), tone = Path.Combine(lib, "a.wav"), xml = Path.Combine(lib, "iTunes Music Library.xml");
                File.WriteAllText(catalog, Empty); SafeWriteSelfTest.WriteTone(tone); WriteLibrary(xml, tone);
                string log; int exit; bool over = false, seen = false;
                var held = new FileStream(catalog, FileMode.Open, FileAccess.Read, FileShare.Read);
                var letGo = new Thread(() =>
                {
                    // The temp file is there from the moment the save starts until it has worked or given up.
                    while (!Volatile.Read(ref over) && !File.Exists(catalog + ".tmp")) Thread.Sleep(10);
                    seen = File.Exists(catalog + ".tmp");
                    if (seen) Thread.Sleep(1500);
                    held.Dispose();
                });
                letGo.Start();
                try { log = ListRecordSelfTest.RunChild(Exe, lib, $"{Q(xml)} --no-config --no-store -p 1", out exit); }
                finally { Volatile.Write(ref over, true); letGo.Join(); }
                bool ok = exit == 0 && !Crashed(log, exit) && File.ReadAllText(catalog).Contains("a.wav") && !File.Exists(catalog + ".tmp");
                assert(ok, $"catalog write: a library scan waits for a program that has the catalog open, and saves once it lets go (exit {exit}, save seen waiting: {seen}){(ok ? "" : " " + Tail(log))}");
            }
        }
    }
}
