using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Diffycat;

internal record Batch(IEnumerable<string> Lines, string[] Errors);

internal static class Inventory
{
    private const string Version = "0.1.0";

    private static bool ReadError(Exception ex) => ex is IOException or UnauthorizedAccessException;
    private static string Reason(Exception ex) => ex is UnauthorizedAccessException ? "accessDenied" : "readError";

    // Inspect ancestors from the volume down so a link is never traversed to inspect its target.
    private static bool HasLink(DirectoryInfo? directory) => directory != null &&
        (HasLink(directory.Parent) || File.GetAttributes(directory.FullName).HasFlag(FileAttributes.ReparsePoint));

    // On Windows, unlike Directory.CreateDirectory, this fails atomically if the directory exists.
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    // Compare the locations Windows opened as well as the supplied names (mapped drives and short names).
    private static string ResolvedDirectory(string path)
    {
        using var handle = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000 /* directory */, IntPtr.Zero);
        var resolved = new StringBuilder(32768);
        uint length = handle.IsInvalid ? 0 : GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        if (length == 0 || length >= resolved.Capacity)
            throw new InvalidDataException("Could not verify the output is outside the source.");
        return resolved.ToString();
    }

    public static void Reserve(string root, string output)
    {
        static string Prefix(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        root = Format.OrdinaryPath(root);
        output = Format.OrdinaryPath(output);
        string a = Prefix(root), b = Prefix(output);
        var parent = Directory.GetParent(output);
        if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)
            || parent == null || HasLink(parent) || Path.Exists(output))
            throw new InvalidDataException("Use a fresh, disjoint output folder under an existing ordinary directory.");
        bool accessible;
        try { accessible = !HasLink(new DirectoryInfo(root)); }
        catch (Exception ex) when (ReadError(ex)) { accessible = false; }
        if (accessible && Prefix(ResolvedDirectory(parent.FullName)).StartsWith(Prefix(ResolvedDirectory(root)),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The output directory resolves inside the music library.");
        if (!CreateDirectory(output, IntPtr.Zero))
            throw new InvalidDataException("Use a fresh, disjoint output folder under an existing ordinary directory.");
    }

    // Machine labels can come from the command line. Never treat one as a path.
    internal static string FileName(string machine)
    {
        string stem = machine.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(machine) || machine.Length > 250 || machine != machine.Trim() ||
            machine.EndsWith('.') || machine.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            machine.Contains('\\') || machine.Contains(':') ||
            stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3])))
            throw new UsageError("Choose a --machine name that is valid as a Windows filename.");
        return machine + ".json";
    }

    public static void Run(string id, string root, string exe, string? output, string machine, string? label)
    {
        var name = FileName(machine);
        if (output == null)
        {
            var home = Environment.GetEnvironmentVariable("USERPROFILE") ??
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.IsPathFullyQualified(home)) throw new UsageError("Choose a new output folder with --out.");
            output = Commands.Fresh(home, "diffycat-" + machine);
        }
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        exe = Path.GetFullPath(exe);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(label ?? id))
            throw new InvalidDataException("Supply a stable library ID and nonempty labels.");
        var saved = Path.Combine(output, name);
        Console.WriteLine($"DIFFYCAT  {id}  |  Reading {root}");
        Console.WriteLine($"Inventory destination: {saved}");
        using var tool = File.OpenRead(exe);
        string build = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(tool)).ToLowerInvariant();
        Reserve(root, output);
        var inventory = Capture(id, root, build, paths => RunTruedat(exe, paths, output), File.GetAttributes, machine, label);
        Console.WriteLine("Saving inventory...");
        Format.Write(saved, inventory);
        var counts = inventory.Rows.GroupBy(r => r.State).Select(g => $"{g.Count()} {g.Key}");
        Console.WriteLine($"{inventory.Rows.Length} files observed. {string.Join(", ", counts)}".TrimEnd());
        var unknown = inventory.Rows.Where(r => r.State == "unknown").GroupBy(r => r.Reason)
            .Select(g => $"{g.Count()} {g.Key}").ToArray();
        if (unknown.Length > 0) Console.WriteLine($"Unverified files: {string.Join(", ", unknown)}");
        if (inventory.Library.Coverage != "complete" || unknown.Length > 0)
            Console.WriteLine($"Warning: coverage {inventory.Library.Coverage}, {inventory.Library.Issues.Length} folder issues. " +
                "You can compare verified audio, but missing matches are inconclusive.");
        Console.WriteLine($"Saved inventory: {saved}");
        Console.WriteLine($"Next: Copy only {name} to the review computer. Drop two or more inventories on diffycat.exe.");
    }

    // Only count complete Truedat status lines. Keep the original bytes for diagnosis.
    // The manifest and error table remain authoritative for verification.
    internal sealed class HashProgress
    {
        private readonly byte[] prefix = new byte[7];
        private int length, completed;
        public int Completed => Volatile.Read(ref completed);

        public async Task CopyLog(Stream source, Stream log)
        {
            var buffer = new byte[8192];
            int read;
            while ((read = await source.ReadAsync(buffer)) != 0)
            {
                await log.WriteAsync(buffer.AsMemory(0, read));
                CountLines(buffer.AsSpan(0, read));
            }
        }

        private void CountLines(ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
            {
                if (b == '\n')
                {
                    var line = prefix.AsSpan(0, length);
                    if (line.StartsWith("[OK] "u8) || line.StartsWith("[SKIP] "u8) || line.StartsWith("[FAIL] "u8))
                        Interlocked.Increment(ref completed);
                    length = 0;
                }
                else if (length < prefix.Length) prefix[length++] = b;
            }
        }
    }

    private static Batch RunTruedat(string exe, string[] paths, string output)
    {
        string list = Path.Combine(output, "files.txt");
        string hashes = Path.Combine(output, "streams.ndjson");
        string errors = Path.Combine(output, "mbxhub-hash-only-errors.csv");
        File.WriteAllLines(list, paths);
        var options = new ProcessStartInfo(exe)
        {
            WorkingDirectory = output, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--hash-only", "--level", "stream", "--file-list", list, "--output", hashes }
        };
        Console.WriteLine($"Hashing {paths.Length} audio files with Truedat...");
        var elapsed = Stopwatch.StartNew();
        var progress = new HashProgress();
        using var stdout = File.Create(Path.Combine(output, "stdout.log"));
        using var stderr = new FileStream(Path.Combine(output, "stderr.log"), FileMode.Create, FileAccess.Write, FileShare.Read);
        using var process = Process.Start(options) ?? throw new IOException("Could not start Truedat.");
        var capture = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(stdout),
            progress.CopyLog(process.StandardError.BaseStream, stderr), process.WaitForExitAsync());
        while (!capture.Wait(TimeSpan.FromSeconds(3)))
        {
            int done = progress.Completed;
            Console.WriteLine($"Hashing  {done}/{paths.Length} processed  ({100L * done / paths.Length}%)  " +
                $"{elapsed.Elapsed:hh\\:mm\\:ss} elapsed");
        }
        if (!HashRunUsable(process.ExitCode) || !File.Exists(hashes))
            throw new InvalidDataException($"Truedat did not return a stream manifest (exit {process.ExitCode}).");
        if (process.ExitCode != 0) Console.Error.WriteLine("WARN Truedat reported failures. Checking each requested file.");
        Console.WriteLine($"Checking Truedat results for {paths.Length} files...");
        return new(File.ReadLines(hashes), ReadErrors(errors));
    }

    // Truedat's hash pass ends with 0 when every file hashed and 6 when some did not; a build before the exit codes were
    // sorted out gave 1 for that. The manifest holds the files that did hash either way, and each one is checked
    // against its file afterwards. Any other code is a run that did not do the work.
    internal static bool HashRunUsable(int exitCode) => exitCode is 0 or 1 or 6;

    internal static string[] ReadErrors(string path)
    {
        if (!File.Exists(path)) return [];
        using var reader = File.OpenText(path);
        if (reader.ReadLine() != "path\terror") throw new InvalidDataException("Invalid Truedat error table header.");
        var failed = new List<string>();
        while (reader.ReadLine() is string line)
        {
            var columns = line.Split('\t', 2);
            if (columns.Length != 2 || columns.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("Invalid Truedat error table row.");
            failed.Add(columns[0]);
        }
        return failed.ToArray();
    }

    public static Snapshot Capture(string id, string root, string build, Func<string[], Batch> hash,
        Func<string, FileAttributes>? stat = null, string? machine = null, string? label = null)
    {
        stat ??= File.GetAttributes;
        var start = DateTime.UtcNow;
        var issues = new List<Issue>();
        var files = new Dictionary<string, Observation>(StringComparer.Ordinal);
        var pending = new Stack<DirectoryInfo>();
        var folder = new DirectoryInfo(root);
        var discovery = Stopwatch.StartNew();
        bool unavailable = false;
        void Issue(string scope, string reason)
        {
            issues.Add(new(scope, reason));
            Log.Debug($"Skipped {scope} ({reason})");
        }
        try
        {
            if (HasLink(folder)) { unavailable = true; Issue(".", "reparsePoint"); }
            else pending.Push(folder);
        }
        catch (Exception ex) when (ReadError(ex)) { unavailable = true; Issue(".", Reason(ex)); }

        while (pending.TryPop(out var current))
        {
            string scope = Path.GetRelativePath(root, current.FullName);
            try
            {
                foreach (var entry in current.EnumerateFileSystemInfos())
                {
                    if (discovery.Elapsed.TotalSeconds >= 3)
                    {
                        Console.WriteLine($"Finding files... {files.Count} found");
                        discovery.Restart();
                    }
                    string full = entry.FullName, path = Path.GetRelativePath(root, full);
                    try
                    {
                        if (stat(full).HasFlag(FileAttributes.ReparsePoint)) { Issue(path, "reparsePoint"); continue; }
                        if (entry is DirectoryInfo child) { pending.Push(child); continue; }

                        var file = (FileInfo)entry;
                        string? reason = null;
                        string state;
                        if (file.Length == 0) state = "zeroLength";
                        else if (Format.IsCompanion(path)) state = "companion";
                        else
                        {
                            state = "unknown";
                            if (!Format.IsAudio(path)) reason = "unsupported";
                            else if (full.Trim() != full) reason = "unsafeListEntry";
                            else reason = "missingResult";
                        }
                        files.Add(full, new(path, state, file.Length, file.LastWriteTimeUtc, Reason: reason));
                    }
                    catch (Exception ex) when (ReadError(ex))
                    {
                        if (entry is DirectoryInfo) Issue(path, Reason(ex));
                        else files.Add(full, new(path, "unknown", null, null, Reason: Reason(ex)));
                    }
                }
            }
            catch (Exception ex) when (ReadError(ex))
            {
                if (scope == "." && files.Count == 0 && pending.Count == 0) unavailable = true;
                Issue(scope, Reason(ex));
            }
        }

        string[] paths = files.Where(kv => kv.Value.Reason == "missingResult").Select(kv => kv.Key).ToArray();
        if (paths.Length != 0) Reconcile(files, paths, hash(paths));
        string coverage = unavailable ? "unavailable" : issues.Count == 0 ? "complete" : "partial";
        var capture = new CaptureInfo("fresh-stream", Version, build, Format.Extensions);
        var library = new Library(id, machine ?? Environment.MachineName, label ?? folder.Name, start, coverage,
            files.Count, issues.OrderBy(i => i.Scope, StringComparer.Ordinal).ToArray(), capture);
        var result = new Snapshot("diffycat.inventory", 1, library, files.Values.OrderBy(r => r.Path, StringComparer.Ordinal).ToArray());
        Format.Validate(result);
        foreach (var row in result.Rows) Log.Debug($"{row.Path} {row.State} {row.Reason ?? row.Source}");
        return result;
    }

    private static void Reconcile(Dictionary<string, Observation> files, string[] candidates, Batch batch)
    {
        var requested = candidates.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failed = batch.Errors.ToHashSet(StringComparer.Ordinal);
        if (!failed.IsSubsetOf(requested)) throw new InvalidDataException("Unrequested file in hash errors.");
        foreach (string path in failed) files[path] = files[path] with { Reason = "hashFailed" };
        foreach (string line in batch.Lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                Format.CheckNames(root);
                string? path = root.GetProperty("path").GetString();
                if (path == null || !requested.Contains(path)) throw new InvalidDataException("Unrequested hash result.");
                if (failed.Contains(path)) continue;
                var row = files[path];
                if (!seen.Add(path))
                {
                    files[path] = new(row.Path, "unknown", row.SizeBytes, row.ModifiedUtc, Reason: "duplicateResult");
                    continue;
                }
                var origin = root.GetProperty("provenance");
                if (origin.GetProperty("tool").GetString() != "truedat-hash" || origin.GetProperty("level").GetString() != "stream")
                    throw new InvalidDataException("Expected a Truedat stream manifest.");
                var identity = root.GetProperty("identity");
                string? sha = identity.TryGetProperty("audioStreamSha256", out var value) ? value.GetString() : null;
                string? source = identity.TryGetProperty("audioStreamSha256Source", out var src) ? src.GetString() : "invariant";
                if (identity.TryGetProperty("fingerprint.v1", out var fp) &&
                    fp.TryGetProperty("audioHead64kMd5Source", out var head) && head.GetString() != source)
                    source = null;
                long size = root.GetProperty("metadata").GetProperty("fileSize").GetInt64();
                files[path] = size != row.SizeBytes ? row with { Reason = "changed" }
                    : !Format.Compatible(path, source, sha) ? row with { Reason = "invalidStreamEvidence" }
                    : row with { State = "verified", Sha256 = sha!.ToLowerInvariant(), Source = source, Reason = null };
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
            {
                throw new InvalidDataException("Malformed stream manifest.", ex);
            }
        }

        foreach (string path in candidates)
        {
            var row = files[path];
            string reason = "changed";
            try
            {
                var file = new FileInfo(path);
                if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    file.Length == row.SizeBytes && file.LastWriteTimeUtc == row.ModifiedUtc) continue;
            }
            catch (Exception ex) when (ReadError(ex)) { reason = Reason(ex); }
            files[path] = new(row.Path, "unknown", row.SizeBytes, row.ModifiedUtc, Reason: reason);
        }
    }
}
