namespace Diffycat;

internal static class ComparisonTests
{
    public static byte[] Fixture(string name)
    {
        using var input = typeof(ComparisonTests).Assembly.GetManifestResourceStream(name + ".json")
            ?? throw new InvalidDataException($"Missing embedded example {name}.json");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    public static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted " + message);
    }

    public static void Run()
    {
        var desktop = Format.Parse(Fixture("desktop"));
        var laptop = Format.Parse(Fixture("laptop"));
        var archive = Format.Parse(Fixture("archive"));
        Report Compare(params Snapshot[] sources) => Comparison.Build(sources);

        var report = Compare(desktop, laptop, archive);
        Check(report.Rows.Length == 10 && report.Libraries.Length == 3, "Account for all three inventories");
        Check(report.AudioGroups.Select(g => g.Members.Length).Order().SequenceEqual([3, 4]),
            "A renamed track must match, and both archive names must survive");
        Check(report.Rows.Count(x => x.State == "companion") == 3 && report.Conflicts.Length == 0,
            "Keep artwork separate, without inventing a conflict");
        Check(report.Rows.Where(r => r.Library == "archive" && r.Path.EndsWith("Dawn.flac")).Select(r => r.SizeBytes)
            .Order().SequenceEqual([15000000L, 16000000L]), "Lost an archive size");
        var reversed = Compare(archive with { Rows = archive.Rows.Reverse().ToArray() }, laptop, desktop);
        Check(report.Libraries[0].InventorySha256 != reversed.Libraries[0].InventorySha256 &&
            Format.Json(report) == Format.Json(reversed with { Libraries = report.Libraries }),
            "Reordering rows must change only the inventory digest");

        var first = desktop.Rows[0];
        var other = desktop.Rows[1];
        Snapshot With(Snapshot source, params Observation[] rows) =>
            source with { Library = source.Library with { Count = rows.Length }, Rows = rows };

        var conflict = Compare(desktop, With(laptop, other with { Path = first.Path.ToUpperInvariant() }));
        Check(conflict.Conflicts is [{ Reason: "differentAudio", Members.Length: 2 }],
            "A same-path replacement vanished in the audio join");
        Check(conflict.AudioGroups.Any(g => g.Members.Length == 1), "Lost a singleton");
        var album = first with { Path = "Band/Café/01.flac" };
        var alias = first with { Path = "BAND\\Cafe\u0301\\01.flac" };
        var compilation = first with { Path = "Various/Hits/09.flac" };
        var local = With(desktop, album, alias, compilation);
        var both = Compare(local, laptop with { Library = laptop.Library with { Machine = desktop.Library.Machine } });
        Check(both.Conflicts is [{ Reason: "pathCollision", Members.Length: 2 }],
            "Preserve the NFC/case/separator collision within one library");
        Check(both.Rows.Any(r => r.Path == alias.Path) && both.Rows.Any(r => r.Path == compilation.Path),
            "Lost original spelling or compilation placement");
        Check(both.Libraries.Length == 2, "Different roots on the same machine got merged");

        Reject(() => Compare(desktop), "one inventory");
        Reject(() => Compare(desktop, desktop), "repeated library");
        Reject(() => Compare(desktop, laptop with { Version = 2 }), "unknown version");
        Reject(() => Compare(desktop, laptop with { Rows = [] }), "truncated count");
        Reject(() => Compare(laptop, With(desktop, first, first)), "duplicate source row");
        foreach (var path in new[] { "../file.flac", "c:/music.flac", "/a", "b//a", @"\root", "a/./b" })
            Reject(() => Compare(laptop, With(desktop, first with { Path = path })), "unsafe path");
        foreach (var invalid in new[] { first with { Sha256 = "bogus" }, first with { Source = "whole-file" },
                     first with { Source = "invariant" }, first with { SizeBytes = -1 }, first with { State = "unknown" },
                     first with { ModifiedUtc = default }, first with { State = "companion" } })
            Reject(() => Compare(laptop, With(desktop, invalid)), "invalid observation");
        Reject(() => Format.Parse("{}"), "empty JSON object");
        Reject(() => Format.Parse("{"), "broken JSON");
        Reject(() => Format.Parse(Format.Json(desktop).Insert(1, "\"version\":1,")), "duplicate JSON property");
        Console.WriteLine("PASS compare: placements, evidence, conflicts, determinism and input validation");
    }
}
