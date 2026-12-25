using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Truedat
{
    // A decision applies to one file version, or to one absence. Keep its evidence
    // and outcome in the same atomic write as the review records it controls.
    internal sealed class ReviewDecision
    {
        public string Path { get; set; } = "";
        public string Action { get; set; } = "";
        public DateTime DecidedUtc { get; set; }
        public string? PreviousState { get; set; }
        public string? PreviousReason { get; set; }
        public string? RecordedReason { get; set; }
        public long? Size { get; set; }
        public DateTime? ModifiedUtc { get; set; }
        public string? Sha256 { get; set; }
        public string? Outcome { get; set; }
        public DateTime? EndedUtc { get; set; }

        // Members this build has no name for, written back as they were read.
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }

        internal const string Corrupt = "corrupt", Removed = "removed", Ignore = "ignore", Undone = "undo";

        // The two decisions that speak for one version of a file, or for its absence. Only these are checked
        // against the disk and reported by name.
        internal bool AboutFile => Action == Corrupt || Action == Removed;

        // False for a word another build wrote. Such a decision is kept as it is: its record stays on ignore,
        // nothing on disk ends it, and only an undo or an analysis of the file closes it.
        internal bool Known => AboutFile || Action == Ignore || Action == Undone;

        internal ReviewDecision Copy() => (ReviewDecision)MemberwiseClone();

        internal void Capture()
        {
            var file = new FileInfo(Program.PathForFileIO(Path));
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            Size = stream.Length;
            ModifiedUtc = file.LastWriteTimeUtc;
            using var sha = SHA256.Create();
            Sha256 = CatalogArchive.Hex(sha.ComputeHash(stream));
        }

        // Null means no positive evidence of a change. Never infer a return from
        // a missing volume, access failure, or a transient I/O error.
        internal string? Change(bool readBytes, bool requireReadable = false)
        {
            if (!AboutFile) return null;
            try
            {
                var file = new FileInfo(Program.PathForFileIO(Path));
                long length = file.Length;
                if (Action == Removed) return "returned";
                if (length != Size || file.LastWriteTimeUtc != ModifiedUtc) return "changed";
                if (readBytes)
                {
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var sha = SHA256.Create();
                    if (!string.Equals(CatalogArchive.Hex(sha.ComputeHash(stream)), Sha256, StringComparison.OrdinalIgnoreCase)) return "changed";
                }
            }
            catch (Exception ex) when (!requireReadable && (ex is IOException || ex is UnauthorizedAccessException))
            {
                if (!(ex is FileNotFoundException || ex is DirectoryNotFoundException))
                    Console.Error.WriteLine($"Review: cannot check {Path}: {ex.Message}");
            }
            return null;
        }
    }

    internal sealed partial class ReviewLedger
    {
        readonly List<ReviewDecision> _history = new List<ReviewDecision>();
        readonly Dictionary<string, ReviewDecision> _active = new Dictionary<string, ReviewDecision>(PathComparer.Instance);
        static readonly JsonSerializerOptions DecisionJson = new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        internal bool HasHistory => _history.Count != 0;
        internal IEnumerable<ReviewDecision> Decisions => _active.Values;
        internal ReviewDecision? Decision(string path) => _active.TryGetValue(path, out var d) ? d : null;

        void ReadHistory(JsonNode? node)
        {
            if (node == null) return;
            int n = 0;
            foreach (var item in node.AsArray())
            {
                n++;
                var d = item?.Deserialize<ReviewDecision>(DecisionJson);
                if (d == null || string.IsNullOrWhiteSpace(d.Path))
                    throw new InvalidDataException($"decision {n} names no file");
                string? wrong = Incomplete(d);
                if (wrong != null) throw new InvalidDataException($"decision {n}, for {d.Path}, {wrong}");
                if (d.Outcome == null)
                {
                    bool held = Find(d.Path)?.State == ReviewState.Ignore;
                    bool other = _active.TryGetValue(d.Path, out var first);
                    if (d.Known && !held)
                        throw new InvalidDataException($"decision {n}, for {d.Path}, is active and its record is not on ignore");
                    if (d.Known && other && first!.Known)
                        throw new InvalidDataException($"decision {n} is a second active decision for {d.Path}");
                    if (held && (!other || d.Known)) _active[d.Path] = d;
                }
                _history.Add(d);
            }
        }

        // What a decision lacks, or null. A word this build does not know is held to nothing but its path.
        static string? Incomplete(ReviewDecision d)
        {
            if (!d.Known) return null;
            if (d.DecidedUtc == default) return "has no time";
            if (d.Action == ReviewDecision.Undone && d.Outcome == null) return "is an undo with no outcome";
            if ((d.Outcome == null) != (d.EndedUtc == null)) return "has an outcome or its time, and not both";
            if (d.Action == ReviewDecision.Corrupt && (d.Size == null || d.Size < 0 || d.ModifiedUtc == null || !IsFileHash(d.Sha256)))
                return "lacks the size, time or hash of the file it was made for";
            return null;
        }

        static bool IsFileHash(string? text) => text != null && text.Length == 64 && text.All(Uri.IsHexDigit);

        // A shard may still have an active copy of a decision already undone or
        // reconsidered elsewhere. The ended copy wins in either merge order.
        void CopyHistory(ReviewLedger source)
        {
            if (!source.HasHistory) return;
            var byPath = _history.Concat(source._history).ToLookup(d => d.Path, PathComparer.Instance);
            _history.Clear();
            _active.Clear();
            foreach (var path in byPath)
            {
                var events = path.GroupBy(d => (d.DecidedUtc, d.Action))
                    .Select(g => g.OrderByDescending(d => d.EndedUtc).First().Copy())
                    .OrderBy(d => d.DecidedUtc).ToList();
                var last = events.Last();
                foreach (var d in events)
                {
                    if (d.Outcome == null && d != last && d.Known)
                    {
                        d.Outcome = "superseded";
                        d.EndedUtc = last.DecidedUtc;
                    }
                    _history.Add(d);
                }
                if (last.Outcome == null) _active.Add(last.Path, last);
                else if (Find(last.Path)?.State == ReviewState.Ignore) _byPath.Remove(last.Path);
            }
            _history.Sort((a, b) => a.DecidedUtc.CompareTo(b.DecidedUtc));
        }

        internal void PrintHistory()
        {
            if (!HasHistory) return;
            Console.WriteLine("\n--- Decision history (UTC) ---");
            foreach (var d in _history)
            {
                string end = d.Outcome != null ? $"{d.Outcome} {d.EndedUtc:o}".TrimEnd() : "active";
                Console.WriteLine($"  {d.DecidedUtc:o}  {d.Action}  {d.Path}  [{end}]");
                if (!string.IsNullOrEmpty(d.RecordedReason)) Console.WriteLine($"    Original finding: {d.RecordedReason}");
            }
            if (_active.Count > 0) Console.WriteLine("  Undo an active decision with --review-unignore \"<path>\".");
        }

        void CloseDecision(string path, string outcome)
        {
            if (!_active.TryGetValue(path, out var d)) return;
            d.Outcome = outcome;
            d.EndedUtc = DateTime.UtcNow;
            _active.Remove(path);
        }

        // A replacement gets a new attempt, not the old failure's retry count.
        internal bool Reconsider(string path)
        {
            var d = Decision(path);
            return Reconsider(path, d, d?.Change(readBytes: true));
        }

        internal bool Reconsider(string path, ReviewDecision? observed, string? why)
        {
            if (why == null || observed == null || Decision(path) != observed) return false;
            CloseDecision(path, why);
            _byPath.Remove(path);
            Console.WriteLine($"  Review: {why}, reconsidering {path}");
            return true;
        }

        internal bool Undo(string path)
        {
            var rec = Find(path);
            if (rec == null) throw new InvalidDataException("No review record for " + path);
            var d = Decision(path);
            if (d == null)
            {
                if (rec.State == ReviewState.Review) return false;
                // Pre-history ignores and automatic conclusions keep the old undo behavior.
                var now = DateTime.UtcNow;
                _history.Add(new ReviewDecision { Path = rec.Path, Action = ReviewDecision.Undone,
                    PreviousState = StateName(rec.State), PreviousReason = rec.StateReason, RecordedReason = rec.Reason,
                    DecidedUtc = now, EndedUtc = now, Outcome = "restored to review" });
                return SetState(path, ReviewState.Review);
            }
            CloseDecision(path, "undone");
            if (d.PreviousState != null)
            {
                rec.State = ParseState(d.PreviousState);
                rec.StateReason = d.PreviousReason;
            }
            else if (d.Action == ReviewDecision.Removed) _byPath.Remove(path);
            else SetState(path, ReviewState.Review);
            return true;
        }

        internal bool Decide(string path, string action, Dictionary<string, string>? states)
        {
            var rec = Find(path);
            var prior = Decision(path);
            if (action == ReviewDecision.Removed)
            {
                if (states == null || !states.TryGetValue(path, out var status))
                    throw new InvalidDataException("Not in the catalog: " + path);
                if (status == QuickVerify.Unavailable)
                    throw new InvalidDataException("The drive or share does not answer: " + path);
                if (status == QuickVerify.Error)
                    throw new InvalidDataException("Could not check " + path);
                if (status != QuickVerify.Missing)
                    throw new InvalidDataException("The file is still there: " + path);
            }
            else if (rec == null || (action == ReviewDecision.Corrupt && rec.Disposition != ReviewDisposition.Failed))
                throw new InvalidDataException("No matching review record for " + path);

            if (prior != null)
            {
                if (prior.Action == action && prior.Change(readBytes: true, requireReadable: action == ReviewDecision.Corrupt) == null)
                    return false;
                throw new InvalidDataException("Review decision already active. Undo or rescan before deciding " + path);
            }
            if (rec?.State == ReviewState.Ignore)
            {
                if (action == ReviewDecision.Ignore) return false;
                throw new InvalidDataException("Undo the existing ignore before deciding " + path);
            }
            var now = DateTime.UtcNow;
            var d = new ReviewDecision { Path = rec?.Path ?? path, Action = action, DecidedUtc = now,
                PreviousState = rec == null ? null : StateName(rec.State), PreviousReason = rec?.StateReason,
                RecordedReason = rec?.Reason };
            if (action == ReviewDecision.Corrupt) d.Capture();
            if (rec == null)
            {
                rec = new ReviewRecord { Path = path, Disposition = ReviewDisposition.Skipped,
                    Reason = "Intentionally removed", FirstSeenUtc = now, LastSeenUtc = now, Attempts = 0 };
                _byPath.Add(path, rec);
            }
            SetState(rec.Path, ReviewState.Ignore);
            _history.Add(d);
            _active.Add(d.Path, d);
            return true;
        }
    }
}
