using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Truedat
{
    internal static class QuickVerifySelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "quick-cli-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string At(string name) => Path.Combine(dir, name);
            string catalog = At("mbxmoods.json"), report = At("mbxmoods-verify-quick.csv");
            string Q(string path) => "\"" + path + "\"";
            string Child(string flags, out int exit) => ListRecordSelfTest.RunChild(typeof(Program).Assembly.Location,
                dir, "--no-config --no-store --moods " + Q(catalog) + " " + flags, out exit);
            const string quick = "--verify --quick";
            foreach (var invalid in new[] { "--quick", quick + " --backfill", quick + " --duplicates", quick + " --chunk 1/2" })
            {
                Child(invalid, out int refused);
                assert(refused == 2, "quick: incompatible options refused " + invalid);
            }
            Child(quick, out int code);
            assert(code == 2 && !File.Exists(report), "quick: missing catalog refused");
            string first = At("first,track.mp3"), second = At("second.mp3");
            File.WriteAllBytes(first, new byte[] { 1, 2 });
            File.WriteAllBytes(second, new byte[] { 3, 4 });
            var stamp = File.GetLastWriteTimeUtc(first);
            File.SetLastWriteTimeUtc(second, stamp);
            var truncated = new DateTime(stamp.Ticks - stamp.Ticks % TimeSpan.TicksPerSecond);
            string date = truncated.ToString("s", CultureInfo.InvariantCulture);
            Dictionary<string, object> Entry(long bytes) => new Dictionary<string, object> {
                ["lastModified"] = date, ["audioStreamSha256"] = new string('a', 64),
                ["fingerprint.v1"] = new { fileSize = bytes }
            };
            string Part(string path, int count) => JsonSerializer.Serialize(new {
                totalTrackCount = count, trackCount = 1, tracks = new Dictionary<string, object> { [path] = Entry(2) }
            });
            File.WriteAllText(catalog + ".1", Part(first, 2));
            Child(quick, out code);
            assert(code == 2 && !File.Exists(report), "quick: incomplete catalog refused");
            File.WriteAllText(catalog + ".3", Part(second, 2));
            Child(quick, out code);
            assert(code == 2 && !File.Exists(report), "quick: gap in numbered parts refused");
            File.Move(catalog + ".3", catalog + ".2");
            string output = Child(quick + " --audit", out code);
            assert(code == 0 && File.ReadAllLines(report).Length == 3 && output.Contains(catalog),
                "quick: numbered parts and zoneless times, prints the resolved catalog");
            assert(File.Exists(At("truedat.log")) && File.ReadAllText(At("truedat.log")).Contains("matched: 2"),
                "quick: audit records counts");
            if (File.Exists(report))
            {
                using (File.Open(report, FileMode.Open, FileAccess.Read, FileShare.None))
                    output = Child(quick, out code);
                assert(code == 5 && output.Contains("matched: 2"), "quick: locked report exits cannot-write after counts");
            }
            var check = new QuickVerify();
            assert(check.Check(first, stamp, 2) == QuickVerify.Matched &&
                File.ReadAllText(report).Contains(Program.CsvEscape(first)), "quick: matching metadata and quoted paths");
            assert(check.Check(first, stamp, 3) == QuickVerify.Updated &&
                check.Check(first, stamp.AddSeconds(-1), 2) == QuickVerify.Updated, "quick: either size or time can change");
            assert(check.Check(first, default, 2) == QuickVerify.Unknown && check.Check(first, stamp, 0) == QuickVerify.Unknown,
                "quick: incomplete metadata cannot certify a match");
            var entry = new TrackEntry { LastModified = stamp, FingerprintV1 = new Program.FingerprintV1 { FileSize = 2 } };
            assert(Program.SameFileMetadata(entry, stamp, 2) && !Program.SameFileMetadata(entry, stamp, 3),
                "quick: a size change with a preserved timestamp cannot use the scan's first cache tier");
            assert(check.Check(first, truncated.AddMilliseconds(999), 2) == QuickVerify.Matched,
                "quick: scan and quick ignore subsecond differences and never shift zoneless ticks");
            assert(!new Program.DupGroup().Eligible(first), "quick: unchecked copies cannot be keepers");
            File.WriteAllText(catalog, Part(first, 1).Replace("\"trackCount\":1", "\"trackCount\":2"));
            Child(quick, out code);
            assert(code == 2, "quick: wrong track count refused");
            File.WriteAllText(catalog, Part(first + "\0", 1));
            Child(quick, out code);
            assert(code == Program.VerifyFoundExit && File.ReadAllLines(report).Last().StartsWith("ERROR,"),
                "quick: invalid file path is a finding, not a lost drive");
            var offline = Enumerable.Range('A', 26).Select(i => (char)i + @":\")
                .FirstOrDefault(root => !Environment.GetLogicalDrives().Contains(root, StringComparer.OrdinalIgnoreCase));
            if (offline != null)
            {
                File.WriteAllText(catalog, Part(offline + "missing.mp3", 1));
                Child(quick, out code);
                assert(code == 3 && File.ReadAllLines(report).Last().StartsWith("UNAVAILABLE,"),
                    "quick: unreachable root exits source-unreachable");
            }

            // Give the updated copy a usable fingerprint. The other has only a recorded size.
            var favorite = Entry(3);
            favorite["fingerprint.v1"] = new { fileSize = 3, audioHead64kMd5 = new string('a', 32) };
            var tracks = new Dictionary<string, object> { [first] = favorite, [second] = Entry(2) };
            string manifest = At("dupes.json"), playlist = At("extras.m3u8");
            string dup = "--duplicates --manifest " + Q(manifest) + " --losers-m3u " + Q(playlist);
            File.WriteAllText(catalog, JsonSerializer.Serialize(new { tracks }));
            output = Child(dup, out code);
            assert(code == 0 && output.Contains("[updated]") && !output.Contains("[matched]"),
                "quick: only exceptions are marked on duplicate console rows");
            assert(File.ReadAllLines(At("mbxmoods-duplicates.csv")).Any(line => line.Contains(",updated,updated,")),
                "quick: duplicate CSV includes file state");
            using (var doc = JsonDocument.Parse(File.ReadAllText(manifest)))
            {
                var rows = doc.RootElement.GetProperty("classes")[0].GetProperty("rows");
                assert(rows[0].GetProperty("fileState").GetString() == "updated" &&
                    !rows[0].GetProperty("keeper").GetBoolean() && rows[1].GetProperty("keeper").GetBoolean(),
                    "quick: manifest protects the only matched copy");
            }
            assert(File.ReadAllLines(playlist).Length == 1, "quick: removal playlist excludes the updated copy and survivor");
            string machine = At("mbxmoods-duplicates.json");
            using (var doc = JsonDocument.Parse(File.ReadAllText(machine)))
            {
                var copies = doc.RootElement.GetProperty("groups")[0].GetProperty("members");
                assert(copies[0].TryGetProperty("decisionReason", out var why) && why.GetString() == "updated" &&
                    copies[1].GetProperty("decisionReason").GetString() == "onlyMatch" &&
                    !copies.EnumerateArray().Any(m => m.TryGetProperty("provisionalRank", out _)),
                    "duplicates: default explains exclusions and the sole match without provisional ranks");
            }
            Child("--provisional-rank", out code);
            assert(code == 2, "duplicates: provisional ranking requires --duplicates");
            string provisional = dup + " --provisional-rank";
            output = Child(provisional, out code);
            assert(code == 0 && output.Contains("provisional #1") && output.Contains("file size"),
                "duplicates: opt-in catalog ranking is clearly labeled and explained");
            if (code == 0)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(machine));
                var copies = doc.RootElement.GetProperty("groups")[0].GetProperty("members");
                assert(copies[0].GetProperty("provisionalRank").GetInt32() == 1 &&
                    copies[0].GetProperty("provisionalReason").GetString() == "fileSize" &&
                    !copies[0].TryGetProperty("keeper", out _) && copies[1].GetProperty("keeper").GetBoolean() &&
                    copies[1].GetProperty("provisionalRank").GetInt32() == 2 && File.ReadAllLines(playlist).Length == 1,
                    "duplicates: stale catalog favorite cannot replace the only match");
                using var hub = JsonDocument.Parse(File.ReadAllText(manifest));
                var cls = hub.RootElement.GetProperty("classes")[0];
                var row = cls.GetProperty("rows")[0];
                assert(cls.GetProperty("columns").EnumerateArray().Any(c => c.GetProperty("label").GetString() == "Provisional rank") &&
                    row.GetProperty("provisionalRank").GetInt32() == 1 && !row.GetProperty("keeper").GetBoolean() &&
                    row.GetProperty("decisionReason").GetString() == "updated",
                    "duplicates: review manifest separates the catalog rank from the keeper");
                assert(File.ReadLines(At("mbxmoods-duplicates.csv")).First().Contains("provisionalRank,provisionalReason") &&
                    File.ReadAllText(At("dupes.html")).Contains("\"provisionalRank\":1"),
                    "duplicates: CSV and offline review preserve provisional evidence");
            }
            // With two real choices, a higher-ranked stale copy still cannot change the playlist.
            string third = At("third.mp3");
            File.Copy(second, third);
            tracks[third] = Entry(2);
            File.WriteAllText(catalog, JsonSerializer.Serialize(new { tracks }));
            Child(dup, out code);
            var baseline = File.ReadAllLines(playlist);
            Child(provisional, out code);
            assert(code == 0 && baseline.Length == 2 && baseline[1] == second &&
                File.ReadAllLines(playlist).SequenceEqual(baseline),
                "duplicates: provisional ranking leaves the actual removal playlist unchanged");
            tracks.Remove(third);
            File.WriteAllText(catalog, JsonSerializer.Serialize(new { tracks }));
            File.Delete(second);
            var original = File.ReadAllText(catalog);
            Child(quick, out code);
            assert(code == Program.VerifyFoundExit && File.ReadAllText(report).Contains("MISSING,") &&
                File.ReadAllText(catalog) == original && !File.Exists(At("mbxmoods-verify.csv")),
                "quick: findings replace the quick report alone, never the catalog or full verification");
            Child(dup, out code);
            using var reportJson = JsonDocument.Parse(File.ReadAllText(At("mbxmoods-duplicates.json")));
            var members = reportJson.RootElement.GetProperty("groups")[0].GetProperty("members");
            assert(members.EnumerateArray().All(m => !m.TryGetProperty("keeper", out _)) &&
                members[1].GetProperty("fileState").GetString() == "missing" && File.ReadAllLines(playlist).Length == 1,
                "quick: all flagged means no keeper or removal candidates");
            Child(provisional, out code);
            using var offlineReport = JsonDocument.Parse(File.ReadAllText(machine));
            var ranked = offlineReport.RootElement.GetProperty("groups")[0].GetProperty("members");
            assert(code == 0 && ranked.EnumerateArray().All(m => m.TryGetProperty("provisionalRank", out _) &&
                !m.TryGetProperty("keeper", out _)) && File.ReadAllLines(playlist).Length == 1,
                "duplicates: an offline group can be ranked without any keeper or removal candidates");
        }
    }
}
