using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Truedat
{
    internal static class ReviewDecisionSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "review-decisions-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var music = Directory.CreateDirectory(Path.Combine(dir, "music")).FullName;
            var file = Path.Combine(music, "bad track.flac");
            var gone = Path.Combine(music, "removed track.flac");
            var list = Path.Combine(dir, ReviewLedger.FileName);
            var report = Path.Combine(dir, QuickVerify.ReportName);
            var exe = ExecutableHost.CurrentExecutablePath;
            string Q(string p) => "\"" + p + "\"";
            int Run(string args, out string log)
            {
                log = ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store --moods " + Q(catalog) + " " + args, out int rc);
                return rc;
            }
            ReviewLedger Read() => ReviewLedger.Load(list, out _);
            try
            {
                File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
                DateTime stamp = File.GetLastWriteTimeUtc(file);
                JsonObject Entry() => new JsonObject {
                    ["lastModified"] = stamp.ToString("o"),
                    ["fingerprint.v1"] = new JsonObject { ["fileSize"] = 3 }
                };
                var tracks = new JsonObject { [gone] = Entry() };
                var data = new JsonObject { ["trackCount"] = 1, ["tracks"] = tracks };
                File.WriteAllText(catalog, data.ToJsonString());
                var ledger = new ReviewLedger();
                ledger.Upsert(new ReviewRecord { Path = file, Disposition = ReviewDisposition.Failed, Reason = "decode failed" }, stamp, false);
                File.WriteAllText(list, ledger.ToJson("test", stamp).ToJsonString());
                string before = File.ReadAllText(list);
                var corrupt = "--review-corrupt " + Q(file);
                var removed = "--review-removed " + Q(gone);
                var undo = "--review-unignore ";
                assert(Run(corrupt + " --review-removed " + Q(file), out _) == 2 && File.ReadAllText(list) == before,
                    "review decision: contradictory requests change nothing");
                assert(Run(corrupt + " --review-removed " + Q(gone + ".typo"), out _) == 2 && File.ReadAllText(list) == before,
                    "review decision: unknown missing path refuses the whole batch");
                assert(Run("--verify --quick", out _) == 8, "review decision: missing before confirmation is actionable");
                int rc = Run(corrupt + " " + removed, out var why);
                assert(rc == 0 && Read().NeedsReviewCount == 0, "review decision: confirm damage and absence together " + (rc == 0 ? "" : why));
                if (rc != 0) return;
                string decided = File.ReadAllText(list);
                assert(Run(corrupt + " " + removed, out _) == 0 && File.ReadAllText(list) == decided,
                    "review decision: repeat is idempotent");
                assert(Run("--verify --quick", out _) == 0 && File.ReadAllText(report).Contains("REMOVED,"),
                    "review decision: confirmed removal is accounted for separately from matches");
                assert(Run("--verify", out var full) == 0 && full.Contains("Removed by decision: 1"),
                    "review decision: full verification distinguishes confirmed absence from an unexpected loss");
                assert(Run("--list-review", out var listing) == 0 && listing.Contains("corrupt") && listing.Contains("removed")
                    && listing.Contains(file) && listing.Contains(gone), "review decision: list names decisions");
                assert(Run(undo + Q(gone) + " " + undo + Q(file), out _) == 0 && Read().Find(gone) == null
                    && Read().Find(file)?.Reason == "decode failed" && Read().NeedsReviewCount == 1,
                    "review decision: undo restores the failure and drops the synthetic removal");
                assert(Run("--verify --quick", out _) == 8 && Run("--list-review", out listing) == 0 && listing.Contains("undone"),
                    "review decision: undo is durable and auditable");
                assert(Run(corrupt + " " + removed, out _) == 0, "review decision: can decide again after undo");
                ledger = Read();
                var snapshot = Read();
                assert(!ledger.Reconsider(file) && !ledger.Reconsider(gone), "review decision: unchanged evidence holds");
                File.WriteAllBytes(gone, new byte[] { 8, 8, 8 });
                File.SetLastWriteTimeUtc(gone, stamp);
                assert(Run("--verify --quick", out _) == 8 && File.ReadAllText(report).Contains("UPDATED,"),
                    "review decision: a returned file needs a scan even with matching metadata");
                assert(Run(removed, out _) == 2, "review decision: cannot reconfirm a returned path");
                File.WriteAllBytes(file, new byte[] { 1, 2, 4 });
                File.SetLastWriteTimeUtc(file, stamp);
                assert(ledger.Reconsider(file) && ledger.Find(file) == null,
                    "review decision: different bytes with identical size and timestamp lift a corruption decision");
                assert(ledger.Reconsider(gone) && ledger.Find(gone) == null,
                    "review decision: a returned path is reconsidered");
                var merged = Program.FoldReviewLists(ledger, new[] { snapshot }, _ => false);
                var reverse = Program.FoldReviewLists(snapshot, new[] { ledger }, _ => false);
                assert(merged.Count == 0 && reverse.Count == 0 && !merged.Decisions.Any() && !reverse.Decisions.Any()
                    && snapshot.Decisions.Count() == 2 && merged.ToJson("test", stamp)["decisions"]!.AsArray().Count(d => (string?)d!["action"] != "undo") == 4,
                    "review decision: a stale shard cannot restore retired holds in either merge order");
                assert(ResetCommand.CarriedLedger(ResetCommand.Verb.Clear, ledger)?.HasHistory == true,
                    "review decision: clear preserves history after the last active hold ends");
                File.WriteAllText(list, ledger.ToJson("test", stamp).ToJsonString());
                assert(Run("--list-review", out listing) == 0 && listing.Contains("changed") && listing.Contains("returned")
                    && listing.Contains("undone") && listing.Contains("decode failed"),
                    "review decision: history keeps the original failure after the last active record");
                assert(Run("--verify --quick", out _) == 0 && File.ReadAllText(report).Contains("MATCHED,"),
                    "review decision: a reconsidered entry uses ordinary verification");
                assert(File.ReadAllText(catalog) == data.ToJsonString(), "review decision: decisions never prune the catalog");

                // A stale catalog could match both copies even while they are on hold.
                tracks[file] = Entry();
                data["trackCount"] = 2;
                foreach (var path in new[] { gone, file }) tracks[path]!["audioStreamSha256"] = new string('a', 64);
                File.WriteAllText(catalog, data.ToJsonString());
                var manifest = Path.Combine(dir, "dupes.json");
                string dupes = "--duplicates --provisional-rank --manifest " + Q(manifest);
                assert(Run(dupes, out _) == 0 && File.ReadAllText(manifest).Contains("bad track.flac"),
                    "review decision: both entries qualify for the duplicate fixture before a hold");
                File.WriteAllText(list, decided);
                assert(Run(dupes, out _) == 0 && !File.ReadAllText(manifest).Contains("track.flac"),
                    "review decision: neither confirmed path can receive a provisional rank or a keeper pick");
                assert(Run("--verify --quick", out _) == 8 && File.ReadAllText(report).Contains("CORRUPT,"),
                    "review decision: quick verification trusts unchanged metadata for confirmed damage");
                File.SetLastWriteTimeUtc(file, stamp.AddMinutes(1));
                assert(Run("--verify --quick", out _) == 8 && File.ReadAllLines(report).Count(s => s.Contains("UPDATED,")) == 2
                    && File.ReadAllText(list) == decided, "review decision: quick flags a new timestamp without changing history");
                File.SetLastWriteTimeUtc(file, stamp);
                assert(Run(corrupt, out _) == 2 && File.ReadAllText(list) == decided,
                    "review decision: refusing a stale confirmation preserves the previous evidence");

                if (File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "essentia_streaming_extractor_music.exe")))
                {
                    // An explicit retry cannot override an unchanged operator decision.
                    File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
                    File.SetLastWriteTimeUtc(file, stamp);
                    File.Delete(gone);
                    var inputs = Path.Combine(dir, "inputs.txt");
                    File.WriteAllLines(inputs, new[] { file, gone });
                    string options = " -p 1 --stage-dir " + Q(Path.Combine(dir, "stage"));
                    int held = Run("--file-list " + Q(inputs) + " --retry-errors" + options, out var heldLog);
                    assert(held == 0 && Read().Decisions.Count() == 2 && !heldLog.Contains("[skipped missing]")
                        && !heldLog.Contains("reconsidering "), "review decision: retry-errors respects unchanged decisions");
                    File.WriteAllBytes(file, new byte[] { 1, 2, 4 });
                    File.WriteAllBytes(gone, new byte[] { 8, 8, 8 });
                    File.SetLastWriteTimeUtc(file, stamp);
                    File.SetLastWriteTimeUtc(gone, stamp);
                    // The replacement files are invalid on purpose. The scan must try them again
                    // despite identical metadata, even when both attempts fail.
                    int scan = Run("--folder " + Q(music) + options, out var log);
                    var after = Read();
                    bool ok = (scan == 0 || scan == 6) && after.HasHistory && !after.Decisions.Any()
                        && log.Contains("reconsidering " + file) && log.Contains("reconsidering " + gone)
                        && after.Records.All(r => r.State != ReviewState.Ignore);
                    assert(ok, "review decision: folder scan retires both holds before retrying replacements"
                        + (ok ? "" : " (exit " + scan + ") " + log));

                    // The XML scan has its own cache and previously failed-file checks.
                    File.WriteAllText(list, decided);
                    File.WriteAllText(catalog, data.ToJsonString());
                    var xml = Path.Combine(dir, "iTunes Music Library.xml");
                    string Track(int id, string path) =>
                        $"<key>{id}</key><dict><key>Track ID</key><integer>{id}</integer>\n"
                        + "<key>Name</key><string>Test</string>\n<key>Artist</key><string>Fixture</string>\n"
                        + "<key>Total Time</key><integer>600000</integer>\n"
                        + $"<key>Location</key><string>{new Uri(path).AbsoluteUri}</string>\n</dict>\n";
                    File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n"
                        + "<dict>\n<key>Tracks</key>\n<dict>\n" + Track(1, file) + Track(2, gone) + "</dict></dict></plist>");
                    log = ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store " + Q(xml) + options, out scan);
                    after = Read();
                    ok = (scan == 0 || scan == 6) && after.HasHistory && !after.Decisions.Any()
                        && log.Contains("reconsidering " + file) && log.Contains("reconsidering " + gone);
                    assert(ok, "review decision: XML scan reconsiders both replacements"
                        + (ok ? "" : " (exit " + scan + ") " + log));

                    var clip = Path.Combine(Path.GetDirectoryName(exe)!, "..", "..", "..", "..",
                        "tests", "edges", "fixtures", "clip-44k-stereo-short.flac");
                    if (File.Exists(clip))
                    {
                        File.WriteAllText(list, decided);
                        File.WriteAllText(catalog, "{\"tracks\":{}}");
                        File.Copy(clip, file, true);
                        File.Copy(clip, gone, true);
                        scan = Run("--file-list " + Q(inputs) + " --enableshortfiles" + options, out log);
                        after = Read();
                        var saved = JsonNode.Parse(File.ReadAllText(catalog))!["tracks"]!.AsObject();
                        ok = scan == 0 && after.Count == 0 && after.HasHistory && saved.ContainsKey(file) && saved.ContainsKey(gone)
                            && Run("--list-review", out listing) == 0 && listing.Contains("decode failed")
                            && listing.Contains("changed") && listing.Contains("returned");
                        assert(ok, "review decision: successful repairs enter the catalog with the original failure still in history"
                            + (ok ? "" : " (exit " + scan + ") " + log));
                    }
                    else Console.WriteLine("  NOT RUN  review decision: successful repairs require the repository FLAC fixture");
                }
                else Console.WriteLine("  NOT RUN  review decision: folder scan requires the extractor beside the test binary");

                var broken = JsonNode.Parse(decided)!;
                broken["decisions"]![0]!["sha256"] = null;
                File.WriteAllText(list, broken.ToJsonString());
                assert(Run(undo + Q(file), out _) == 2 && File.ReadAllText(list) == broken.ToJsonString(),
                    "review decision: incomplete evidence refuses a write and preserves history");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }
}
