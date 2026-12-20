using static Diffycat.ComparisonTests;

namespace Diffycat;

internal static class ReplayTests
{
    public static void Run()
    {
        // These inventories have display labels only. None of their music roots exist here.
        Report Read(params string[] names) => Comparison.FromInventories(names.Select(Fixture));
        var two = Read("laptop", "desktop");
        var three = Read("desktop", "laptop", "archive");
        Check(two.Rows.Length == 6 && three.Rows.Length == 10 && three.AudioGroups.Length == 2 &&
            three.AudioGroups.Select(g => g.Members.Length).Order().SequenceEqual([3, 4]) &&
            three.Rows.Count(r => r.State == "companion") == 3 && three.Conflicts.Length == 0, "Wrong offline totals");
        Check(three.PathGroups.Length == 6 && three.PathGroups.SelectMany(g => g.Members).Order()
            .SequenceEqual(three.Rows.Select(r => r.Id).Order()), "Missing explicit path memberships");
        Check(three.Libraries.All(l => l.AbsenceProvable &&
            l.InventorySha256 == Format.Digest(Fixture(l.Id))), "Missing inventory evidence");
        Check(Format.Json(three) == Format.Json(Read("archive", "laptop", "desktop")), "File order changed report bytes");
        foreach (var group in two.AudioGroups)
        {
            static string[] Members(Report report, AudioGroup group) => report.Rows
                .Where(r => r.Library != "archive" && group.Members.Contains(r.Id))
                .Select(r => r.Library + "/" + r.Path).Order(StringComparer.Ordinal).ToArray();
            var other = three.AudioGroups.Single(g => (g.Source, g.Sha256) == (group.Source, group.Sha256));
            Check(Members(two, group).SequenceEqual(Members(three, other)), "Third source changed a prior match");
        }

        var desktop = Format.Parse(Fixture("desktop"));
        var offline = desktop with
        {
            Rows = [], Library = desktop.Library with { Id = "offline", Count = 0, Coverage = "unavailable",
                Issues = [new(".", "unreadable")] }
        };
        var withheld = Comparison.Build([desktop, offline]);
        Check(!withheld.Libraries.Single(l => l.Id == "offline").AbsenceProvable, "Unavailable source proved absence");
        var partial = offline with { Library = offline.Library with { Coverage = "partial" } };
        Check(!Comparison.Build([desktop, partial]).Libraries.Single(l => l.Id == "offline").AbsenceProvable,
            "Partial source proved absence");
        foreach (var lib in new[] { offline.Library with { Coverage = "complete" }, partial.Library with { Issues = [] },
                     offline.Library with { Count = 3 } })
            Reject(() => Comparison.Build([desktop, offline with { Library = lib, Rows = lib.Count == 3 ? desktop.Rows : [] }]),
                "inconsistent coverage");

        var edges = Read("edge-a", "edge-b");
        Check(edges.Conflicts.Count(c => c.Reason == "stateMismatch") == 2 &&
            edges.Conflicts.Any(c => c.Reason == "differentCompanionSize") &&
            edges.Conflicts.Any(c => c.Reason == "differentAudio" && c.Members.Length == 3) &&
            edges.Conflicts.Any(c => c.Reason == "pathCollision"), "Hidden same-path differences");
        Check(edges.AudioGroups.Any(g => g.Source == "invariant" && g.Members.Length == 1) &&
            edges.AudioGroups.Any(g => g.Sha256.StartsWith('8') && g.Members.Length == 3), "Merged codecs or lost padding tracks");
        Check(!edges.Libraries.Single(l => l.Id == "edge-b").AbsenceProvable, "Unknown audio proved absence");

        foreach (var (name, report) in new[] { ("comparison", three), ("edge-comparison", edges),
            ("comparison-after", Read("archive", "desktop", "laptop-after")) })
            Check(Fixture(name).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(Format.Json(report))),
                $"Reference report mismatch for {name}");
        Console.WriteLine("PASS replay: two and three sources, coverage, mixed states and reference reports");
    }
}
