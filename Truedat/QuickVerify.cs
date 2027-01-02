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
        internal const string ReportName = "mbxmoods-verify-quick.csv";
        internal const string Matched = "matched", Updated = "updated", Missing = "missing",
            Unavailable = "unavailable", Unknown = "unknown", Error = "error", Conflict = "conflict";
        static readonly string[] Order = { Matched, Updated, Missing, Unavailable, Unknown, Error,
            ReviewDecision.Removed, ReviewDecision.Corrupt, Conflict };
        readonly Dictionary<string, string> roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> details = new Dictionary<string, string>(StringComparer.Ordinal);

        static bool FileError(Exception ex) => ex is IOException || ex is UnauthorizedAccessException ||
            ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException;

        bool Offline(string root, string path, bool refresh = false)
        {
            if (refresh || !roots.TryGetValue(root, out var reason))
                roots[root] = reason = Program.ProbeRootReachable(root, out var error) ? "" : error;
            if (reason.Length == 0) return false;
            details[path] = reason;
            return true;
        }

        /// <summary>Why the last check of a path could not read it or reach it, or null.</summary>
        internal string? DetailOf(string path) => details.TryGetValue(path, out var why) ? why : null;

        internal string Check(string path, DateTime modified, long size)
        {
            string root = "";
            try
            {
                root = Program.ReachabilityRoot(path);
                if (root.Length == 0) return Unknown;
                if (Offline(root, path)) return Unavailable;
                var file = new FileInfo(Program.PathForFileIO(path));
                long length = file.Length; // Exists would hide permissions and I/O errors.
                bool knownTime = modified.Year > 1601;
                if (size > 0 && size != length) return Updated;
                if (knownTime && Program.TruncateToSeconds(modified) != Program.TruncateToSeconds(file.LastWriteTimeUtc))
                    return Updated;
                return knownTime && size > 0 ? Matched : Unknown;
            }
            catch (Exception ex) when (FileError(ex))
            {
                // A share can disappear during a pass. Only a failed root probe means offline.
                if (root.Length > 0 && Offline(root, path, refresh: true)) return Unavailable;
                if (ex is FileNotFoundException || ex is DirectoryNotFoundException) return Missing;
                details[path] = ex.Message;
                return Error;
            }
        }

        internal static void Summary(IEnumerable<string> states)
        {
            var counts = states.ToLookup(s => s);
            foreach (string state in Order)
                if (counts.Contains(state)) Console.WriteLine($"  {state}: {counts[state].Count()}");
        }

        // A recorded size is useful even without a valid audio fingerprint. Never create
        // a partial fingerprint to supply it to the ranking or feature comparison code.
        internal static long RecordedSize(JsonElement row)
            => row.TryGetProperty("fingerprint.v1", out var fp) && fp.ValueKind == JsonValueKind.Object &&
               fp.TryGetProperty("fileSize", out var length) && length.ValueKind == JsonValueKind.Number &&
               length.TryGetInt64(out var bytes) ? bytes : 0;

        internal Dictionary<string, string> ReadCatalog(string catalog, HashSet<string>? requested = null)
        {
            var files = File.Exists(catalog) ? new List<KeyValuePair<int, string>> {
                new KeyValuePair<int, string>(1, catalog) } : Program.EnumerateCatalogParts(catalog);
            if (files.Count == 0) throw new FileNotFoundException("Catalog not found: " + catalog);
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
                    if (row.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid track in " + part.Value);
                    string path = PathHelper.NormalizeSeparators(name);
                    Program.TryRecordedTime(row, out var stamp);
                    current[path] = requested == null || requested.Contains(path) ? Check(path, stamp, RecordedSize(row)) : Unknown;
                }, fields, onTracksStart: current.Clear)) throw new InvalidDataException("Missing tracks in " + part.Value);
                if (Count("trackCount") is long n && n != current.Count)
                    throw new InvalidDataException("Wrong track count in " + part.Value);
                if (Count("totalTrackCount") is long declared)
                {
                    if (total.HasValue && total != declared) throw new InvalidDataException("Conflicting catalog totals.");
                    total = declared;
                }
                foreach (var pair in current) states[pair.Key] = pair.Value;

                long? Count(string key) => fields.ContainsKey(key)
                    ? Program.RootCount(fields, key) ?? throw new InvalidDataException("Invalid " + key + " in " + part.Value)
                    : (long?)null;
            }
            if (total.HasValue && total.Value != states.Count) throw new InvalidDataException("Incomplete catalog.");
            return states;
        }

        /// <summary>The same states for a library that has its store and no catalog files.</summary>
        Dictionary<string, string> ReadStore(string store)
        {
            var states = new Dictionary<string, string>(PathComparer.Instance);
            foreach (var kv in StoreCatalog.FromStore(store))
                states[PathHelper.NormalizeSeparators(kv.Key)] = Check(kv.Key, kv.Value.LastModified, kv.Value.FingerprintV1?.FileSize ?? 0);
            return states;
        }

        internal static int Run(string catalog, bool audit)
        {
            var check = new QuickVerify();
            Dictionary<string, string> states;
            try { states = StoreCatalog.For(catalog) is string store ? check.ReadStore(store) : check.ReadCatalog(catalog); }
            catch (Store.StoreException ex) { Console.Error.WriteLine("Error: " + ex.Message); return ex.ExitCode; }
            catch (Exception ex) when (FileError(ex) || ex is InvalidDataException || ex is JsonException || ex is FormatException)
            {
                return Program.ReportCatalogNotRead(catalog, ex);
            }

            string dir = Path.GetDirectoryName(catalog)!;
            // A list that cannot be read changes no row: the check reports the files as it finds them and says so.
            string listPath = Program.ReviewLedgerOf(catalog, forWrite: false);
            var ledger = ReviewLedger.Load(listPath, out var error);
            foreach (var path in ledger.Conflicts)
            {
                if (!states.TryGetValue(path, out var status) || status == Unavailable || status == Error) continue;
                states[path] = Conflict;
                check.details[path] = $"Conflicting review decisions ({status}). See --list-review.";
            }
            foreach (var d in ledger.Decisions)
            {
                if ((!d.AboutFile && d.Action != ReviewDecision.Retry) || !states.TryGetValue(d.Path, out var status)
                    || status == Unavailable || status == Error) continue;
                if (d.Action == ReviewDecision.Removed && status == Missing)
                    states[d.Path] = ReviewDecision.Removed;
                else if (status != Missing)
                    states[d.Path] = d.Action != ReviewDecision.Corrupt || d.Change(readBytes: false) != null
                        ? Updated : ReviewDecision.Corrupt;
                else continue;
                check.details[d.Path] = $"Review decision {d.Action} {d.DecidedUtc:o}";
            }
            string report = Path.Combine(dir, ReportName);
            string tmp = report + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var console = Console.Out;
            try
            {
                string? logPath = audit ? Path.Combine(dir, "truedat.log") : null;
                using var log = logPath != null ? new TeeWriter(console, logPath) : null;
                if (log != null) { Console.SetOut(log); Program._tee = log; }
                Console.WriteLine("Moods file: " + catalog);
                Console.WriteLine($"Quick verify (size and modification time only): {states.Count} entries");
                if (error != null) Console.WriteLine(Program.ReviewDecisionsNotApplied(listPath, error));
                Summary(states.Values);
                using (var writer = new StreamWriter(tmp, false, Encoding.UTF8))
                {
                    writer.WriteLine("status,path,detail");
                    foreach (var pair in states.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        check.details.TryGetValue(pair.Key, out var reason);
                        writer.WriteLine(pair.Value.ToUpperInvariant() + "," + Program.CsvEscape(pair.Key) + "," +
                            Program.CsvEscape(reason ?? ""));
                    }
                }
                Program.AtomicReplace(tmp, report);
                Console.WriteLine("Report: " + report);
                if (logPath != null) Console.WriteLine("Log:    " + logPath);
            }
            catch (Exception ex) when (FileError(ex))
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch (Exception cleanup) when (FileError(cleanup))
                    { Console.Error.WriteLine("Could not remove temporary report: " + cleanup.Message); }
                var kind = Failure.KindOf(ex) ?? Failure.Kind.CannotWrite;
                Failure.Report(kind, "Could not write quick verification output in " + dir + ". " + ex.Message);
                return Failure.ExitFor(kind);
            }
            finally { Program._tee = null; Console.SetOut(console); }

            if (states.ContainsValue(Unavailable))
            {
                Failure.Report(Failure.Kind.SourceUnreachable, "A library root did not respond. Reconnect it and run --verify --quick again.");
                return Failure.ExitFor(Failure.Kind.SourceUnreachable);
            }
            return states.Values.Any(s => s != Matched && s != ReviewDecision.Removed && s != ReviewDecision.Corrupt)
                ? Program.VerifyFoundExit : 0;
        }
    }
}
