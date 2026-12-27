# Truedat Scan Output Reference

This document explains the input and output lines printed to the console when running a mood
analysis scan. It is primarily written against the **default iTunes-XML scan** (the zero-arg /
`truedat.exe "iTunes Music Library.xml"` invocation, internally `MoodsMode`) — that is the
scan the vast majority of runs use. `--file-list` and `--folder` print a much shorter one-line
summary instead of the block below; see [Other scan modes](#other-scan-modes) at the end.

## Input Lines

A scan starts with a `=== Tool Check ===` block:

| Line | Meaning |
|------|---------|
| `truedat: <version>` | The build that is running. |
| `App dir:` / `Output dir:` | Where truedat runs from, and the folder the catalog is written to. |
| `Store: <path>` | The store this scan writes, or `none — this scan writes the catalog only`. |
| `Essentia:` / `ffmpeg:` | The tools found. A missing extractor stops the scan. Without ffmpeg, multi-channel files cannot be analyzed. |
| `fpcalc:` / `Tags:` | Printed only when `--chromaprint` or `--tag-capture` is asked for, to say where fpcalc is or why nothing will be kept. |
| `Source staging: enabled, dir=<path>` | Where staged copies go. `DISABLED (--no-stage)` when you turned it off. |
| `Signal extraction: bitUsage=… hfAnalysis=… smfm=…` | Printed only when a setting differs from the default (bitUsage and HF on, SMFM off). |
| `Catalog: <path>` | The catalog a bare command would use, when one exists. |
| `Extractor: <build>` | The extractor build truedat recognized. |

Then truedat prints these lines while it loads:

| Line | Meaning |
|------|---------|
| `Loading iTunes library: <path>` | The iTunes XML file being read. |
| `Found <N> tracks` | Total `<dict>` track entries parsed from the XML — before any filtering. A track referencing the same file path as another counts twice here (see the `Output` note below). |
| `  Exclusions: <path> (<N> rule(s))` | The exclusion file in force (`mbxmoods-exclude.json`, or `--exclusions <path>`) and how many rules it holds. When the file does not exist: `  Exclusions: <path> (not present — nothing excluded)`. |
| `  Exclude playlist: <path> (<N> file(s))` | The exclusion playlist in force. `, <N> URL(s) skipped` is added when it lists stream URLs. When there is none: `  Exclude playlist: none found (mbxmoods-exclude.m3u8/.m3u)`. |
| `  WARNING: --no-exclusions — ignoring <path> for this run` | Printed instead of the two lines above when `--no-exclusions` is passed. |
| `Existing moods: <N>` | Entries already in `mbxmoods.json` (or in the store, when one is in force) from a previous run, loaded before this run's work list is built. |
| `  SHA index:  <N> entries available for tag-edit / cross-machine matching` | Size of the `audioStreamSha256 → entry` cross-index built from the existing catalog; feeds the Cross-SHA cache tier. |
| `Existing errors: <N>` | Rows loaded from `mbxmoods-errors.csv` (tracks that failed on a prior run and are skipped until the file changes or you run `--retry-errors`). With `--retry-errors`, `Errors CSV cleared (--retry-errors)` comes first. |
| `  New to catalog: up to <N> track(s) / <size> — full analysis expected (estimate; cache tiers may reduce this at scan time)` | Pre-flight estimate of tracks that will need full Essentia analysis, computed from cache membership alone (no file IO) — an upper bound, since the sha/head-64k cache tiers can still turn some of these into cache hits once the scan actually reads them. |
| `  Estimated time: <duration>  (<audio-duration> of new audio, <rtf>x realtime, <N> workers)` | Duration-based ETA from the catalog's own measured real-time factor. Reads `not estimable yet (no analyzed history to learn a rate from)` when there is no analyzed history. |

## Pre-scan filtering (exclusions, structural drops)

Four filters run over the full track list before the per-track loop begins, each printing its
own line (and each ledgering every dropped track to `mbxmoods-skipped.csv` — see
[Other Output Files](#other-output-files)):

1. **Remote stream URLs** (un-downloaded podcast-feed episodes whose XML `Location` is a
   stream URL, not a file):
   `  Skipped <N> remote stream URL(s) — listed in mbxmoods-skipped.csv (--audit lists each)`.
2. **Exclusions** — `mbxmoods-exclude.json` is the sole authority over what a scan skips for
   *policy* reasons (as opposed to "structurally cannot analyze"). Three rule kinds — `folder`,
   `genre`, `file` — each `exclude` or `include`, with `include` always winning. When any track
   is dropped:
   ```
     Excluded 340 track(s) by rule — listed in mbxmoods-skipped.csv (--audit lists each)
       genre=Podcast: 340 matched
       folder=\Old Shows\**: 0 matched   (stale rule?)
   ```
   Every rule prints its match count, always. A rule that matches zero tracks is marked
   `(stale rule?)`, which is how a renamed folder or retagged genre shows up. Under `--chunk M/N`, rule evaluation is still library-wide (so
   the match counts stay identical and trustworthy on every shard), but each shard's ledgered
   count and CSV rows are its own bucket only; the console adds a note explaining the two
   numbers legitimately disagree in that case.
3. **Video files** (extension-based):
   `  Skipped <N> video file(s) — listed in mbxmoods-skipped.csv (--audit lists each)`.
4. **Playlists / redirectors** (`.m3u`, `.m3u8`, `.pls`, `.wpl`, `.asx`, `.cue`, `.xspf`):
   `  Skipped <N> playlist / redirector file(s) — listed in mbxmoods-skipped.csv (--audit lists each)`.

The `(--audit lists each)` suffix is only appended when `--audit` was **not** passed — it's a
pointer to the flag that would have printed the per-track detail instead of just the count. With
`--audit`, each dropped track gets its own `[skipped ...] Artist - Title :: path` line and the
suffix is omitted.

Tracks dropped here are removed from the work list entirely — they are never counted in
`Processed` below, which only tallies what reaches the per-track loop. DSD files (`.dsf`,
`.dff`, `.dsd`) are **not** filtered at this stage. They reach the per-track loop and are
skipped there, along with files over `--max-duration` and files under 5 seconds (next section).

`--preview` reports the same categories, but folds them into one compact block with
different, shorter labels (`streamUrl`, `missing`, `video`, `nonAudio`, `dsd`, `overLimit`, plus
its own `Excluded:` line) — see the README's *Previewing a scan* section. `--preview` does not
count files under 5 seconds. Don't expect the exact wording to match between `--preview` and a
real scan; the underlying counts do.

## Output Summary Lines

At scan completion, truedat prints a summary block. This is an **illustrative** example (not a
real captured run) built to show the common lines in one place — a real run typically won't show every
optional line at once:

```
Command:    truedat.exe
Started:    2026-07-26 09:00:00
Finished:   2026-07-26 09:41:12
Elapsed:    41m12s  (scan 41m08s, write 4.2s)
Build:      truedat <version>, extractor output-x64.11
Workers:    14 (default: cores-2)

  Cached:     11,400
  Head-quick: 500  (of 11,400 cached: tags-only via audioHead64kMd5)
  Cross-SHA:  150  (of 11,400 cached: 120 same-path tag-edits, 30 cross-path)
  Analyzed:   250
  Skipped:    4  (failed in an earlier scan — truedat --list-review)
  Missing:    5  (file not found — see mbxmoods-skipped.csv)
  Failed:     21  (2 timed out)
  Retried:    3  (failed the first attempt, analyzed on the retry — in the catalog)
  --------    -----
  Processed:  11,680
  Output:     11,867 tracks published to the moods file (generation 42)
  Avg/track:  74.3s (analysis only, staging copy not included)
  Avg length: 3m48s of audio per analyzed track  (3.1x realtime per core)
  Throughput: 23.1x realtime scan-wide  (15h50m of audio in 41m08s; 9.8 GB @ 4.1 MB/s)
  Staging:    150 staged from the network (one local copy per track)
              2.1 GB pulled over the source link @ 38.5 MB/s while copying
  Peak mem:   3120 MB

Output: D:\MusicBee\Library\mbxmoods.json
        + mbxmoods.mbxs, mbxedges.v1.json, truedat.db
Summary:    D:\MusicBee\Library\mbxmoods-scan-2026-07-26-1.txt
```

A catalog report follows `Peak mem:` and comes before the final `Output:` line. It is not shown
here.

### Summary Line Definitions

#### Run

| Line | Meaning |
|------|---------|
| `=== Stopped on request - progress saved ===` | Printed first when a `--control` file asked the scan to stop. |
| `=== Interrupted (Ctrl+C) - progress saved ===` | Printed first when you pressed Ctrl+C. |
| `=== INCOMPLETE - the library went away mid-scan; work up to that point was saved ===` | Printed first when the library's drive or share stopped answering. The tracks after the drop were not recorded as missing. Run the scan again once it is back. |
| `Command: <command line>` | What you typed. A `+ config: <options>` line follows when `truedat.config.json` added options. |
| `Clear: …` / `Reset: …` | Printed after `--clear` or `--reset`: what was archived. |

#### Timestamps & Duration

| Line | Meaning |
|------|---------|
| `Started: YYYY-MM-DD HH:MM:SS` | Scan begin time (local clock). |
| `Finished: YYYY-MM-DD HH:MM:SS` | Scan end time, taken after the final writes. |
| `Elapsed: <total>  (scan <time>, write <seconds>s)` | Total wall-clock duration. The scan part covers I/O, cache checks and analysis. The write part is the final write of the catalog, the store and the files published from it. |
| `Build: truedat <version>, extractor <build>` | The truedat build and the extractor build that made this run. The extractor reads `NOT FOUND` when there was none. |
| `Workers: <N> (<origin>)` | How many tracks ran at once, and where the count came from: `default: cores-2`, `--parallel <N>` or `config: parallel <N>`. |

#### Cache Statistics

| Line | Meaning |
|------|---------|
| `Cached: N` | Tracks reused from the cache this run, by any tier. Tier-1 (path + mtime equality, no body read at all) is the bulk of this in a steady-state library. |
| `Head-quick: H (of N cached: tags-only via audioHead64kMd5)` | Subset of `Cached` resolved by tier 1.5 — path matched, mtime drifted, but a 64 KB head-hash check confirmed only tags changed (no full audio re-hash needed). Printed only when `H > 0`; disabled by `--no-quick-cache`. |
| `Cross-SHA: M (of N cached: A same-path tag-edits, B cross-path)` | Subset of `Cached` re-keyed via `audioStreamSha256` match (tier 2 / tier 4). `A`: same path, different mtime, unchanged audio. `B`: different path, unchanged audio (moved/renamed file, detected by audio hash). Printed only when `A + B > 0`. |
| `Same audio: N track(s) reused the analysis of an identical track in this scan instead of being analyzed again` | Tracks whose audio matched a track already analyzed in this scan. Printed only when `N > 0`. A second line names old paths that were kept because their volume did not answer. |
| `SHA backfill: N (legacy cache hits gained audioStreamSha256)` | Cache hits from entries that pre-date `audioStreamSha256` and had it computed in place this run. Printed only when `N > 0`. |
| `FLAC re-key: N (pre-transition hash + tag rewrite; audio props verified, no re-analysis)` | FLAC entries hashed by an older build whose tags were rewritten since. The audio properties match, so the entry is re-keyed without analysis. Printed only when `N > 0`. |
| `SMFM added: N (tracks that gained Sony 12-TONE data this scan)` | Cache hits whose file newly carries an embedded SMFM/12-TONE tag that wasn't there (or wasn't read) before. Printed only when `N > 0`. |

#### Analysis & Skips

| Line | Meaning |
|------|---------|
| `Analyzed: N` | Tracks that required a full Essentia audio decode this run (cache miss). The slow tracks that dominate wall-clock time. |
| `Skipped: N (failed in an earlier scan — truedat --list-review)` | Tracks that failed in an earlier scan. They are skipped until the file changes or you run `--retry-errors`. `truedat --list-review` lists them. Printed only when `N > 0`. |
| `Missing: N (file not found — see mbxmoods-skipped.csv)` | Tracks whose file no longer exists. A missing file is a structural skip on every scan mode: it is listed in `mbxmoods-skipped.csv`, it is not a failure, it is not written to `mbxmoods-errors.csv`, and it does not cause a non-zero exit code by itself. The reason names the MAX_PATH cause when the path is 260 characters or longer, since that is usually the real explanation. Printed only when `N > 0`. |
| `Failed: N (M timed out)` | Tracks that failed analysis this run (Essentia crash, ffmpeg transcode error, unreadable file, timeout, etc.). Logged to `mbxmoods-errors.csv` with a reason. Skipped on later runs until the file changes or you run `--retry-errors`. The `(M timed out)` suffix is only appended when at least one failure was a timeout. |
| `Retried: N (failed the first attempt, analyzed on the retry — in the catalog)` | Tracks that failed once and analyzed on the second attempt in the same scan. Printed only when `N > 0`. |
| `Intentionally removed: N` | Files you confirmed as removed with `--review-removed`, and still absent. They are not counted as missing. Printed only when `N > 0`. |

The scan also prints a line for each file it tries again, and what changed in the review list. Each is printed only when it applies:

| Line | Meaning |
|------|---------|
| `Review: changed, reconsidering <path>` | The file is not the one that failed, or not the one you marked, so the scan tries it. `returned` means a file you marked as removed is back. `retried` means you asked for the retry while resolving a conflict. |
| `Review: N record(s) cleared — file is now in the catalog` | Files that failed before and have now been analyzed. |
| `Review: N file(s) marked corrupt are gone — taken off the review list` | You marked them corrupt and they have since been deleted. |
| `Review: N file(s) set to retry are gone — taken off the review list` | You asked for a retry while resolving a conflict, and the files have since been deleted. |
| `Review: N record(s) retired — no longer in the library` | The library no longer lists these files. |
| `Review: N file(s) failed and need you (truedat --list-review)` | Failures nobody has decided on, and files with conflicting decisions. |

Three skips go to the log only, not the console. With `--audit` they are in `truedat.log`. Every
skipped file is also listed in `mbxmoods-skipped.csv`:

| Log line | Meaning |
|------|---------|
| `Skipped (structural): N (DSD / video / playlist — see mbxmoods-skipped.csv)` | Files truedat cannot analyze. In practice this is DSD, because video and playlist files are removed by the pre-scan filters above. |
| `Over-length: N (exceeds --max-duration ceiling — see mbxmoods-skipped.csv)` | Tracks longer than `--max-duration` (default 48000 s = 800 min). They are not failures and are not written to `mbxmoods-errors.csv`, so raising `--max-duration` analyzes them on the next run. Only the library scan applies this limit; `--analyze-file`, `--file-list` and `--folder` do not. |
| `Short files: N (under 5s — see mbxmoods-skipped.csv; --enableshortfiles to include)` | Tracks shorter than 5 seconds. `--enableshortfiles` analyzes them. |

#### Processing Summary

| Line | Meaning |
|------|---------|
| `Processed: N` | `Cached + Analyzed + Skipped + Missing + Intentionally removed + Failed` — the rows printed above it. The log adds a second line, `Processed, with the files skipped on purpose:`, which also counts the three log-only skips. Tracks dropped by the pre-scan filters (excluded by rule, remote URL, video, playlist) never reach the per-track loop, so neither number counts them. |
| `Output: M tracks in moods file` | With no store: the entries in `mbxmoods.json` after this run's save. |
| `Output: M tracks published to the moods file (generation G)` | With a store: the entries the store published to `mbxmoods.json`, and the store's generation. |
| `Output: the store only (publication off: config publish false / --no-publish)` | With a store and publication turned off. |
| `Output: NOT PUBLISHED — mbxmoods.json was not written from the store` | The publication failed. The lines under it give the reason. The store holds the run's results. |

`Output` is the size of the whole catalog, not a count derived from `Processed`. It can differ in
either direction. It can be **higher**, because the catalog keeps entries this run never touched:
tracks dropped by the pre-scan filters, and tracks removed from the library. A scan never
removes them; `truedat --fixup` removes entries whose file is gone, and `truedat
--prune-excluded` removes entries a rule now covers. It can be **lower**, because `mbxmoods.json`
is keyed by file path, and an iTunes library can list the same file under more than one track
entry. Each of those counts in `Found <N> tracks` and in `Processed`, but they share one catalog
entry.

#### Performance Metrics

| Line | Meaning |
|------|---------|
| `Avg/track: N.Ns (analysis only, staging copy not included)` | Average time per **analyzed** (cache-miss) track — total analysis thread-time divided by `Analyzed`. Higher than true wall-clock-per-track because parallelism hides the slowest tracks. |
| `Avg length: MmSSs of audio per analyzed track (R.Rx realtime per core)` | Average length of the analyzed audio, and how many seconds of audio one worker analyzed per second. Cost scales with audio length, so a 40-minute average track costs about 20 times what a 2-minute one does. A `, K of N sampled` suffix appears when only some tracks had a known length. |
| `Throughput: R.Rx realtime scan-wide (<audio> of audio in <time>; <size> @ N.N MB/s)` | Audio analyzed per second of the whole scan, with all workers together, and the bytes read. Printed when the analyzed audio's length is known. |
| `Analyzed IO: <size> @ N.N MB/s scan-wide` | Printed instead of `Throughput` when only the bytes are known. |
| `Contention: N file(s) …` | Files another program held open while truedat read them. `recovered by retry` means truedat read them on a later try. `still locked after retries` means no catalog entry was written, and the file is listed in `mbxmoods-errors.csv`. Separate lines cover the audio hash, the tags and the fingerprint. |
| `WARNING: N measured track(s) were not kept by the store (…) — see store-result.json` | Tracks this scan measured that the store did not keep, with the reasons. Printed only with a store, and only when it happens. |
| `Peak mem: NNNN MB` | Peak working-set memory for the process. Depends on parallelism (`-p`) and library size. |
| `Spool: N track(s) held in memory for analysis (… GB shared)` | How many tracks were held in memory for the extractor. It adds how many were decoded once per pass for lack of room, and how many had an unreadable length. |

#### Staging

The staging lines are printed only when something was staged. Local-only scans usually print none.

| Line | Meaning |
|------|---------|
| `Staging: N staged from the network (one local copy per track)` | Files copied from a network source to the staging folder before analysis. |
| `Staging: N staged from the network, M direct-fallback (P% fell back)` | Printed instead of the line above when some copies failed and truedat read the original directly. When more than 5% fell back, a line under it reads `source link slow or unstable — M of T reads bypassed staging`. |
| `N local copies for non-ASCII file names` | Files on a local disk copied so every tool reads an ASCII name. `(no network source)` is added when nothing came from the network. |
| `N staged file(s) briefly locked by another process — retried OK (see [stage-lock] lines; --stage-dir to relocate)` | Another program, such as antivirus or a sync tool, held a staged copy for a moment. `--stage-dir` moves the staging folder. |
| `<size> pulled over the source link @ N.N MB/s while copying` | Bytes copied from the network and the rate while copies ran. Compare it with the analysis rate. A much lower link rate means the workers waited on copies. |

#### Optional blocks

These blocks appear between `Avg length` and `Peak mem` when they apply. Their rows vary from run
to run:

- **Per-track cost by outcome** — the average thread-time for each kind of track, such as
  `analyzed` or `cached·sha`. The rows for the three log-only skips go to the log.
- **Analysis stages** and **Long pole** — how long each analysis stage took, and which stage
  each track waited on last. When bit depth and high frequencies share one FFmpeg decode,
  both stages report its elapsed time. Count that time once. If it was the longest task,
  the log calls it `bit usage + HF`.
- **Resampled** and **By rate** — hi-res files converted to 44.1 kHz before analysis, what that
  cost, and the extractor's time per minute of audio at each sample rate.
- **Metadata** — how many file lookups were served from folder listings.
- **Where the time went** — how busy the workers were, the extractor's share of each
  worker-second, and the source link's load.

#### Final Output

| Line | Meaning |
|------|---------|
| `Output: <path>` | Filesystem path to the written `mbxmoods.json`. Default: next to the iTunes XML. Override with `--moods <path>`. A `+ <files>` line under it names the other files this run wrote: `mbxmoods.mbxs` and, with a store, `mbxedges.v1.json` and `truedat.db`. |
| `Output: <store path>` | Printed instead when the store was written but the catalog was not published from it. The line under it names the files that were not published. |
| `Log: <path>` | `truedat.log`, with `--audit`. |
| `Summary: <path>` | The saved copy of this summary. See [Other Output Files](#other-output-files). |

## Exit Codes

See the exit code table in the README, under *What truedat returns*.

## Other Output Files

Alongside `mbxmoods.json`, these may be written:

| File | When | Contents |
|------|------|----------|
| `mbxmoods-errors.csv` | Failures occurred | Tracks that failed Essentia analysis: path, codec, size, duration, error reason. Later runs skip these files until the file changes or you run `--retry-errors`. |
| `mbxmoods-skipped.csv` | Any pre-analysis drop occurred | The ledger for **every** track a scan declined to analyze for a reason other than "it failed": remote stream URLs, tracks matching an exclusion rule, video files, playlists/redirectors, DSD files, tracks over `--max-duration`, files under 5 seconds, and missing files — on all scan modes. Columns: `path`, `extension`, `reason`, `timestamp`. The `reason` column values in current use: `remote stream URL (not a file)`, `excluded (rule: <description>)`, `video file extension`, `playlist / redirector extension`, `unsupported codec: DSD`, `over max duration: <dur> > <dur> ceiling (--max-duration to override)`, `short file: <N> s < 5 s min (--enableshortfiles to include)`, `file not found` (or `file not found (path N chars >= 260 MAX_PATH)`). Under `--chunk M/N`, each shard writes only the rows for tracks it owns — the union of every shard's CSV is the library's full picture, not any single shard's file. |
| `mbxmoods-review.json` | A file failed, or you made a review decision | The review list: the files that failed, the files you marked corrupt or removed or chose to ignore, and the history of those decisions. `truedat --list-review` shows it. |
| `store-result.json` | Every scan, with or without a store | The run's outcome (`completed`, `failed`, `interrupted`). A run that failed adds one plain sentence under an id that starts with `failure:`. With no store, `store` and `export` are null. |
| `mbxmoods-scan-<date>-<n>.txt` | Every library scan | The end-of-scan summary as printed. `<n>` counts that day's scans. Every one is kept. Config `scan-summary false` turns it off; `--no-scan-summary` skips it for one run. |
| `mbxmoods-verify.csv` | `--verify` or `--verify --backfill` mode | Per-entry status (OK / BACKFILLED / DRIFT / MISSING / REANALYZE_NEEDED / ERROR), plus the list of fields that were backfilled. |
| `mbxmoods-verify-quick.csv` | `--verify --quick` mode | One row per catalog path: status, path and detail. See the README's *Quick file check* section for each status. |
| `preview.json` / `mbxmoods-preview.json` / `mbxmoods-preview.html` | `--preview` mode | See below. |
| `truedat.log` | `--audit` flag used, or truedat stopped on an error | With `--audit`: the full console output, including per-track progress, timings and the log-only lines. When truedat stops on an unexpected error, it adds the error, the stack, the build and the command line here, with or without `--audit`. |

## Previewing a scan (`--preview`)

`--preview` answers "what would a scan do?" without scanning: it analyzes nothing, writes no
`mbxmoods.json`, and never touches the exclusion file. It is **not** read-only over the
filesystem, though — with no explicit output path it creates
`<library root>\AppData\MBXHub\review\` (a running MBXHub instance's data directory, if one
owns that library) and writes `preview.json` plus a self-contained `mbxmoods-preview.html`
review page into it; falling back to beside the moods file
(`mbxmoods-preview.json`) when no instance owns the library. Pass `--preview <path>` to choose
the destination yourself. See the README's *Previewing a scan* section for the full console
output shape and the exact guarantees.

`preview.json` is also the machine-readable manifest MBXHub's review surface renders directly —
there's no separate offline producer for it.

## Other scan modes

`--file-list` and `--folder` share one code path and print a **single summary line** instead of
the block above (to stderr), after the `Command:` line:

```
Done: 412 processed (380 cached, 30 analyzed), 2 failed, 3 skipped in 118.4s
```

`skipped` here lumps together every non-failure drop this run (missing files, DSD/video/
playlist, and excluded-by-rule tracks) behind one counter — it does not break them out the way
the default scan's summary does; consult `mbxmoods-skipped.csv` for the per-track reasons. A
`(N more recovered on retry)` suffix follows the failed count, and a `, N SMFM-added` suffix
follows the skipped count, when they apply. The staging lines follow the `Done:` line.
`--analyze-file` processes a single file and prints its own one-track result rather than any of
the above.

## Cache tier names

The cache tiers are numbered **1, 1.5, 2 and 4**. There is no tier 3.
