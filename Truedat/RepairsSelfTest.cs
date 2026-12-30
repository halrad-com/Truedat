using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Truedat.Edges;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Small faults, each with the case that showed it: a verify that meets a file another program holds, a verify's receipts
    /// under a catalog with a name of its own, a store completed on open, an edges file over a row that cannot be read, a preview
    /// whose write fails part way, a typed SMFM flag against a saved one, a share that gives no file index, and two messages.
    /// </summary>
    internal static class RepairsSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Repairs: small faults, each with the case that showed it");
            EvidenceSelfTest.Part(assert, "verify", Verify);
            EvidenceSelfTest.Part(assert, "long path", LongPath);
            EvidenceSelfTest.Part(assert, "store completed on open", StoreMark);
            EvidenceSelfTest.Part(assert, "edges file", EdgesFile);
            EvidenceSelfTest.Part(assert, "preview", Preview);
            EvidenceSelfTest.Part(assert, "words and settings", Words);
        }

        static string Q(string p) => "\"" + p + "\"";
        static string Dir(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;

        static string Catalog(params (string Path, JsonObject Entry)[] tracks)
        {
            var list = new JsonObject();
            foreach (var t in tracks) list[t.Path] = t.Entry;
            return new JsonObject { ["version"] = 1, ["trackCount"] = list.Count, ["tracks"] = list }.ToJsonString();
        }

        static string Reports(string lib) => string.Join("\n", Directory.GetFiles(lib, "mbxmoods-verify*.csv", SearchOption.AllDirectories).Select(File.ReadAllText));

        // ---- --verify: a file another program holds, and the receipts of a catalog with its own name ----------

        static void Verify(Action<bool, string> check, string root)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            string lib = Dir(root, "lib"), music = Dir(root, "music");
            var wav = Path.Combine(music, "a.wav");
            DeferPublishSelfTest.Tone(wav, 440);
            var moods = Path.Combine(lib, "mine.json");
            File.WriteAllText(moods, Catalog((wav, new JsonObject { ["audioStreamSha256"] = new string('a', 64) })));

            string held;
            using (File.Open(wav, FileMode.Open, FileAccess.Read, FileShare.None))
                held = ListRecordSelfTest.RunChild(exe, lib, "--no-config --no-store --verify --moods " + Q(moods), out _);
            var report = Reports(lib);
            check(report.Contains("ERROR"), "fixture: a file held by another program is an error row (" + held.Trim().Split('\n').Last().Trim() + ")");
            check(report.Contains($"{Program.SharedReadRetries} retries"), "a file another program holds is tried again before it is called an error, and the row says how often");

            var run = ListRecordSelfTest.RunChild(exe, lib, "--no-config --no-store --verify --moods " + Q(moods), out int verifyExit);
            var receipts = Directory.GetFiles(lib, "*.receipt.json");
            check(receipts.Length == 1, $"fixture: a verify of a catalog named mine.json leaves one receipt (exit {verifyExit}, {string.Join(", ", receipts.Select(Path.GetFileName))})");
            var coverage = ListRecordSelfTest.RunChild(exe, lib, "--no-config --no-store --verify-coverage --moods " + Q(moods), out int coverageExit);
            check(!coverage.Contains("No verify receipts found"), $"--verify-coverage finds the receipt that --verify wrote for a catalog with a name of its own (exit {coverageExit})");
            if (run.Length == 0) check(false, "fixture: the verify printed nothing");
        }

        // ---- --verify --backfill on a file whose path is 260 characters or more ---------------------------------

        static void LongPath(Action<bool, string> check, string root)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            string lib = Dir(root, "lib"), music = Dir(root, "music");
            var deep = music;
            while (deep.Length < 270) deep = Path.Combine(deep, new string('d', 40));
            Directory.CreateDirectory(deep);
            string near = Path.Combine(music, "near.wav"), far = Path.Combine(deep, "far.wav");
            DeferPublishSelfTest.Tone(near, 440);
            DeferPublishSelfTest.Tone(far, 330);
            var moods = Path.Combine(lib, Program.MoodsFileName);
            JsonObject Entry(string f) => new JsonObject { ["fingerprint.v1"] = new JsonObject { ["fileSize"] = new FileInfo(f).Length } };
            File.WriteAllText(moods, Catalog((near, Entry(near)), (far, Entry(far))));
            var log = ListRecordSelfTest.RunChild(exe, lib, "--no-config --no-store --verify --backfill --backfill-level identity --moods " + Q(moods), out int exit);
            var tracks = JsonNode.Parse(File.ReadAllText(moods))?["tracks"];
            int Rate(string f) => (int?)tracks?[f]?["fingerprint.v1"]?["sampleRate"] ?? 0;
            check(Rate(near) == 44100, $"fixture: a backfill reads a file's properties into an entry that lacks them (exit {exit}, {log.Trim().Split('\n').Last().Trim()})");
            check(Rate(far) == 44100, $"and of a file whose path is {far.Length} characters long ({Rate(far)})");
        }

        // ---- a store an earlier build of this schema made ------------------------------------------------------

        static void StoreMark(Action<bool, string> check, string root)
        {
            var store = Path.Combine(root, "truedat.db");
            var one = new Dictionary<string, TrackEntry>(PathComparer.Instance)
            {
                [@"D:\music\a.flac"] = new TrackEntry
                {
                    Features = new TrackFeatures { Artist = "A", Title = "a", Bpm = 120 },
                    LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('a', 64),
                },
            };
            ImportCommand.ExecuteEntries(store, one, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
            using (var db = SqliteDb.Open(store, false))
            {
                db.Exec("DROP VIEW IF EXISTS analysis;");
                foreach (var c in new[] { "tempo", "tempoAgreement", "tempoHalf", "tempoHalfStrength", "tempoDouble", "tempoDoubleStrength" })
                    db.Exec($"ALTER TABLE track_content DROP COLUMN {c};");
            }
            // The open is stopped right after the columns are added: by the line that says so, which a full disk or a closed
            // console can fail.
            var sinkWas = StoreLog.Sink; var thresholdWas = StoreLog.Threshold;
            string? stopped = null;
            try
            {
                StoreLog.Threshold = StoreLogLevel.Notice;
                StoreLog.Sink = s => { if (s.Contains("was updated to schema")) throw new IOException("the line could not be written"); };
                try { using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")); }
                catch (IOException ex) { stopped = ex.Message; }
            }
            finally { StoreLog.Sink = sinkWas; StoreLog.Threshold = thresholdWas; }
            bool added; string? mark;
            using (var db = SqliteDb.Open(store, false))
            {
                added = db.ExecScalar("SELECT count(*) FROM pragma_table_info('track_content') WHERE name = 'tempo';") == "1";
                mark = db.ExecScalar($"SELECT value FROM store_meta WHERE key = '{StoreScan.RescanPendingKey}';");
            }
            check(stopped != null && added, $"fixture: the open stopped after the columns were added ({stopped ?? "not stopped"}, columns {(added ? "added" : "not added")})");
            check(!string.IsNullOrEmpty(mark) && mark!.Contains("tempo"), $"a store that got its new columns is marked for a rescan with them, so a stop in between cannot lose the mark ({mark ?? "no mark"})");
        }

        // ---- mbxedges.v1.json over a row that cannot be read ---------------------------------------------------

        static void EdgesFile(Action<bool, string> check, string root)
        {
            const string kind = "content_hash:audio-stream-sha256";
            string bad = new string('a', 64), good = new string('b', 64);
            var version = new EdgeSettings().ProducerVersion;
            var path = Path.Combine(root, EdgeCompanion.FileName);
            string? threw = null;
            using (var os = OpenStore.Open(Path.Combine(root, "truedat.db"), true, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
            {
                var fold = EdgeSelfTest.SyntheticFold(root);
                using (var tx = os.Db.BeginTransaction())
                {
                    EdgeStore.Write(os.Dal, bad, kind, null, fold, captureArrays: true);
                    EdgeStore.Write(os.Dal, good, kind, null, fold, captureArrays: true);
                    tx.Complete();
                }
                os.Db.Exec($"UPDATE edge SET arrays = x'0102030405060708' WHERE content_hash = '{bad}';");
                try { EdgeCompanion.WriteFromStore(os.Dal, path, version, "essentia_streaming_extractor_music unknown"); }
                catch (Exception ex) { threw = ex.GetType().Name + ": " + ex.Message; }
            }
            check(threw == null, $"one track whose edge row cannot be read does not stop the file for every other track ({threw ?? "written"})");
            var doc = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
            check(doc?["tracks"]?[good] != null && doc?["tracks"]?[bad] == null, "the file holds the track that can be read and leaves the other out");
            check((int?)doc?["trackCount"] == 1, $"and its count is the tracks it holds ({(int?)doc?["trackCount"]})");
            check(!File.Exists(path + ".tmp"), "no temporary file is left");
        }

        // ---- preview.json and its page -------------------------------------------------------------------------

        static void Preview(Action<bool, string> check, string root)
        {
            const string earlier = "{\"kind\":\"preview\",\"earlier\":true}";
            var path = Path.Combine(root, "preview.json");
            File.WriteAllText(path, earlier);
            var broken = new PreviewPlan();
            broken.Review.Add(new PreviewCandidate { Reasons = null! });
            string? threw = null;
            try { PreviewWriter.WritePreviewJson(path, broken); } catch (Exception ex) { threw = ex.GetType().Name; }
            check(threw != null, "fixture: the write fails part way");
            check(File.ReadAllText(path) == earlier, "a write that fails leaves the preview.json that was there whole");
            check(Directory.GetFiles(root).Length == 1, $"and nothing beside it ({string.Join(", ", Directory.GetFiles(root).Select(Path.GetFileName))})");

            string? failed = null;
            try { PreviewWriter.WritePreviewJson(path, new PreviewPlan()); } catch (Exception ex) { failed = ex.GetType().Name + ": " + ex.Message; }
            var now = File.ReadAllText(path);
            check(failed == null && now != earlier && JsonNode.Parse(now)?["kind"]?.GetValue<string>() == "preview", $"a write that works replaces it ({failed ?? "written"})");
            var page = Path.Combine(root, PreviewWriter.PreviewHtmlFileName);
            File.WriteAllText(page, "earlier page");
            try { PreviewWriter.WritePreviewHtml(page, new PreviewPlan()); } catch (Exception ex) { failed = ex.GetType().Name + ": " + ex.Message; }
            check(failed == null && File.ReadAllText(page).Contains("<html"), $"and so does the page ({failed ?? "written"})");
            check(Directory.GetFiles(root).Length == 2, $"with no temporary file left ({string.Join(", ", Directory.GetFiles(root).Select(Path.GetFileName))})");
        }

        // ---- settings, identities and two messages -------------------------------------------------------------

        static void Words(Action<bool, string> check, string root)
        {
            string[] Left(string[] saved, params string[] typed) => Program.DropConfigArgsOverriddenBy(saved, typed);
            check(Left(new[] { "--refresh-smfm", "--keep-backups", "3" }, "--no-smfm").SequenceEqual(new[] { "--keep-backups", "3" }),
                "a typed --no-smfm wins over a saved refresh-smfm, and nothing else is dropped");
            check(Left(new[] { "--no-smfm" }, "--refresh-smfm").Length == 0, "a typed --refresh-smfm wins over a saved no-smfm");
            check(Left(new[] { "--no-smfm" }, "--smfm").Length == 0, "a typed --smfm wins over a saved no-smfm");
            check(Left(new[] { "--no-smfm", "--refresh-smfm" }).Length == 2, "with neither typed the saved settings stay as they are");

            check(!WorkFolder.IdentityKnown(0x1234ABCD, 0, 0), "a volume that gives a serial number and no file index does not identify a file");
            check(WorkFolder.IdentityKnown(0x1234ABCD, 0, 7) && WorkFolder.IdentityKnown(0, 1, 0) && !WorkFolder.IdentityKnown(0, 0, 0), "a file index does, with or without a serial number");
            string a = Path.Combine(root, "a.bin"), b = Path.Combine(root, "b.bin");
            File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
            check(WorkFolder.TryIdentity(a, out var ia) && WorkFolder.TryIdentity(b, out var ib) && ia != ib && WorkFolder.SameEntry(a, Path.Combine(root, ".", "a.bin")),
                "two files on a local disk are two, and one file under two spellings is one");

            var stall = Program.StallMessage(200, 4, 5, "");
            int window = Program.EssentiaPollSeconds * Program.EssentiaStallIdlePolls;
            check(stall.Contains($"for {window}s") && !stall.Contains("60s"), $"a stalled extractor's message gives the window that was waited ({stall})");

            var dir = Path.Combine(root, "lib");
            check(Program.RestoredPlace(dir, ResetCommand.ConfigEntryName) == ResetCommand.ConfigDestination,
                $"--restore names the config file where it put it ({Program.RestoredPlace(dir, ResetCommand.ConfigEntryName)})");
            check(Program.RestoredPlace(dir, ExclusionStore.FileName) == Path.Combine(dir, ExclusionStore.FileName), "and a rule file beside the catalog");
        }
    }
}
