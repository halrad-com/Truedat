using System.Diagnostics;
using Diffycat;

bool interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected;
bool pause = interactive && (args.Any(Commands.Pause) || Commands.OwnWindow());
try
{
    args = args.Where(arg => !Commands.Pause(arg)).ToArray();
    if (args.Length == 0 && interactive)
    {
        var folder = Commands.Prompt(Console.In, Console.Out, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        if (folder == null) return 0;
        args = ["inventory", folder];
    }

    var request = Commands.Parse(args);
    if (request.Verb == "help")
    {
        Console.WriteLine(Commands.Help(request.Paths[0]));
        return 0;
    }

    var watch = Stopwatch.StartNew();
    switch (request.Verb)
    {
        case "inventory":
            var root = request.Paths[0];
            if (string.IsNullOrWhiteSpace(root) || (!request.Options.ContainsKey("root") && !Directory.Exists(root)))
                throw new UsageError($"Music folder not found: {root}. Check the path or drop a folder onto diffycat.exe.");
            var machine = request.Get("machine") ?? Environment.MachineName;
            var scanner = request.Get("truedat") ?? Commands.FindScanner(AppContext.BaseDirectory);
            Inventory.Run(request.Get("id") ?? machine, root, scanner, request.Get("out"), machine, request.Get("root-label"));
            break;
        case "compare":
            var output = request.Get("out") ?? Commands.Fresh(
                Path.GetDirectoryName(Path.GetFullPath(request.Paths[0]))!, "comparison", ".json");
            Console.WriteLine($"Comparing {request.Paths.Length} inventories...");
            var report = Comparison.FromFiles(request.Paths);
            Format.Write(output, report);
            Comparison.Summarize(report);
            Console.WriteLine($"Saved comparison: {Path.GetFullPath(output)}");
            break;
        case "self-test":
            var suite = request.Paths[0].ToLowerInvariant();
            if (suite is "all" or "commands") CommandTests.Run();
            if (suite is "all" or "compare") ComparisonTests.Run();
            if (suite is "all" or "inventory") InventoryTests.Run();
            if (suite is "all" or "replay") ReplayTests.Run();
            if (suite is not ("all" or "commands" or "compare" or "inventory" or "replay"))
                throw new UsageError($"Unknown self-test '{suite}'. Try diffycat self-test all.");
            break;
    }
    Console.WriteLine($"Elapsed {watch.Elapsed:hh\\:mm\\:ss}");
    return 0;
}
catch (UsageError error)
{
    Console.Error.WriteLine($"Error: {error.Message}");
    Console.Error.WriteLine("Run diffycat --help all for the full option list.");
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine("ERROR " + error.Message);
    return 1;
}
finally
{
    if (pause)
    {
        Console.Write("Press Enter to close.");
        Console.ReadLine();
    }
}

internal static class Log
{
    private static readonly bool Verbose = Environment.GetEnvironmentVariable("DIFFYCAT_DEBUG") == "1";
    public static void Debug(string message)
    {
        if (Verbose) Console.Error.WriteLine("DEBUG " + message);
    }
}
