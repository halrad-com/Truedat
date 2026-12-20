namespace Diffycat;

internal static class Comparison
{
    public static Report FromFiles(IEnumerable<string> names) => Join(names.Select(name =>
    {
        byte[] bytes = File.ReadAllBytes(name);
        string json = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        return (Format.Parse(json), Format.Digest(bytes));
    }).ToArray());
    private static string Key(string path) => path.Replace('\\', '/').Normalize();

    public static Report Build(Snapshot[] inputs) => Join(inputs.Select(s =>
    {
        Format.Validate(s);
        return (s, Format.Digest(System.Text.Encoding.UTF8.GetBytes(Format.Json(s))));
    }).ToArray());

    private static Report Join((Snapshot Input, string Digest)[] inputs)
    {
        if (inputs.Length < 2) throw new InvalidDataException("Supply at least two inventories.");
        var sorted = inputs.OrderBy(s => s.Input.Library.Id, StringComparer.Ordinal).ToArray();
        var libraries = sorted.Select(s => new ReportLibrary(s.Input, s.Digest)).ToArray();
        if (libraries.DistinctBy(l => l.Id).Count() != libraries.Length)
            throw new InvalidDataException("Each library ID must be unique.");

        var rows = new List<Row>();
        var identities = new Dictionary<string, (string Source, string Sha)>();
        foreach (var (input, _) in sorted)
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
        var paths = new List<PathGroup>();
        foreach (var path in rows.GroupBy(r => Key(r.Path), StringComparer.OrdinalIgnoreCase))
        {
            var members = path.Select(r => r.Id).ToArray();
            paths.Add(new(members));
            if (members.Length == 1) continue;
            foreach (var local in path.GroupBy(r => r.Library))
                if (local.Count() > 1)
                    conflicts.Add(new("pathCollision", local.Select(r => r.Id).ToArray()));

            if (path.DistinctBy(r => r.State).Skip(1).Any())
                conflicts.Add(new("stateMismatch", members));
            var companions = path.Where(r => r.State == "companion").ToArray();
            if (companions.DistinctBy(r => r.SizeBytes).Skip(1).Any())
                conflicts.Add(new("differentCompanionSize", companions.Select(r => r.Id).ToArray()));
            var verified = path.Where(r => identities.ContainsKey(r.Id)).ToArray();
            if (verified.Select(r => identities[r.Id]).Distinct().Skip(1).Any())
                conflicts.Add(new("differentAudio", verified.Select(r => r.Id).ToArray()));
        }
        return new("diffycat.comparison", 1, libraries, rows.ToArray(), paths.ToArray(), groups, conflicts.ToArray());
    }

    public static void Summarize(Report report)
    {
        var byId = report.Rows.ToDictionary(r => r.Id);
        var shared = report.AudioGroups.Where(g => g.Members.Select(id => byId[id].Library).Distinct().Skip(1).Any()).ToArray();
        var sharedIds = shared.SelectMany(g => g.Members).ToHashSet();
        var oneSide = report.PathGroups.Where(g => g.Members.Select(id => byId[id].Library).Distinct().Count() == 1)
            .SelectMany(g => g.Members.Select(id => byId[id]))
            .Where(r => r.State == "verified").ToArray();
        int repeated = report.AudioGroups.Count(g => g.Members.Select(id => byId[id].Library).Distinct().Count() < g.Members.Length);
        Console.Error.WriteLine($"INFO {report.Libraries.Length} libraries, {report.Rows.Length} rows, {report.AudioGroups.Length} streams, " +
            $"{shared.Length} shared, {repeated} repeated within a library, {report.Conflicts.Length} conflicts.");
        Console.Error.WriteLine($"INFO {oneSide.Length} verified rows at paths observed in one library, " +
            $"{oneSide.Count(r => sharedIds.Contains(r.Id))} match audio in another library.");
        if (report.Libraries.DistinctBy(l => (l.Capture.HarnessVersion, l.Capture.TruedatSha256)).Skip(1).Any())
            Console.Error.WriteLine("WARN Mixed harness or Truedat builds. Check capture provenance.");
        foreach (var lib in report.Libraries.Where(l => !l.AbsenceProvable))
            Console.Error.WriteLine($"WARN {lib.Id} coverage {lib.Coverage}. Incomplete evidence, absence cannot be inferred.");
        foreach (var state in report.Rows.Where(r => r.State is "unknown" or "zeroLength").GroupBy(r => r.State))
            Console.Error.WriteLine($"WARN {state.Count()} {state.Key} rows without audio evidence.");
        foreach (var c in report.Conflicts) Log.Debug($"{c.Reason} {string.Join(", ", c.Members)}");
    }
}
