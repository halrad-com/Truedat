namespace Diffycat;

internal static class Comparison
{
    private static string Key(string path) => path.Replace('\\', '/').Normalize();

    public static Report Build(Snapshot[] inputs)
    {
        if (inputs.Length < 2) throw new InvalidDataException("Supply at least two inventories.");
        foreach (var input in inputs) Format.Validate(input);
        var sorted = inputs.OrderBy(s => s.Library.Id, StringComparer.Ordinal).ToArray();
        var libraries = sorted.Select(s => s.Library).ToArray();
        if (libraries.DistinctBy(l => l.Id).Count() != libraries.Length)
            throw new InvalidDataException("Each library ID must be unique.");

        var rows = new List<Row>();
        var identities = new Dictionary<string, (string Source, string Sha)>();
        foreach (var input in sorted)
        {
            foreach (var item in input.Rows.OrderBy(r => r.Path, StringComparer.Ordinal))
            {
                string id = $"r{rows.Count + 1}";
                rows.Add(new(id, input.Library.Id, item.Path, item.State, item.SizeBytes, item.ModifiedUtc, item.Reason));
                if (item.State == "verified")
                    identities.Add(id, (item.Source!, item.Sha256!.ToLowerInvariant()));
            }
        }

        // Index every placement, even when another library already has this path or stream.
        var groups = rows.Where(r => identities.ContainsKey(r.Id)).GroupBy(r => identities[r.Id])
            .Select(g => new AudioGroup(g.Key.Source, g.Key.Sha, g.Select(r => r.Id).ToArray())).ToArray();
        var conflicts = new List<Conflict>();
        foreach (var path in rows.GroupBy(r => Key(r.Path), StringComparer.OrdinalIgnoreCase))
        {
            foreach (var local in path.GroupBy(r => r.Library))
                if (local.Count() > 1)
                    conflicts.Add(new("pathCollision", local.Select(r => r.Id).ToArray()));

            var verified = path.Where(r => identities.ContainsKey(r.Id)).ToArray();
            if (verified.Select(r => identities[r.Id]).Distinct().Skip(1).Any())
                conflicts.Add(new("differentAudio", verified.Select(r => r.Id).ToArray()));
        }
        return new("diffycat.comparison", 1, libraries, rows.ToArray(), groups, conflicts.ToArray());
    }

    public static void Summarize(Report report)
    {
        var byId = report.Rows.ToDictionary(r => r.Id);
        var shared = report.AudioGroups.Where(g => g.Members.Select(id => byId[id].Library).Distinct().Skip(1).Any()).ToArray();
        var sharedIds = shared.SelectMany(g => g.Members).ToHashSet();
        var oneSide = report.Rows.GroupBy(r => Key(r.Path), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.DistinctBy(r => r.Library).Count() == 1).SelectMany(g => g)
            .Where(r => r.State == "verified").ToArray();
        int repeated = report.AudioGroups.Count(g => g.Members.Select(id => byId[id].Library).Distinct().Count() < g.Members.Length);
        Console.Error.WriteLine($"INFO {report.Libraries.Length} libraries, {report.Rows.Length} rows, {report.AudioGroups.Length} streams, " +
            $"{shared.Length} shared, {repeated} repeated within a library, {report.Conflicts.Length} conflicts.");
        Console.Error.WriteLine($"INFO {oneSide.Length} verified rows at paths observed in one library, " +
            $"{oneSide.Count(r => sharedIds.Contains(r.Id))} match audio in another library.");
        foreach (var lib in report.Libraries.Where(l => l.Coverage != "complete"))
            Console.Error.WriteLine($"WARN {lib.Id} coverage {lib.Coverage}. Absence cannot be inferred.");
        foreach (var state in report.Rows.Where(r => r.State is "unknown" or "zeroLength").GroupBy(r => r.State))
            Console.Error.WriteLine($"WARN {state.Count()} {state.Key} rows without audio evidence.");
        foreach (var c in report.Conflicts) Log.Debug($"{c.Reason} {string.Join(", ", c.Members)}");
    }
}
