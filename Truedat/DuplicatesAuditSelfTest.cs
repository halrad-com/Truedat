using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Truedat
{
    /// <summary>
    /// <c>--duplicates --moods &lt;catalog&gt; --audit</c> writes its report to <c>truedat.log</c> beside that catalog, as
    /// <c>--stats --audit</c> does. The route that reports over a named catalog returns before the scan sets up its log, so
    /// it has to set up its own. Drives the real exe as a child process: which route runs is what is tested, and a call into
    /// the reporter cannot see that.
    /// </summary>
    internal static class DuplicatesAuditSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("--duplicates --moods --audit writes its log");
            var exe = ExecutableHost.CurrentExecutablePath;
            var root = Path.Combine(SelfTestTemp.Root, "dupes-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var catalog = Path.Combine(root, "mbxmoods.json");
            var sha = new string('a', 64);
            object Entry(string title) => new Dictionary<string, object>
            {
                ["artist"] = "Art", ["title"] = title, ["album"] = "Alb", ["audioStreamSha256"] = sha,
                ["fingerprint.v1"] = new Dictionary<string, object>
                {
                    ["audioHead64kMd5"] = new string('0', 32), ["fileSize"] = 1000, ["pathTail"] = "x", ["durationMs"] = 200000,
                    ["sampleRate"] = 44100, ["channels"] = 2, ["codec"] = "mp3", ["bitrate"] = 320,
                },
            };
            var tracks = new Dictionary<string, object>
            {
                [Path.Combine(root, "A", "01 - Song.mp3")] = Entry("Song"),
                [Path.Combine(root, "B", "01 - Song.mp3")] = Entry("Song"),
            };
            File.WriteAllText(catalog, JsonSerializer.Serialize(new Dictionary<string, object>
                { ["version"] = "1.0", ["trackCount"] = tracks.Count, ["tracks"] = tracks }));

            var log = Path.Combine(root, "truedat.log");
            var output = ListRecordSelfTest.RunChild(exe, root,
                "--no-config --duplicates --moods \"" + catalog + "\" --audit --no-store", out int exit);
            assert(exit == 0, "dupes-audit: the report runs (exit " + exit + ")");
            assert(output.Contains("1 exact groups"), "dupes-audit: the report found the duplicate in the named catalog");
            assert(File.Exists(log), "dupes-audit: --audit writes truedat.log beside the named catalog");
            var text = File.Exists(log) ? File.ReadAllText(log) : "";
            assert(text.Contains("=== Duplicate Audio ===") && text.Contains("1 exact groups"),
                "dupes-audit: the log holds the report, not just an empty file");
            assert(output.Contains("Log:") && output.Contains(log), "dupes-audit: the console names the log it wrote");

            // The log is the library's: a report adds to it, and a scan that holds it open does not stop a report.
            foreach (var verb in new[] { "--duplicates", "--stats" })
            {
                var args = "--no-config " + verb + " --moods \"" + catalog + "\" --audit --no-store";
                File.WriteAllText(log, "earlier line" + Environment.NewLine);
                var added = ListRecordSelfTest.RunChild(exe, root, args, out int addedExit);
                text = File.ReadAllText(log);
                assert(addedExit == 0 && text.StartsWith("earlier line") && text.Length > 40 && added.Contains("Log:"),
                    $"audit log: {verb} adds to the log that is there (exit {addedExit}, the log starts \"{text.Substring(0, Math.Min(12, text.Length))}\")");
                string held; int heldExit;
                using (new FileStream(log, FileMode.Open, FileAccess.Write, FileShare.Read))
                    held = ListRecordSelfTest.RunChild(exe, root, args, out heldExit);
                assert(heldExit == 0 && held.Contains("2 tracks") || heldExit == 0 && held.Contains("1 exact groups"),
                    $"audit log: {verb} reports while a scan holds the log open (exit {heldExit})");
                assert(!held.Contains("Log:    ") && held.Contains("truedat.log"), $"audit log: and {verb} says the log was not written, in one line");
            }

            var quiet = Path.Combine(SelfTestTemp.Root, "dupes-quiet-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(quiet);
            File.Copy(catalog, Path.Combine(quiet, "mbxmoods.json"));
            ListRecordSelfTest.RunChild(exe, quiet,
                "--no-config --duplicates --moods \"" + Path.Combine(quiet, "mbxmoods.json") + "\" --no-store", out _);
            assert(!File.Exists(Path.Combine(quiet, "truedat.log")), "dupes-audit: without --audit no log is written");
        }
    }
}
