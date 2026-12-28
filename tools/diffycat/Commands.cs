using System.Runtime.InteropServices;

namespace Diffycat;

internal sealed class UsageError(string message) : Exception(message);

internal static class Commands
{
    private static readonly string[] Verbs = ["inventory", "compare", "self-test"];
    private static readonly string[] Fields = ["root", "out", "truedat", "id", "machine", "root-label"];

    internal const string Front = """
        DIFFYCAT   Compare music libraries offline

        Everyday
          Double-click diffycat.exe to choose a music folder.
          Drop a music folder on diffycat.exe to create its inventory.
          Drop two or more inventory JSON files together to compare them.

        From a command prompt
          diffycat "D:\Music"                    Inventory a folder
          diffycat compare Desktop.json PC.json  Compare two inventories
          diffycat self-test all                 Check this installation

        Inventory capture needs truedat.exe, beside diffycat.exe or in the
        truedat folder next to the tools folder.
        Your music stays unchanged. Look for "Saved inventory" and its path.
        Help   diffycat --help inventory   |   --help compare   |   --help all
        """;

    private const string Capture = """
        Inventory
          diffycat inventory <folder> [options]
          diffycat inventory --root "D:\Music" --id main --out "C:\Reports\run1"

          --root <folder>       Music folder, in place of a positional folder
          --id <id>             Stable library ID. Defaults to the computer name.
                                Use different IDs for multiple roots on one computer.
          --truedat <exe>       Use this truedat.exe
          --out <new-folder>    New folder outside the music tree. Its parent must exist.
          --machine <name>      Set the machine label and save as <name>.json
          --root-label <name>   Override the folder label in the inventory

        By default a new diffycat-<computer> folder under your user profile
        holds <computer>.json and private logs. Share only the inventory JSON.
        """;

    private const string Compare = """
        Compare
          diffycat compare <first.json> <second.json> [more...] [--out <new-file>]
          diffycat compare Desktop.json Laptop.json Archive.json --out review.json

        The default is comparison.json beside the first inventory. Automatic names
        get a number if needed. Explicit output paths must be new.
        """;

    private const string Tests = """
        Self-test
          diffycat self-test all
          diffycat self-test inventory | compare | replay | commands
        """;

    internal static string Help(string topic = "") => topic.ToLowerInvariant() switch
    {
        "" => Front,
        "inventory" => Capture,
        "compare" => Compare,
        "self-test" => Tests,
        "all" => string.Join("\n\n", Front, Capture, Compare, Tests,
            "  --help, -h, -?, /?    Show help. Try diffycat --help inventory or compare.\n" +
            "  --pause               Wait for Enter before closing the window."),
        _ => throw Unknown(topic, [.. Verbs, "all"])
    };

    private static string Key(string arg) => arg.TrimStart('-', '/').ToLowerInvariant();
    private static bool Flag(string arg) => arg.StartsWith('-') || arg.StartsWith('/');
    internal static bool Pause(string arg) => Flag(arg) && Key(arg) == "pause";

