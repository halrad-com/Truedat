using static Diffycat.ComparisonTests;

namespace Diffycat;

internal static class CommandTests
{
    private static void ExpectError(Action action, string hint)
    {
        try { action(); }
        catch (UsageError error) when (error.Message.Contains(hint)) { return; }
        throw new InvalidDataException($"Expected a hint containing '{hint}'");
    }

    public static void Run()
    {
        foreach (string flag in new[] { "-?", "/?", "-h", "--help", "/Help" })
            Check(Commands.Parse([flag]).Verb == "help", $"Help alias {flag}");
        Check(Commands.Parse([]).Verb == "help", "Redirected launch must not start a scan");
        Check(Commands.Parse(["--help", "all"]).Paths[0] == "all" && Commands.Help("all").Contains("--root-label"),
            "Missing full help");
        Check(Commands.Parse(["inventory", "--help"]).Paths[0] == "inventory", "Missing command help");
        ExpectError(() => Commands.Parse(["inventroy"]), "Did you mean inventory?");
        ExpectError(() => Commands.Parse(["inventory", "--rot", "music"]), "Did you mean --root?");
        ExpectError(() => Commands.Parse(["inventory", "--root", "--id", "one"]), "--root requires");
        ExpectError(() => Commands.Parse(["compare", "one.json"]), "two inventories");
        ExpectError(() => Commands.Parse(["inventory", "--id", "one", "--id", "two"]), "only once");
        Check(Commands.Prompt(new StringReader("\n"), TextWriter.Null, "Music") == "Music", "Default Music folder");
        Check(Commands.Prompt(new StringReader("\"My Music\"\n"), TextWriter.Null, "") == "My Music", "Dropped path");
        Check(Commands.Prompt(new StringReader("Q\n"), TextWriter.Null, "Music") == null, "Canceled scan");

        var original = Commands.Parse(["inventory", "--id", "one", "--root", "My Music", "--truedat",
            "tool.exe", "--out", "report", "--machine", "Home PC", "--root-label", "Audio"]);
        Check(original.Paths.Single() == "My Music" && original.Get("id") == "one" &&
            original.Get("machine") == "Home PC" && original.Get("out") == "report", "Explicit inventory options");
        Check(Commands.Parse(["--inventory", "--root", "songs"]).Verb == "inventory", "Flag verb");
        var compare = Commands.Parse(["compare", "--out", "review.json", "a.json", "b.json"]);
        Check(compare.Get("out") == "review.json" && compare.Paths.Length == 2, "Explicit comparison");
        Check(Commands.Parse(["a.json", "b.json", "c.json"]).Verb == "compare", "Dropped inventories");
        Check(Inventory.FileName("Home PC") == "Home PC.json", "Machine filename");
        foreach (var invalid in new[] { "..", "../x", @"C:\x", @"a\b", "a:b", "NUL", "con.foo", "COM2", "lpt¹", "foo." })
            ExpectError(() => Inventory.FileName(invalid), "--machine");

        var work = Directory.CreateTempSubdirectory("diffycat-commands-");
        try
        {
            Check(Commands.Parse([work.FullName]).Verb == "inventory", "Dropped folder");
            ExpectError(() => Commands.FindScanner(work.FullName), "--truedat");
            var scanner = Path.Combine(work.FullName, "truedat.exe");
            File.WriteAllText(scanner, "");
            Check(Commands.FindScanner(work.FullName) == scanner, "Adjacent scanner discovery");
            var tools = work.CreateSubdirectory("tools").FullName + "\\";
            ExpectError(() => Commands.FindScanner(tools), "--truedat");
            var installed = Path.Combine(work.CreateSubdirectory("truedat").FullName, "truedat.exe");
            File.WriteAllText(installed, "");
            Check(Commands.FindScanner(tools) == installed, "Scanner beside the tools folder");
            ExpectError(() => Commands.FindScanner(work.CreateSubdirectory("Other").FullName), "--truedat");
            File.WriteAllText(Path.Combine(work.FullName, "comparison.json"), "keep");
            Check(Path.GetFileName(Commands.Fresh(work.FullName, "comparison", ".json")) == "comparison-2.json",
                "Never overwrite a prior report");
        }
        finally { work.Delete(recursive: true); }
        Console.WriteLine("PASS commands: guided capture, drops, help, hints and safe names");
    }
}
