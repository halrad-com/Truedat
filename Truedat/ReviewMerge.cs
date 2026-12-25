using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truedat
{
    // A decision or an ending is an event. Its parents are exactly the choices the
    // writer saw for that path. Timestamps describe events, never precedence.
    internal sealed partial class ReviewLedger
    {
        readonly Dictionary<string, ReviewDecision> _events = new Dictionary<string, ReviewDecision>(StringComparer.Ordinal);
        readonly Dictionary<string, ReviewDecision[]> _tips = new Dictionary<string, ReviewDecision[]>(PathComparer.Instance);
        readonly HashSet<string> _conflicts = new HashSet<string>(PathComparer.Instance);

        internal bool HasHistory => _events.Count != 0;
        internal int ConflictCount => _conflicts.Count;
        internal IEnumerable<string> Conflicts => _conflicts;
        internal bool Conflicted(string path) => _conflicts.Contains(path);
        internal IEnumerable<string> ExcludedFromDuplicates =>
            Decisions.Where(d => d.AboutFile || d.Action == ReviewDecision.Retry).Select(d => d.Path).Concat(_conflicts);

        // Keep the public decisions array and its outcome fields for existing readers.
        // Endings have their own identity, including two independent undos of one decision.
        IEnumerable<ReviewDecision> Events(bool endings) => _events.Values.Where(d => d.IsEnd == endings)
            .OrderBy(d => d.Path, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.DecidedUtc).ThenBy(d => d.Id, StringComparer.Ordinal);

        static string Identity(ReviewDecision d)
        {
            var copy = d.Copy();
            copy.Path = PathHelper.NormalizeSeparators(copy.Path).ToUpperInvariant();
            if (!d.IsEnd && (d.Known || d.EndedUtc.HasValue)) { copy.Outcome = null; copy.EndedUtc = null; }
            // Legacy parent links come from coexisting rows. A partial copy may
            // prove fewer links for exactly the same decision.
            if (LegacyChoice(d)) copy.Parents = Array.Empty<string>();
            return JsonSerializer.Serialize(copy, DecisionJson);
        }

        static bool LegacyChoice(ReviewDecision d) =>
            !d.IsEnd && d.Id?.StartsWith("legacy-", StringComparison.Ordinal) == true;

        static string LegacyId(ReviewDecision d)
        {
            using var sha = SHA256.Create();
            return "legacy-" + CatalogArchive.Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(Identity(d))));
        }

        void Import(ReviewDecision d)
        {
            if (string.IsNullOrWhiteSpace(d.Id) || d.Parents == null || d.Parents.Any(string.IsNullOrWhiteSpace)
                || d.Parents.Distinct(StringComparer.Ordinal).Count() != d.Parents.Length)
                throw new InvalidDataException("Invalid review event ID or parents for " + d.Path);
            if (_events.TryGetValue(d.Id, out var old))
            {
                if (old.IsEnd != d.IsEnd || Identity(old) != Identity(d))
                    throw new InvalidDataException($"Review event {d.Id} has inconsistent evidence for {d.Path}. Check the source ledgers.");
                if (LegacyChoice(d))
                    old.Parents = old.Parents.Union(d.Parents).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                return;
            }
            _events.Add(d.Id, d);
        }

        void ReadHistory(JsonNode? decisions, JsonNode? endings)
        {
            var legacy = new List<ReviewDecision>();
            int n = 0;
            void Read(JsonNode? node, bool isEnd)
            {
                if (node == null) return;
                foreach (var item in node.AsArray())
                {
                    n++;
                    var d = item?.Deserialize<ReviewDecision>(DecisionJson);
                    if (d == null || string.IsNullOrWhiteSpace(d.Path))
                        throw new InvalidDataException($"decision {n} names no file");
                    d.IsEnd = isEnd;
                    if (isEnd && (d.Action != ReviewDecision.Undone || d.Parents == null || (d.Parents.Length == 0 && d.Outcome != "restored to review")))
                        throw new InvalidDataException($"Invalid decision ending for {d.Path}");
                    string? wrong = Incomplete(d);
                    if (wrong != null) throw new InvalidDataException($"decision {n}, for {d.Path}, {wrong}");
                    if (d.Id == null && !isEnd)
                    {
                        d.Id = LegacyId(d);
                        legacy.Add(d);
                    }
                    Import(d);
                }
            }
            Read(decisions, false);
            Read(endings, true);

            // A pre-ID writer closes an existing row in place. Reconstruct only that
            // direct relationship. Never infer order between unrelated legacy rows.
            var closed = new Dictionary<string, string>(StringComparer.Ordinal);
            var referenced = new HashSet<string>(_events.Values.SelectMany(d => d.Parents), StringComparer.Ordinal);
            foreach (var d in Events(false).Where(d => d.Outcome != null && d.EndedUtc.HasValue && !referenced.Contains(d.Id)).ToList())
            {
                var end = Ending(d.Path, d.Outcome!, d.EndedUtc ?? d.DecidedUtc, new[] { d.Id });
                end.Source = null;
                end.Id = LegacyId(end);
                Import(end);
                closed[d.Id] = end.Id;
            }
            // An EV4.4 list allowed only one active known choice for a path.
            // That choice follows its own list's closed rows, never those seen
            // only in another shard. Compute this before joining any sources.
            foreach (var path in legacy.GroupBy(d => d.Path, PathComparer.Instance))
            {
                var live = path.Where(d => d.Outcome == null).Take(2).ToArray();
                if (live.Length != 1 || !live[0].Known) continue;
                live[0].Parents = path.Where(d => closed.ContainsKey(d.Id)).Select(d => closed[d.Id])
                    .OrderBy(id => id, StringComparer.Ordinal).ToArray();
            }
            Rebuild();
            foreach (var pair in _tips)
            {
                if (pair.Value.Any(d => !d.IsEnd && d.Known) && Find(pair.Key)?.State != ReviewState.Ignore)
                    throw new InvalidDataException($"Active decision for {pair.Key} has no matching ignore record.");
                if (Conflicted(pair.Key)) SetState(pair.Key, ReviewState.Ignore);
            }
        }

        // Validate the whole graph before using any part of it. Walk iteratively so
        // an arbitrarily long history needs no recursion or per-event ancestor sets.
        void Rebuild()
        {
            var children = new Dictionary<string, List<ReviewDecision>>(StringComparer.Ordinal);
            var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
            var ready = new Queue<ReviewDecision>();
            foreach (var d in _events.Values)
            {
                if (d.Parents.Length == 0) ready.Enqueue(d);
                else remaining.Add(d.Id, d.Parents.Length);
                foreach (var id in d.Parents)
                {
                    if (!_events.TryGetValue(id, out var parent) || !PathComparer.Instance.Equals(parent.Path, d.Path))
                        throw new InvalidDataException("Missing or cross-file review parent for " + d.Path);
                    if (!children.TryGetValue(id, out var list)) children[id] = list = new List<ReviewDecision>();
                    list.Add(d);
                }
            }
            while (ready.Count > 0)
            {
                var d = ready.Dequeue();
                if (!children.TryGetValue(d.Id, out var next)) continue;
                foreach (var child in next)
                    if (--remaining[child.Id] == 0) { remaining.Remove(child.Id); ready.Enqueue(child); }
                if (!d.IsEnd) ProjectEnding(d, next.OrderBy(c => c.Id, StringComparer.Ordinal).First());
            }
            if (remaining.Count != 0) throw new InvalidDataException("Cycle in review decision history.");

            _active.Clear();
            _tips.Clear();
            _conflicts.Clear();
            foreach (var group in _events.Values.Where(d => !children.ContainsKey(d.Id))
                .OrderBy(d => d.Id, StringComparer.Ordinal).GroupBy(d => d.Path, PathComparer.Instance))
            {
                var tips = group.ToArray();
                _tips[group.Key] = tips;
                if (tips.All(t => t.IsEnd || t.Outcome != null)) continue;
                if (tips.Skip(1).All(t => Equivalent(tips[0], t))) _active[group.Key] = tips[0];
                else _conflicts.Add(group.Key);
            }
        }

        static bool Equivalent(ReviewDecision a, ReviewDecision b) =>
            !a.IsEnd && !b.IsEnd && a.Known && b.Known && a.Action == b.Action && a.Size == b.Size &&
            a.ModifiedUtc == b.ModifiedUtc && string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase);

        static void ProjectEnding(ReviewDecision prior, ReviewDecision child)
        {
            prior.Outcome = child.IsEnd ? child.Outcome : "superseded";
            prior.EndedUtc = child.IsEnd ? child.EndedUtc : child.DecidedUtc;
        }

        void CopyHistory(ReviewLedger source)
        {
            if (!source.HasHistory) return;
            var held = _active.Keys.Concat(_conflicts).ToArray();
            foreach (var d in source._events.Values) Import(d.Copy());
            Rebuild();
            foreach (var path in held)
                if (!Held(path) && Find(path)?.State == ReviewState.Ignore) _byPath.Remove(path);
        }

        bool Held(string path) => Conflicted(path) || Decision(path) != null;

        static ReviewDecision Ending(string path, string reason, DateTime now, string[] parents) =>
            new ReviewDecision { IsEnd = true, Action = ReviewDecision.Undone, Path = path, Parents = parents,
                DecidedUtc = now, Outcome = reason, EndedUtc = now };

        // A local change observes all the current tips. Only this path changes.
        void Append(ReviewDecision d)
        {
            d.Id = Guid.NewGuid().ToString("N");
            d.Source = Environment.MachineName;
            if (_tips.TryGetValue(d.Path, out var tips))
            {
                d.Parents = tips.Select(t => t.Id).ToArray();
                foreach (var prior in tips)
                    if (!prior.IsEnd) ProjectEnding(prior, d);
            }
            Import(d);
            _tips[d.Path] = new[] { d };
            _conflicts.Remove(d.Path);
            if (d.IsEnd) _active.Remove(d.Path);
            else _active[d.Path] = d;
        }

        void CloseDecision(string path, string outcome)
        {
            if (_active.ContainsKey(path)) Append(Ending(path, outcome, DateTime.UtcNow, Array.Empty<string>()));
        }

        internal bool Resolve(string path, string action, Dictionary<string, string>? states)
        {
            if (!Conflicted(path)) throw new InvalidDataException("No review conflict for " + path);
            // Keep all old branches. The new choice is validated against disk exactly
            // as a normal decision is, then links every branch in a single write.
            return Decide(path, action == "undo" ? ReviewDecision.Retry : action, states, resolving: true);
        }
    }
}
