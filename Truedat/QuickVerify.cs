using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    // One instance per pass. Only filesystem metadata is read, never tags or audio.
    internal sealed class QuickVerify
    {
        internal const string Matched = "matched", Updated = "updated", Missing = "missing",
            Unavailable = "unavailable", Unknown = "unknown";
        readonly Dictionary<string, bool> roots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        internal string Check(string path, DateTime modified, long size)
        {
            try
            {
                string root = Program.ReachabilityRoot(path);
                if (root.Length == 0) return Unknown;
                if (!roots.TryGetValue(root, out bool up))
                    roots[root] = up = Program.ProbeRootReachable(root, out _);
                if (!up) return Unavailable;
                var file = new FileInfo(path);
                try
                {
                    long length = file.Length; // Exists would hide permissions and I/O errors.
                    var time = file.LastWriteTimeUtc;
                    bool knownTime = modified.Year > 1601;
                    if (size > 0 && size != length) return Updated;
                    if (knownTime && modified.ToUniversalTime().Ticks / TimeSpan.TicksPerSecond !=
                        time.Ticks / TimeSpan.TicksPerSecond) return Updated;
                    return knownTime && size > 0 ? Matched : Unknown;
                }
                catch (IOException ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
                {
                    // A share can vanish between the first probe and a later file.
                    roots[root] = Program.ProbeRootReachable(root, out _);
                    return roots[root] ? Missing : Unavailable;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                return Unavailable;
            }
        }

        // Stream just the two recorded values. Scan loaders can substitute the current
        // timestamp for an absent one, which would manufacture a match here.
        internal static int Run(string catalog)
        {
            string? tmp = null;
            try
            {
                var files = File.Exists(catalog) ? new List<KeyValuePair<int, string>> {
                    new KeyValuePair<int, string>(1, catalog) } : Program.EnumerateCatalogParts(catalog);
                if (files.Count == 0) throw new FileNotFoundException("Catalog not found: " + catalog);
                var checks = new QuickVerify();
                var states = new Dictionary<string, string>(PathComparer.Instance);
                long? total = null;
                int next = 1;
                foreach (var part in files)
                {
                    if (part.Key != next++) throw new InvalidDataException("Missing catalog part.");
                    using var stream = File.OpenRead(part.Value);
                    var fields = new Dictionary<string, string?>();
                    var current = new Dictionary<string, string>(PathComparer.Instance);
                    if (!Program.StreamCatalog(stream, (name, row) =>
                    {
                        string path = PathHelper.NormalizeSeparators(name);
                        DateTime stamp = default;
                        long bytes = 0;
                        if (row.TryGetProperty("lastModified", out var date) && date.ValueKind == JsonValueKind.String)
                            date.TryGetDateTime(out stamp);
                        if (row.TryGetProperty("fingerprint.v1", out var fp) && fp.ValueKind == JsonValueKind.Object &&
                            fp.TryGetProperty("fileSize", out var length) && length.ValueKind == JsonValueKind.Number)
                            length.TryGetInt64(out bytes);
                        current[path] = checks.Check(path, stamp, bytes);
                    }, fields, onTracksStart: current.Clear)) throw new InvalidDataException("Missing tracks in " + part.Value);
                    if (fields.TryGetValue("totalTrackCount", out var count) && long.TryParse(count, out var n)) total = n;
                    foreach (var pair in current) states[pair.Key] = pair.Value;
                }
                if (total.HasValue && total.Value != states.Count) throw new InvalidDataException("Incomplete catalog.");
                var report = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(catalog))!, "mbxmoods-verify-quick.csv");
                tmp = report + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var writer = new StreamWriter(tmp, false, Encoding.UTF8))
                {
                    writer.WriteLine("status,path");
                    foreach (var pair in states.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                        writer.WriteLine(pair.Value.ToUpperInvariant() + "," + Program.CsvEscape(pair.Key));
                }
                Program.AtomicReplace(tmp, report);
                tmp = null;
                Console.WriteLine($"Quick verify (size and UTC timestamp only): {states.Count} entries");
                foreach (var group in states.Values.GroupBy(s => s)) Console.WriteLine($"  {group.Key}: {group.Count()}");
                Console.WriteLine("Report: " + report);
                if (states.ContainsValue(Unavailable)) return 3;
                return states.Values.Any(s => s != Matched) ? 8 : 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Quick verify failed: " + ex.Message);
                return 1;
            }
            finally
            {
                if (tmp != null) try { File.Delete(tmp); } catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            }
        }

        internal static void SelfTest(Action<bool, string> assert)
        {
            string folder = Path.Combine(SelfTestTemp.Root, "quick-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "test,track.mp3");
            string catalog = Path.Combine(folder, "mbxmoods.json");
            string report = Path.Combine(folder, "mbxmoods-verify-quick.csv");
            var check = new QuickVerify();
            try
            {
                File.WriteAllBytes(path, new byte[] { 1, 2 });
                var stamp = File.GetLastWriteTimeUtc(path);
                assert(check.Check(path, stamp, 2) == Matched, "quick: matching metadata");
                assert(check.Check(path, stamp, 3) == Updated, "quick: size changed");
                assert(check.Check(path, stamp.AddSeconds(-1), 2) == Updated, "quick: timestamp changed");
                assert(check.Check(path, default, 2) == Unknown && check.Check(path, stamp, 0) == Unknown,
                    "quick: missing baseline never certifies a match");
                var track = new Dictionary<string, object> {
                    ["lastModified"] = stamp, ["fingerprint.v1"] = new { fileSize = 2 }
                };
                string json = JsonSerializer.Serialize(new { tracks = new Dictionary<string, object> { [path] = track } });
                File.WriteAllText(catalog, json);
                assert(Run(catalog) == 0 && File.ReadAllLines(report).Last() == "MATCHED," + Program.CsvEscape(path),
                    "quick: XML-free report matches a file and quotes its path");
                File.Delete(path);
                assert(Run(catalog) == 8 && File.ReadAllLines(report).Last().StartsWith("MISSING,") &&
                    File.ReadAllText(catalog) == json && !File.Exists(Path.Combine(folder, "mbxmoods-verify.csv")),
                    "quick: missing file replaces only the quick report and leaves the catalog untouched");
                check.roots[Program.ReachabilityRoot(path)] = false;
                assert(check.Check(path, default, 0) == Unavailable, "quick: disconnected root is not missing");
            }
            finally
            {
                File.Delete(report);
                File.Delete(catalog);
                File.Delete(path);
                Directory.Delete(folder);
            }
        }
    }
}
