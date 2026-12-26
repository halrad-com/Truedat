using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Truedat
{
    internal static class ReviewMergeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var dir = Directory.CreateDirectory(Path.Combine(SelfTestTemp.Root, "decision-merge-" + Guid.NewGuid().ToString("N"))).FullName;
            string file = Path.Combine(dir, "test.flac"), twin = Path.Combine(dir, "other.flac");
            string list = Path.Combine(dir, ReviewLedger.FileName), catalog = Path.Combine(dir, "mbxmoods.json");
            var stamp = DateTime.UtcNow.AddDays(-2);
            string Q(string path) => "\"" + path + "\"";
            int Run(string args, out string log)
            {
                log = ListRecordSelfTest.RunChild(typeof(Program).Assembly.Location, dir,
                    "--no-config --no-store --moods " + Q(catalog) + " " + args, out int rc);
                return rc;
            }
            void Check(bool yes, string msg) => assert(yes, "review merge: " + msg);
            ReviewLedger Load(JsonObject json)
            {
                File.WriteAllText(list, json.ToJsonString());
                var ledger = ReviewLedger.Load(list, out var error);
                if (error != null) throw new InvalidDataException(error);
                return ledger;
            }
            ReviewLedger Make(string action, DateTime when)
            {
                var ledger = new ReviewLedger();
                ledger.Upsert(new ReviewRecord { Path = file, Disposition = ReviewDisposition.Failed, Reason = "decode failed" }, stamp, false);
                ledger.Decide(file, action, null);
                var json = ledger.ToJson("test", stamp);
                json["decisions"]![0]!["decidedUtc"] = when.ToString("o");
                return Load(json);
            }
            ReviewLedger Merge(params ReviewLedger[] sources)
                => Program.FoldReviewLists(new ReviewLedger(), sources, _ => false);
            JsonNode[] Rows(ReviewLedger led, bool endings) => led.ToJson("test", stamp)["decisions"]!.AsArray()
                .Where(d => ((string?)d!["action"] == "undo") == endings).Select(d => d!).ToArray();
            JsonNode[] History(ReviewLedger led) => Rows(led, false);
            bool Conflict(ReviewLedger led) => (int?)led.ToJson("test", stamp)["counts"]!["conflicts"] == 1;
            try
            {
                File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
                File.Copy(file, twin);
                File.SetLastWriteTimeUtc(file, stamp);
                File.SetLastWriteTimeUtc(twin, stamp);
                JsonObject Entry() => new JsonObject {
                    ["lastModified"] = stamp.ToString("o"), ["audioStreamSha256"] = new string('a', 64),
                    ["fingerprint.v1"] = new JsonObject { ["fileSize"] = 3 }
                };
                File.WriteAllText(catalog, new JsonObject { ["trackCount"] = 2,
                    ["tracks"] = new JsonObject { [file] = Entry(), [twin] = Entry() } }.ToJsonString());

                var fast = Make("ignore", stamp.AddDays(10));
                var next = Load(fast.ToJson("test", stamp));
                next.Undo(file);
                next.Decide(file, "corrupt", null);
                var joined = Merge(fast, next);
                Check(joined.Decision(file)?.Action == "corrupt" && Merge(next, fast).Decision(file)?.Action == "corrupt",
                    "undo and a new choice on a slow clock defeat the stale fast clock in either order");
                var first = History(next).Single(d => (string?)d!["action"] == "ignore")!;
                Check(first["id"] != null && first["source"] != null && Rows(next, true).SingleOrDefault()?["parents"]?[0]?.ToString() == first["id"]?.ToString(),
                    "the undo records the specific choice and its source");

                var bad = Make("corrupt", stamp);
                var same = Make("corrupt", stamp);
                var agree = Merge(bad, same, bad);
                Check(!Conflict(agree) && agree.Decisions.Count() == 1 && History(agree).Length == 2,
                    "equal timestamps keep independent evidence, coalesce identical holds and deduplicate replay");
                agree.Undo(file);
                Check(!Merge(bad, agree, same).Decisions.Any() && !Conflict(Merge(agree, bad, same)),
                    "one undo covers all equivalent decisions without resurrection");

                var tie = fast.ToJson("test", stamp);
                tie["records"]![0]!["reason"] = "another finding";
                var alternate = Load(tie);
                Check(Merge(bad, alternate).ToJson("test", stamp).ToJsonString() ==
                    Merge(alternate, bad).ToJson("test", stamp).ToJsonString(),
                    "simultaneous observations give the same review record in either order");
                var clash = Merge(fast, bad);
                Check(Conflict(clash) && clash.NeedsReviewCount == 1 && !clash.Reconsider(file) &&
                    !clash.Remove(file) && Conflict(Load(clash.ToJson("test", stamp))),
                    "independent choices stay held for review across a round trip and an attempted clear");
                var variants = new[] { fast, bad, same };
                var all = new HashSet<string>();
                foreach (int a in new[] { 0, 1, 2 })
                    foreach (int b in new[] { 0, 1, 2 }.Where(i => i != a))
                    {
                        var folded = Merge(variants[a], variants[b], variants[3 - a - b]);
                        all.Add(folded.ToJson("test", stamp).ToJsonString());
                    }
                Check(all.Count == 1 && Conflict(Merge(fast, Merge(bad, same))),
                    "three-way merges converge under every input order and a nested fold");

                var old = fast.ToJson("test", stamp);
                var action = old["decisions"]![0]!.AsObject();
                foreach (string k in new[] { "id", "parents", "source" }) action.Remove(k);
                var legacy = Load(old);
                var closed = Load(old);
                closed.Undo(file);
                Check(!Merge(closed, legacy).Decisions.Any() && History(Merge(legacy, closed)).Length == 1,
                    "re-importing a legacy decision gives it the same identity after undo");
                // A legacy list had one active slot per path. Its current choice
                // follows the ended rows it contains, even when its clock went back.
                var single = bad.ToJson("test", stamp);
                var current = single["decisions"]![0]!.AsObject();
                foreach (string k in new[] { "id", "parents", "source" }) current.Remove(k);
                var earlier = action.DeepClone().AsObject();
                earlier["outcome"] = "undone";
                earlier["endedUtc"] = stamp.AddDays(11).ToString("o");
                var sequence = single.DeepClone().AsObject();
                sequence["decisions"]!.AsArray().Insert(0, earlier);
                var upgraded = Load(sequence);
                Check(!Conflict(upgraded) && upgraded.Decision(file)?.Action == "corrupt" && History(upgraded).Length == 2,
                    "an earlier build's list with an undo and a new decision keeps its sole active choice");
                var shortCopy = Load(single);
                var upgradeReplay = Merge(legacy, shortCopy, upgraded);
                Check(!Conflict(upgradeReplay) && History(upgradeReplay).Length == 2 &&
                    Merge(upgraded, shortCopy, legacy).Decision(file)?.Action == "corrupt",
                    "the same legacy choice imported without the older history keeps a stable identity");
                var allClosed = sequence.DeepClone().AsObject();
                allClosed["decisions"]![1]!["outcome"] = "undone";
                allClosed["decisions"]![1]!["endedUtc"] = stamp.AddHours(1).ToString("o");
                allClosed["records"]![0]!["state"] = "review";
                Check(!Merge(upgraded, Load(allClosed), shortCopy).Decisions.Any(),
                    "a subsequent legacy undo ends the choice after migration");
                Check(Conflict(Merge(closed, shortCopy)),
                    "an independent hold and undo from separate lists remain ambiguous");
                var different = Make("corrupt", stamp).ToJson("test", stamp);
                different["decisions"]![0]!["sha256"] = new string('b', 64);
                Check(Conflict(Merge(bad, Load(different))), "different versions cannot agree by action alone");

                // A build that knows only `decisions` writes back each row it read with every member, and drops
                // any other section. It closes a choice in place and adds a choice as a row with no ID.
                JsonObject Earlier(ReviewLedger led)
                {
                    var json = led.ToJson("earlier build", stamp);
                    foreach (var name in json.Select(p => p.Key).Except(new[] { "kind", "version", "generatedAt", "generatedBy", "counts", "decisions", "records" }).ToList())
                        json.Remove(name);
                    return json;
                }
                void EarlierUndo(JsonObject json)
                {
                    var live = json["decisions"]!.AsArray().Single(d => d!["outcome"] == null)!;
                    live["outcome"] = "undone";
                    live["endedUtc"] = stamp.AddDays(12).ToString("o");
                    json["records"]![0]!["state"] = "review";
                }
                void EarlierIgnore(JsonObject json, int day)
                {
                    json["decisions"]!.AsArray().Add(new JsonObject { ["path"] = file, ["action"] = "ignore",
                        ["decidedUtc"] = stamp.AddDays(day).ToString("o"), ["previousState"] = "review", ["recordedReason"] = "decode failed" });
                    json["records"]![0]!["state"] = "ignore";
                }
                ReviewLedger? Reread(JsonObject json, out string why)
                {
                    File.WriteAllText(list, json.ToJsonString());
                    var led = ReviewLedger.Load(list, out var error);
                    why = error ?? "read";
                    return error == null ? led : null;
                }
                var reread = Reread(Earlier(next), out var why);
                Check(reread != null && !Conflict(reread) && reread.Decision(file)?.Action == "corrupt" &&
                    reread.ToJson("test", stamp).ToJsonString() == next.ToJson("test", stamp).ToJsonString(),
                    $"an earlier build writing the list loses no decision, ending or link ({why})");
                Check(reread != null && !Conflict(Merge(reread, next, fast)) && Merge(fast, reread).Decision(file)?.Action == "corrupt",
                    "a list an earlier build rewrote still merges with a copy it never touched");
                var redone = Earlier(fast);
                EarlierUndo(redone);
                EarlierIgnore(redone, 13);
                reread = Reread(redone, out why);
                Check(reread != null && !Conflict(reread) && reread.Decision(file)?.Action == "ignore" && reread.Undo(file) && !reread.Decisions.Any(),
                    $"an undo and a new choice made by an earlier build are one history, and can be undone ({why})");
                var undone = Load(fast.ToJson("test", stamp));
                undone.Undo(file);
                redone = Earlier(undone);
                EarlierIgnore(redone, 13);
                reread = Reread(redone, out why);
                Check(reread != null && !Conflict(reread) && reread.Decision(file)?.Action == "ignore",
                    $"a choice an earlier build adds after this build's undo follows that undo ({why})");
                // The same through two more changes by the earlier build: every row has its place in one chain.
                if (reread != null)
                {
                    redone = Earlier(reread);
                    EarlierUndo(redone);
                    EarlierIgnore(redone, 14);
                }
                reread = Reread(redone, out why);
                Check(reread != null && !Conflict(reread) && History(reread).Length == 3 && reread.Decisions.Count() == 1 && !Conflict(Merge(undone, reread)),
                    $"several changes by an earlier build stay one history ({why})");
                var restored = fast.ToJson("test", stamp);
                restored["decisions"] = new JsonArray(new JsonObject { ["path"] = file, ["action"] = "undo", ["decidedUtc"] = stamp.ToString("o"),
                    ["previousState"] = "auto", ["outcome"] = "restored to review", ["endedUtc"] = stamp.ToString("o") });
                EarlierIgnore(restored, 1);
                reread = Reread(restored, out why);
                Check(reread != null && !Conflict(reread) && reread.Decision(file)?.Action == "ignore" && Rows(reread, true).Length == 1,
                    $"an earlier build's undo of an ignore with no decision behind it is an ending, not a choice ({why})");
                // A choice this build made says what it followed. Losing sight of another branch is not a settlement.
                var halfUndone = Merge(undone, bad);
                Check(Conflict(halfUndone) && Reread(Earlier(halfUndone), out _) is ReviewLedger still && Conflict(still),
                    "a conflict between an undo and another choice survives an earlier build writing the list");

                var absent = new ReviewLedger();
                absent.Decide(file, "removed", new Dictionary<string, string> { [file] = QuickVerify.Missing });
                var split = Merge(bad, absent);
                Check(Conflict(split) && split.Find(file)?.Disposition == ReviewDisposition.Failed &&
                    split.IgnoreOnly().Conflicted(file) && split.RetireGone(_ => true) == 0,
                    "a later removal marker cannot obscure the failure or clear its conflict");
                var another = new ReviewLedger();
                another.Upsert(new ReviewRecord { Path = twin, Disposition = ReviewDisposition.Failed, Reason = "another failure" }, stamp, false);
                another.Decide(twin, "ignore", null);
                var mixed = Merge(clash, another);
                Check(mixed.Conflicted(file) && mixed.Decision(twin)?.Action == "ignore" && !mixed.Conflicted(twin),
                    "an unrelated path merges and stays actionable independently");
                var repaired = Load(bad.ToJson("test", stamp));
                File.WriteAllBytes(file, new byte[] { 3, 2, 1 });
                File.SetLastWriteTimeUtc(file, stamp);
                Check(repaired.Reconsider(file) && !Merge(bad, repaired).Decisions.Any()
                    && !Merge(repaired, bad).Decisions.Any(), "a same-size repair survives stale copies with identical timestamps");
                File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
                File.SetLastWriteTimeUtc(file, stamp);
                var invalid = bad.ToJson("test", stamp);
                var node = invalid["decisions"]![0]!;
                node["parents"] = new JsonArray(node["id"]!.ToString());
                File.WriteAllText(list, invalid.ToJsonString());
                var unusable = ReviewLedger.Load(list, out var problem);
                Check(problem != null && !unusable.HasHistory, "cyclic evidence is refused as a whole");
                node["parents"] = new JsonArray("missing-parent");
                File.WriteAllText(list, invalid.ToJsonString());
                Check(!ReviewLedger.Load(list, out problem).HasHistory && problem != null,
                    "a missing parent cannot silently release a path");

                var copy = clash.ToJson("test", stamp);
                var conflicting = copy["records"]![0]!["conflictingEventIds"]?.AsArray();
                Check(conflicting?.Count == 2 && conflicting.All(id => History(clash).Any(d => d!["id"]!.ToString() == id!.ToString())),
                    "each conflicted record exposes the IDs a reader needs to display its evidence");
                Load(copy);
                var manifest = Path.Combine(dir, "dupes.json");
                var playlist = Path.Combine(dir, "extras.m3u8");
                string report = "--duplicates --provisional-rank --manifest " + Q(manifest) + " --losers-m3u " + Q(playlist);
                string resolve = "--resolve-conflicts --review-unignore " + Q(file);
                Check(Run("--list-review", out var log) == 0 && log.Contains("CONFLICT") && log.Contains("ignore")
                    && log.Contains("corrupt") && log.Contains("--resolve-conflicts"), "the operator sees both choices and the resolution command");
                var quick = Path.Combine(dir, QuickVerify.ReportName);
                Check(Run("--verify --quick", out _) == 8 && File.ReadAllText(quick).Contains("CONFLICT,"),
                    "quick verification reports conflicting choices even for matching files");
                Check(Run(report, out _) == 0 && !File.ReadAllText(manifest).Contains("test.flac")
                    && !File.ReadAllText(playlist).Contains(".flac"), "a conflict cannot be ranked, picked or sent to the removal playlist");
                Check(Run("--review-unignore " + Q(file), out _) == 2 && Run(resolve + " --review-unignore " + Q(twin), out _) == 2
                    && File.ReadAllText(list) == copy.ToJsonString(), "implicit and partial resolutions are refused atomically");
                Check(Run(resolve, out _) == 0, "explicit retry resolves a conflict");
                var resolved = ReviewLedger.Load(list, out _);
                var replay = Merge(fast, resolved, bad, resolved);
                Check(replay.ToJson("test", stamp)["records"]![0]!["conflictingEventIds"] == null,
                    "the conflict indicator clears after an explicit resolution");
                Check(!Conflict(replay) && replay.Decision(file)?.Action == "retry" &&
                    Run("--verify --quick", out _) == 8 && File.ReadAllText(quick).Contains("UPDATED,") &&
                    Run(report, out _) == 0 && !File.ReadAllText(manifest).Contains("test.flac"),
                    "a requested retry remains out of recommendations pending a scan");
                Check(replay.Reconsider(file) && !Merge(fast, replay, resolved, bad).Decisions.Any()
                    && !Conflict(Merge(resolved, bad, replay, fast)), "a completed retry stands across stale merges");
                Load(replay.ToJson("test", stamp));
                Check(Run(report, out _) == 0 && File.ReadAllText(manifest).Contains("test.flac"),
                    "once the hold ends, ordinary matching and ranking apply");
                if (File.Exists(Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location)!, "essentia_streaming_extractor_music.exe")))
                {
                    // The same version is still present and cached. An explicit retry must bypass both holds.
                    var input = Path.Combine(dir, "input.txt");
                    File.WriteAllText(input, file + Environment.NewLine);
                    Load(resolved.ToJson("test", stamp));
                    var before = File.ReadAllText(catalog);
                    int scan = Run("--file-list " + Q(input) + " -p 1 --stage-dir " + Q(Path.Combine(dir, "stage")), out var scanLog);
                    var scanned = ReviewLedger.Load(list, out var err);
                    Check((scan == 0 || scan == 6) && err == null && scanLog.Contains("retried, reconsidering " + file)
                        && !scanned.Decisions.Any() && !Conflict(Merge(scanned, fast, bad)),
                        "a real scan consumes an explicit retry even when the old metadata still matches");
                    File.WriteAllText(catalog, before);
                }
                else Console.WriteLine("  NOT RUN  review merge: retry scan requires the extractor beside the test binary");
                Load(copy);
                Check(Run("--resolve-conflicts --review-corrupt " + Q(file), out _) == 0 &&
                    Merge(ReviewLedger.Load(list, out _), fast, bad).Decision(file)?.Action == "corrupt",
                    "a new explicit hold resolves both branches and survives replay");
                var chosen = ReviewLedger.Load(list, out _);
                Check(chosen.ToJson("test", stamp)["decisions"]!.AsArray()
                    .Any(d => d!["parents"]?.AsArray().Count == 2), "resolution links both observed choices");
                Check(Conflict(Merge(chosen, Make("ignore", stamp))), "a genuinely unseen competing choice is still reviewed");

                // The actual merge command must carry the conflict and the eventual resolution.
                File.WriteAllText(Path.Combine(dir, "mbxmoods-review.left.json"), fast.ToJson("test", stamp).ToJsonString());
                File.WriteAllText(Path.Combine(dir, "mbxmoods-review.right.json"), bad.ToJson("test", stamp).ToJsonString());
                File.Copy(catalog, Path.Combine(dir, "mbxmoods.left.json"));
                File.Copy(catalog, Path.Combine(dir, "mbxmoods.right.json"));
                File.WriteAllText(list, new ReviewLedger().ToJson("test", stamp).ToJsonString());
                string Fold() => ListRecordSelfTest.RunChild(typeof(Program).Assembly.Location, dir,
                    "--no-config --merge-moods --no-store --merge-source mbxmoods.left.json --merge-source mbxmoods.right.json --merge-output mbxmoods.json", out _);
                var output = Fold();
                Check(output.Contains("Review conflicts: 1") && Conflict(ReviewLedger.Load(list, out _)),
                    "the real merge command reports unresolved paths");
                Check(Run("--resolve-conflicts --review-ignore " + Q(file), out _) == 0
                    && !Fold().Contains("Review conflicts:") && ReviewLedger.Load(list, out _).Decision(file)?.Action == "ignore",
                    "a second CLI merge cannot revive resolved choices");

                var damaged = bad.ToJson("test", stamp);
                damaged["decisions"]![0]!["sha256"] = new string('c', 64);
                File.WriteAllText(Path.Combine(dir, "mbxmoods-review.left.json"), damaged.ToJsonString());
                var originalList = File.ReadAllText(list);
                File.WriteAllText(catalog, "{\"trackCount\":0,\"tracks\":{}}");
                var originalCatalog = File.ReadAllText(catalog);
                var diagnostic = ListRecordSelfTest.RunChild(typeof(Program).Assembly.Location, dir,
                    "--no-config --merge-moods --no-store --merge-source mbxmoods.left.json --merge-source mbxmoods.right.json --merge-output mbxmoods.json", out int code);
                Check(code == 2 && diagnostic.Contains("inconsistent evidence") && File.ReadAllText(list) == originalList
                    && File.ReadAllText(catalog) == originalCatalog, "a reused ID with different evidence refuses the merge before either output changes");
                File.WriteAllText(Path.Combine(dir, "mbxmoods-review.left.json"), "{");
                Check(Fold().Contains("Cannot merge review history") && File.ReadAllText(list) == originalList
                    && File.ReadAllText(catalog) == originalCatalog, "an unreadable shard cannot drop a hold from a published merge");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }
}
