using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    internal sealed record DataItem(string Path, string Kind, long Bytes, DateTime LastWriteUtc,
        bool Eligible, string Reason);

    internal sealed record DataReport(string? Library, string? DataFolder, string? ProposedFolder,
        string? Catalog, string? Store, string? Id, string State, string Reason, InstallationPaths Install,
        IReadOnlyList<string> Warnings, IReadOnlyList<DataItem> Files, int Keep, string? TrimCommand)
    {
        public int Version => 1;
        public long TotalBytes => Files.Sum(file => file.Bytes);
        public long ReclaimableBytes => Files.Where(file => file.Eligible).Sum(file => file.Bytes);
    }

    // Keep preview arguments local to this verb. In particular, the Hub uses --help all as a
    // capability probe for programs that can write to the new layout. Scans still use --paths.
    internal static class DataCommand
    {
        private const string Help = """
            TrueDat library data
              truedat --data [library folder] [--keep-backups N] [--json | --view | --html new-file.html]
              truedat --data --library <folder> [--musicbee <folder>] [--musicbee-storage <folder>]
                             [--moods <catalog>] [--store <database>]

            Preview locations, file sizes, backups and space you could reclaim. No scan or migration.
            --view opens a temporary offline report in your browser.
            --html saves a new report outside the library. Both reports include local file paths.
            Keep the newest N automatic backups per type and protect larger recovery copies.
            Default 1. Use 0 to keep all. This preview does not change your saved retention settings.
            To permanently remove only reviewed backups, use the exact --trim command from a fresh
            report in PowerShell. Run the preview again if any backups change. Close writers first.
            """;

        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        internal static int Run(string[] args)
        {
            if (args.Length == 2 && args[1] is "--help" or "-h" or "/?")
            {
                Console.WriteLine(Help);
                return 0;
            }
            try
            {
                var opts = Parse(args);
                int keep = 1;
                if (opts.TryGetValue("--keep-backups", out var number) &&
                    !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out keep))
                    throw new ArgumentException("Use a nonnegative count for --keep-backups.");
                string? trim = opts.GetValueOrDefault("--trim");
                string? html = opts.GetValueOrDefault("--html");
                bool json = opts.ContainsKey("--json");
                bool view = opts.ContainsKey("--view");
                if ((trim != null ? 1 : 0) + (html != null ? 1 : 0) + (json ? 1 : 0) + (view ? 1 : 0) > 1)
                    throw new ArgumentException("Choose only one of --json, --html, --view and --trim.");
                if (trim != null && !opts.ContainsKey("--library"))
                    throw new ArgumentException("Use the full reviewed command, including the library folder.");

                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var install = LibraryHome.Find(ExecutableHost.BaseDirectory, opts.GetValueOrDefault("--musicbee"), opts.GetValueOrDefault("--musicbee-storage"));
                string? library = opts.GetValueOrDefault("--library");
                string? moods = opts.GetValueOrDefault("--moods");
                string? store = opts.GetValueOrDefault("--store");
                if (library == null && !install.Ambiguous && install.Storage == null)
                {
                    var existing = Program.ResolveMoodsCatalog(moods, null, out string? refusal);
                    if (refusal != null) throw new ArgumentException(refusal);
                    if (existing != null && (moods != null || File.Exists(existing) || File.Exists(
                        Path.Combine(Path.GetDirectoryName(existing)!, Store.StoreLocation.FileName))))
                        library = Path.GetDirectoryName(existing);
                }

                LibraryPaths paths = library == null
                    ? new(install.Ambiguous ? "ambiguous" : "select", "Name the library folder with --data <folder>.",
                        null, null, null, null, null, install.Warnings)
                    : LibraryLocations.Resolve(install, library, moods, store, local);
                if (store == null && paths.Catalog != null)
                {
                    // The store-dir setting names the store for every command, so the backups shown are the ones of that store.
                    var config = TruedatConfig.Load(ExecutableHost.BaseDirectory);
                    if (config.Errors.Count > 0) throw new ArgumentException(config.Errors[0]);
                    if (config.Values.TryGetValue("store-dir", out var storeDir) && !string.IsNullOrWhiteSpace(storeDir))
                    {
                        string dir = Path.GetDirectoryName(paths.Catalog)!;
                        bool own = paths.State == "ready" && LibraryLocations.IsIn(dir, paths.DataFolder!);
                        paths = paths with { Store = Path.Combine(Path.GetFullPath(storeDir), own ? paths.Id! : Store.StoreLocation.LibraryId(dir), Store.StoreLocation.FileName) };
                    }
                }
                System.Diagnostics.Trace.TraceInformation("Data preview: installation {0}, library {1}, state {2}.",
                    install.Source, library, paths.State);
                var warnings = paths.Warnings.ToList();
                var files = new List<DataItem>();
                BackupPlan? plan = null;
                string? command = null;
                if (paths.DataFolder != null && paths.Catalog != null && paths.Store != null)
                {
                    CollectData(paths, files, warnings);
                    if (paths.State == "copying")
                        warnings.Add("Backup cleanup is disabled until the move has been resolved.");
                    try
                    {
                        plan = DataBackups.Inspect(paths.Catalog, paths.Store, keep);
                        var backupPaths = plan.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (warnings.Count == 0 && plan.Files.Any(f => f.Eligible))
                        {
                            try { command = MakeCommand(opts, library!, plan); }
                            catch (InvalidDataException ex) { warnings.Add(ex.Message); }
                        }
                        files.RemoveAll(item => backupPaths.Contains(item.Path));
                        foreach (var f in plan.Files)
                        {
                            files.Add(new(f.Path, f.Kind == "store" ? "Store backup" : "Catalog backup",
                                f.Bytes, f.LastWriteUtc, f.Eligible && command != null,
                                f.Eligible && command == null ? "Review location warnings first." : f.Reason));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        warnings.Add("Cannot verify backups. " + ex.Message);
                        command = null;
                    }
                }

                if (trim != null)
                {
                    if (command == null || plan == null || !string.Equals(trim, plan.Token, StringComparison.Ordinal))
                        throw new ArgumentException("No matching cleanup plan. Review a fresh --data report before trimming backups.");
                    int removed = DataBackups.Trim(plan);
                    Console.WriteLine($"Removed {removed} reviewed automatic backup(s).");
                    return 0;
                }

                var report = new DataReport(library, paths.DataFolder, paths.ProposedFolder, paths.Catalog,
                    paths.Store, paths.Id, paths.State, paths.Reason, install, warnings,
                    files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray(), keep, command);
                if (view)
                {
                    var path = Path.Combine(Path.GetTempPath(), $"TrueDat-data-{Guid.NewGuid():N}.html");
                    SaveReport(report, path);
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
                    catch (System.ComponentModel.Win32Exception ex) { Console.Error.WriteLine("Could not open the browser. " + ex.Message); }
                }
                else if (html != null) SaveReport(report, html);
                else if (json) Console.WriteLine(JsonSerializer.Serialize(report, Json));
                else Print(report);
                return paths.State is "ambiguous" or "unavailable" or "disconnected" or "select" ? Failure.RefusedExit : 0;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                or InvalidDataException or InvalidOperationException or NotSupportedException)
            {
                Console.Error.WriteLine($"TrueDat data: {ex.Message}");
                if (DiskFull.Is(ex)) return DiskFull.Exit;
                return ex is IOException or UnauthorizedAccessException ? Failure.ExitFor(Failure.Kind.CannotWrite) : Failure.RefusedExit;
            }
        }

        private static Dictionary<string, string> Parse(string[] args)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                string key = args[i].ToLowerInvariant();
                bool positional = i == 1 && !key.StartsWith('-');
                if (positional) key = "--library";
                string value = "";
                if (key is not ("--json" or "--view"))
                {
                    if (key is not ("--keep-backups" or "--trim" or "--html" or "--library" or "--moods"
                        or "--store" or "--musicbee" or "--musicbee-storage"))
                        throw new ArgumentException($"Unknown data option '{key}'. See truedat --data --help.");
                    if (!positional) i++;
                    if (i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"Missing value for {key}.");
                    value = args[i];
                    if (key is not ("--keep-backups" or "--trim"))
                        value = InstallationLocations.Normalize(Path.GetFullPath(value));
                    if (key == "--moods" && Directory.Exists(value))
                        value = Path.Combine(value, Program.MoodsFileName);
                    if ((key == "--moods" && !value.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ||
                        (key == "--store" && !value.EndsWith(".db", StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException($"Expected a catalog (.json) or database (.db) for {key}.");
                }
                if (!result.TryAdd(key, value)) throw new ArgumentException($"Repeated option: {key}.");
            }
            return result;
        }

        private static void CollectData(LibraryPaths paths, List<DataItem> files, List<string> warnings)
        {
            string catalog = paths.Catalog!, store = paths.Store!;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string path, string kind)
            {
                if (!seen.Add(path)) return;
                var info = new FileInfo(path);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    warnings.Add("Linked file skipped: " + path);
                    return;
                }
                files.Add(new(path, kind, info.Length, info.LastWriteTimeUtc, false, "Outside automatic backup cleanup."));
            }
            try
            {
                foreach (var f in ResetCommand.Collect(ResetCommand.Verb.Reset, catalog, store, null))
                {
                    string name = Path.GetFileName(f.Path);
                    string kind = StringComparer.OrdinalIgnoreCase.Equals(f.Path, catalog) ? "Catalog"
                        : StringComparer.OrdinalIgnoreCase.Equals(f.Path, store) ? "Store"
                        : ResetCommand.IsOperatorFile(name) ? "Library decisions"
                        : name.Contains(".damaged.", StringComparison.OrdinalIgnoreCase) ? "Recovery copy"
                        : name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ? "Log" : "Supporting data";
                    Add(f.Path, kind);
                }
                string dir = Path.GetDirectoryName(catalog)!;
                if (Directory.Exists(dir))
                    foreach (string p in Directory.EnumerateFiles(dir, "mbxmoods-*.zip"))
                        if (ResetCommand.Keeps(ResetCommand.Verb.Reset, Path.GetFileName(p))) Add(p, "Recovery archive");
                if (paths.State == "ready")
                {
                    Add(Path.Combine(paths.DataFolder!, "library.json"), "Library identity");
                    var matches = Path.Combine(paths.DataFolder!, "waxmatter.db");
                    if (File.Exists(matches)) Add(matches, "Library matches");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                warnings.Add("Incomplete file listing. " + ex.Message);
            }
        }

        private static string MakeCommand(Dictionary<string, string> opts, string library, BackupPlan plan)
        {
            static string Quote(string value)
            {
                if (value.Any(c => char.IsControl(c) || c is '\u2018' or '\u2019' or '\u201a' or '\u201b'))
                    throw new InvalidDataException("A path contains a character unsafe to copy into PowerShell.");
                return "'" + value.Replace("'", "''") + "'";
            }
            var line = new StringBuilder("& ").Append(Quote(ExecutableHost.CurrentExecutablePath))
                .Append(" --data --library ").Append(Quote(library));
            foreach (string name in new[] { "--musicbee", "--musicbee-storage", "--moods", "--store" })
                if (opts.TryGetValue(name, out var value)) line.Append(' ').Append(name).Append(' ').Append(Quote(value));
            return line.Append(" --keep-backups ").Append(plan.Keep).Append(" --trim ").Append(plan.Token).ToString();
        }

        private static void SaveReport(DataReport report, string html)
        {
            if (!html.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a new .html file for the report.");
            foreach (string? dir in new[] { report.Library, report.DataFolder, report.ProposedFolder,
                Path.GetDirectoryName(report.Store ?? ""), Path.GetDirectoryName(report.Catalog ?? "") })
            {
                if (dir != null && html.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a report path outside the library and its data folders.");
            }
            for (var parent = Directory.GetParent(html); parent != null; parent = parent.Parent)
                if ((File.GetAttributes(parent.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Choose an output folder without directory links.");
            var text = DataViewer.Render(report);
            using (var output = new FileStream(html, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(output, new UTF8Encoding(false))) writer.Write(text);
            Console.WriteLine("Open the local report in your browser: " + html);
        }

        private static void Print(DataReport report)
        {
            Console.WriteLine("TrueDat library data | " + (report.Library ?? "No library selected"));
            Console.WriteLine($"{report.State}: {report.Reason}");
            Console.WriteLine($"Installation: {report.Install.Source}   Storage: {report.Install.Storage ?? "unknown"}");
            if (report.Install.Fpcalc != null) Console.WriteLine("fpcalc override: " + report.Install.Fpcalc);
            foreach (var library in report.Install.Libraries) Console.WriteLine("Listed library: " + library);
            if (report.Catalog != null) Console.WriteLine("Catalog: " + report.Catalog);
            if (report.Store != null) Console.WriteLine("Store: " + report.Store);
            if (report.ProposedFolder != null) Console.WriteLine("Proposed: " + report.ProposedFolder);
            foreach (var w in report.Warnings) Console.WriteLine("Warning: " + w);
            foreach (var item in report.Files)
                Console.WriteLine($"{(item.Eligible ? "Trim" : "Keep")} {item.Bytes,14:N0}  {item.Path}  {item.Reason}");
            Console.WriteLine($"{report.Files.Count} files, {report.TotalBytes:N0} bytes. Eligible to trim: {report.ReclaimableBytes:N0} bytes.");
            if (report.TrimCommand != null)
                Console.WriteLine("To permanently remove only the indicated backups, run in PowerShell:\n" + report.TrimCommand);
            Console.WriteLine("Add --view to open the browser report, --html <new-file.html> to save it, or --json for machine-readable output.");
        }
    }
}
