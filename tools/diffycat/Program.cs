using System.Diagnostics;
using Diffycat;

try
{
    var watch = Stopwatch.StartNew();
    switch (args)
    {
        case ["self-test", "compare"]:
            ComparisonTests.Run();
            break;
        case ["compare", "--out", var output, .. var inputs] when inputs.Length >= 2:
            var report = Comparison.Build(inputs.Select(Format.Read).ToArray());
            Format.Write(output, report);
            Comparison.Summarize(report);
            break;
        default:
            Console.Error.WriteLine("Usage: compare --out <report.json> <a.json> <b.json> [more...] | self-test compare");
            return 2;
    }
    Console.Error.WriteLine($"INFO Elapsed {watch.ElapsedMilliseconds} ms.");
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
