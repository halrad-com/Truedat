using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Truedat
{
    /// <summary>A failed file nobody has decided on: a scan holds it back while it is the file that failed, and tries it again
    /// once its size or time differs. Also what a refused batch of decisions says. Every case runs the real command line.</summary>
    internal static class ReviewChangedSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            var dir = Path.Combine(SelfTestTemp.Root, "review-changed-" + Guid.NewGuid().ToString("N"));
            var music = Directory.CreateDirectory(Path.Combine(dir, "music")).FullName;
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var list = Path.Combine(dir, ReviewLedger.FileName);
            string bad = Path.Combine(music, "bad.flac"), gone = Path.Combine(music, "gone.flac");
            string Q(string p) => "\"" + p + "\"";
            int Run(string args, out string log)
            {
                log = ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store " + args, out int rc);
                return rc;
            }
            string moods = "--moods " + Q(catalog) + " ";
            JsonNode? Record(string path) => JsonNode.Parse(File.ReadAllText(list))!["records"]!.AsArray()
                .FirstOrDefault(r => PathComparer.Instance.Equals((string?)r!["path"] ?? "", path));
            void Edit(Action<JsonNode> change)
            {
                var root = JsonNode.Parse(File.ReadAllText(list))!;
                change(root["records"]!.AsArray().Single(r => PathComparer.Instance.Equals((string?)r!["path"] ?? "", bad))!);
                File.WriteAllText(list, root.ToJsonString());
            }
            var then = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
            void Put(byte last, int minutes)
            {
                File.WriteAllBytes(bad, new byte[] { 1, 2, last });
                File.SetLastWriteTimeUtc(bad, then.AddMinutes(minutes));
            }
            void Marked(string state, string? why = null, int attempts = 2) => File.WriteAllText(list, new JsonObject { ["kind"] = "review", ["version"] = 1,
                ["decisions"] = new JsonArray(), ["records"] = new JsonArray(new JsonObject { ["path"] = bad, ["disposition"] = "failed",
                    ["reason"] = "decode failed", ["state"] = state, ["stateReason"] = why, ["firstSeen"] = then.ToString("o"), ["lastSeen"] = then.ToString("o"),
                    ["attempts"] = attempts }) }.ToJsonString());
            try
            {
                File.WriteAllText(catalog, new JsonObject { ["trackCount"] = 1, ["tracks"] = new JsonObject { [gone] = new JsonObject() } }.ToJsonString());
                Put(3, 0);
                Marked("review");

                int exit = Run(moods + "--review-corrupt " + Q(bad + ".x") + " --review-removed " + Q(gone + ".y"), out var log);
                assert(exit == 2 && log.Contains(bad + ".x") && log.Contains(gone + ".y"),
                    $"review batch: a refused batch names every path it could not decide (exit {exit})");
                using (File.Open(bad, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    exit = Run(moods + "--review-corrupt " + Q(bad), out log);
                assert(exit == 2 && log.Contains("Could not read " + bad), $"review batch: a file held by another program is named in truedat's own words (exit {exit})");
                var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c)
                    .FirstOrDefault(c => !DriveInfo.GetDrives().Any(d => char.ToUpperInvariant(d.Name[0]) == c));
                if (free != default)
                {
                    string away = free + @":\music\away.flac";
                    var kept = File.ReadAllText(catalog);
                    File.WriteAllText(catalog, new JsonObject { ["trackCount"] = 1, ["tracks"] = new JsonObject { [away] = new JsonObject() } }.ToJsonString());
                    exit = Run(moods + "--review-removed " + Q(away), out log);
                    assert(exit == 3 && log.Contains(away), $"review batch: a removal on a drive that does not answer ends with exit 3 (exit {exit})");
                    File.WriteAllText(catalog, kept);
                    Edit(r => r["path"] = away);
                    exit = Run(moods + "--review-corrupt " + Q(away), out log);
                    assert(exit == 3 && log.Contains(away), $"review batch: a corrupt mark on a drive that does not answer ends with exit 3 (exit {exit})");
                    Marked("review");
                }
                else Console.WriteLine("  NOT RUN  review batch: a drive that does not answer needs a free drive letter");
                exit = Run(moods + "--review-corrupt " + Q(bad), out _);
                int again = Run(moods + "--review-corrupt " + Q(bad) + " --review-removed " + Q(gone), out log);
                assert(exit == 0 && again == 0 && log.Contains("unchanged: " + bad) && log.Contains("removed: " + gone),
                    "review batch: a request that changed nothing is not listed as done");
                Run("--help all", out log);
                assert(new[] { "corrupt", "removed", "ignore", "unignore" }.All(w => log.Contains("  --review-" + w + " <path>")),
                    "review batch: the full help names the four deciding flags, as the hub looks for them");

                if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "essentia_streaming_extractor_music.exe")))
                {
                    Console.WriteLine("  NOT RUN  review changed: the scans require the extractor beside the test binary");
                    return;
                }
                string options = " --enableshortfiles -p 1 --stage-dir " + Q(Path.Combine(dir, "stage"));
                var inputs = Path.Combine(dir, "inputs.txt");
                File.WriteAllLines(inputs, new[] { bad });
                string scan = moods + "--file-list " + Q(inputs) + options;

                // A record from an earlier build has no version, so nothing says the file changed.
                Marked("review");
                exit = Run(scan, out _);
                assert(exit == 0 && (string?)Record(bad)?["reason"] == "decode failed", $"review changed: a record with no version holds its file back (exit {exit})");
                exit = Run(scan + " --retry-errors", out _);
                assert(exit == 6 && (long?)Record(bad)?["size"] == 3 && (string?)Record(bad)?["modifiedUtc"] == then.ToString("o"),
                    $"review changed: a failure is saved with the size and exact time of the file that failed (exit {exit}, {Record(bad)?["size"]}, {Record(bad)?["modifiedUtc"]})");
                exit = Run(scan, out log);
                assert(exit == 0 && !log.Contains("reconsidering"), $"review changed: the same file is not tried again (exit {exit})");

                // truedat's own conclusion in a record with no version may be about a file that is no longer there.
                Marked("auto", "the extractor identified the content as silent", 1);
                exit = Run(scan, out _);
                assert(exit == 0 && (string?)Record(bad)?["state"] == "auto" && Record(bad)?["size"] == null,
                    $"review retry: a scan leaves a conclusion with no version alone (exit {exit})");
                exit = Run(scan + " --retry-errors", out _);
                assert(exit == 6 && (long?)Record(bad)?["size"] == 3 && (string?)Record(bad)?["modifiedUtc"] == then.ToString("o"),
                    $"review retry: --retry-errors tries a file an earlier build gave up on (exit {exit}, {Record(bad)?["size"]})");
                assert((string?)Record(bad)?["state"] == "review" && Record(bad)?["stateReason"] == null,
                    $"review retry: the new failure is judged on its own, not by the old conclusion ({Record(bad)?["state"]}, {Record(bad)?["stateReason"]})");
                Marked("auto", "attempted 3 times, failing each time", 3);
                exit = Run(scan + " --retry-errors", out _);
                assert(exit == 6 && (string?)Record(bad)?["state"] == "auto" && ((string?)Record(bad)?["stateReason"] ?? "").Contains("attempted 4 times"),
                    $"review retry: a file that fails once more is given up on again (exit {exit}, {Record(bad)?["stateReason"]})");
                exit = Run(scan + " --retry-errors", out _);
                assert(exit == 0 && (int?)Record(bad)?["attempts"] == 4, $"review retry: and is not tried a second time (exit {exit}, attempts {Record(bad)?["attempts"]})");
                Marked("ignore");
                exit = Run(scan + " --retry-errors", out _);
                assert(exit == 0 && (string?)Record(bad)?["state"] == "ignore", $"review retry: an ignore with no version holds (exit {exit})");
                Marked("review");
                exit = Run(scan + " --retry-errors", out _);

                Put(4, 5);
                exit = Run(scan, out log);
                var second = Record(bad);
                assert(exit == 6 && log.Contains("reconsidering " + bad), $"review changed: a list scan tries a replaced file again (exit {exit})");
                assert((int?)second?["attempts"] == 1 && (string?)second?["firstSeen"] != then.ToString("o")
                    && (string?)second?["modifiedUtc"] == then.AddMinutes(5).ToString("o"),
                    $"review changed: a replacement that fails is a new failure, not another attempt at the old one (attempts {second?["attempts"]})");
                exit = Run(scan, out _);
                assert(exit == 0, $"review changed: a replacement that failed is held back in its turn (exit {exit})");

                Put(5, 10);
                exit = Run(moods + "--folder " + Q(music) + options, out log);
                assert(exit == 6 && log.Contains("reconsidering " + bad), $"review changed: a folder scan tries a replaced file again (exit {exit})");

                Edit(r => { r["state"] = "ignore"; });
                Put(6, 15);
                exit = Run(scan, out log);
                assert(exit == 0 && !log.Contains("reconsidering"), $"review changed: a plain ignore holds across a change (exit {exit})");
                Edit(r => { r["state"] = "auto"; r["stateReason"] = "attempted 3 times"; });
                exit = Run(scan, out log);
                assert(exit == 6 && (string?)Record(bad)?["state"] == "review" && Record(bad)?["stateReason"] == null,
                    $"review changed: truedat's own conclusion about the old file does not carry to the new one (exit {exit}, {Record(bad)?["state"]})");

                var clip = Path.Combine(Path.GetDirectoryName(exe)!, "..", "..", "..", "..", "tests", "edges", "fixtures", "clip-44k-stereo-short.flac");
                if (!File.Exists(clip)) { Console.WriteLine("  NOT RUN  review changed: a repaired file requires the repository FLAC fixture"); return; }

                // The library scan has a second hold, the errors file, and its own summary.
                var xml = Path.Combine(dir, "iTunes Music Library.xml");
                string Track(int id, string path) => $"<key>{id}</key><dict><key>Track ID</key><integer>{id}</integer>\n"
                    + "<key>Name</key><string>Test</string>\n<key>Artist</key><string>Fixture</string>\n<key>Total Time</key><integer>5000</integer>\n"
                    + $"<key>Location</key><string>{new Uri(path).AbsoluteUri}</string>\n</dict>\n";
                File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n<key>Tracks</key>\n<dict>\n"
                    + Track(1, bad) + Track(2, gone) + "</dict></dict></plist>");
                Put(7, 20);
                exit = Run(Q(xml) + options, out _);
                var errors = Path.Combine(dir, "mbxmoods-errors.csv");
                assert(exit == 6 && File.ReadAllText(errors).Contains(bad), $"review changed: the library scan records the failure in both places (exit {exit})");
                Run(moods + "--review-removed " + Q(gone), out _);
                File.Copy(clip, bad, true);
                exit = Run(Q(xml) + options, out log);
                bool saved = JsonNode.Parse(File.ReadAllText(catalog))!["tracks"]!.AsObject().Any(t => PathComparer.Instance.Equals(t.Key, bad));
                assert(exit == 0 && saved && Record(bad) == null && !File.ReadAllText(errors).Contains(bad),
                    $"review changed: a library scan analyzes a repaired file and clears its failure (exit {exit}, in the catalog {saved})");
                assert(log.Contains("Intentionally removed: 1") && log.Split('\n').Any(l => l.Trim().StartsWith("Processed:") && l.Trim().EndsWith(" 2")),
                    "review changed: the scan summary counts a confirmed removal as processed");

                bool Saved() => JsonNode.Parse(File.ReadAllText(catalog))!["tracks"]!.AsObject().Any(t => PathComparer.Instance.Equals(t.Key, bad));
                File.WriteAllText(catalog, new JsonObject { ["trackCount"] = 1, ["tracks"] = new JsonObject { [gone] = new JsonObject() } }.ToJsonString());
                foreach (var sidecar in Directory.GetFiles(dir, "mbxmoods.mbx*")) File.Delete(sidecar);
                Marked("auto", "the extractor identified the content as silent", 1);
                exit = Run(Q(xml) + options, out _);
                assert(exit == 0 && !Saved(), $"review retry: a library scan holds a file an earlier build gave up on (exit {exit}, in the catalog {Saved()})");
                exit = Run(Q(xml) + options + " --retry-errors", out _);
                assert(exit == 0 && Saved() && Record(bad) == null,
                    $"review retry: a library scan with --retry-errors analyzes its replacement (exit {exit}, in the catalog {Saved()})");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }
}
