using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>What a person decided outlives the verbs that rewrite the files it is in: the review list through a merge, and a
    /// playlist rule through --apply-exclusions. And a backfill that could not write says so in its exit code.</summary>
    internal static class ReviewKeptSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Decisions kept: the review list through a merge, playlist rules through an apply");
            var root = Path.Combine(SelfTestTemp.Root, "kept-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Guard(assert, "fold", Fold);
                Guard(assert, "merge", a => Merge(a, Path.Combine(root, "merge")));
                Guard(assert, "rules", a => Rules(a, Path.Combine(root, "rules")));
                Guard(assert, "backfill", a => Backfill(a, root));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>> test)
        {
            try { test(assert); }
            catch (Exception ex) { assert(false, $"kept ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static ReviewLedger List(params (string Path, bool Ignored)[] records)
        {
            var l = new ReviewLedger();
            foreach (var (path, ignored) in records)
            {
                l.Upsert(new ReviewRecord { Path = path, Disposition = ReviewDisposition.Failed, Reason = "decode failed" }, new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc), false);
                if (ignored) l.SetState(path, ReviewState.Ignore);
            }
            return l;
        }

        static string Show(ReviewLedger l) => string.Join(" ", l.Records.OrderBy(r => r.Path, StringComparer.Ordinal).Select(r => Path.GetFileName(r.Path) + "=" + ReviewLedger.StateName(r.State)));

        static void Fold(Action<bool, string> assert)
        {
            var there = List((@"D:\m\ignored.mp3", true), (@"D:\m\failed.mp3", false), (@"D:\m\analyzed.mp3", false), (@"D:\m\ignored-analyzed.mp3", true), (@"D:\m\both.mp3", true));
            var shard = List((@"D:\m\both.mp3", false), (@"D:\m\new.mp3", false));
            var merged = new HashSet<string>(PathComparer.Instance) { @"D:\m\analyzed.mp3", @"D:\m\ignored-analyzed.mp3" };
            var got = Show(Program.FoldReviewLists(there, new[] { shard }, merged.Contains));
            assert(got == "both.mp3=ignore failed.mp3=review ignored-analyzed.mp3=ignore ignored.mp3=ignore new.mp3=review",
                $"kept: a merge keeps the list that was there, less the failures the merged catalog now holds ({got})");
        }

        static void Merge(Action<bool, string> assert, string dir)
        {
            Directory.CreateDirectory(dir);
            const string Entry = "{\"bpm\":100,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"2026-05-01T00:00:00Z\"}";
            foreach (var n in new[] { "PC1", "PC2" })
                File.WriteAllText(Path.Combine(dir, $"mbxmoods.{n}.json"), "{\"trackCount\":1,\"tracks\":{\"D:\\\\m\\\\" + n + ".wav\":" + Entry + "}}");
            var list = Path.Combine(dir, ReviewLedger.FileName);
            string Go() => ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir, "--no-config --merge-moods --no-store --merge-source mbxmoods.PC1.json --merge-source mbxmoods.PC2.json --merge-output mbxmoods.json", out _);
            Program.SaveReviewLedger(List((@"D:\m\ignored.mp3", true)), list, out _);
            Program.SaveReviewLedger(List((@"D:\m\new.mp3", false)), Path.Combine(dir, "mbxmoods-review.PC1.json"), out _);
            var log = Go();
            var got = Show(ReviewLedger.Load(list, out _));
            assert(got == "ignored.mp3=ignore new.mp3=review", $"kept: --merge-moods keeps the decisions in the list beside the merged catalog ({got}) {(got.StartsWith("ignored") ? "" : log)}");
            File.WriteAllText(list, "{ not json");
            log = Go();
            assert(File.ReadAllText(list) == "{ not json" && log.Contains(ReviewLedger.FileName), "kept: a review list that cannot be read is left alone by a merge, and named");
        }

        static void Rules(Action<bool, string> assert, string dir)
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, ExclusionStore.FileName);
            File.WriteAllText(file, "{\"schemaVersion\":1,\"rules\":[{\"kind\":\"playlist\",\"action\":\"exclude\",\"playlist\":\"talk.m3u8\",\"note\":\"spoken word\"}]}");
            ExclusionStore.Merge(file, "{\"add\":[{\"kind\":\"genre\",\"action\":\"exclude\",\"value\":\"Podcast\"}]}", "selftest", out var error);
            var rules = ExclusionStore.Load(file, out _).Rules;
            assert(error == null && rules.Count == 2 && rules[0].Kind == ExclusionKind.Playlist && rules[0].Value == "talk.m3u8" && rules[0].Note == "spoken word",
                $"kept: --apply-exclusions leaves a playlist rule a playlist rule ({string.Join(" ", rules.Select(r => r.Describe()))} {error})");

            File.WriteAllText(Path.Combine(dir, "talk.m3u8"), "D:\\m\\talk.wav\r\n");
            var names = new[] { "talk" }.Concat(Enumerable.Range(0, 60).Select(n => "song" + n));   // enough for the summary, not the list of a small catalog
            File.WriteAllText(Path.Combine(dir, "mbxmoods.json"), "{\"trackCount\":61,\"tracks\":{"
                + string.Join(",", names.Select(n => "\"D:\\\\m\\\\" + n + ".wav\":{\"bpm\":100,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"2026-05-01T00:00:00Z\"}")) + "}}");
            File.WriteAllText(file, "{\"schemaVersion\":1,\"rules\":[{\"kind\":\"playlist\",\"action\":\"exclude\",\"playlist\":\"talk.m3u8\"}]}");
            var log = ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir, "--no-config --stats mbxmoods.json", out _);
            assert(log.Contains("1 entries an exclusion rule covers"), $"kept: --stats counts the entries a playlist rule covers {(log.Contains("1 entries an exclusion rule covers") ? "" : log)}");
        }

        static void Backfill(Action<bool, string> assert, string dir)
        {
            var before = Program._storePath;
            var notAStore = Path.Combine(dir, "not-a-store.db");
            File.WriteAllText(notAStore, new string('x', 4096));
            try
            {
                Program._storePath = notAStore;
                Program._smfmBackfilled[@"D:\m\a.mp3"] = (new byte[] { 1 }, "id3");
                var failed = Program.FinishChromaprintBackfill(0);
                assert(failed != null, "kept: a backfill whose last store write failed reports it");
                assert(Program.ExitAfterBackfill(0, failed) != 0 && Program.ExitAfterBackfill(Program.VerifyFoundExit, failed) != Program.VerifyFoundExit
                    && Program.ExitAfterBackfill(3, failed) == 3 && Program.ExitAfterBackfill(Program.VerifyFoundExit, null) == Program.VerifyFoundExit,
                    "kept: and its exit code says so, unless the walk had already failed");
            }
            finally { Program._storePath = before; Program._smfmBackfilled.Clear(); }
        }
    }
}
