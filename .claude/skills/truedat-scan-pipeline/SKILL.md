---
name: truedat-scan-pipeline
description: The scan pipeline — RunSourceWorkers fan-out, resample-once, source staging, hash-only mode, the cache tiers and re-extract gate, scan health. Read before touching staging, the cache tiers, the fan-out or ClassifyTrackHealth.
---

## Review decisions during a scan

After confirming presence, call `ReviewSkipReason` before the XML and file-list/folder cache gates. A returned removal or changed corrupt file gets a fresh attempt. Bypass the old failure CSV and the path cache for that attempt. Compare the exact UTC timestamp and size, then check the whole-file SHA-256 only for a confirmed corrupt version with matching metadata. Keep file reads outside the shared ledger lock.

An unchanged decision survives `--retry-errors`. Keep plain ignores across changes. Report a confirmed absence separately when the root is reachable. Never infer a removal from an unavailable root. Flush decision history even when no active records remain.

A changed file with an undecided failure is let through by `ReviewSkipReason` with its record left in place. An analysis clears the record and a new failure replaces it, so a scan stopped in between loses nothing. `--retry-errors` lets through an `auto` conclusion only when its record holds no `size` and `modifiedUtc`.

A corrupt decision whose file is gone ends once, after the workers and before the ledger is written (`EndCorruptDecisionsOfGoneFiles`), never at the missing-file check: the library may no longer list the path, and a folder walk never meets it.

## Concurrent hashing in mood analysis

The per-track fan-out lives in **`RunSourceWorkers`** — one shared helper called from all three scan paths (MoodsMode, `--file-list`, `--analyze-file`). It launches Essentia + `ComputeFileMd5` (`--file-md5` only; the task returns null otherwise) + `ComputeFingerprintV1` + `ComputeAudioStreamSha256FromFile` + `ComputeBitUsage` (Phase 2.5) + `ComputeHfAnalysis` (Phase 3+5, produces both `hfEnergyRatio` and `hfSpectralStructure` from one ffmpeg pipe) + SMFM concurrently via `Task.Run` + `Task.WaitAll`, returns a `WorkerResults` bundle. Wall-clock is ~`max(analysis, slowest-task)` per track. The `extractTags` parameter controls whether `ExtractFileTags` runs (false for MoodsMode — iTunes XML supplies metadata; true for `--file-list` / `--analyze-file`). `knownDurationSec > 0` short-circuits the bitUsage TagLib re-parse for callers that already have duration. All workers read from `src.Path` (the staged copy if staging happened, the original otherwise). All managed hashes are pure-managed (no subprocess), no path-escape exposure. The `audioStreamSha256` task hashes the TagLib invariant audio region with SHA-256 — content-stable, portable, fast (SHA-NI hardware accel). `ComputeBitUsage` and `ComputeHfAnalysis` are the subprocess-bearing tasks (each is a single ffmpeg pipe) — both silently return null when ffmpeg.exe is absent, so the worker still completes. Phase 5 consolidated the prior two-ffmpeg `hfEnergyRatio` pipeline into a single ffmpeg pipe feeding a managed-FFT loop, netting −1 subprocess per applicable track vs Phase 3.

## Resample once (hi-res)

A source above 44.1 kHz (mono or stereo, ffmpeg present) is converted **once** to a 44.1 kHz 32-bit float WAV in the stage dir (`ResampleTo44k`, ffmpeg `aresample=resampler=soxr:precision=28`) and the extractor analyses that copy (`AnalyzeWithEssentia`, deleted in `finally`). The extractor analyses at 44.1 kHz anyway but otherwise resamples the file five channel-times with libsamplerate 0.1.8's medium converter — measured 2x slower at 48 kHz, ~3x at 88.2/96, ~5x at 176.4/192. Measured on a set of hi-res files: no key, scale, BPM or speech-verdict change, `replay_gain`/`length` unchanged, and median drift under 0.3% of the interquartile range per consumed field, so the faster path is taken. Two rules that make it safe: **soxr, not ffmpeg's default resampler** (the default flipped a weak tempo 3:2 in the spike; soxr did not), and **32-bit float, not 16-bit** (quantising would itself move the low-level features). **The authenticity checks (`ComputeBitUsage`, `ComputeHfAnalysis`) and the identity hashes still read the ORIGINAL file** — native rate and untouched samples are their whole point — which is why the conversion lives at the extractor call, not in source staging. More than two channels keeps the downmix retry path; below 44.1 kHz is left alone; no ffmpeg means the original goes to the extractor as before. Existing catalog entries are never re-analysed for this (cache hits), so a library holds both kinds of hi-res values until a track is re-analysed for some other reason.

