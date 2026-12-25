using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Truedat.Store
{
    /// <summary>
    /// <c>store-result.json</c> — the machine record of a store verb's outcome (store-v3 T11), written beside
    /// <c>truedat.db</c> on EVERY exit path of a verb that touched the store (the <c>apply-result.json</c> rule: a
    /// caller that captures only a bounded stdout tail must never have to parse it). The hub's result-file reader
    /// (hub:H03d) consumes it after every launched scan/verb exit; the field names below are the hub's, verbatim
    /// (restfulbee:architect, 2026-10-15 18:30Z) — the hub renders <c>messages[].text</c> as written and never
    /// composes wording of its own, so a message's text IS the operator-facing sentence.
    /// </summary>
    internal sealed class StoreResultFile
    {
        internal const string KindValue = "store-result";
        internal const int SchemaVersionValue = 1;
        /// <summary>store-result.json; store-result.PC1.json in a <c>--chunk</c> run on machine PC1 (<see cref="StoreLocation.ShardSuffix"/>),
        /// so a shard never writes over the library's record.</summary>
        internal static string FileName => "store-result" + StoreLocation.ShardSuffix + ".json";

        /// <summary>scan | store-import | store-export | edges-export | fixup | remap | migrate | merge-moods | backfill | strip | prune | restore.</summary>
        public string Verb = "";
        public string StartedUtc = "";
        /// <summary>The process boundary's time — present iff <see cref="ExitCode"/> is; NULL on a provisional record (a finish that has
        /// not happened is not observed; RBA 052: "last written" in a field named finished would be the stand-in the rule forbids).</summary>
        public string? FinishedUtc;
        /// <summary>When this record was written, every write, provisional or final — "how stale is this provisional record" (additive, RBA 052).</summary>
        public string WrittenUtc = "";
        /// <summary>The process exit code the launcher also sees; the file is the tiebreak when the launcher saw none. NULL while
        /// the process has not finished (a provisional scan record): a file left behind by a killed process must not claim 0
        /// (TDA review of 368374a, P1).</summary>
        public int? ExitCode;
        /// <summary>completed | interrupted | failed.</summary>
        public string Outcome = StoreResult.OutcomeCompleted;
        /// <summary>A verbatim sentence the hub renders; null when completed.</summary>
        public string? Reason;
        public StoreResultStore Store = new StoreResultStore();
        public StoreResultExport Export = new StoreResultExport();
        public StoreResultCapture? Capture;
        public StoreResultCoverage? Coverage;
        public List<StoreResultMessage> Messages = new List<StoreResultMessage>();
        /// <summary>Verb-specific counters (an import's matched/created counts, a scan's entries/failures) — outside
        /// the hub contract, under one key the hub ignores; for the operator and the self-tests.</summary>
        public Dictionary<string, long>? Detail;
        /// <summary>No store was in force for this run: <c>store</c> and <c>export</c> are written as null — there is no store
        /// to describe and nothing was published from one. The record sits where the store's would (the reader looks in one place).</summary>
        public bool NoStore;
        /// <summary>A list scan's account of the paths it was given; null for every other verb.</summary>
        public StoreResultList? List;
        /// <summary>Only a --folder run. Its verb stays scan so existing readers still recognize the result.</summary>
        public StoreResultFolder? Folder;
        public StoreResultPaths? Paths => (StoreResultPaths?)List ?? Folder;
        /// <summary>Scans only: how many tracks the library holds, and how many of them --refresh-chroma would analyze again with the
        /// extractor beside truedat. Null = not known, never 0 (restfulbee 054; operator 2026-12-12: the hub showed nothing).</summary>
        public long? AnalysisTracks, AnalysisBehind;
        /// <summary>Where this run's working files are (<see cref="global::Truedat.WorkFolder"/>), read back by <see cref="StoreResult.TryRead"/>;
        /// null when the record carries none.</summary>
        public string? WorkFolder;
    }

    /// <summary>What became of the paths a list scan (<c>--file-list</c>) was given. Every listed path is in exactly one count,
    /// so the seven add up to <see cref="Listed"/>. A count not known yet is null (a pending record knows only how many were listed).</summary>
    internal sealed class StoreResultList : StoreResultPaths
    {
        /// <summary>The list as it was named on the command line (several lists joined with <c>|</c>; <c>-</c> for standard input).
        /// A record of what was asked, not a handle: the caller may remove its list after the run.</summary>
        public string Path = "";
        /// <summary>Distinct paths after a path listed more than once is counted once.</summary>
        public long? Listed;
        public override long? Total => Listed;
    }

    internal sealed class StoreResultFolder : StoreResultPaths
    {
        public string[] Roots = Array.Empty<string>();
        /// <summary>Distinct worker paths plus recognized walk skips. Unknown until all roots have been walked.</summary>
        public long? Found;
        public override long? Total => Found;
        /// <summary>What the walk passed over and why, named up to <see cref="StoreResult.MaxListOutcomes"/>: hidden and system
        /// items, macOS resource files, and folders that refused listing. None of it was ever a candidate, so none of it is in
        /// <see cref="Found"/>, and a passed-over folder is named once, never its contents.</summary>
        public List<StoreResultPassedOver> NeverScanned = new List<StoreResultPassedOver>();
        /// <summary>How many passed-over items are counted but not named in <see cref="NeverScanned"/>.</summary>
        public long NeverScannedOmitted;
        /// <summary>The files under the roots that are neither audio nor a recognized skip, counted by extension in lower case
        /// (<c>(none)</c> for a file without one). Counted, never named: they are mostly cover art and notes.</summary>
        public SortedDictionary<string, long> OtherFiles = new SortedDictionary<string, long>(StringComparer.Ordinal);
    }

    /// <summary>One item a folder walk passed over: <c>kind</c> is <c>folder</c> or <c>file</c>.</summary>
    internal sealed class StoreResultPassedOver { public string Path = "", Kind = "", Reason = ""; }

    internal abstract class StoreResultPaths
    {
        public abstract long? Total { get; }
        public long? Analyzed, Current, Excluded, Failed, NotFound;
        /// <summary>Not attempted for a reason that is not an exclusion rule: not an audio file, or held by a review record.</summary>
        public long? Skipped;
        /// <summary>Never reached — the run stopped, or the source went away, before this path's turn.</summary>
        public long? NotExamined;
        /// <summary>The named outcomes, up to <see cref="StoreResult.MaxListOutcomes"/>.</summary>
        public List<StoreResultListOutcome> Outcomes = new List<StoreResultListOutcome>();
        /// <summary>How many outcomes exceeded the name limit in <see cref="Outcomes"/>.</summary>
        public long OutcomesOmitted;
    }

    /// <summary><c>outcome</c> is the same word as the count it belongs to.</summary>
    internal sealed class StoreResultListOutcome { public string Path = "", Outcome = "", Reason = ""; }

    /// <summary>Counters shared by the folder walk and the scan workers.</summary>
    internal sealed class ListTally
    {
        long _analyzed, _current, _excluded, _skipped, _failed, _notFound;
        int _named;
        readonly ConcurrentQueue<StoreResultListOutcome> _outcomes = new ConcurrentQueue<StoreResultListOutcome>();

        // The walk sees every structural skip before the first worker can report a failure.
        // Keep those names separately so they only take the space left by failures and missing files.
        readonly ConcurrentQueue<StoreResultListOutcome>? _folderSkips;
        int _skipNames;

        internal ListTally(bool folder = false)
        {
            if (folder) _folderSkips = new ConcurrentQueue<StoreResultListOutcome>();
        }

        public void Analyzed() => Interlocked.Increment(ref _analyzed);
        public void Current() => Interlocked.Increment(ref _current);
        public void Excluded(string path = "", string reason = "")
        {
            Interlocked.Increment(ref _excluded);
            if (_folderSkips != null) Name(path, "excluded", reason);
        }
        /// <summary>A skip names itself, like a failure does: the count alone left a hub able to say "148 skipped"
        /// and nothing else, so a person could not tell DSD from a file held by a review record (operator, 2026-12-15).</summary>
        public void Skipped(string path, string reason) { Interlocked.Increment(ref _skipped); Name(path, "skipped", reason); }
        public void Failed(string path, string reason) { Interlocked.Increment(ref _failed); Name(path, "failed", reason); }
        public void NotFound(string path, string reason) { Interlocked.Increment(ref _notFound); Name(path, "notFound", reason); }

        void Name(string path, string outcome, string? reason)
        {
            var skips = outcome == "skipped" || outcome == "excluded" ? _folderSkips : null;
            int position = skips == null ? Interlocked.Increment(ref _named) : Interlocked.Increment(ref _skipNames);
            if (position > StoreResult.MaxListOutcomes) return;
            var line = (reason ?? "").Replace((char)13, ' ').Replace((char)10, ' ').Trim();
            (skips ?? _outcomes).Enqueue(new StoreResultListOutcome { Path = path ?? "", Outcome = outcome, Reason = line });
        }

        /// <summary>Only a complete walk tells us how many paths were never reached.</summary>
        internal void ApplyTo(StoreResultPaths list)
        {
            list.Analyzed = Interlocked.Read(ref _analyzed); list.Current = Interlocked.Read(ref _current);
            list.Excluded = Interlocked.Read(ref _excluded); list.Skipped = Interlocked.Read(ref _skipped);
            list.Failed = Interlocked.Read(ref _failed); list.NotFound = Interlocked.Read(ref _notFound);
            long reached = list.Analyzed.Value + list.Current.Value + list.Excluded.Value + list.Skipped.Value + list.Failed.Value + list.NotFound.Value;
            list.NotExamined = list.Total.HasValue ? Math.Max(0, list.Total.Value - reached) : (long?)null;
            list.Outcomes = _outcomes.ToList();
            if (_folderSkips != null) list.Outcomes.AddRange(_folderSkips.Take(StoreResult.MaxListOutcomes - list.Outcomes.Count));
            long named = list.Failed.Value + list.NotFound.Value + list.Skipped.Value;
            if (_folderSkips != null) named += list.Excluded.Value;
            list.OutcomesOmitted = Math.Max(0, named - list.Outcomes.Count);
        }
    }

    internal static partial class StoreResult
    {
        internal const string VerbScanList = "scan-list";
        /// <summary>The most paths a record names. Counts are independent of this limit.</summary>
        internal const int MaxListOutcomes = 1000;
        static ListTally? _listTally;
        /// <summary>The shared file-list and folder tally while a record is pending.</summary>
        internal static ListTally? List => _listTally;

        /// <summary>A scan with NO store in force has begun: its record is kept where the store's would be (the one place a reader
        /// looks), with <c>store</c> and <c>export</c> null. Nothing when a record is already pending (the store's own, when a store is
        /// in force), and nothing without a catalog target — there is then no place a reader would look.</summary>
        internal static void BeginScanWithoutStore(string? catalogPath, string? storeDir, string startedUtc)
        {
            if (string.IsNullOrWhiteSpace(catalogPath) || _scan != null) return;
            string at;
            try
            {
                at = StoreLocation.Resolve(null, storeDir, catalogPath!, out _);
                var dir = Path.GetDirectoryName(at);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);
            }
            catch (Exception ex) { StoreLog.Debug($"store-result.json not begun for a run with no store: {ex.Message}"); return; }
            ResetScanForTest();
            _scanRecordAt = at;
            _scan = Begin("scan");
            _scan.StartedUtc = startedUtc;
            _scan.NoStore = true;
            Write(at, _scan, null, OutcomeInterrupted, ProvisionalReason);
        }

        /// <summary>The pending scan is a list scan and its list has been read: the record says so, with how many distinct paths
        /// were listed. The other counts stay null until the run ends (the agreed rule: a count not known yet is null).</summary>
        internal static void BeginList(string listPath, long listed)
        {
            var rec = _scan;
            if (rec == null) return;
            rec.Verb = VerbScanList;
            rec.List = new StoreResultList { Path = listPath ?? "", Listed = listed };
            _listTally = new ListTally();
            WritePendingPaths();
        }

        internal static void BeginFolders(IEnumerable<string> roots)
        {
            if (_scan == null) return;
            _scan.Folder = new StoreResultFolder { Roots = roots.ToArray() };
            _listTally = new ListTally(folder: true);
            WritePendingPaths();
        }

        internal static void FolderWalked(long found)
        {
            var folder = _scan?.Folder;
            if (folder == null) return;
            folder.Found = found;
            WritePendingPaths();
        }

        /// <summary>The walk passed over a folder or a file it will never scan: named with its reason up to
        /// <see cref="MaxListOutcomes"/>, counted past that. Nothing when no folder record is pending.</summary>
        internal static void FolderPassedOver(string path, bool isFolder, string reason)
        {
            var folder = _scan?.Folder;
            if (folder == null) return;
            lock (folder)
            {
                if (folder.NeverScanned.Count >= MaxListOutcomes) { folder.NeverScannedOmitted++; return; }
                folder.NeverScanned.Add(new StoreResultPassedOver
                {
                    Path = path ?? "", Kind = isFolder ? "folder" : "file",
                    Reason = (reason ?? "").Replace((char)13, ' ').Replace((char)10, ' ').Trim(),
                });
            }
        }

        /// <summary>The walk met a file that is neither audio nor a recognized skip: counted under its extension.</summary>
        internal static void FolderOtherFile(string extension)
        {
            var folder = _scan?.Folder;
            if (folder == null) return;
            var key = string.IsNullOrEmpty(extension) ? "(none)" : extension.ToLowerInvariant();
            lock (folder)
            {
                folder.OtherFiles.TryGetValue(key, out var n);
                folder.OtherFiles[key] = n + 1;
            }
        }

        static void WritePendingPaths()
        {
            var at = _scanStore ?? _scanRecordAt;
            if (_scan != null && at != null && _scanStoreFailure == null) Write(at, _scan, null, OutcomeInterrupted, ProvisionalReason);
        }

        /// <summary>The scan holds the whole library and is over: what the record says of its analyses. Nothing when no record is pending.</summary>
        internal static void NoteAnalysis(long tracks, long behind) { if (_scan != null) { _scan.AnalysisTracks = tracks; _scan.AnalysisBehind = behind; } }

        static void ApplyPaths(StoreResultFile rec)
        {
            if (rec.Paths is StoreResultPaths paths) _listTally?.ApplyTo(paths);
        }
    }

    internal sealed class StoreResultStore
    {
        public string Path = "";
        /// <summary>NULL when the verb never read the store (it did not exist, or the verb refused before opening it) — 0 is a
        /// store fact, null is "not read" (TDA review of 368374a, P3b).</summary>
        public int? SchemaVersion;
        /// <summary>The COMMITTED generation after this verb (0 is valid: nothing has advanced it yet); NULL when not read.</summary>
        public long? Generation;
        public string TruedatVersion = "";
    }

    internal sealed class StoreResultFileRef
    {
        public string Path = "";
        /// <summary>64 lower-case hex; null only for a companion that was not hashed.</summary>
        public string? Sha256;
        public long Bytes;
    }

    /// <summary><c>performed</c> false means nothing on disk changed — the hub then expects M8 "behind" until the next export.</summary>
    internal sealed class StoreResultExport
    {
        public bool Performed;
        public long? Generation;
        public StoreResultFileRef? Catalog;
        public StoreResultFileRef? Sidecar;
        public StoreResultFileRef? Companion;
    }

    internal sealed class StoreResultCapture { public string EdgeArrays = "off"; public int StickyRowsRefreshed; }

    internal static partial class StoreResult
    {
        /// <summary>The detail keys that partition `entries`: every entry a scan or import received is in exactly one, so they sum to
        /// `entries` (operator 2026-10-22: every entry accounted for). `failures` are error rows, not entries, and stay beside them.</summary>
        internal static readonly string[] EntryBuckets =
            { "described", "rekeyed", "edited", "remeasured", "confirmed", "drift", "contentReplaced", "filled", "copyOnly", "unchanged", "stale", "unrooted", "unstorable" };
    }

    internal sealed class StoreResultCoverage { public long Tracks, WithEdges, WithHpcp, SpeechLikely, Excluded; }

    internal sealed class StoreResultMessage
    {
        /// <summary>M1 | M6 | M11 | M12 | M13 (unknown ids render as Info and are logged, never dropped).</summary>
        public string Id = "";
        public string Text = "";
        /// <summary>The exact command to run, rendered as the actionable part; null when there is nothing to type.</summary>
        public string? Action;
    }

    internal static partial class StoreResult
    {
        internal const string OutcomeCompleted = "completed", OutcomeInterrupted = "interrupted", OutcomeFailed = "failed";

        // ---- the scan's record: begun when the scan starts, enriched by the flush, FINISHED at the process boundary ----
        //
        // Keeper review of 9706c5b (P1, reproduced with the compiled exe): the flush wrote "completed / exit 0" from the
        // sink report alone, so a --file-list run whose source volume was gone (process exit 3, nothing analysed) left a
        // record saying it completed. Persistence success is not operation success: the exit code, source loss, analysis
        // failures and Ctrl+C are all decided by the scan AFTER its flush. So the flush writes a PROVISIONAL record
        // (outcome "interrupted" — true if the process dies before the boundary), the scan notes what it decides as it
        // decides it (<see cref="NoteScanOutcome"/>), and <see cref="FinishScan"/> — called from Main's finally, on
        // every exit path — writes the final outcome against the exit code the launcher sees.
        static StoreResultFile? _scan;
        static string? _scanStore;
        // A scan with no store in force: where its store WOULD be — the record sits beside that, with store and export null.
        static string? _scanRecordAt;
        static string? _scanStoreFailure;
        static string? _scanNotKept;

        /// <summary>What the scan measured and the store did NOT keep, for the end summary — null when it kept
        /// everything. The buckets carrying this have always been in <c>store-result.json</c> and in the live
        /// <c>store:</c> console line, but that line is printed during the final writes, BEFORE the summary tee
        /// opens, so it reaches no saved summary. A scan that analysed a track, had its description dropped, and
        /// printed nothing but <c>Analyzed: 1</c> is how a permanently-unanalyzable track went unnoticed for six
        /// weeks (field report 2026-11-30). Actionable, so it earns a console line: the operator paid for an
        /// analysis and the store threw it away.</summary>
        internal static string? ScanNotKept => _scanNotKept;

        /// <summary>The sentence, or null when nothing was dropped. Pure so the rule is testable without a scan.</summary>
        internal static string? NotKeptNote(long stale, long unrooted, long unstorable)
        {
            long total = stale + unrooted + unstorable;
            if (total <= 0) return null;
            var parts = new List<string>();
            if (stale > 0) parts.Add($"{stale} older than what the store holds");
            if (unrooted > 0) parts.Add($"{unrooted} under no library root");
            if (unstorable > 0) parts.Add($"{unstorable} with a value the store cannot hold");
            return $"{total} measured track(s) were not kept by the store ({string.Join(", ", parts)}) — see store-result.json";
        }
        static string? _scanOutcome, _scanReason;
        // Dormant outside self-tests: hold the real stopped-result write at its completion boundary.
        internal static Action? BeforeStoppedSealForTest;
        internal const string ProvisionalReason = "the scan has not reported its outcome yet";

        /// <summary>A scan with a store in force has begun: the previous verb's record is stale from here, so a
        /// provisional one replaces it — a refusal before the first flush still leaves a record at the boundary.
        /// Keyed on the STORE: the hooks re-enter on the per-file modes (same store → the same pending record), and a
        /// different store starts a fresh one — the keeper's recovery finding (six scan-result failures): a record left
        /// pending for a deleted fixture must never receive the next store's flush.</summary>
        internal static void BeginScan(string? storePath, string startedUtc)
        {
            if (storePath == null) return;
            string fullStore;
            try { fullStore = Path.GetFullPath(storePath); } catch { fullStore = storePath; }
            if (_scan != null && string.Equals(_scanStore, fullStore, StringComparison.OrdinalIgnoreCase)) return;
            // The scan began its record before it knew its library (the first guess at the store's place is the folder truedat was
            // started in) and has now settled somewhere else. The record at the guess is this scan's own provisional one; left
            // there it would say "interrupted" for good, in a folder no later run of this library writes to.
            if (_scan != null && _scanStore != null) RemoveOwnProvisional(PathFor(_scanStore), _scan.StartedUtc);
            ResetScanForTest();
            _scanStore = fullStore;
            _scan = Begin("scan");
            _scan.StartedUtc = startedUtc;
            _scan.Store = new StoreResultStore { Path = fullStore, TruedatVersion = VersionInfo.Display };
            _scan.Export = new StoreResultExport { Performed = false };
            Write(fullStore, _scan, null, OutcomeInterrupted, ProvisionalReason);
        }

        /// <summary>Removes the record at <paramref name="recordPath"/> only when it is still the provisional record this scan wrote
        /// there: same start, still "has not reported its outcome yet". A record any run finished is never removed here.</summary>
        /// <summary>Self-test seam: runs after a provisional record has been judged this scan's own and before it is removed.</summary>
        internal static Action? BeforeProvisionalRemovedForTest;

        static void RemoveOwnProvisional(string recordPath, string? startedUtc)
        {
            // Review #21: reading the record and then deleting the path were two steps, and another scan could finish its own record
            // at that place in between - the delete then removed THAT one. The record is moved aside under a name of this scan's own
            // first (one atomic rename): from then on nothing another scan writes at the path can be touched, and what was moved is
            // what gets judged. Not ours after all: put back, unless a newer record has been written there since.
            string aside = recordPath + "." + Guid.NewGuid().ToString("N") + ".removing";
            try
            {
                if (!File.Exists(recordPath)) return;
                try { File.Move(recordPath, aside); } catch (FileNotFoundException) { return; }
                BeforeProvisionalRemovedForTest?.Invoke();
                bool ours = TryRead(aside, out var r)
                    && r.Verb == "scan" && r.Outcome == OutcomeInterrupted && r.Reason == ProvisionalReason && r.StartedUtc == startedUtc;
                if (ours)
                {
                    File.Delete(aside);
                    StoreLog.Debug($"removed the provisional run record at {recordPath}: the scan settled on a store elsewhere");
                    return;
                }
                try { File.Move(aside, recordPath); }
                catch (IOException) { File.Delete(aside); }   // a newer record is at the path now; the one moved aside is older
            }
            catch (Exception ex)
            {
                StoreLog.Debug($"could not remove the provisional run record at {recordPath}: {ex.Message}");
                try { if (File.Exists(aside) && !File.Exists(recordPath)) File.Move(aside, recordPath); } catch { }
            }
        }

        /// <summary>The scan decided something about its own outcome (source lost → interrupted; Ctrl+C → interrupted;
        /// analysis failures → failed): recorded for <see cref="FinishScan"/>. Later notes replace earlier ones.</summary>
        internal static void NoteScanOutcome(string outcome, string reason) { _scanOutcome = outcome; _scanReason = reason; }

        /// <summary>An id'd message for the record's messages channel, which a hub renders. A condition a person
        /// must be told about by name — a full disk — says so here, not only inside the reason's prose: the hub
        /// otherwise falls back to "the last scan stopped", which tells nobody anything (restfulbee, 2026-12-15).
        /// Replaces an earlier message with the same id; nothing is recorded when no record is pending.</summary>
        internal static void NoteMessage(string id, string text, string? action = null)
        {
            if (_scan == null || string.IsNullOrEmpty(id)) return;
            _scan.Messages.RemoveAll(m => m.Id == id);
            _scan.Messages.Add(new StoreResultMessage { Id = id, Text = text, Action = action });
        }

        /// <summary>T18a-d: a store-authoritative scan published the triple derived from the store (at a checkpoint or at the end). The scan's
        /// pending record carries what the LAST publication wrote; a failed publication says so (the store is ahead of the files, T07) and
        /// names its cause. FinishScan writes it at the process boundary.</summary>
        internal static void NoteScanExport(ExportReport rep, Exception? error)
        {
            if (_scan == null) return;
            bool ok = error == null && rep.Published;
            _scan.Export = new StoreResultExport
            {
                Performed = ok, Generation = ok ? rep.Generation : (long?)null,
                Catalog = ok ? Describe(rep.OutPath) : null, Sidecar = ok ? Describe(rep.SidecarPath) : null,
                Companion = ok && rep.Companion ? Describe(rep.CompanionPath) : null,
            };
            // The store block was read at the last flush; a publication after it can have advanced the generation (the edge
            // version stamp does). The publication knows the generation it published at, so the record ends on that one.
            if (ok && !_scan.NoStore) _scan.Store.Generation = rep.Generation;
            _scan.Messages.RemoveAll(m => m.Id == "publish-failed" || m.Id == "publication-off");
            if (rep.PublicationOff && error == null)
            {
                _scan.Messages.Add(new StoreResultMessage { Id = "publication-off", Text = "publication is off (config publish false / --no-publish): the store is the only output; no catalog, sidecar or mbxedges.v1.json was written" });
                return;
            }
            if (!ok) _scan.Messages.Add(new StoreResultMessage
            {
                Id = "publish-failed",
                Text = "The files were not published from the store (" + (error?.Message ?? "the export did not publish") + "). "
                    + global::Truedat.Program.PublicationRecovery,
            });
        }

        /// <summary>--defer-publish: the store was written and the files were left as they were on purpose. Not a failed publication.</summary>
        internal static void NoteScanDeferred()
        {
            if (_scan == null) return;
            _scan.Export = new StoreResultExport { Performed = false };
            _scan.Messages.RemoveAll(m => m.Id == "publish-failed" || m.Id == "publication-off" || m.Id == "publication-deferred");
            _scan.Messages.Add(new StoreResultMessage { Id = "publication-deferred", Text = "publication deferred (--defer-publish): the store was written and the published files were not touched; " + StoreScan.ScanPublishes });
        }

        /// <summary>The final write, from the process boundary — EXACTLY ONCE: the pending record is cleared on the way out,
        /// so Main's finally after its crash catch is a no-op and cannot overwrite the CLR exit code with 0 (keeper recovery
        /// packet, item 4). Precedence: a store write failure is a failed verb whatever the exit code (the catalog is complete;
        /// the STORE verb is not); then what the scan noted; then the exit code — 0 is completed, anything else failed with a
        /// plain sentence. Null when no scan record is pending.</summary>
        internal static string? FinishScan(int exitCode)
        {
            var rec = _scan; var store = _scanStore ?? _scanRecordAt;
            if (rec == null || store == null) return null;
            ApplyPaths(rec);
            string outcome, reason;
            if (_scanStoreFailure != null) { outcome = OutcomeFailed; reason = _scanStoreFailure; }
            else if (_scanOutcome != null) { outcome = _scanOutcome; reason = _scanReason ?? ""; }
            else if (exitCode == 0) { outcome = OutcomeCompleted; reason = ""; }
            else { outcome = OutcomeFailed; reason = $"truedat exited {exitCode}; see the console output"; }
            var path = Write(store, rec, exitCode, outcome, reason.Length == 0 ? null : reason);
            ResetScanForTest();
            return path;
        }

        /// <summary>Self-test only: forget a pending scan so one process can exercise several.</summary>
        internal static void ResetScanForTest() { _scan = null; _scanStore = null; _scanRecordAt = null; _listTally = null; _scanStoreFailure = null; _scanNotKept = null; _scanOutcome = null; _scanReason = null; }

        /// <summary>
        /// The scan's record, from the SCAN-WIDE sink tally (<see cref="ScanSink.Total"/>: every checkpoint flush and the final
        /// one summed — a per-flush report would carry only the last flush's counts, TDA review P2a). Written by
        /// <see cref="ScanSink.Flush"/> itself (so a flush is self-contained and names its record) and again by the scan after
        /// the companion step, with the companion named by hash — latest wins. Both are PROVISIONAL ("interrupted", exit code
        /// null, until <see cref="FinishScan"/>); a failed final store write is final on its own. <c>export.performed</c> is
        /// false until T18 moves the scan's save onto the publisher: today the scan writes a v1 catalog. Never throws.
        /// </summary>
        internal static string? WriteScan(string? storePath, ScanSinkReport r, bool edgesOn, string? companionPath, string? startedUtc = null)
        {
            if (storePath == null) return null;
            BeginScan(storePath, startedUtc ?? DateTime.UtcNow.ToString("o"));
            var rec = _scan!; var fullStore = _scanStore!;
            if (startedUtc != null) rec.StartedUtc = startedUtc;
            RefreshScanFacts(rec, fullStore, r, edgesOn);
            rec.Export = new StoreResultExport { Performed = false, Companion = companionPath != null ? Describe(companionPath) : null };
            // Exit code stays NULL here either way: the process has not finished; FinishScan writes the real one.
            var path = _scanStoreFailure == null
                ? Write(fullStore, rec, null, OutcomeInterrupted, ProvisionalReason)
                : Write(fullStore, rec, null, OutcomeFailed, _scanStoreFailure);
            r.ResultPath = path;
            return path;
        }

        /// <summary>codex rescan 2026-10-23 R7: a STOP's own final write of the scan record. The explicit stop paths save and then end the
        /// process past Main's finally (Environment.Exit, or the OS after a close handler), so the record on disk stayed PROVISIONAL —
        /// export.performed false, exit code null, stale store facts — while the store and the files were saved. The stop seals it:
        /// the committed store facts and the scan-wide tally refreshed, the LAST publication kept exactly as <see cref="NoteScanExport"/>
        /// left it (never reset), outcome interrupted (a store write failure still outranks it), the exit code the stop knows — 130 from
        /// the scan's own handler, null for a native close — and the stop's own sentence. Sealed: the pending record is cleared, so a
        /// later <see cref="FinishScan"/> or <see cref="WriteScan"/> cannot rewrite it completed/0. Null when no scan record is pending.</summary>
        internal static string? FinishStoppedScan(string? storePath, ScanSinkReport r, bool edgesOn, string? companionPath, int? exitCode, string reason)
        {
            var rec = _scan; var fullStore = _scanStore;
            if (rec != null && rec.NoStore && _scanRecordAt != null) return SealStoppedWithoutStore(rec, exitCode, reason);
            if (storePath == null || rec == null || fullStore == null) return null;
            RefreshScanFacts(rec, fullStore, r, edgesOn);
            ApplyPaths(rec);
            if (rec.Export.Companion == null && companionPath != null && File.Exists(companionPath)) rec.Export.Companion = Describe(companionPath);
            var path = SealStopped(rec, fullStore, exitCode, reason);
            ResetScanForTest();
            return path;
        }

        /// <summary>A stop that JOINED the scan's final writes (ScanStop.EndFinal): the pending record already carries the final flush's
        /// facts (WriteScan) and the last publication (NoteScanExport); it is sealed as the stop's — interrupted (or failed, when the
        /// scan noted a failure), the exit code the stop knows — and cleared, so Main's finally (which an Environment.Exit skips
        /// anyway) rewrites nothing. Null when no scan record is pending.</summary>
        internal static string? FinishStoppedAfterFinal(int? exitCode, string reason)
        {
            var rec = _scan; var fullStore = _scanStore;
            if (rec != null && rec.NoStore && _scanRecordAt != null) return SealStoppedWithoutStore(rec, exitCode, reason);
            if (rec == null || fullStore == null) return null;
            ApplyPaths(rec);
            // The final store flush may have been SKIPPED (a persistent checkpoint failure) so no flush refreshed the record: the committed
            // generation and the scan-wide tally are read now, the export block kept as the last publication left it (codex Cli.Persistent).
            RefreshScanFacts(rec, fullStore, ScanSink.Total, Program._stageOpts.Edges);
            var path = SealStopped(rec, fullStore, exitCode, reason);
            ResetScanForTest();
            return path;
        }

        /// <summary>A stop of a scan with no store: there are no store facts to refresh and no publication to keep — the record takes
        /// the list's counts as they stand and the stop's outcome, and is cleared so the boundary cannot rewrite it completed.</summary>
        static string? SealStoppedWithoutStore(StoreResultFile rec, int? exitCode, string reason)
        {
            ApplyPaths(rec);
            var path = SealStopped(rec, _scanRecordAt!, exitCode, reason);
            ResetScanForTest();
            return path;
        }

        /// <summary>The stop's outcome precedence: a store write failure, then a failure the scan noted (a persistently failed or failed
        /// stop checkpoint — the pending work is NOT on disk, and "interrupted" would read as saved), else interrupted.</summary>
        static string? SealStopped(StoreResultFile rec, string fullStore, int? exitCode, string reason)
        {
            BeforeStoppedSealForTest?.Invoke();
            if (_scanStoreFailure != null) return Write(fullStore, rec, exitCode, OutcomeFailed, _scanStoreFailure + "; " + reason);
            if (_scanOutcome == OutcomeFailed) return Write(fullStore, rec, exitCode, OutcomeFailed, string.IsNullOrEmpty(_scanReason) || _scanReason == reason ? reason : _scanReason + "; " + reason);
            return Write(fullStore, rec, exitCode, OutcomeInterrupted, reason);
        }

        /// <summary>The record's facts from the store and the scan-wide tally — shared by the flush's provisional write and the stop's
        /// sealing write. Touches nothing about the export block.</summary>
        static void RefreshScanFacts(StoreResultFile rec, string fullStore, ScanSinkReport r, bool edgesOn)
        {
            rec.Store = new StoreResultStore { Path = fullStore, TruedatVersion = VersionInfo.Display };
            try
            {
                if (File.Exists(fullStore))
                {
                    using (StoreLog.Quiet())
                    using (var os = OpenStore.Open(fullStore, create: false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    {
                        rec.Store.SchemaVersion = SchemaMigrator.ReadVersion(os.Db);
                        rec.Store.Generation = os.Dal.Generation();
                    }
                }
            }
            catch (Exception ex) { StoreLog.Warn($"store-result: store not readable for the record ({ex.Message})"); }
            // Keeper 099: the scan's RESOLVED array flag (the persistence gate it set before any write) and the rows the sticky rule kept
            // arrays on while that flag was off — the tally over every flush. Edges on/off stays the companion's presence + detail.edgesOn.
            rec.Capture = new StoreResultCapture
            {
                EdgeArrays = global::Truedat.Edges.EdgeStore.CaptureArraysDefault ? "on" : "off",
                StickyRowsRefreshed = r.StickyRowsRefreshed,
            };
            rec.Detail = new Dictionary<string, long>
            {
                ["entries"] = r.Entries, ["failures"] = r.Failures, ["unchanged"] = r.Unchanged, ["remeasured"] = r.Remeasured, ["drift"] = r.Drift,
                ["contentReplaced"] = r.ContentReplaced, ["entitiesCreated"] = r.EntitiesCreated, ["edges"] = r.Edges, ["edgesFailed"] = r.EdgesFailed,
                ["edgesOn"] = edgesOn ? 1 : 0, ["elapsedMs"] = r.ElapsedMs, ["checkpointFailures"] = r.CheckpointFailures, ["spillsLost"] = r.SpillsLost,
                ["supersededPruned"] = r.SupersededPruned,
                // Operator 2026-10-22: the outcome buckets — one per entry, summing to `entries` (EntryBuckets names them all).
                ["described"] = r.Described, ["rekeyed"] = r.ContentRekeyed, ["edited"] = r.Edited, ["confirmed"] = r.Confirmed, ["filled"] = r.Filled,
                ["copyOnly"] = r.CopyOnly, ["stale"] = r.Stale, ["unrooted"] = r.Unrooted, ["unstorable"] = r.Unstorable, ["cacheHitKeys"] = r.CacheHitKeys,
            };
            _scanNotKept = NotKeptNote(r.Stale, r.Unrooted, r.Unstorable);
            if (r.Accounted != r.Entries) StoreLog.Error($"store accounting: the outcome buckets sum to {r.Accounted} of {r.Entries} entries ({r.Buckets})");
            if (!r.Ok) _scanStoreFailure = "store write failed: " + (r.Error ?? "unknown");
            else if (r.SpillsLost > 0) _scanStoreFailure = $"store write lost {r.SpillsLost} edge fold(s): the spilled fold could not be read back when writing (recorded as failed edges runs; --refresh re-analyses them)";
        }

        /// <summary>Beside the store: <c>&lt;store directory&gt;/store-result.json</c>.</summary>
        internal static string PathFor(string storePath)
            => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(storePath)) ?? ".", StoreResultFile.FileName);

        internal static StoreResultFile Begin(string verb)
            => new StoreResultFile { Verb = verb, StartedUtc = DateTime.UtcNow.ToString("o") };

        /// <summary>A file's path, SHA-256 (64 lower-case hex) and length; null when it does not exist.</summary>
        internal static StoreResultFileRef? Describe(string? path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return new StoreResultFileRef { Path = path!, Sha256 = Publication.Sha256Hex(path!), Bytes = new FileInfo(path!).Length };
        }

        /// <summary>
        /// Finish and write the record atomically (temp + rename, UTF-8 without BOM). Never throws into the verb — a
        /// record that cannot be written is logged, because the verb's own outcome must not become the record's.
        /// Returns the path written, or null.
        /// </summary>
        internal static string? Write(string? storePath, StoreResultFile r, int? exitCode, string outcome, string? reason = null)
        {
            r.ExitCode = exitCode; r.Outcome = outcome; r.Reason = reason;
            r.WrittenUtc = DateTime.UtcNow.ToString("o");
            r.FinishedUtc = exitCode.HasValue ? r.WrittenUtc : null;   // the agreed rule: a finish that has not happened is null
            // A verb that fails names its failure under the same ids a scan does.
            if (outcome == OutcomeFailed && !string.IsNullOrEmpty(reason) && exitCode is int code && global::Truedat.Failure.KindForExit(code) is global::Truedat.Failure.Kind kind
                && !r.Messages.Exists(m => m.Id.StartsWith(global::Truedat.Failure.Family, StringComparison.Ordinal)))
                r.Messages.Add(new StoreResultMessage { Id = global::Truedat.Failure.IdFor(kind), Text = reason! });
            if (string.IsNullOrWhiteSpace(storePath)) { StoreLog.Warn("store-result.json not written: no store path"); return null; }
            string path;
            try { path = PathFor(storePath!); } catch (Exception ex) { StoreLog.Warn($"store-result.json not written: {ex.Message}"); return null; }
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { StoreLog.Warn($"store-result.json not written: {dir} does not exist"); return null; }
            var tmp = path + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 14))
                using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true }))
                {
                    w.WriteStartObject();
                    w.WriteString("kind", StoreResultFile.KindValue);
                    w.WriteNumber("schemaVersion", StoreResultFile.SchemaVersionValue);
                    w.WriteString("verb", r.Verb);
                    w.WriteString("startedUtc", r.StartedUtc);
                    if (r.FinishedUtc == null) w.WriteNull("finishedUtc"); else w.WriteString("finishedUtc", r.FinishedUtc);
                    w.WriteString("writtenUtc", r.WrittenUtc);
                    if (r.ExitCode.HasValue) w.WriteNumber("exitCode", r.ExitCode.Value); else w.WriteNull("exitCode");
                    w.WriteString("outcome", r.Outcome);
                    if (r.Reason == null) w.WriteNull("reason"); else w.WriteString("reason", r.Reason);
                    // Hub contract (2026-11-21, additive): where this run's working files are — the hub's utility lists them from this,
                    // never re-deriving the rule. The folder actually used (the catalog folder after a fallback); ABSENT — not empty,
                    // not null — when the run settled none.
                    var workFolder = global::Truedat.WorkFolder.Current;
                    if (!string.IsNullOrEmpty(workFolder)) w.WriteString("workFolder", workFolder);
                    if (r.NoStore)
                    {
                        // No store in force: there is none to describe and nothing was published from one. Null, not empty objects —
                        // "export.performed false" beside a store means the files are behind it, which is not this.
                        w.WriteNull("store");
                        w.WriteNull("export");
                    }
                    else
                    {
                    w.WriteStartObject("store");
                    w.WriteString("path", r.Store.Path);
                    if (r.Store.SchemaVersion.HasValue) w.WriteNumber("schemaVersion", r.Store.SchemaVersion.Value); else w.WriteNull("schemaVersion");
                    if (r.Store.Generation.HasValue) w.WriteNumber("generation", r.Store.Generation.Value); else w.WriteNull("generation");
                    w.WriteString("truedatVersion", r.Store.TruedatVersion);
                    w.WriteEndObject();
                    w.WriteStartObject("export");
                    w.WriteBoolean("performed", r.Export.Performed);
                    if (r.Export.Generation.HasValue) w.WriteNumber("generation", r.Export.Generation.Value); else w.WriteNull("generation");
                    WriteRef(w, "catalog", r.Export.Catalog);
                    WriteRef(w, "sidecar", r.Export.Sidecar);
                    WriteRef(w, "companion", r.Export.Companion);
                    w.WriteEndObject();
                    }
                    // Hub contract (2026-12-12, additive): a scan's count of what a rescan would improve. Null = not known, never 0;
                    // no block in another verb's record.
                    if (r.Verb == "scan" || r.Verb == VerbScanList)
                    {
                        w.WriteStartObject("analysis");
                        WriteCount(w, "tracks", r.AnalysisTracks); WriteCount(w, "behindThisBuild", r.AnalysisBehind);
                        w.WriteEndObject();
                    }
                    if (r.Paths is StoreResultPaths l)
                    {
                        if (l is StoreResultFolder folder)
                        {
                            w.WriteStartObject("folder");
                            w.WriteStartArray("roots");
                            foreach (var root in folder.Roots) w.WriteStringValue(root);
                            w.WriteEndArray();
                            WriteCount(w, "found", folder.Found);
                        }
                        else
                        {
                            var list = (StoreResultList)l;
                            w.WriteStartObject("list");
                            w.WriteString("path", list.Path);
                            WriteCount(w, "listed", list.Listed);
                        }
                        WriteCount(w, "analyzed", l.Analyzed); WriteCount(w, "current", l.Current);
                        WriteCount(w, "excluded", l.Excluded); WriteCount(w, "failed", l.Failed); WriteCount(w, "notFound", l.NotFound);
                        WriteCount(w, "skipped", l.Skipped); WriteCount(w, "notExamined", l.NotExamined);
                        w.WriteStartArray("outcomes");
                        foreach (var o in l.Outcomes)
                        {
                            w.WriteStartObject();
                            w.WriteString("path", o.Path); w.WriteString("outcome", o.Outcome); w.WriteString("reason", o.Reason);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                        w.WriteNumber("outcomesOmitted", l.OutcomesOmitted);
                        if (l is StoreResultFolder walk)
                        {
                            lock (walk)
                            {
                                w.WriteStartArray("neverScanned");
                                foreach (var o in walk.NeverScanned)
                                {
                                    w.WriteStartObject();
                                    w.WriteString("path", o.Path); w.WriteString("kind", o.Kind); w.WriteString("reason", o.Reason);
                                    w.WriteEndObject();
                                }
                                w.WriteEndArray();
                                w.WriteNumber("neverScannedOmitted", walk.NeverScannedOmitted);
                                w.WriteStartObject("otherFiles");
                                foreach (var kv in walk.OtherFiles) w.WriteNumber(kv.Key, kv.Value);
                                w.WriteEndObject();
                            }
                        }
                        w.WriteEndObject();
                    }
                    if (r.Capture != null)
                    {
                        w.WriteStartObject("capture");
                        w.WriteString("edgeArrays", r.Capture.EdgeArrays);
                        w.WriteNumber("stickyRowsRefreshed", r.Capture.StickyRowsRefreshed);
                        w.WriteEndObject();
                    }
                    if (r.Coverage != null)
                    {
                        w.WriteStartObject("coverage");
                        w.WriteNumber("tracks", r.Coverage.Tracks); w.WriteNumber("withEdges", r.Coverage.WithEdges); w.WriteNumber("withHpcp", r.Coverage.WithHpcp);
                        w.WriteNumber("speechLikely", r.Coverage.SpeechLikely); w.WriteNumber("excluded", r.Coverage.Excluded);
                        w.WriteEndObject();
                    }
                    w.WriteStartArray("messages");
                    foreach (var m in r.Messages)
                    {
                        w.WriteStartObject();
                        w.WriteString("id", m.Id); w.WriteString("text", m.Text);
                        if (m.Action == null) w.WriteNull("action"); else w.WriteString("action", m.Action);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    if (r.Detail != null)
                    {
                        w.WriteStartObject("detail");
                        foreach (var kv in r.Detail) w.WriteNumber(kv.Key, kv.Value);
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                    w.Flush();
                    fs.Flush(true);
                }
                if (File.Exists(path)) RetryReplace(path, () => File.Replace(tmp, path, null), Thread.Sleep);
                else File.Move(tmp, path);
                return path;
            }
            catch (Exception ex)
            {
                try { File.Delete(tmp); } catch { }
                StoreLog.Error($"store-result.json not written: {path} (HRESULT 0x{ex.HResult:X8}): {ex.Message}");
                return null;
            }
        }

        // Only retry the atomic swap of the already flushed receipt. Errors 1176 and 1177
        // can mean files have moved, so retrying those could lose the previous receipt.
        internal static void RetryReplace(string path, Action replace, Action<int> wait)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { replace(); return; }
                catch (IOException ex)
                {
                    StoreLog.Debug($"Replace {path} failed on attempt {attempt} (HRESULT 0x{ex.HResult:X8})");
                    if (attempt >= 4 || !IsTransientReplaceError(ex.HResult)) throw;
                    wait(25 << (attempt - 1));
                }
            }
        }

        static bool IsTransientReplaceError(int hr) =>
            hr == unchecked((int)0x80070020)    // sharing violation
            || hr == unchecked((int)0x80070021) // lock violation
            || hr == unchecked((int)0x80070497); // unable to remove the replaced file

        static void WriteCount(Utf8JsonWriter w, string name, long? v) { if (v.HasValue) w.WriteNumber(name, v.Value); else w.WriteNull(name); }

        static void WriteRef(Utf8JsonWriter w, string name, StoreResultFileRef? f)
        {
            if (f == null) { w.WriteNull(name); return; }
            w.WriteStartObject(name);
            w.WriteString("path", f.Path);
            if (f.Sha256 == null) w.WriteNull("sha256"); else w.WriteString("sha256", f.Sha256);
            w.WriteNumber("bytes", f.Bytes);
            w.WriteEndObject();
        }

        // Keep reading this version even if the writer replaces it with the final receipt.
        internal static FileStream OpenSnapshot(string path) =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        /// <summary>Read a record back (the self-tests and <c>--store-info</c>). False for a missing, malformed, or
        /// other-kind file; never throws.</summary>
        internal static bool TryRead(string path, out StoreResultFile r)
        {
            r = new StoreResultFile();
            try
            {
                using var snapshot = OpenSnapshot(path);
                using var doc = JsonDocument.Parse(snapshot);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (!root.TryGetProperty("kind", out var k) || k.GetString() != StoreResultFile.KindValue) return false;
                if (!root.TryGetProperty("schemaVersion", out var sv) || sv.GetInt32() != StoreResultFile.SchemaVersionValue) return false;
                r.Verb = Str(root, "verb"); r.StartedUtc = Str(root, "startedUtc"); r.FinishedUtc = NullableStr(root, "finishedUtc"); r.WrittenUtc = Str(root, "writtenUtc");
                r.ExitCode = root.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : (int?)null;
                r.Outcome = Str(root, "outcome"); r.Reason = NullableStr(root, "reason");
                r.WorkFolder = NullableStr(root, "workFolder");
                if (root.TryGetProperty("store", out var s) && s.ValueKind == JsonValueKind.Object)
                    r.Store = new StoreResultStore
                    {
                        Path = Str(s, "path"), TruedatVersion = Str(s, "truedatVersion"),
                        SchemaVersion = s.TryGetProperty("schemaVersion", out var ssv) && ssv.ValueKind == JsonValueKind.Number ? ssv.GetInt32() : (int?)null,
                        Generation = s.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : (long?)null,
                    };
                r.NoStore = root.TryGetProperty("store", out var ns) && ns.ValueKind == JsonValueKind.Null;
                if (root.TryGetProperty("analysis", out var an) && an.ValueKind == JsonValueKind.Object) { r.AnalysisTracks = NL(an, "tracks"); r.AnalysisBehind = NL(an, "behindThisBuild"); }
                if (root.TryGetProperty("list", out var li) && li.ValueKind == JsonValueKind.Object)
                    r.List = new StoreResultList { Path = Str(li, "path"), Listed = NL(li, "listed") };
                else if (root.TryGetProperty("folder", out li) && li.ValueKind == JsonValueKind.Object)
                {
                    r.Folder = new StoreResultFolder { Found = NL(li, "found") };
                    if (li.TryGetProperty("roots", out var roots) && roots.ValueKind == JsonValueKind.Array)
                        r.Folder.Roots = roots.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
                    if (li.TryGetProperty("neverScanned", out var nsc) && nsc.ValueKind == JsonValueKind.Array)
                        foreach (var o in nsc.EnumerateArray())
                            r.Folder.NeverScanned.Add(new StoreResultPassedOver { Path = Str(o, "path"), Kind = Str(o, "kind"), Reason = Str(o, "reason") });
                    r.Folder.NeverScannedOmitted = L(li, "neverScannedOmitted");
                    if (li.TryGetProperty("otherFiles", out var of) && of.ValueKind == JsonValueKind.Object)
                        foreach (var kv in of.EnumerateObject())
                            if (kv.Value.ValueKind == JsonValueKind.Number) r.Folder.OtherFiles[kv.Name] = kv.Value.GetInt64();
                }
                if (r.Paths is StoreResultPaths paths)
                {
                    paths.Analyzed = NL(li, "analyzed"); paths.Current = NL(li, "current"); paths.Excluded = NL(li, "excluded");
                    paths.Failed = NL(li, "failed"); paths.NotFound = NL(li, "notFound"); paths.Skipped = NL(li, "skipped");
                    paths.NotExamined = NL(li, "notExamined"); paths.OutcomesOmitted = L(li, "outcomesOmitted");
                    if (li.TryGetProperty("outcomes", out var os) && os.ValueKind == JsonValueKind.Array)
                        foreach (var o in os.EnumerateArray())
                            paths.Outcomes.Add(new StoreResultListOutcome { Path = Str(o, "path"), Outcome = Str(o, "outcome"), Reason = Str(o, "reason") });
                }
                if (root.TryGetProperty("export", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    r.Export = new StoreResultExport
                    {
                        Performed = e.TryGetProperty("performed", out var p) && p.ValueKind == JsonValueKind.True,
                        Generation = e.TryGetProperty("generation", out var eg) && eg.ValueKind == JsonValueKind.Number ? eg.GetInt64() : (long?)null,
                        Catalog = ReadRef(e, "catalog"), Sidecar = ReadRef(e, "sidecar"), Companion = ReadRef(e, "companion"),
                    };
                }
                if (root.TryGetProperty("capture", out var c) && c.ValueKind == JsonValueKind.Object)
                    r.Capture = new StoreResultCapture { EdgeArrays = Str(c, "edgeArrays"), StickyRowsRefreshed = c.TryGetProperty("stickyRowsRefreshed", out var sr) ? sr.GetInt32() : 0 };
                if (root.TryGetProperty("coverage", out var cv) && cv.ValueKind == JsonValueKind.Object)
                    r.Coverage = new StoreResultCoverage { Tracks = L(cv, "tracks"), WithEdges = L(cv, "withEdges"), WithHpcp = L(cv, "withHpcp"), SpeechLikely = L(cv, "speechLikely"), Excluded = L(cv, "excluded") };
                if (root.TryGetProperty("messages", out var ms) && ms.ValueKind == JsonValueKind.Array)
                    foreach (var m in ms.EnumerateArray())
                        r.Messages.Add(new StoreResultMessage { Id = Str(m, "id"), Text = Str(m, "text"), Action = NullableStr(m, "action") });
                if (root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    r.Detail = new Dictionary<string, long>();
                    foreach (var kv in d.EnumerateObject()) if (kv.Value.ValueKind == JsonValueKind.Number) r.Detail[kv.Name] = kv.Value.GetInt64();
                }
                return true;
            }
            catch { return false; }
        }

        static string Str(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static string? NullableStr(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static long? NL(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : (long?)null;
        static long L(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
        static StoreResultFileRef? ReadRef(JsonElement o, string name)
        {
            if (!o.TryGetProperty(name, out var f) || f.ValueKind != JsonValueKind.Object) return null;
            return new StoreResultFileRef { Path = Str(f, "path"), Sha256 = NullableStr(f, "sha256"), Bytes = L(f, "bytes") };
        }
    }
}
