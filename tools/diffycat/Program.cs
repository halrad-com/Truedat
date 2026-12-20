using System.Diagnostics;
using Diffycat;

try
{
    var watch = Stopwatch.StartNew();
    switch (args)
    {
        case ["self-test", "replay"]:
            ReplayTests.Run();
            break;
        case ["self-test", "all"]:
            ComparisonTests.Run();
            InventoryTests.Run();
            ReplayTests.Run();
            break;
        case ["inventory", "--id", var id, "--root", var root, "--truedat", var exe, "--out", var directory, .. var labels]
            when labels is [] or ["--machine", _, "--root-label", _]:
            Inventory.Run(id, root, exe, directory, labels.Length == 0 ? null : labels[1], labels.Length == 0 ? null : labels[3]);
            break;
        case ["self-test", "inventory"]:
            InventoryTests.Run();
            break;
        case ["self-test", "compare"]:
            ComparisonTests.Run();
            break;
        case ["compare", "--out", var output, .. var inputs] when inputs.Length >= 2:
            Console.WriteLine($"Comparing {inputs.Length} inventories...");
            var report = Comparison.FromFiles(inputs);
            Format.Write(output, report);
            Comparison.Summarize(report);
            Console.WriteLine($"Saved comparison: {Path.GetFullPath(output)}");
            break;
        default:
            Console.Error.WriteLine("Usage: compare --out <report.json> <a.json> <b.json> [more...] | self-test compare|inventory|replay|all");
            Console.Error.WriteLine("       inventory --id <id> --root <folder> --truedat <exe> --out <new-folder> [--machine <label> --root-label <label>]");
            return 2;
    }
    Console.WriteLine($"Elapsed {watch.Elapsed:hh\\:mm\\:ss}");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine("ERROR " + error.Message);
    return 1;
}

internal static class Log
{
    private static readonly bool Verbose = Environment.GetEnvironmentVariable("DIFFYCAT_DEBUG") == "1";
    public static void Debug(string message)
    {
        if (Verbose) Console.Error.WriteLine("DEBUG " + message);
    }
}