**How long a conversion may run, and when it is not started.** The resample, the stereo downmix and the two standalone conversion utilities all wait through one helper (`WaitForConversion` → `SubprocessWait.WhileProgressing`). There is no fixed wall-clock cap: the work is proportional to the track's length, so the cap that used to apply (300 s) fired on the longest tracks after spending the 300 s, and the fallback is the slow path. A conversion is stopped when it makes no progress (CPU, bytes read or written) for the extractor watchdog's own stall window, or when it has run longer than the track itself lasts (`ConversionCeilingMs`, never less than the old 300 s) — progress alone cannot tell a long job from ffmpeg spinning on a damaged file, and a conversion slower than real time has already lost to analyzing the original. The resample is also not started when its copy would not fit: the copy is uncompressed float, so its size is known from the track's length (`ResampledBytes`), and `ResampleFits` checks it against the staging volume's free space less a headroom and less what conversions already running were promised (`_conversionReservedBytes`). A copy that does not fit prints a NOTE and the original is analyzed. An unknown length makes no size estimate (the conversion then runs and its own failure covers a full disk), and its ceiling comes from the file's size at the lowest bitrate audio is commonly kept at — a conversion is never without a ceiling. A float WAV past 4 GiB is read in full by the extractor (measured), so the output container needs no change for long tracks.

## Source staging

