using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Truedat
{
    /// <summary>How the review list is read: a list with no records, a list that cannot be read, a decision word this
    /// build does not know, and a list an earlier build wrote last. Every case runs the real command line.</summary>
    internal static class ReviewListSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "review-list-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var music = Directory.CreateDirectory(Path.Combine(dir, "music")).FullName;
            var held = Path.Combine(music, "held.flac");
            var bad = Path.Combine(music, "bad.flac");
            var gone = Path.Combine(music, "gone.flac");
            var list = Path.Combine(dir, ReviewLedger.FileName);
            var report = Path.Combine(dir, QuickVerify.ReportName);
            var manifest = Path.Combine(dir, "dupes.json");
            var exe = ExecutableHost.CurrentExecutablePath;
            string Q(string p) => "\"" + p + "\"";
            int Run(string args, out string log)
            {
                log = ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store --moods " + Q(catalog) + " " + args, out int rc);
                return rc;
            }
            string dupes = "--duplicates --manifest " + Q(manifest);
            try
            {
                File.WriteAllBytes(held, new byte[] { 1, 2, 3 });
                File.WriteAllBytes(bad, new byte[] { 4, 5, 6 });
                DateTime stamp = File.GetLastWriteTimeUtc(held);
                File.SetLastWriteTimeUtc(bad, stamp);
                JsonObject Entry() => new JsonObject {
                    ["lastModified"] = stamp.ToString("o"),
                    ["fingerprint.v1"] = new JsonObject { ["fileSize"] = 3 }
                };
                var data = new JsonObject { ["trackCount"] = 2, ["tracks"] = new JsonObject { [held] = Entry(), [gone] = Entry() } };
                File.WriteAllText(catalog, data.ToJsonString());
                JsonObject Record(string path, string state) => new JsonObject {
                    ["path"] = path, ["disposition"] = "failed", ["reason"] = "decode failed", ["state"] = state,
                    ["firstSeen"] = stamp.ToString("o"), ["lastSeen"] = stamp.ToString("o"), ["attempts"] = 1 };

                // What each report does with no list at all is what it does with a list it cannot use.
                int quickPlain = Run("--verify --quick", out _);
                int fullPlain = Run("--verify", out _);
                assert(quickPlain == 8 && fullPlain == 8, $"review list: the fixture has a missing file for both checks to find (quick {quickPlain}, full {fullPlain})");

                // A list with no records array holds nothing.
                File.WriteAllText(list, "{\"kind\":\"review\",\"version\":1}");
                int rc = Run("--list-review", out var log);
                assert(rc == 0 && log.Contains("Nothing recorded"), $"review list: no records array lists as nothing recorded (exit {rc})");
                rc = Run("--verify --quick", out _);
                assert(rc == quickPlain, $"review list: no records array leaves the quick check as it was (exit {rc})");
                rc = Run("--verify", out _);
                assert(rc == fullPlain, $"review list: no records array leaves the full check as it was (exit {rc})");
                rc = Run(dupes, out _);
                assert(rc == 0, $"review list: no records array leaves the duplicate report as it was (exit {rc})");
                rc = Run("--review-removed " + Q(gone), out log);
                assert(rc == 0 && ReviewLedger.Load(list, out _).Decision(gone) != null,
                    $"review list: a decision can be made on a list with no records array (exit {rc}) {(rc == 0 ? "" : log)}");

                // A list that cannot be read: the two checks go on without decisions and say so; the rest refuse.
                const string damaged = "{ this is not a review list";
                File.WriteAllText(list, damaged);
                if (File.Exists(report)) File.Delete(report);
                rc = Run("--verify --quick", out log);
                assert(rc == quickPlain && log.Contains(list) && log.Contains("could not be read")
                    && File.Exists(report) && File.ReadAllText(report).Contains("MISSING,"),
                    $"review list: the quick check goes on without decisions and names the list it could not read (exit {rc})");
                rc = Run("--verify", out log);
                assert(rc == fullPlain && log.Contains(list) && log.Contains("could not be read"),
                    $"review list: the full check goes on without decisions and names the list it could not read (exit {rc})");
                if (File.Exists(manifest)) File.Delete(manifest);
                rc = Run(dupes, out log);
                assert(rc == 2 && log.Contains(list) && log.Contains("--duplicates again") && !File.Exists(manifest),
                    $"review list: the duplicate report refuses, names the list and says what to do (exit {rc})");
                rc = Run("--review-corrupt " + Q(bad), out log);
                assert(rc == 2 && log.Contains(list) && File.ReadAllText(list) == damaged,
                    $"review list: a decision on a list that cannot be read is refused and the file is left alone (exit {rc})");

                // A new list is this build's own.
                File.Delete(list);
                rc = Run("--review-removed " + Q(gone), out log);
                assert(rc == 0 && !log.Contains("drops"), $"review list: a decision into a new list is saved with no word about earlier builds (exit {rc}) {(rc == 0 ? "" : log)}");

                // One decision that cannot be used makes the whole list unusable: none of it is applied.
                string good = File.ReadAllText(list);
                var half = JsonNode.Parse(good)!.AsObject();
                half["decisions"]!.AsArray().Add(new JsonObject { ["path"] = bad, ["action"] = "corrupt",
                    ["decidedUtc"] = stamp.ToString("o"), ["size"] = 3, ["modifiedUtc"] = stamp.ToString("o"), ["sha256"] = "zz" });
                half["records"]!.AsArray().Add(Record(bad, "ignore"));
                File.WriteAllText(list, half.ToJsonString());
                rc = Run("--verify --quick", out log);
                string halfRows = File.Exists(report) ? File.ReadAllText(report) : "";
                assert(rc == quickPlain && halfRows.Contains("MISSING,") && !halfRows.Contains("REMOVED,")
                    && log.Contains("decision 2") && log.Contains(bad),
                    $"review list: a list with one unusable decision applies none of them, and the line says which one (exit {rc})");
                File.WriteAllText(list, good);

                // A decision word from a later build.
                var later = JsonNode.Parse(File.ReadAllText(list))!.AsObject();
                later["decisions"]![0]!["note"] = "kept";
                later["decisions"]!.AsArray().Add(new JsonObject {
                    ["path"] = held, ["action"] = "quarantine", ["decidedUtc"] = stamp.ToString("o"),
                    ["extra"] = new JsonObject { ["a"] = 1 } });
                later["decisions"]!.AsArray().Add(new JsonObject { ["path"] = bad, ["action"] = "archive", ["outcome"] = "done" });
                later["records"]!.AsArray().Add(Record(held, "ignore"));
                File.WriteAllText(list, later.ToJsonString());
                JsonObject? Saved(string path) => JsonNode.Parse(File.ReadAllText(list))!["decisions"]!.AsArray()
                    .Select(d => d!.AsObject()).LastOrDefault(d => (string?)d["path"] == path && (string?)d["action"] != "undo");

                rc = Run("--list-review", out log);
                assert(rc == 0 && log.Contains("quarantine") && log.Contains(held) && log.Contains("archive") && log.Contains("[done]"),
                    $"review list: a decision word this build does not know is listed, not refused, whatever else it lacks (exit {rc})");
                rc = Run("--verify --quick", out log);
                string rows = File.Exists(report) ? File.ReadAllText(report) : "";
                assert(rc == 0 && rows.Contains("REMOVED,") && !rows.Contains("CORRUPT,") && !rows.Contains("UPDATED,"),
                    $"review list: the quick check says nothing for a decision word it does not know (exit {rc})");
                rc = Run(dupes, out log);
                assert(rc == 0 && log.Contains("Left out by review decision: 1."),
                    $"review list: the duplicate report leaves out only the decisions it knows (exit {rc})");
                var read = ReviewLedger.Load(list, out var readError);
                assert(readError == null && !read.Reconsider(held) && read.Decision(held) != null && read.Find(held)?.State == ReviewState.Ignore,
                    "review list: a scan does not end a decision whose word it does not know" + (readError == null ? "" : " (" + readError + ")"));
                rc = Run("--review-corrupt " + Q(held), out log);
                assert(rc == 2, $"review list: a file with an unknown active decision cannot be decided again before an undo (exit {rc})");

                rc = Run("--review-unignore " + Q(gone), out log);
                var kept = Saved(held);
                assert(rc == 0 && kept != null && (string?)kept["action"] == "quarantine" && kept["outcome"] == null
                    && (int?)kept["extra"]?["a"] == 1 && (string?)Saved(gone)?["note"] == "kept",
                    $"review list: a write keeps an unknown decision and every member this build does not know (exit {rc})");
                rc = Run("--review-unignore " + Q(held), out log);
                kept = Saved(held);
                assert(rc == 0 && (string?)kept?["outcome"] == "undone" && (int?)kept?["extra"]?["a"] == 1
                    && ReviewLedger.Load(list, out _).Find(held)?.State == ReviewState.Review,
                    $"review list: an undo ends an unknown decision and puts its record back (exit {rc}) {(rc == 0 ? "" : log)}");

                // Two lists of one library, one with a word this build does not know: joined, neither decision is
                // ended by the other, and the result reads back.
                ReviewLedger Made(string action, DateTime when)
                {
                    var made = Path.Combine(dir, "made-" + Guid.NewGuid().ToString("N") + ".json");
                    File.WriteAllText(made, new JsonObject { ["kind"] = "review", ["version"] = 1,
                        ["decisions"] = new JsonArray(new JsonObject { ["path"] = held, ["action"] = action, ["decidedUtc"] = when.ToString("o") }),
                        ["records"] = new JsonArray(Record(held, "ignore")) }.ToJsonString());
                    var loaded = ReviewLedger.Load(made, out var madeError);
                    if (madeError != null) throw new InvalidDataException(madeError);
                    return loaded;
                }
                foreach (bool unknownFirst in new[] { true, false })
                {
                    var joined = Made("quarantine", unknownFirst ? stamp : stamp.AddMinutes(1));
                    joined.MergeFrom(Made("ignore", unknownFirst ? stamp.AddMinutes(1) : stamp));
                    var written = joined.ToJson("test", stamp);
                    var theirs = written["decisions"]!.AsArray().Select(d => d!.AsObject()).Single(d => (string?)d["action"] == "quarantine");
                    var back = Path.Combine(dir, "joined.json");
                    File.WriteAllText(back, written.ToJsonString());
                    var again = ReviewLedger.Load(back, out var backError);
                    string order = unknownFirst ? "made first" : "made last";
                    assert(theirs["outcome"] == null && joined.Find(held)?.State == ReviewState.Ignore,
                        $"review list: joining two lists does not end a decision whose word is unknown ({order})");
                    assert(backError == null && again.Conflicted(held) && again.Decision(held) == null
                        && again.Find(held)?.State == ReviewState.Ignore,
                        $"review list: the joined list reads back with its record on ignore ({order})" + (backError == null ? "" : " (" + backError + ")"));
                }

                // A list an earlier build wrote last has no decisions section.
                File.WriteAllText(list, new JsonObject { ["kind"] = "review", ["version"] = 1, ["generatedBy"] = "0.0-earlier",
                    ["records"] = new JsonArray(Record(bad, "review")) }.ToJsonString());
                data["tracks"]![bad] = Entry();
                data["trackCount"] = 3;
                File.WriteAllText(catalog, data.ToJsonString());
                rc = Run("--review-corrupt " + Q(bad), out log);
                assert(rc == 0 && log.Contains("0.0-earlier") && log.Contains("drops"),
                    $"review list: the first decision on a list an earlier build wrote says that build drops decisions (exit {rc}) {(rc == 0 ? "" : log)}");
                rc = Run("--review-removed " + Q(gone), out log);
                assert(rc == 0 && !log.Contains("drops"),
                    $"review list: a list this build wrote gets no such line (exit {rc})");
                File.WriteAllText(list, new JsonObject { ["kind"] = "review", ["version"] = 1, ["generatedBy"] = "0.0-earlier",
                    ["records"] = new JsonArray(Record(bad, "review")) }.ToJsonString());
                rc = Run("--review-unignore " + Q(bad), out log);
                assert(rc == 0 && !log.Contains("drops"), $"review list: a run that saves no decision gets no such line (exit {rc})");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }
}
