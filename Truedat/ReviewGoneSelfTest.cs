using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Truedat
{
    /// <summary>A file marked corrupt and then deleted: a scan that covers its path ends the decision once the drive answers
    /// and the file is not there. Every case runs the real command line.</summary>
    internal static class ReviewGoneSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            var dir = Path.Combine(SelfTestTemp.Root, "review-gone-" + Guid.NewGuid().ToString("N"));
            var music = Directory.CreateDirectory(Path.Combine(dir, "music")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(dir, "music 2")).FullName;
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var list = Path.Combine(dir, ReviewLedger.FileName);
            var errors = Path.Combine(dir, "mbxmoods-errors.csv");
            string gone = Path.Combine(music, "gone.flac"), here = Path.Combine(music, "here.flac"),
                elsewhere = Path.Combine(other, "elsewhere.flac"), removed = Path.Combine(music, "removed.flac"),
                ignored = Path.Combine(music, "ignored.flac");
            var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c)
                .FirstOrDefault(c => !DriveInfo.GetDrives().Any(d => char.ToUpperInvariant(d.Name[0]) == c));
            string? away = free == default ? null : free + @":\music\away.flac";
            string Q(string p) => "\"" + p + "\"";
            string options = " -p 1 --stage-dir " + Q(Path.Combine(dir, "stage"));
            int Run(string args, out string log)
            {
                log = ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store " + args, out int rc);
                return rc;
            }
            string Moods() => "--moods " + Q(catalog) + " ";
            JsonNode Json() => JsonNode.Parse(File.ReadAllText(list))!;
            string? Outcome(string path) => (string?)Json()["decisions"]!.AsArray()
                .Last(d => (string?)d!["action"] != "undo" && PathComparer.Instance.Equals((string?)d!["path"] ?? "", path))!["outcome"];
            bool Listed(string path) => Json()["records"]!.AsArray().Any(r => PathComparer.Instance.Equals((string?)r!["path"] ?? "", path));
            bool Active(string path) => Listed(path) && Outcome(path) == null;
            bool ErrorRow(string path) => File.ReadAllText(errors).Contains(path);

            // Four files marked corrupt, one confirmed removal, one plain ignore; then the first two are deleted.
            void Fresh()
            {
                foreach (var p in new[] { gone, here, elsewhere, ignored }) File.WriteAllBytes(p, new byte[] { 1, 2, 3 });
                var marked = new List<string> { gone, here, elsewhere };
                var now = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                JsonObject Record(string p) => new JsonObject { ["path"] = p, ["disposition"] = "failed", ["reason"] = "decode failed",
                    ["state"] = "review", ["firstSeen"] = now.ToString("o"), ["lastSeen"] = now.ToString("o"), ["attempts"] = 1 };
                File.WriteAllText(catalog, new JsonObject { ["trackCount"] = 1, ["tracks"] = new JsonObject { [removed] = new JsonObject() } }.ToJsonString());
                File.WriteAllText(list, new JsonObject { ["kind"] = "review", ["version"] = 1, ["decisions"] = new JsonArray(),
                    ["records"] = new JsonArray(marked.Append(ignored).Select(p => (JsonNode)Record(p)).ToArray()) }.ToJsonString());
                int rc = Run(Moods() + string.Join(" ", marked.Select(p => "--review-corrupt " + Q(p)))
                    + " --review-removed " + Q(removed) + " --review-ignore " + Q(ignored), out var log);
                if (rc != 0) throw new InvalidOperationException("fixture decisions: exit " + rc + " " + log);
                if (away != null)
                {
                    var root = Json();
                    var copy = root["decisions"]!.AsArray().Single(d => (string?)d!["path"] == here)!.DeepClone();
                    copy["path"] = away;
                    copy["id"] = Guid.NewGuid().ToString("N");   // a distinct choice on another path
                    root["decisions"]!.AsArray().Add(copy);
                    var record = Record(away); record["state"] = "ignore";
                    root["records"]!.AsArray().Add(record);
                    File.WriteAllText(list, root.ToJsonString());
                }
                File.WriteAllText(errors, "Error,Artist,Title,FilePath,SizeMB,Duration,FailedComponents\r\n"
                    + string.Join("", marked.Select(p => $"decode failed,,,\"{p}\",0.1,1.0,decode\r\n")));
                File.Delete(gone); File.Delete(elsewhere); File.Delete(ignored);
            }
            // What no scan may end: a file still there, a confirmed removal, a plain ignore, a drive that does not answer.
            void Untouched(string scan)
            {
                assert(Active(here), $"review gone: {scan} keeps the decision on a file that is still there");
                assert(Active(removed), $"review gone: {scan} keeps a confirmed removal");
                assert(Active(ignored), $"review gone: {scan} keeps a plain ignore");
                if (away != null) assert(Active(away), $"review gone: {scan} keeps the decision when the drive does not answer");
            }

            try
            {
                Fresh();
                using (var sha = SHA256.Create())
                    assert((string?)Json()["decisions"]!.AsArray().First(d => (string?)d!["path"] == here)!["sha256"]
                        == string.Concat(sha.ComputeHash(File.ReadAllBytes(here)).Select(b => b.ToString("x2"))),
                        "review gone: a corrupt decision saves the file's SHA-256 as lowercase hex");
                if (away == null) Console.WriteLine("  NOT RUN  review gone: a drive that does not answer needs a free drive letter");

                if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "essentia_streaming_extractor_music.exe")))
                {
                    Console.WriteLine("  NOT RUN  review gone: the scans require the extractor beside the test binary");
                    return;
                }

                var inputs = Path.Combine(dir, "inputs.txt");
                File.WriteAllLines(inputs, new[] { gone, here });
                int exit = Run(Moods() + "--file-list " + Q(inputs) + options, out var log1);
                assert(exit == 0 && !Listed(gone) && Outcome(gone) == "gone" && log1.Contains("marked corrupt"),
                    $"review gone: a list scan ends the decision on a listed file that was deleted (exit {exit}, {Outcome(gone) ?? "active"})");
                assert(!ErrorRow(gone) && ErrorRow(here), "review gone: a list scan drops the old error row of the deleted file only");
                assert(Active(elsewhere), "review gone: a list scan leaves a deleted file it was not given");
                Untouched("a list scan");
                exit = Run(Moods() + "--file-list " + Q(inputs) + options, out log1);
                assert(exit == 0 && !log1.Contains("marked corrupt"), "review gone: the next scan has nothing more to say about it");

                // A retry asked for while settling a conflict: with the file deleted there is nothing left to try.
                void AskForRetry()
                {
                    Fresh();
                    var root = Json();
                    foreach (var d in root["decisions"]!.AsArray().Where(d => (string?)d!["path"] == gone || (string?)d!["path"] == elsewhere))
                        d!["action"] = "retry";
                    File.WriteAllText(list, root.ToJsonString());
                }
                AskForRetry();
                exit = Run(Moods() + "--file-list " + Q(inputs) + options, out log1);
                assert(exit == 0 && !Listed(gone) && Outcome(gone) == "gone" && !log1.Contains("marked corrupt"),
                    $"review gone: a list scan ends a retry whose file was deleted (exit {exit}, {Outcome(gone) ?? "active"})");
                assert(Active(elsewhere), "review gone: a list scan leaves a retry it was not given");

                Fresh();
                exit = Run(Moods() + "--folder " + Q(music) + options, out _);
                assert(exit == 0 && !Listed(gone) && Outcome(gone) == "gone",
                    $"review gone: a folder scan ends the decision on a file deleted from that folder (exit {exit}, {Outcome(gone) ?? "active"})");
                assert(Active(elsewhere), "review gone: a folder scan leaves a file deleted from a folder with a longer name");
                Untouched("a folder scan");

                // The library lists one deleted file and no longer lists the other.
                Fresh();
                var xml = Path.Combine(dir, "iTunes Music Library.xml");
                string Track(int id, string path) => $"<key>{id}</key><dict><key>Track ID</key><integer>{id}</integer>\n"
                    + "<key>Name</key><string>Test</string>\n<key>Artist</key><string>Fixture</string>\n<key>Total Time</key><integer>600000</integer>\n"
                    + $"<key>Location</key><string>{new Uri(path).AbsoluteUri}</string>\n</dict>\n";
                File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n<key>Tracks</key>\n<dict>\n"
                    + Track(1, gone) + Track(2, here) + "</dict></dict></plist>");
                exit = Run(Q(xml) + options, out _);
                assert(exit == 0 && !Listed(gone) && Outcome(gone) == "gone",
                    $"review gone: a library scan ends the decision on a listed file that was deleted (exit {exit}, {Outcome(gone) ?? "active"})");
                assert(!Listed(elsewhere) && Outcome(elsewhere) == "gone",
                    $"review gone: a library scan ends the decision on a deleted file the library no longer lists ({Outcome(elsewhere) ?? "active"})");
                Untouched("a library scan");

                // The file comes back: it is a new file, tried like any other.
                File.WriteAllBytes(gone, new byte[] { 9, 9, 9 });
                exit = Run(Q(xml) + options, out _);
                var back = ReviewLedger.Load(list, out _).Find(gone);
                assert(exit == 6 && back != null && back.State != ReviewState.Ignore && back.Reason != "decode failed",
                    $"review gone: a file that comes back after that is tried again (exit {exit}, {back?.Reason ?? "no record"})");

                Fresh();
                exit = Run(Q(xml) + " --fixup", out _);
                assert(exit == 0 && !Listed(gone) && Outcome(gone) == "gone",
                    $"review gone: --fixup ends the decision with the same word as a scan (exit {exit}, {Outcome(gone) ?? "active"})");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }
}
