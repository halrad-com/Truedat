using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Truedat
{
    /// <summary>
    /// <c>--duplicates --moods &lt;catalog&gt; --audit</c> writes its report to <c>truedat.log</c> beside that catalog, as
    /// <c>--stats --audit</c> does. The route that reports over a named catalog returns before the scan sets up its log, so
    /// until 2026-12-07 the flag was accepted and nothing was written. Drives the real exe as a child process: the
    /// fault was in which route ran, which a call into the reporter cannot see.
    /// </summary>
    internal static class DuplicatesAuditSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("--duplicates --moods --audit writes its log");
            var exe = typeof(Program).Assembly.Location;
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

            var quiet = Path.Combine(SelfTestTemp.Root, "dupes-quiet-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(quiet);
            File.Copy(catalog, Path.Combine(quiet, "mbxmoods.json"));
            ListRecordSelfTest.RunChild(exe, quiet,
                "--no-config --duplicates --moods \"" + Path.Combine(quiet, "mbxmoods.json") + "\" --no-store", out _);
            assert(!File.Exists(Path.Combine(quiet, "truedat.log")), "dupes-audit: without --audit no log is written");
        }
    }
}