    // An Explorer-launched console closes when its only process exits.
    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);

    internal static bool OwnWindow() =>
        OperatingSystem.IsWindows() && GetConsoleProcessList(new uint[2], 2) == 1;

    internal static string? Prompt(TextReader input, TextWriter output, string music)
    {
        output.WriteLine(Front);
        output.WriteLine();
        output.WriteLine("Paste or drag a music folder here. Enter Q to cancel.");
        output.Write(music.Length > 0 ? $"Press Enter to scan [{music}] or enter a folder: " : "Music folder: ");
        var line = input.ReadLine()?.Trim().Trim('"');
        if (line == null || line.Equals("q", StringComparison.OrdinalIgnoreCase)) return null;
        if (line.Length != 0) return line;
        return music.Length == 0 ? null : music;
    }

    internal record Request(string Verb, string[] Paths, Dictionary<string, string> Options)
    {
        public string? Get(string name) => Options.GetValueOrDefault(name);
    }

    internal static Request Parse(string[] args)
    {
        var options = new Dictionary<string, string>();
        var paths = new List<string>();
        if (args.Length == 0) return new("help", [""], options);
        int help = Array.FindIndex(args, arg => Flag(arg) && Key(arg) is "?" or "h" or "help");
        if (help >= 0 || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            return new("help", [Key(args.ElementAtOrDefault(help > 0 ? 0 : 1) ?? "")], options);

        string first = Key(args[0]);
        bool explicitVerb = Verbs.Contains(first);
        string verb = explicitVerb ? first :
            args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "compare" : "inventory";
        for (int i = explicitVerb ? 1 : 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!Flag(arg)) { paths.Add(arg); continue; }
            string name = Key(arg);
            bool supported = verb == "inventory" ? Fields.Contains(name) : verb == "compare" && name == "out";
            if (!supported)
                throw Unknown(arg, verb == "inventory" ? [.. Fields, .. Verbs, "help", "pause"] : ["out", "help", "pause"]);
            if (++i == args.Length || Flag(args[i]) || string.IsNullOrWhiteSpace(args[i]))
                throw new UsageError($"--{name} requires a value. Run diffycat --help {verb}.");
            if (!options.TryAdd(name, args[i])) throw new UsageError($"Supply --{name} only once.");
        }

        if (verb == "inventory")
        {
            if (options.TryGetValue("root", out var root)) paths.Add(root);
            if (paths.Count == 0)
                throw new UsageError("Choose a music folder. Try diffycat inventory \"D:\\Music\".");
            if (!explicitVerb && !Flag(args[0]) && !Directory.Exists(args[0]) &&
                !args[0].Contains('\\') && !args[0].Contains('/') && !args[0].Contains(':'))
                throw Unknown(args[0], Verbs);
            if (paths.Count != 1) throw new UsageError("Capture one folder at a time. To compare, drop inventory JSON files together.");
        }
        if (verb == "compare" && paths.Count < 2)
            throw new UsageError("Compare needs at least two inventories. Try diffycat compare Desktop.json Laptop.json.");
        if (verb == "self-test" && paths.Count != 1) throw new UsageError("Try diffycat self-test all.");
        return new(verb, paths.ToArray(), options);
    }

    internal static string Fresh(string parent, string stem, string extension = "")
    {
        string path = Path.Combine(parent, stem + extension);
        for (int n = 2; Path.Exists(path); n++) path = Path.Combine(parent, $"{stem}-{n}{extension}");
        return path;
    }

    internal static string FindScanner(string folder)
    {
        var adjacent = Path.Combine(folder, "truedat.exe");
        if (File.Exists(adjacent)) return adjacent;
        // Truedat is in a neighboring folder when the tools are installed in a "tools" folder,
        // and in the repository's distribution folders.
        var location = new DirectoryInfo(folder);
        if (location.Parent != null && (location.Name.Equals("tools", StringComparison.OrdinalIgnoreCase) ||
            (location.Name.Equals("diffycat", StringComparison.OrdinalIgnoreCase) &&
             location.Parent.Name.Equals("dist", StringComparison.OrdinalIgnoreCase))))
        {
            var sibling = Path.Combine(location.Parent.FullName, "truedat", "truedat.exe");
            if (File.Exists(sibling)) return sibling;
        }
        throw new UsageError($"Truedat was not found. Put truedat.exe in {folder} or pass --truedat <exe>.");
    }

    private static UsageError Unknown(string token, string[] choices)
    {
        string key = Key(token);
        string? near = key.Length is >= 3 and <= 16 ? choices.MinBy(word => Distance(key, word)) : null;
        string hint = near != null && Distance(key, near) <= 2
            ? $" Did you mean {(Flag(token) ? "--" : "")}{near}?" : "";
        return new($"Unknown {(Flag(token) ? "option" : "command")} '{token}'.{hint}");
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(d[i - 1, j - 1] + cost, 1 + Math.Min(d[i - 1, j], d[i, j - 1]));
                if (i > 1 && j > 1 && a[i - 2] == b[j - 1] && a[i - 1] == b[j - 2])
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }
}
