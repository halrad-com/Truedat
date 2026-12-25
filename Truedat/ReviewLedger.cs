using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truedat
{
    /// <summary>
    /// One record per file the catalog does NOT hold analyzed features for, and why.
    ///
    /// Replaces <c>mbxmoods-errors.csv</c>, <c>mbxmoods-skipped.csv</c> and
    /// <c>mbxmoods-errors.log</c> — three artefacts describing one question ("why isn't
    /// this track in my catalog") that could disagree with each other, and did.
    ///
    /// Two independent axes, because they answer different questions:
    ///   DISPOSITION — why it is not in the catalog (a rule, a filter, a failure)
    ///   STATE       — why it is not being attempted (nobody looked / operator said
    ///                 leave it / truedat concluded it cannot succeed)
    ///
    /// Trying is the DEFAULT: a file with no record is scanned and needs no state.
    /// Excluding is an ACTION that removes a record from the queue by writing a rule —
    /// it is deliberately not a resting state here, because an excluded file never
    /// reaches the scan and so can never fail.
    /// </summary>
    internal enum ReviewDisposition
    {
        /// <summary>An operator rule in mbxmoods-exclude.json matched. Names the rule.</summary>
        Excluded,
        /// <summary>Structural or policy: video, stream URL, non-audio, DSD, over
        /// --max-duration, short file. Never attempted.</summary>
        Skipped,
        /// <summary>Analysis ran and produced nothing usable.</summary>
        Failed,
    }

    /// <summary>Why this file is not being attempted. See <see cref="ReviewDisposition"/>
    /// for why it is not in the catalog — the two are independent.</summary>
    internal enum ReviewState
    {
        /// <summary>Default for any new record: a human has not looked at it yet.
        /// This is the ONLY state counted as needing review.</summary>
        Review,
        /// <summary>The operator looked and chose to leave it alone.</summary>
        Ignore,
        /// <summary>truedat's OWN conclusion, on evidence that is not a guess.
        /// Never re-attempted automatically. Always carries the trigger that fired.</summary>
        Auto,
    }

    /// <summary>One failing component and what it actually said. The message is the tool's
    /// VERBATIM output — never summarized, never normalized. It is the evidence, and a
    /// paraphrase of an error is not evidence.</summary>
    internal sealed class ReviewComponent
    {
        public string Name = "";
        public string Message = "";
        public int? ExitCode;
        public long? DurationMs;
    }

    internal sealed class ReviewRecord
    {
        internal ReviewRecord Copy() => (ReviewRecord)MemberwiseClone();

        public string Path = "";
        public ReviewDisposition Disposition;
        public string Reason = "";
        public ReviewState State = ReviewState.Review;

        /// <summary>Which <see cref="ReviewState.Auto"/> trigger fired, and the value behind
        /// it. Present ONLY for Auto, and mandatory there: an automatic conclusion the
        /// operator cannot audit is indistinguishable from a guess.</summary>
        public string? StateReason;

        public DateTime FirstSeenUtc;
        public DateTime LastSeenUtc;

        /// <summary>How many times analysis has been ATTEMPTED. Only an explicit retry can
        /// advance this past 1, because a first failure stops automatic re-attempts — which
        /// is what makes the failed-too-often trigger a guard against repeated manual
        /// retries rather than a slow-converging counter.</summary>
        public int Attempts = 1;

        public List<ReviewComponent> Components = new List<ReviewComponent>();

        /// <summary>For <see cref="ReviewDisposition.Excluded"/>: the id of the rule that
        /// caught it. An exclusion the operator cannot trace back to its cause is
        /// unreviewable — they cannot undo it without guessing.</summary>
        public string? RuleId;

        /// <summary>The size and exact modified time of the file that failed. Absent in a record an earlier build wrote.</summary>
        public long? Size;
        public DateTime? ModifiedUtc;

        public double? SizeMb;
        public double? DurationSec;
        public string? LastRunMode;
    }

    internal static class ReviewLedgerRules
    {
        /// <summary>Is this failure about another version of the file than the one given? Never without both facts on
        /// each side, and never for a record on <see cref="ReviewState.Ignore"/>.</summary>
        internal static bool AnotherVersion(ReviewRecord r, long? size, DateTime? modifiedUtc)
            => r.Disposition == ReviewDisposition.Failed && r.State != ReviewState.Ignore
               && NamesVersion(r) && size.HasValue && modifiedUtc.HasValue
               && (r.Size != size || r.ModifiedUtc != modifiedUtc);

        /// <summary>Does the record say which version of the file failed?</summary>
        internal static bool NamesVersion(ReviewRecord r) => r.Size.HasValue && r.ModifiedUtc.HasValue;

        /// <summary>A file at or under this size cannot carry analyzable audio.</summary>
        internal const long TinyFileBytes = 5 * 1024;

        /// <summary>Attempts after which truedat stops obliging without an explicit
        /// override. Only manual retries can reach it (see <see cref="ReviewRecord.Attempts"/>).</summary>
        internal const int TooManyAttempts = 2;

        /// <summary>
        /// truedat's own conclusion that a file cannot succeed, or null to leave it in
        /// <see cref="ReviewState.Review"/> for a human.
        ///
        /// Deliberately NARROW. Only evidence that is definitive rather than inferred
        /// qualifies: the extractor refusing the content outright, a file too small to hold
        /// audio, or a failure the operator has already re-driven past the point of value.
        /// Everything else stays in Review, because guessing here reproduces the
        /// heuristics-decide failure the exclusion arc removed.
        ///
        /// Notably NOT a trigger: speech. speechLikely is untuned and demonstrably fires on
        /// sparse instrumental, live and ambient music; auto-skipping on it would silently
        /// stop analyzing real music with nothing surfacing that it happened.
        /// </summary>
        internal static string? AutoConclusion(string reason, long sizeBytes, int attempts, string? path = null)
        {
            if (sizeBytes > 0 && sizeBytes <= TinyFileBytes)
                return $"file is {sizeBytes} bytes — too small to hold analyzable audio";
            if (ExtractorSaysSilent(reason, path))
                return "the extractor identified the content as silent";
            if (attempts > TooManyAttempts)
                return $"attempted {attempts} times, failing each time";
            return null;
        }

        /// <summary>The words the extractor ends on for a file with no signal: "File looks like a completely silent file".</summary>
        internal const string ExtractorSilentWords = "completely silent file";

        /// <summary>
        /// Does the failure text hold the extractor's own sentence for a file with no signal?
        ///
        /// A failure text names the file it is about, and a file or folder can be called anything ("Silent Night"), so the
        /// word alone proves nothing. The extractor's sentence is looked for, and only after the file's path, its folder and
        /// its name are taken out of the text.
        /// </summary>
        internal static bool ExtractorSaysSilent(string? reason, string? path)
        {
            if (string.IsNullOrEmpty(reason)) return false;
            string text = reason!;
            if (!string.IsNullOrEmpty(path))
            {
                string? folder = null, name = null;
                try { folder = Path.GetDirectoryName(path); name = Path.GetFileName(path); } catch (ArgumentException) { }
                foreach (var part in new[] { path, folder, name })
                    if (!string.IsNullOrEmpty(part)) text = Without(text, part!);
            }
            return text.IndexOf(ExtractorSilentWords, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary><paramref name="text"/> with every occurrence of <paramref name="part"/> removed, whatever its case.</summary>
        static string Without(string text, string part)
        {
            int at;
            while ((at = text.IndexOf(part, StringComparison.OrdinalIgnoreCase)) >= 0)
                text = text.Remove(at, part.Length);
            return text;
        }

        /// <summary>The review queue is what a human still has to look at. `ignore` was
        /// decided by the operator and `auto` by truedat, so neither is pending work.</summary>
        internal static bool NeedsReview(ReviewRecord r) => r.State == ReviewState.Review;

        /// <summary>
        /// Does this record stop its file being attempted? Only two things do: the operator's
        /// <see cref="ReviewState.Ignore"/>, and a recorded FAILURE.
        ///
        /// A policy, structural or exclusion record does not. Those are decided by a rule, the
        /// rule is cheap, and it is evaluated for every unrecorded file anyway — so it is
        /// evaluated again for a recorded one. When a record of that kind stopped the attempt, the
        /// scan never reached the rule: a file once recorded as too short stayed skipped after
        /// <c>--enableshortfiles</c>, and the summary's own advice to pass that flag could not work.
        ///
        /// <c>--retry-errors</c> re-attempts a failure still in <see cref="ReviewState.Review"/>, and an
        /// <see cref="ReviewState.Auto"/> conclusion that does not name the version it was made for: the file may
        /// have been replaced since, and nothing else would notice. A conclusion that names its version holds.
        /// </summary>
        internal static bool StopsAttempt(ReviewRecord r, bool retryErrors)
        {
            if (r.State == ReviewState.Ignore) return true;
            if (r.Disposition != ReviewDisposition.Failed) return false;
            return !(retryErrors && (r.State == ReviewState.Review || !NamesVersion(r)));
        }

        /// <summary>
        /// Does this record do anything, and so earn a place in the list?
        ///
        /// Exactly two things do, and they are the two clauses of
        /// <see cref="StopsAttempt"/>: a recorded FAILURE, which is the only thing that holds a
        /// file back, and the operator's <see cref="ReviewState.Ignore"/>, which is their decision
        /// and not ours to drop. Derived from that method rather than deciding it again, so the two
        /// cannot come to disagree about the same record.
        ///
        /// <para>A structural or policy skip — video, stream URL, non-audio, DSD, short file — and
        /// an exclusion match earn nothing. Their rule is cheap and is evaluated for every
        /// unrecorded file every run, so recording them changes no behavior; they are listed in
        /// <c>mbxmoods-skipped.csv</c> already; and they arrive in the hundreds, so they swamped the
        /// one surface meant to show what needs a person (operator 2026-11-30: "i cant see how
        /// anything related works and think its clutter" — on a real instance all but three records
        /// were these). A list where the signal is 2% of the rows is not a list anyone reads.</para>
        /// </summary>
        internal static bool Earns(ReviewRecord r)
            => r != null && (StopsAttempt(r, retryErrors: false) || StopsAttempt(r, retryErrors: true));

        /// <summary>Is this component's own message worth a line of its own, next to the record's
        /// reason? Not when it says the same thing: a failure whose reason IS the component's message
        /// printed it twice under every path in <c>--list-review</c>, which is the same clutter the
        /// list itself was carrying, one level down. The component name alone is not news — the
        /// reason already names what failed.</summary>
        internal static bool ComponentWorthPrinting(string? reason, ReviewComponent c)
        {
            if (c == null || string.IsNullOrEmpty(c.Message)) return false;
            if (string.IsNullOrEmpty(reason)) return true;
            // Equal, or the reason already contains it (the reason is often the message with a prefix).
            return !string.Equals(reason, c.Message, StringComparison.Ordinal)
                   && reason!.IndexOf(c.Message, StringComparison.Ordinal) < 0;
        }

        /// <summary>Leads a reprinted reason. A reason read back from the ledger describes an
        /// earlier run, and printed bare it is indistinguishable from a failure in this one.</summary>
        internal static string RecordedPrefix(ReviewRecord r)
            => r.FirstSeenUtc == DateTime.MinValue
                ? "previous record — "
                : "recorded " + r.FirstSeenUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " — ";
    }

    /// <summary>
    /// Load / upsert / save. Written ONCE per run, atomically (staged + swapped), never
    /// live-updating: the hub globs this directory and reads each manifest, and a reader
    /// that hits a file mid-write loses the manifest from its list entirely. A stale count
    /// is wrong by a little; a vanished manifest is wrong by everything.
    /// </summary>
    internal sealed partial class ReviewLedger
    {
        internal const string FileName = "mbxmoods-review.json";
        internal const string Kind = "review";

        readonly Dictionary<string, ReviewRecord> _byPath =
            new Dictionary<string, ReviewRecord>(PathComparer.Instance);

        internal int Count => _byPath.Count;
        internal IEnumerable<ReviewRecord> Records => _byPath.Values;

        internal ReviewRecord? Find(string path)
            => _byPath.TryGetValue(path ?? "", out var r) ? r : null;

        /// <summary>True when the ledger holds a record for this path — "already accounted for",
        /// which is what the stats breakdown asks. Whether a record STOPS an attempt is a different
        /// question with a different answer: <see cref="ReviewLedgerRules.StopsAttempt"/>.</summary>
        internal bool ShouldSkip(string path) => Find(path) != null;

        /// <summary>
        /// Add or update. The operator's <see cref="ReviewRecord.State"/> and the original
        /// <see cref="ReviewRecord.FirstSeenUtc"/> SURVIVE — a scan may observe, it may not
        /// overwrite a human decision or rewrite history. This is the direct fix for the
        /// old ledger, which was destroyed wholesale by the very command the advisor
        /// recommended, so the failure history never survived a retry.
        /// </summary>
        internal ReviewRecord Upsert(ReviewRecord incoming, DateTime nowUtc, bool isRetry)
        {
            // A failure of a replaced file is a new failure: the old one's count and conclusion were about other bytes.
            if (!_byPath.TryGetValue(incoming.Path, out var existing)
                || (incoming.Disposition == ReviewDisposition.Failed
                    && ReviewLedgerRules.AnotherVersion(existing, incoming.Size, incoming.ModifiedUtc)))
            {
                incoming.FirstSeenUtc = nowUtc;
                incoming.LastSeenUtc = nowUtc;
                incoming.Attempts = 1;
                ApplyAuto(incoming);
                _byPath[incoming.Path] = incoming;
                return incoming;
            }

            existing.LastSeenUtc = nowUtc;
            // A FAILURE keeps its identity: a skip arriving for a path that already holds one
            // leaves its disposition, reason and components alone.
            //
            // This is load-bearing, not tidiness. A record that does nothing is drained
            // (<see cref="ReviewLedgerRules.Earns"/>), and a skip stops nothing — so if a skip could
            // convert a failure, one scan with the library's share offline would read every file as
            // missing and delete the whole library's failure history. The scan has no reachability
            // probe; only --fixup does, and retiring a record for a file that is really gone is
            // deliberately its job for exactly that reason. The file being absent right now is
            // reported from the filesystem on every run and needs no record to say so.
            bool keepsFailure = existing.Disposition == ReviewDisposition.Failed
                                && incoming.Disposition != ReviewDisposition.Failed;
            if (!keepsFailure)
            {
                existing.Disposition = incoming.Disposition;
                existing.Reason = incoming.Reason;
                existing.Components = incoming.Components;
                existing.RuleId = incoming.RuleId;
            }
            if (ReviewLedgerRules.NamesVersion(incoming))
            {
                // A conclusion about an unnamed version is judged again on this failure.
                if (incoming.Disposition == ReviewDisposition.Failed && existing.State == ReviewState.Auto
                    && !ReviewLedgerRules.NamesVersion(existing))
                {
                    existing.State = ReviewState.Review;
                    existing.StateReason = null;
                }
                existing.Size = incoming.Size;
                existing.ModifiedUtc = incoming.ModifiedUtc;
            }
            existing.SizeMb = incoming.SizeMb ?? existing.SizeMb;
            existing.DurationSec = incoming.DurationSec ?? existing.DurationSec;
            existing.LastRunMode = incoming.LastRunMode ?? existing.LastRunMode;
            if (isRetry) existing.Attempts++;
            // A skip is definitive by rule, so it brings its own conclusion: a record that held a
            // skip's own reason must not keep saying so once the file is missing or ruled out
            // differently. The operator's ignore still holds, and a failure (above) is not touched.
            if (!keepsFailure && incoming.Disposition != ReviewDisposition.Failed && existing.State != ReviewState.Ignore)
            {
                existing.State = ReviewState.Auto;
                existing.StateReason = incoming.StateReason ?? incoming.Reason;
            }
            // An operator decision is never overwritten by an automatic conclusion.
            if (existing.State == ReviewState.Review) ApplyAuto(existing);
            return existing;
        }

        static void ApplyAuto(ReviewRecord r)
        {
            long bytes = r.SizeMb.HasValue ? (long)(r.SizeMb.Value * 1024 * 1024) : 0;
            var why = ReviewLedgerRules.AutoConclusion(r.Reason, bytes, r.Attempts, r.Path);
            if (why == null) return;
            r.State = ReviewState.Auto;
            r.StateReason = why;
        }

        /// <summary>
        /// Fold another shard's ledger into this one. Union by path.
        ///
        /// `--chunk` partitions deterministically by <c>ChunkOwns</c>, so the same path should
        /// appear in exactly one shard and most of this never fires. It is defined anyway
        /// because "should" is not "does": a path that moved between shard runs, or overlapping
        /// M/N arguments, produces a genuine conflict, and a merge that resolved those
        /// arbitrarily would silently drop an operator decision.
        ///
        /// Conflict rules, each chosen so the merge cannot LOSE information:
        ///   firstSeen  — earliest wins. A merge must not rewrite history any more than a
        ///                rescan may.
        ///   lastSeen   — latest wins.
        ///   attempts   — MAX, not sum. The shards describe the same file, not two attempts
        ///                at it; summing would inflate it toward the auto trigger.
        ///   state      — a DECISION beats undecided, and an OPERATOR decision beats
        ///                truedat's: Ignore > Auto > Review. Anything else lets a shard that
        ///                merely has not looked at a file overwrite a shard where the
        ///                operator already ruled on it.
        ///   observations — a held failure retains its evidence over a removal marker.
        ///                  Otherwise the more recent observation supplies the details.
        ///                  Observation time never selects the operator's decision.
        /// </summary>
        internal void MergeFrom(ReviewLedger other)
        {
            if (other == null) return;
            CopyHistory(other);
            foreach (var source in other._byPath.Values)
            {
                // A stale shard cannot resurrect an ignore after its decision ended.
                if (other.Held(source.Path) && !Held(source.Path)) continue;
                var incoming = source.Copy();
                if (!_byPath.TryGetValue(incoming.Path, out var mine))
                {
                    _byPath[incoming.Path] = incoming;
                    continue;
                }

                var merged = PreferObservation(incoming, mine, Held(source.Path)) ? incoming : mine;
                var older = ReferenceEquals(merged, incoming) ? mine : incoming;
                merged.FirstSeenUtc = (older.FirstSeenUtc != DateTime.MinValue
                                       && (merged.FirstSeenUtc == DateTime.MinValue
                                           || older.FirstSeenUtc < merged.FirstSeenUtc))
                                      ? older.FirstSeenUtc : merged.FirstSeenUtc;
                merged.Attempts = Math.Max(mine.Attempts, incoming.Attempts);
                merged.State = StrongerState(mine.State, incoming.State);
                if (merged.State == ReviewState.Auto && string.IsNullOrEmpty(merged.StateReason))
                    merged.StateReason = mine.StateReason ?? incoming.StateReason;
                _byPath[incoming.Path] = merged;
            }
        }

        // Keep a failure available for --review-corrupt even if another machine
        // only saw a missing file. Break equal observation times by stable data,
        // excluding counters and states that the merge itself aggregates.
        static bool PreferObservation(ReviewRecord a, ReviewRecord b, bool held)
        {
            if (held && (a.Disposition == ReviewDisposition.Failed) != (b.Disposition == ReviewDisposition.Failed))
                return a.Disposition == ReviewDisposition.Failed;
            if (a.LastSeenUtc != b.LastSeenUtc) return a.LastSeenUtc > b.LastSeenUtc;
            string Key(ReviewRecord r) => JsonSerializer.Serialize(new {
                r.Path, r.Reason, r.Disposition, r.RuleId, r.Size, r.ModifiedUtc, r.SizeMb, r.DurationSec, r.LastRunMode,
                components = r.Components.Select(c => new { c.Name, c.Message, c.ExitCode, c.DurationMs })
            });
            return string.CompareOrdinal(Key(a), Key(b)) < 0;
        }

        /// <summary>Ignore &gt; Auto &gt; Review. An operator decision outranks truedat's, and
        /// any decision outranks not having looked.</summary>
        internal static ReviewState StrongerState(ReviewState a, ReviewState b)
        {
            if (a == ReviewState.Ignore || b == ReviewState.Ignore) return ReviewState.Ignore;
            if (a == ReviewState.Auto || b == ReviewState.Auto) return ReviewState.Auto;
            return ReviewState.Review;
        }

        /// <summary>Drop a path's record. The ledger lists what the catalog does NOT hold, so
        /// once an analysis succeeds and the entry is written, any record for that path is
        /// stale and must go — otherwise a file that rescanned fine stays in the review list
        /// forever. Returns false when the path had no record.</summary>
        internal bool Remove(string path, string outcome = "cleared")
        {
            if (string.IsNullOrEmpty(path) || Conflicted(path)) return false;
            CloseDecision(path, outcome);
            return _byPath.Remove(path);
        }

        /// <summary>A new ledger holding only the records the operator marked ignore, each the same record — what
        /// <c>--clear</c> carries across ("i dont want to resetup how its working now"). This ledger is not changed.</summary>
        internal ReviewLedger IgnoreOnly()
        {
            var kept = new ReviewLedger();
            kept.CopyHistory(this);
            foreach (var r in _byPath.Values)
                if (r.State == ReviewState.Ignore) kept._byPath[r.Path] = r.Copy();
            return kept;
        }

        /// <summary>
        /// Retire every record whose path the library no longer lists. Returns how many.
        ///
        /// A record used to leave only when its file was analyzed, so a file removed from the
        /// library — never walked again, never analyzed — kept its record for good, and no verb
        /// could clear it. The operator's <see cref="ReviewState.Ignore"/> is kept: membership
        /// comes from whichever library file the run was handed, and a decision a person made is
        /// not discarded on that evidence alone (<see cref="RetireGone"/> retires it once the file
        /// itself is gone).
        ///
        /// <paramref name="libraryPaths"/> must compare with <see cref="PathComparer"/>.
        /// </summary>
        internal int RetireNotListed(ICollection<string> libraryPaths)
        {
            if (libraryPaths == null) return 0;
            var drop = _byPath.Values
                .Where(r => r.State != ReviewState.Ignore && !libraryPaths.Contains(r.Path))
                .Select(r => r.Path).ToList();
            foreach (var p in drop) _byPath.Remove(p);
            return drop.Count;
        }

        /// <summary>The outcome of a decision whose file is no longer there.</summary>
        internal const string FileGone = "gone";

        /// <summary>Retire every record whose file no longer exists, in any state: there is
        /// nothing left to review or to ignore. The caller owns the meaning of "gone" — it must
        /// have ruled out an unreachable volume first, exactly as <c>--fixup</c> does for catalog
        /// entries. Returns how many.</summary>
        internal int RetireGone(Func<string, bool> fileIsGone)
        {
            if (fileIsGone == null) return 0;
            var drop = _byPath.Values.Where(r => !Conflicted(r.Path) && fileIsGone(r.Path)).Select(r => r.Path).ToList();
            foreach (var p in drop) Remove(p, FileGone);
            return drop.Count;
        }

        /// <summary>Retire every record that does nothing (<see cref="ReviewLedgerRules.Earns"/>).
        /// Returns how many. A one-off in practice: no write site creates such a record any more, so
        /// this drains what earlier builds left and then has nothing to do.</summary>
        internal int RetireWithoutFunction()
        {
            var drop = _byPath.Values.Where(r => !ReviewLedgerRules.Earns(r)).Select(r => r.Path).ToList();
            foreach (var p in drop) _byPath.Remove(p);
            return drop.Count;
        }

        /// <summary>Set an operator state. Returns false when the path has no record.</summary>
        internal bool SetState(string path, ReviewState state)
        {
            var r = Find(path);
            if (r == null) return false;
            r.State = state;
            if (state != ReviewState.Auto) r.StateReason = null;
            return true;
        }

        internal int NeedsReviewCount => _byPath.Values.Count(ReviewLedgerRules.NeedsReview) + ConflictCount;

        // -- persistence ---------------------------------------------------

        /// <summary>True when the file read had no decisions section: a build from before decisions wrote it last.
        /// Such a build writes the list without the section, so a decision saved now is gone at its next write.</summary>
        internal bool WrittenBeforeDecisions { get; private set; }

        /// <summary>The build that wrote the file read, as the file names it, or null.</summary>
        internal string? WrittenBy { get; private set; }

        /// <summary>Tolerant read: a missing file is an empty ledger (not an error), and so is a file with no
        /// records array. Unknown members are ignored, and a decision whose word this build does not know is
        /// kept as written, so a newer truedat's ledger does not break an older one. A file that cannot be read
        /// is different: <paramref name="error"/> says why and the ledger returned is empty, so the caller can
        /// refuse rather than start from empty and lose the decisions in it.</summary>
        internal static ReviewLedger Load(string path, out string? error)
        {
            error = null;
            var ledger = new ReviewLedger();
            try
            {
                var text = File.ReadAllText(path);
                var root = JsonNode.Parse(text)?.AsObject();
                var arr = root? ["records"]?.AsArray();
                if (arr != null)
                    foreach (var node in arr)
                    {
                        var o = node?.AsObject();
                        if (o == null) continue;
                        var rec = FromJson(o);
                        if (rec != null && rec.Path.Length > 0) ledger._byPath[rec.Path] = rec;
                    }
                ledger.ReadHistory(root?["decisions"]);
                ledger.WrittenBeforeDecisions = root != null && !root.ContainsKey("decisions");
                ledger.WrittenBy = root?["generatedBy"] is JsonValue by && by.TryGetValue<string>(out var name) ? name : null;
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException) { }
            catch (Exception ex)
            {
                error = ex.Message;
                return new ReviewLedger();
            }
            return ledger;
        }

        static ReviewRecord? FromJson(JsonObject o)
        {
            string S(string k) => o[k]?.GetValue<string>() ?? "";
            var rec = new ReviewRecord
            {
                Path = S("path"),
                Reason = S("reason"),
                RuleId = o["ruleId"]?.GetValue<string>(),
                StateReason = o["stateReason"]?.GetValue<string>(),
                LastRunMode = o["lastRunMode"]?.GetValue<string>(),
            };
            rec.Disposition = ParseDisposition(S("disposition"));
            rec.State = ParseState(S("state"));
            if (int.TryParse(o["attempts"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var a))
                rec.Attempts = a;
            rec.FirstSeenUtc = ParseUtc(S("firstSeen"));
            rec.LastSeenUtc = ParseUtc(S("lastSeen"));
            if (long.TryParse(o["size"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes))
                rec.Size = bytes;
            var modified = ParseUtc(S("modifiedUtc"));
            if (modified != DateTime.MinValue) rec.ModifiedUtc = modified;
            if (double.TryParse(o["sizeMb"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mb))
                rec.SizeMb = mb;
            if (double.TryParse(o["durationSec"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ds))
                rec.DurationSec = ds;
            var comps = o["components"]?.AsArray();
            if (comps != null)
            {
                foreach (var c in comps)
                {
                    var co = c?.AsObject();
                    if (co == null) continue;
                    var comp = new ReviewComponent
                    {
                        Name = co["name"]?.GetValue<string>() ?? "",
                        Message = co["message"]?.GetValue<string>() ?? "",
                    };
                    if (int.TryParse(co["exitCode"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ec))
                        comp.ExitCode = ec;
                    if (long.TryParse(co["durationMs"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dm))
                        comp.DurationMs = dm;
                    rec.Components.Add(comp);
                }
            }
            return rec;
        }

        internal static ReviewDisposition ParseDisposition(string s)
        {
            if (string.Equals(s, "excluded", StringComparison.OrdinalIgnoreCase)) return ReviewDisposition.Excluded;
            if (string.Equals(s, "skipped", StringComparison.OrdinalIgnoreCase)) return ReviewDisposition.Skipped;
            return ReviewDisposition.Failed;
        }

        internal static ReviewState ParseState(string s)
        {
            if (string.Equals(s, "ignore", StringComparison.OrdinalIgnoreCase)) return ReviewState.Ignore;
            if (string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase)) return ReviewState.Auto;
            return ReviewState.Review;
        }

        internal static string DispositionName(ReviewDisposition d)
            => d == ReviewDisposition.Excluded ? "excluded"
             : d == ReviewDisposition.Skipped ? "skipped"
             : "failed";

        internal static string StateName(ReviewState s)
            => s == ReviewState.Ignore ? "ignore"
             : s == ReviewState.Auto ? "auto"
             : "review";

        static DateTime ParseUtc(string s)
            => DateTime.TryParse(s, CultureInfo.InvariantCulture,
                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
               ? d : DateTime.MinValue;

        static string Utc(DateTime d) => d == DateTime.MinValue ? "" : d.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>Serialize to the manifest envelope the hub renders. <c>kind</c> is
        /// REQUIRED and declared, never inferred from the payload's shape: a shape-sniff
        /// fails silently and renders the wrong view with no error.</summary>
        internal JsonObject ToJson(string generatedBy, DateTime nowUtc)
        {
            var arr = new JsonArray();
            foreach (var r in _byPath.Values.OrderBy(r => ReviewLedgerRules.NeedsReview(r) ? 0 : 1)
                                            .ThenBy(r => DispositionName(r.Disposition), StringComparer.Ordinal)
                                            .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase))
            {
                var o = new JsonObject
                {
                    ["path"] = r.Path,
                    ["disposition"] = DispositionName(r.Disposition),
                    ["reason"] = r.Reason,
                    ["state"] = StateName(r.State),
                    ["firstSeen"] = Utc(r.FirstSeenUtc),
                    ["lastSeen"] = Utc(r.LastSeenUtc),
                    ["attempts"] = r.Attempts,
                };
                // A reader can display both choices without reimplementing the merge.
                if (Conflicted(r.Path))
                    o["conflictingEventIds"] = JsonSerializer.SerializeToNode(_tips[r.Path].Select(t => t.Id));
                if (!string.IsNullOrEmpty(r.StateReason)) o["stateReason"] = r.StateReason;
                if (!string.IsNullOrEmpty(r.RuleId)) o["ruleId"] = r.RuleId;
                if (r.Size.HasValue) o["size"] = r.Size.Value;
                if (r.ModifiedUtc.HasValue) o["modifiedUtc"] = Utc(r.ModifiedUtc.Value);
                if (r.SizeMb.HasValue) o["sizeMb"] = Math.Round(r.SizeMb.Value, 2);
                if (r.DurationSec.HasValue) o["durationSec"] = Math.Round(r.DurationSec.Value, 1);
                if (!string.IsNullOrEmpty(r.LastRunMode)) o["lastRunMode"] = r.LastRunMode;
                if (r.Components.Count > 0)
                {
                    var ca = new JsonArray();
                    foreach (var c in r.Components)
                    {
                        var co = new JsonObject { ["name"] = c.Name, ["message"] = c.Message };
                        if (c.ExitCode.HasValue) co["exitCode"] = c.ExitCode.Value;
                        if (c.DurationMs.HasValue) co["durationMs"] = c.DurationMs.Value;
                        ca.Add(co);
                    }
                    o["components"] = ca;
                }
                arr.Add(o);
            }

            return new JsonObject
            {
                ["kind"] = Kind,
                ["version"] = 1,
                ["generatedAt"] = Utc(nowUtc),
                ["generatedBy"] = generatedBy,
                ["counts"] = new JsonObject
                {
                    ["total"] = _byPath.Count,
                    ["needsReview"] = NeedsReviewCount,
                    ["conflicts"] = ConflictCount,
                    ["excluded"] = _byPath.Values.Count(r => r.Disposition == ReviewDisposition.Excluded),
                    ["skipped"] = _byPath.Values.Count(r => r.Disposition == ReviewDisposition.Skipped),
                    ["failed"] = _byPath.Values.Count(r => r.Disposition == ReviewDisposition.Failed),
                },
                ["decisions"] = JsonSerializer.SerializeToNode(Events(), DecisionJson),
                ["records"] = arr,
            };
        }
    }
}