`OpenStagedSource` copies the file once to `%TEMP%\.truedat-stage\<guid>.<ext>` and points every worker at the local copy when the source is on a remote share or has a non-ASCII path: UNC (`\\server\share\…`, method `staged`), mapped network drive (drive letter where `DriveInfo.DriveType == Network`, method `staged`), or local non-ASCII path (method `staged-fallback`). Local-ASCII paths pass through directly. Net: 1× full network read per track instead of ~3× full + ≥3× partial. The GUID name is always ASCII (extension sanitized to `.bin` when the source ext isn't ASCII printable), so the non-ASCII / 8.3-disabled footgun disappears for free. `--no-stage` opts out; `--stage-dir <path>` overrides the staging directory (default `%TEMP%\.truedat-stage`). Steady-state disk footprint = at most `parallel_worker_count` staged files (per-track `using var src` / `try/finally` cleans up); orphans from killed scans are swept at the next startup by `CleanupOrphanedFiles`. The sweep deletes only a file whose whole name is one truedat writes (`IsStageFileName` in the stage folder, `IsLinkFileName` in a `.truedat-tmp` link folder; a new name written to either folder is added to its test), and does not sweep a `.truedat-tmp` that is a link to another folder (`IsLinkToAnotherFolder`). Single-instance is still the design, but it is now *enforced at the sweep* rather than merely asserted (I-3): `ShouldSweepOrphans` refuses the whole sweep when `CountSiblingTruedatProcesses() > 0` (warning to stderr), and `IsSweepableOrphan` additionally spares any file touched within `OrphanMinAge` (60 min) — two guards because each covers the other's blind spot (blocked process enumeration; a sibling on another machine sharing a stage dir). `--stage-dir` now isolates **two** of the three sweep targets: staged copies and the multi-channel downmix WAVs (`DownmixToStereo` writes into `_stageOpts.StageDir`, not `%TEMP%` — the old hard-coded `%TEMP%` meant a second run deleted a live run's in-flight downmix and the failure landed in `mbxmoods-errors.csv` looking like a corrupt track). The third, `<drive>\.truedat-tmp` hardlinks, is **not relocatable** — a hardlink cannot cross volumes — so it depends on those two guards; the `TryCreateHardlink` *fallback* candidate does follow `--stage-dir`. Cross-machine scaling is `--chunk M/N`, not concurrent same-library. The original source path stays the cache key, JSON output path, and errors-CSV identifier — the GUID staging name never leaks out of the worker fan-out.

Mapped-drive detection is per-root memoized in `_networkDriveCache` (ConcurrentDictionary, FNV root → bool, failures cached as false). `SourceHandle.SourceLastWriteUtc` snapshots the source mtime inside `OpenStagedSource` before `File.Copy`, as the direct read takes it before its read — the scan modes record `TrackEntry.LastModified` from this snapshot, so a write to the source during the copy or after it can't make the recorded mtime newer than the analyzed audio, and the next scan sees the file changed. End-of-scan `EmitStagingSummary` prints `staging: N staged [, M direct-fallback]` and warns to stderr when >5% of attempted stages fell back to direct read (wedged stage-dir surfaces visibly instead of silently slow).

## Hash-only mode (offline NDJSON manifest)

`--hash-only --level fingerprint|stream --file-list <paths.txt> --output <manifest.ndjson>` runs identity-only passes without Essentia and writes one envelope per file to an NDJSON manifest. Each run replaces the manifest (`FileMode.Create`). Used by the determinism rig at `tools/verify-audiosha-determinism.ps1`.

Envelope shape is defined by `BuildIdentityOnlyEnvelope` in `Program.cs`. It has no external consumers — when the rig and the format need to evolve, evolve them together.

## Cache hierarchy & re-extract gate

All four scan modes — `MoodsMode` (default iTunes-XML), `--folder`, `--file-list`, `--analyze-file` — check the cache in this order before falling through to Essentia:

1. **Path + mtime + recorded size** (`SameFileMetadata`, `TruncateToSeconds` equality) — the fastest path. If a size is recorded, it must match even when the time is unchanged. A change falls through to the content checks. Returns `(cached)` / `[CACHED]`. **Does NOT open a staging handle** — no body read happens, so a UNC tier-1 hit is free. The file is not opened for its tags either: the library scan takes the text from the XML, the per-file modes keep the entry's stored text (`StoredTags`), and a genre exclusion rule is matched on the stored genre (`GenreForExclusion`; `--analyze-file` checks its one file's genre before the catalog is loaded, so it still reads the tag). The folder walk hands each folder's listing to `DirStatCache.Seed`, so the stat is answered without a second listing.
1.5. **Path + head-64k quick tier** (`(cached·head)` / `[CACHED·head]`, default ON, `--no-quick-cache` opts out) — when path matches but time or size changed, recompute `fingerprint.v1` (TagLib parse + 64 KB head hash, ~1 ms, on the **original** path — no staging, which would copy the whole file). `IsTagsOnlyChange` accepts when the fresh and stored fingerprints agree on `audioHead64kMd5` (measured from `InvariantStartPosition`, so a tag write can't move it) plus codec/sampleRate/channels/bitDepth and durationMs within 500 ms. On a hit: reuse Essentia features, refresh `fingerprint.v1`, and **clear `fileMd5`** (the whole-file MD5 is stale after a tag write and recomputing it needs the full read this tier exists to avoid — `--verify --backfill --backfill-level identity --file-md5` refills it). Any mismatch falls through to tier 2. This is the fast path for a post-retag rescan: ~64 KB/track instead of a full audio-hash read. Residual risk: an in-place audio edit past the first 64 KB that preserves duration and codec props slips through — deliberate tampering, which `--verify` (full SHA) still catches; the durable `audioStreamSha256` in the JSON is untouched.
2. **Path + audioStreamSha256** (`(cached·sha)` / `[CACHED·sha]`) — when path matches but time or size changed and the quick tier didn't fire (or `--no-quick-cache`), recompute `audioStreamSha256` (SHA256Cng / SHA-NI). If it matches the cached value, audio bytes are unchanged (just tags). Reuse Essentia features, refresh `lastModified` + `fileMd5` + `fingerprint.v1` (the tag-affected fields).
4. **Cross-SHA** (`moodShaIndex`, `(cached·sha)` / `[CACHED·sha]`) — different path, invariant audio region matches (covers clean moves, copies with preserved mtimes, and moved-plus-tag-edited files alike). Re-keys old → new path; recomputes `fileMd5` + `fingerprint.v1`. (There is no tier 3: cross-SHA covers everything a cross-MD5 tier would. The number 4 is kept so hit tags stay readable.) In the library scan, a track the catalog does not hold under its path, and whose library length is past `--max-duration` or under the short-file minimum, skips this tier: nothing of it is copied or hashed on the way to its row in `mbxmoods-skipped.csv`.

Tiers 2/4 and the cache-miss worker fan-out all route body reads through one lazily-opened staged copy via `EnsureStagedSrc()` — opened on first body read, reused for every subsequent read in the tier walk and the workers, disposed in `finally`. Within a walk the whole-file MD5 and invariant-region SHA-256 are computed in a **single read pass** (`ComputeFileMd5AndAudioSha`, memoized per track as `EnsureBodyHashes()`): tier-2's refreshed `fileMd5` and tier-4's hashes come from that one pass — worst-case tier fall-through is one full read. So a tier-2/4 hit on a UNC track copies once and amortizes that copy across the tier's hashes + the worker fan-out, instead of re-reading the same source N times across the network. `audioStreamSha256` uses `SHA256Cng` (SHA-NI hardware accel) — `SHA256.Create()` resolves to the managed implementation on net48 (no SHA-NI, ~5-10× slower).

`MoodsMode` uses `RebuildCacheEntry` (takes an `ITunesTrack` for metadata); `--folder` / `--file-list` / `--analyze-file` use `RebuildCacheEntryFromTags` (takes TagLib-derived metadata). Both delegate to `RebuildCacheEntryCore` — single source of truth for the 55-feature copy. Adding a new `TrackFeatures` field means updating one helper, not 7 inline call sites.

The plugin-driven autoscan workflow (MBXHub plugin pipes new file paths to `truedat --file-list -` or `truedat --folder ... --moods ...` after MusicBee detects new files) depends on these tiers — without them, every poll re-runs Essentia on the entire library.

Re-extract (cache miss → full Essentia) when any of these are missing:

- `DynamicRange` — pre-LRA builds.
- `LoudnessMomentary` — pre-extended-feature builds (canary for the 40-extended set).

Under `--refresh-features` (opt-in) the gate additionally treats an entry as stale when it
lacks a later group's marker: `averageLoudness` (tonal and rhythm) or `dynamicComplexity`
(harmonic texture). Both are markers because the extractor emits them
for any decodable track; `hpcp12` is deliberately **not** a marker (null on silence would
re-analyze that track every pass). A normal scan never re-analyzes for these — only
`--refresh-features` does — which is why one refresh pass populates the whole capture-once set.

The cache tiers ask **`HasCurrentEntry`** (per entry), not `HasCurrentFeatures` (per feature set):
under `--refresh` with a store and edges in force, an entry whose `audioStreamSha256` is on the store's
lacking-edges list (`StoreDal.ContentKeysLackingEdges`, loaded once per scan by `LoadEdgesStale`) is
stale too, so edge backfill is the scan's own cache-miss path — same workers, progress, ETA and saves —
never a second pipeline (a serial pass leaves most of the CPU idle). A
recorded failed fold is off the list unless `--retry-errors` (no re-analysis loop), and an entry with no
sha is never edge-stale. The store flushes at the periodic catalog save (`final: false`, which leaves
in-flight folds alone) as well as at the end.

When adding a new always-extracted field, decide whether to add it to the canary. Avoid canary conditions that depend on optional external tools — those caused infinite re-extraction loops on installs without the tool, which is why the old `audioMd5`-presence canary was removed when the binary left the default codepath.

## Scan health (pass/fail)

**No silent failures.** After the Essentia gate, every analyzed track passes through
`ClassifyTrackHealth` (pure, self-tested): a track **fails** when any component that
should have produced a value came back empty — fingerprint / `audioStreamSha256`
(TagLib refused the file), tags (per-file modes only; `DurationMs == 0` is the refusal
signature since `ExtractFileTags` swallows into an empty object), or an **applicable**
bitUsage / HF signal — or when Essentia's decoded length (`metadata.audio_properties.length`,
read into the **transient, never-persisted** `TrackFeatures.AnalyzedLengthSec`) covers
< 95% of the claimed duration (truncated file: features describe a fraction of the track).
On fail: row in `mbxmoods-errors.csv` with the `FailedComponents` column
(`decode-27%;fingerprint;sha`), **no catalog entry written** (an identity-less phantom is
what MBXHub can't index and re-queues forever), and the existing error-list skip stops
re-analysis (`--retry-errors` re-attempts). The applicability rule is what keeps the fail
list meaningful: `ComputeBitUsage`/`ComputeHfAnalysis` report `notApplicable` (no ffmpeg,
lossy/sub-24-bit codec, ≤ 44.1 kHz, **pure-silence window** — a content limitation) and
those absences never fail a track; `fileMd5` is never considered; SMFM has its own report.
Do not "simplify" the gate to plain null-checks — the tri-state exists because a silent
30 s window on a healthy 24-bit FLAC would otherwise cost the file its entry.

Throughput reporting is duration-normalized: progress line + summary
lead with `Nx realtime` (audio-seconds per wall-second; numerator = decoded length), MB/s
is the IO footnote. The ETA model is RTF-based.
