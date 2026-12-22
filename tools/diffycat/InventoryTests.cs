using System.Text.Json;
using static Diffycat.ComparisonTests;

namespace Diffycat;

internal static class InventoryTests
{
    public static void Run()
    {
        CheckProgress();
        var work = Directory.CreateTempSubdirectory("diffycat-test-");
        try { Exercise(work.FullName); }
        finally { work.Delete(recursive: true); }
        Console.WriteLine("PASS inventory: coverage, accounting, stream provenance, changes and output safety");
    }

    private static void CheckProgress()
    {
        var progress = new Inventory.HashProgress();
        var log = new MemoryStream();
        foreach (var chunk in new[] { "Starting\r\n[O", "K] Café.flac\r", "\n[SKIP] x\n[F", "AIL] y\r\n",
            "other [OK] ignored\nDone: summary\n[OK] unfinished" })
        {
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(chunk));
            progress.CopyLog(input, log).GetAwaiter().GetResult();
        }
        Check(progress.Completed == 3, "Count only complete per-file status lines, including failures and skips");
        Check(System.Text.Encoding.UTF8.GetString(log.ToArray()) ==
            "Starting\r\n[OK] Café.flac\r\n[SKIP] x\n[FAIL] y\r\nother [OK] ignored\nDone: summary\n[OK] unfinished",
            "Progress reporting changed the Truedat log");
    }

    private static void Exercise(string work)
    {
        string root = Path.Combine(work, "songs");
        string At(string name) => Path.Combine(root, name);
        string build = new('c', 64);
        Snapshot Read(Func<string[], Batch> hash) => Inventory.Capture("test", root, build, hash);
        Batch NoAudio(string[] paths) => throw new InvalidOperationException("Unexpected hash request");

        Check(Read(NoAudio).Library.Coverage == "unavailable", "Missing root must be unavailable");
        Directory.CreateDirectory(root);
        var empty = Read(NoAudio);
        Check(empty.Library is { Coverage: "complete", Count: 0 }, "Empty root looks offline");
        Check(Format.Json(empty).Contains(build), "Missing Truedat build");
        Reject(() => Inventory.Reserve(root, At("results")), "output under source");
        Reject(() => Inventory.Reserve(root, work), "output containing source");
        Reject(() => Inventory.Reserve(root, root), "output equals source");
        string target = Path.Combine(work, "results");
        Inventory.Reserve(root, target);
        Reject(() => Inventory.Reserve(root, target), "existing output");

        foreach (string file in new[] { "good.flac", "good.mp3", "whole.mp3", "other.flac", "changed.mp3",
            "repeat.mp3", "missing.mp3", "bad.mp3", "short.mp3", "denied.mp3", "art.jpg", "link.flac" })
            File.WriteAllBytes(At(file), [1, 2]);
        File.WriteAllBytes(At("empty.mp3"), []);
        File.WriteAllBytes(At("track.dsf"), [1]);
        File.WriteAllBytes(At("failed.mp3"), [1]);
        Directory.CreateDirectory(At("blocked"));

        FileAttributes Stat(string path) => Path.GetFileName(path) switch
        {
            "blocked" or "denied.mp3" => throw new UnauthorizedAccessException(),
            "link.flac" => FileAttributes.ReparsePoint,
            _ => File.GetAttributes(path)
        };
        string Line(string name, string? source = null, long size = 2, string? head = null)
        {
            var identity = new Dictionary<string, object> { ["audioStreamSha256"] = new string('a', 64) };
            if (head != null) identity.Add("fingerprint.v1", new { audioHead64kMd5Source = head });
            if (source != null) identity.Add("audioStreamSha256Source", source);
            return JsonSerializer.Serialize(new { path = At(name), metadata = new { fileSize = size },
                identity, provenance = new { level = "stream", tool = "truedat-hash" } });
        }
        Batch Fake(string[] paths)
        {
            Check(paths.Length == 10 && !paths.Contains(At("link.flac")), "Wrong hash candidates");
            File.AppendAllText(At("changed.mp3"), "changed");
            return new([Line("repeat.mp3"), Line("changed.mp3"), Line("whole.mp3", "whole-file"),
                Line("good.mp3"), Line("repeat.mp3"), Line("other.flac"), Line("short.mp3", size: 1),
                Line("bad.mp3", "unknown"), Line("good.flac", "flac-frames")], [At("failed.mp3")]);
        }

        var result = Inventory.Capture("test", root, build, Fake, Stat);
        Check(result.Library is { Coverage: "partial", Count: 14 } &&
            result.Library.Issues.Any(i => i.Scope == "blocked") && result.Library.Issues.Any(i => i.Scope == "link.flac"),
            "Missing coverage issues or incorrect counts");
        var rows = Format.Parse(Format.Json(result)).Rows.ToDictionary(x => x.Path);
        Check(rows.Count == 14 && rows.Values.Count(r => r.State == "verified") == 2 &&
            rows["art.jpg"].State == "companion" && rows["empty.mp3"].State == "zeroLength" &&
            rows.Values.Count(r => r.State == "unknown") == 10, "State accounting failed");
        Check(rows["good.mp3"].Source == "invariant" && rows["good.flac"].Source == "flac-frames",
            "Incorrect stream provenance or join");
        Check(rows["changed.mp3"].Reason == "changed" && rows["repeat.mp3"].Reason == "duplicateResult" &&
            rows["missing.mp3"].Reason == "missingResult" && rows["denied.mp3"].SizeBytes == null,
            "Unverified file lost its reason");
        Check(rows["track.dsf"].Reason == "unsupported" && rows["failed.mp3"].Reason == "hashFailed", "Hidden media");
        Check(Inventory.HashRunUsable(0) && Inventory.HashRunUsable(6) && Inventory.HashRunUsable(1),
            "A hash run with failed files was refused");
        Check(!Inventory.HashRunUsable(2) && !Inventory.HashRunUsable(3) && !Inventory.HashRunUsable(5) && !Inventory.HashRunUsable(130),
            "A hash run that did not do the work was accepted");
        Reject(() => Read(_ => new(["{"], [])), "truncated hash envelope");
        Reject(() => Read(_ => new([Line("foreign.mp3")], [])), "unexpected file");
        var failures = new List<string>();
        void MustReject(Action action, string name)
        {
            try { action(); failures.Add(name); }
            catch (InvalidDataException) { }
        }

        string errors = Path.Combine(target, "errors.csv");
        File.WriteAllText(errors, $"path\terror\n{At("good.mp3")}\tread failure\n");
        var conflict = Read(_ => new([Line("good.mp3")], Inventory.ReadErrors(errors)));
        Check(conflict.Rows.Single(r => r.Path == "good.mp3").Reason == "hashFailed", "Success overrode a failure");
        foreach (string bad in new[] { "file.mp3\tfailure", "path\terror\nmissing-column", "path\terror\nfile.mp3\t" })
        {
            File.WriteAllText(errors, bad);
            MustReject(() => Inventory.ReadErrors(errors), "malformed errors table");
        }
        var contradictory = Read(_ => new([Line("good.mp3", head: "whole-file-start")], []));
        if (contradictory.Rows.Single(r => r.Path == "good.mp3").State != "unknown")
            failures.Add("contradictory fingerprint provenance");

        string source = Path.Combine(target, "source.json");
        Format.Write(source, empty);
        MustReject(() => Format.Write(source + ":report.json", empty), "alternate data stream");
        MustReject(() => Inventory.Reserve(@"\\?\" + root, At("inside")), "source alias containing output");
        MustReject(() => Inventory.Reserve(root, @"\\?\" + At("second")), "output alias inside source");
        Check(failures.Count == 0, "Accepted " + string.Join(", ", failures));
        Check(!Directory.Exists(At("inside")) && !Directory.Exists(At("second")), "Created output inside a library");
        Check(!File.Exists(source + ":report.json") && File.ReadAllText(source) == Format.Json(empty), "Changed input");
    }
}
