# <img src="assets/truedat-logo-light.svg" width="40" height="40" align="top" alt=""> Truedat - Music Mood Extractor & Fingerprinter

Truedat is a Windows .NET command-line tool that analyzes the audio of a music library and writes the result, per track, into `mbxmoods.json`. [MBXHub's](https://mbxhub.com/download.htm) [AutoQ](https://mbxhub.com/features.html#autoq) engine reads that file for **mood-aware shuffle**.

For each track it records:

- **Acoustic features** — when [Essentia](https://essentia.upf.edu/) is present, truedat runs it and keeps the feature set listed under [Extracted Features](#extracted-features). Truedat writes features, not an interpretation: valence and arousal are worked out downstream by MBXHub. Essentia is a separate AGPL tool, run if found; this project supplies a 64-bit build (see [Essentia Builds](#essentia-builds)).
- **Identity** — `fingerprint.v1` (file size, path tail, audio properties, a 64 KB head MD5, and the LAME tag block for MP3), `audioStreamSha256` (SHA-256 over the audio region; survives moves, renames and tag edits), and an optional whole-file MD5 (`--file-md5`).
- **Authenticity signals** — `bitUsage` (catches 16-bit audio padded into a 24-bit file), `hfEnergyRatio` and `hfSpectralStructure` (catch upsampled "hi-res"), and the MP3 LAME tag (transcode detection), summed up in the `truedat` verdict block.
- **Sony SMFM (12 TONE / SensMe)**, optionally — Sony's own analysis when it is already embedded in a file. Off until you ask with `--smfm` (or `truedat --config smfm true`). Once a library holds any, every scan reads it; `--no-smfm` keeps it out.
- **Chromaprint signature**, optionally — the acoustic fingerprint that [AcoustID](https://acoustid.org/) matches to MusicBrainz recordings. Made on your computer with `fpcalc.exe` and kept in the store. Off until you ask with `--chromaprint` (see [Chromaprint signatures](#chromaprint-signatures---chromaprint)).

Around that sit the library-scale operations: incremental, cache-aware scanning, `--verify` / `--verify --backfill`, `--merge-moods`, multi-machine `--chunk M/N`, `--hash-only`, duplicate reports, exclusion rules, and an optional SQLite store.

**What a scan writes**, all beside the library's catalog. That is the library folder, or the library's data folder if [its files were moved there](#a-library-with-a-data-folder):

- `mbxmoods.json` — the catalog: features, identity and authenticity for every track. `mbxmoods.mbxs` is the same data in a compact binary form MBXHub loads first.
- `mbxmoods-errors.csv` — tracks that failed, with the reason, file size, duration and a `FailedComponents` column naming what failed (for example `decode-27%;fingerprint;sha`). A track that analyzes but cannot be hashed or identified, whose tags cannot be read, whose decode covers less than 95% of its claimed length, or whose applicable bitUsage / HF signal failed is a failure: no entry is written, and later scans skip it until the file changes or you run `--retry-errors`. A signal that does not apply (bitUsage on a lossy file, HF at 44.1 kHz, no ffmpeg, no SMFM) is never a failure.
- `mbxmoods-skipped.csv` — every track dropped before analysis and why: stream URLs, DSD, video, playlist entries, missing files, files over `--max-duration`, files under 5 seconds (`--enableshortfiles` analyzes them), and tracks an `exclude` rule covers (see [Excluding files from analysis](#excluding-files-from-analysis)). Columns `path,extension,reason,timestamp`, appended per run. A `--folder`, `--file-list` or `--analyze-file` run with no catalog shows them on the console and writes no list.
- `mbxmoods-review.json` stores failures, active decisions, and their history beside the catalog. Run `truedat --list-review` to see the paths and [record or undo a decision](#review-decisions).
- `mbxmoods-scan-<date>-<n>.txt` — the end-of-scan summary as printed (config `scan-summary false` turns it off).
- `truedat.log` — the full console output, with `--audit`.
- With a store: `truedat.db`, `mbxedges.v1.json` and the `store-*.json` records (see [Store](#store-preview)).

Backups, snapshots and clear or reset archives are written there too. Each library keeps its own files with it.

## Download

[**truedat.zip**](https://halrad.com/truedat/truedat.zip) — full self-contained bundle (`truedat.exe` + Essentia + ffmpeg). Runs offline, no install. Unzip anywhere and run `truedat.exe`.

What's inside and what happens if you drop pieces: [dependency-surface notes](https://halrad.com/truedat/dependency-surface.md).

Source tree and tagged snapshots are on [GitHub](https://github.com/halrad-com/Truedat).

## Migration

Install the [.NET 10 Runtime for Windows x64](#installation) before updating, even if you use the lightweight package. Save your `truedat.config.json` if you have one. Replace the truedat folder with the new bundle, restore your configuration and run `truedat --version` to check which extractor it found.

**Upgrading from `output-x64.10` to `output-x64.11`?** Run your normal scan. Both builds use the same analysis rules (`chromaFold` 6). The upgrade alone requires no `--refresh-chroma` pass.

- **A store from an earlier build** is used as before. It is updated on open, and a copy is written beside it first (`truedat.db.bak.v<N>.<timestamp>`).
- **No store yet, and you want one** — `truedat --config store true`, then `truedat`. The store is filled from your catalog (no audio is read, nothing is analyzed again). Tracks already in the catalog get edges only with `truedat --refresh`, which analyzes them again.
- **`tempo` / `tempoAgreement`** (new with extractor `output-x64.9`) are written for every track analyzed from now on. To add them to tracks analyzed earlier, run `truedat --refresh-chroma` — a full analysis pass, resumable.
- **`tempoHalf` / `tempoDouble`** and their strengths are written beside `tempo` by the current extractor. A store made by an earlier preview of this version is updated when it is opened: the new fields are added to it, and the scans that follow analyze its tracks again to fill them, over as many scans as it takes (`--budget` limits one).
- **Files that failed under an earlier build** — run `truedat --retry-errors` once.
- **Tags this build reads better than the one before it** — a scan reads a file's tags only when the store has no reading for it, or the file has changed, so an ordinary scan does not read them again. Run this to re-read the tags without scanning the audio again: `truedat --verify --backfill --backfill-level identity --tag-capture`. It reads each file in full to check its audio hash, then opens its tags. Nothing is decoded or analyzed.
- **Working files from 0.5.5.4-EV6.2**, which kept them in a folder by the exe, are moved back beside the catalog by the first run that writes. Nothing is written over; if both places hold a name, the older copy is kept as `<name>.moved-<time>`.
- **The review list** from an earlier build (in MusicBee's `AppData\MBXHub\review`) is brought beside the catalog by the first run that writes it, and records that are not failures or decisions are dropped from it.

## Quick Start

```cmd
truedat.exe "iTunes Music Library.xml"
```

Output: `mbxmoods.json`, next to the XML file.

**Auto-discovery.** With no XML argument truedat looks for the library nearest-first: the exe's parent directory (put the truedat folder under your library folder and it just works), the exe's own directory, the `Library\` subfolder of each, the libraries that `%LOCALAPPDATA%\halrad\locations.json` lists for your MusicBee, successive parent directories and their `Library\` subfolders, the instance's `AppData\` subfolders, and finally `%APPDATA%\MusicBee`. It is a fixed list of places, not a recursive search; when nothing is found the error lists where it looked.

The catalog commands (`--stats`, `--prune-excluded`, `--list-speech`, `--list-smfm`, `--list-missing-smfm`, `--list-formats`, `--snapshot`, `--compact` / `--prettify`, `--restore`, `--verify`, `--verify --quick`, `--verify-coverage`) find `mbxmoods.json` the same way, and the exclusion file follows the catalog. So a bare `truedat --stats` means the same library a bare `truedat` scan does.

**`truedat --paths`** prints every path a run would use (catalog, sidecar, exclusion file, playlist, logs, lists, staging, store), whether each exists, and which step found the catalog. It ends with the library's features: the store, edges, tag capture, fingerprints and SMFM, with what the library holds, what the next scan will keep up, and what this computer can do. It writes nothing, and a command line that also names a verb that changes files, such as `--compact`, `--restore` or `--config`, is refused (exit 2). Run it first when something looks wrong.

`truedat --paths --json` prints the same as JSON. It also lists the file types truedat never analyzes, under `analysis.neverAnalyzed` (DSD, video and playlist files, such as `.dsf`, `.mp4` and `.m3u`). A program that hands files to truedat can leave those out. The features are under `features`, one object each, with the flag that turns each one on.

## What It Does

Truedat reads an iTunes Music Library XML file (or a `--folder`, a `--file-list`, or one `--analyze-file`) and runs each track through Essentia and its own analyses, in parallel across cores. Everything is cache-aware, so a re-run touches only what changed.

### Default scan (analysis + identity + authenticity)

One run produces the whole per-track record:

- **Features (Essentia)** — the core, extended, tonal/rhythm and texture fields under [Extracted Features](#extracted-features).
- **Identity** — `fingerprint.v1`, `audioStreamSha256`, and `fileMd5` with `--file-md5`. Computed in managed code while Essentia decodes, so they add almost no time.
- **Authenticity signals** — `bitUsage`, `hfEnergyRatio`, `hfSpectralStructure` (these need ffmpeg) and the MP3 LAME tag.
- **`truedat` verdict block** — hi-res, lossy-transcode and speech verdicts, computed from the signals each time an entry is written, so a threshold change needs no rescan.

### Scanning a folder (`--folder`)

The library scan takes its track list from the library XML, and MusicBee writes that file when it exits — a track added while MusicBee is open is not in it yet. With no XML it takes the tracks the catalog lists, so new files need a folder scan. A folder scan does not use the XML: it walks a folder and its subfolders for audio files, serves the ones already in the catalog from the cache, and analyzes the rest.

```
truedat --folder "D:\Music" --moods "D:\MusicBee\Library\mbxmoods.json"
truedat --folder music --moods library
truedat --folder "D:\Music" --folder "\\server\share\Live Sets" --moods "D:\MusicBee\Library\mbxmoods.json"
```

Repeat `--folder` to scan several folders in one run. Truedat checks every selection before walking any of them. If a folder is not there, the run stops before reading or writing anything and names it: exit 3 when its drive or share does not answer, exit 2 when the drive answers and the folder is not on it. A folder selected twice or already covered by a selected parent is scanned once. Separate folders on the same drive or share stay separate.

Without `--moods` a folder scan saves nothing, and says so. `--folder music` (or `MyMusic`) is your Windows Music folder, and `--moods library` is the catalog beside the library (the XML named on the command line, or the one truedat finds). Each word is read that way only when no folder or file of that name exists, and the run prints the path it resolved to. A folder scan covers everything under the folder, including files that are not in your MusicBee library; exclusion rules apply as in any scan.

The walk leaves out anything hidden or system, such as the `System Volume Information` folder and the recycle bin at a drive root, `desktop.ini`, and the `._` resource files a Mac leaves beside each track. A folder it is not allowed to list is passed over and named, and the scan goes on. If the folder you selected cannot be read, or its drive or share stops answering, the run stops instead.

### Review decisions

Use the exact failed path from `--list-review` or the missing catalog path from `--verify --quick`. Run the following commands against the same library.

```bat
truedat --moods "C:\Library\mbxmoods.json" --list-review
truedat --moods "C:\Library\mbxmoods.json" --review-corrupt "D:\Music\Bad track.mp3" --review-removed "D:\Music\Old copy.flac"
truedat --moods "C:\Library\mbxmoods.json" --review-unignore "D:\Music\Old copy.flac"
```

- `--review-corrupt` confirms a readable file with a recorded analysis failure. Truedat saves the file size, exact UTC modification time, and SHA-256 of the whole file. When a scan encounters that path again, it checks the metadata and, if needed, reads the bytes. A change to any of the three starts a fresh attempt, even when a replacement kept the old size and timestamp.
- `--review-removed` confirms an intentional absence. The path must be in the catalog or selected store, the root must respond, and the file must be missing. A scan that encounters the file again retries it automatically. A disconnected drive cannot confirm a removal.
- When a file marked corrupt is deleted, the next scan ends the decision and takes the file off the review list. A library scan does this for every marked file. A folder or file-list scan does it for the folders or files it was given. The drive must answer, and the history keeps the decision with the outcome `gone`. A retry you asked for ends the same way when its file is deleted.
- A failed file you have not decided on needs no command either. Replace it, and the next scan that reaches it tries it again, because its size or modification time differs from the file that failed. Failures an earlier build recorded do not have these: use `--retry-errors` once. It tries all of them, including the files truedat had given up on. A file truedat gives up on now (silent, 5 KB or smaller, or failed more than twice) is tried again only when it changes.
- `--review-ignore` is a persistent choice for an existing review record. Use it only when the choice should survive file changes.
- `--review-unignore` undoes an active decision. It restores the previous review state or drops a record created solely to acknowledge a removal. Use `--retry-errors` on the next scan to retry a restored failure. Undo never restores deleted audio.

Repeat the switches to decide several paths in one command. A typo, conflicting decisions, or invalid evidence refuses the whole batch. Repeating the same decision for an unchanged file leaves its original timestamp intact. The command writes only the review ledger. It never deletes music or prunes the catalog.

`--list-review` shows when each decision was made and when it ended. The ledger keeps the original reason and evidence along with the outcome. XML, folder, and file-list scans reconsider the paths they encounter. Include the affected paths in a scan after replacing or restoring files. Use the same decision-aware Truedat version for every writer of the library to preserve this history. A build from before review decisions writes the list back without them: the history is gone and the file stays on ignore for good. Truedat says so when you save a corrupt or removed decision into a list such a build wrote last.

When the review list cannot be read, `--verify` and `--verify --quick` still run, apply no decision, and say so in one line. `--duplicates`, scans and the deciding commands stop and name the file: fix it or move it away, then run the command again.

#### Review decisions from multiple machines

Upgrade every machine that writes the review list before making decisions on separate machines. A 0.5.5.5-EV4.4 truedat can still write the list, and no decision or history is lost. It refuses a list with two competing choices for one file until you resolve them. Builds before that drop the decisions. Keep the catalog and its review list together when moving a library. A catalog made by one part of a `--chunk` scan, such as `mbxmoods.PC1.json`, has a list of its own, `mbxmoods-review.PC1.json`: decisions made with `--moods` on that catalog go there, and `--merge-moods` brings them into the library's list.

`--merge-moods` follows the choices each machine had seen. For example, an undo on a laptop takes effect even when its clock is a day behind the desktop where you made the decision. Both choices stay in the history. Matching independent choices with the same file evidence share one hold. Repeating a merge with an old copy cannot bring back a choice you already resolved.

When machines make incompatible choices independently, the merge reports a **conflict** for that path and continues with the rest of the library. Run `--list-review` to see the source machines, actions, evidence and event IDs. Scans leave the conflict in place. The path stays out of keeper picks, provisional ranks and removal playlists.

Use `--resolve-conflicts` with a review switch to make a new choice covering every conflicting event for the named path. For example, to have the next scan try the file again, run

```bat
truedat --moods "<catalog>" --list-review
truedat --moods "<catalog>" --resolve-conflicts --review-unignore "<path>"
```

Include the file in your next scan. Until then it stays out of duplicate reports. Alternatively use `--review-corrupt`, `--review-removed`, or `--review-ignore` with `--resolve-conflicts` to confirm a hold. The usual file checks still apply. Every path in that command must have an unresolved conflict. A failed check leaves the entire batch unchanged.

Preexisting decisions without IDs receive repeatable identities on import. An older list keeps its one active choice over the closed entries it already contains. Where separate histories cannot prove which choice superseded another, Truedat asks for review. A missing shard list is normal. An unreadable list, broken event links, or one ID carrying different evidence stops the merge before the output files are replaced. Check the source lists and merge again.

### Quick file check (`--verify --quick`)

Run `truedat --verify --quick --moods "path/to/mbxmoods.json"` to compare catalog paths with disk without a library XML file. The check reads file size and UTC modification time to the second. It never opens the audio, updates the catalog, or writes a full verification receipt. Use plain `--verify` to check audio content, including changes that preserve both attributes.

The separate `mbxmoods-verify-quick.csv` beside the catalog records status, path and error detail. `--audit` writes the selected catalog and the counts to `truedat.log` beside the catalog, starting that file over. Quick verification cannot run with backfill or chunking. It uses the same catalog discovery and whole-second timestamps as a scan.

| Status | Meaning and next step |
| --- | --- |
| MATCHED | Size and time agree. Use `--verify` if you need an audio integrity check. |
| REMOVED | An intentionally removed catalog file is still absent. No action is needed. |
| CORRUPT | A confirmed corrupt file still has the recorded size and time. A scan checks the bytes. |
| CONFLICT | Use `--list-review` and resolve the conflicting choices before acting on this path. |
| UPDATED | Size or time changed, an intentionally removed file returned, or a retry is pending. Run a scan or `truedat --analyze-file "<file>" --moods "<catalog>"`. A size change triggers content checks even if the tag editor preserved the timestamp. |
| MISSING | The root responded but the file was absent. Check for moves before using `--fixup` to reconcile confirmed deletions. |
| UNAVAILABLE | Reconnect the drive or share and repeat the check. |
| ERROR | Check the report detail for a path or permissions problem, correct it and retry. |
| UNKNOWN | The recorded size or time is incomplete. Check the entry with `--verify` before trusting it. |

Exit 0 means every entry matched or has an acknowledged decision. Exit 8 means findings need review, including individual file errors. An unreachable root takes precedence with exit 3, and a catalog on a drive or share that does not answer is exit 3 too. An invalid or incomplete catalog, or one that is not there, is refused with exit 2. Output failures return 4 for a full disk or 5 for other write failures. Exit 1 indicates an unexpected program error.

### Reviewing duplicates on a copied catalog

`--duplicates` can group entries from a catalog even when the computer running Truedat cannot reach the music. It checks size and modification time at the recorded paths before recommending a keeper. Only `matched` copies qualify. Confirmed corrupt and intentionally removed paths stay out of all duplicate groups, provisional ranks, and removal playlists until a scan reconsiders them or you undo the decision. Conflicts require explicit resolution. Requested retries remain on hold until a scan reaches the file.

| Matches in a group | Recommendation | Removal playlist |
| --- | --- | --- |
| None | No keeper | No entries |
| One | The only matching file | No entries |
| Two or more | The highest-ranked matching file | Other matching files for review |

On the offline review page, **Accept all recommended** includes every actionable group and restores its recommended track. An album can keep tracks from several folders. Choose a folder explicitly to override those picks. Review probable matches before including them.

If a report or playlist cannot be refreshed, Truedat returns exit 5, or 4 for a full disk. Close the file or free space, then run the search again before you use the output. Exit 1 means a bug in Truedat; the details are in `truedat.log` beside the catalog. If the interactive page cannot be refreshed, the new Hub manifest leaves out its link. If the Hub manifest itself cannot be refreshed, the Hub still shows the previous results until a search succeeds.

To compare every copy that remains in a group using recorded metadata, add `--provisional-rank`. This option is off by default and leaves the file check, keeper picks and playlists unchanged.

```text
truedat --duplicates --moods "mbxmoods.json" --provisional-rank
```

For example, a missing FLAC can have provisional rank 1 while the only matching MP3 is the recommended keeper. Reconnect the drive or share, rescan updated files and rerun the report before acting on changed circumstances. Probable groups still need confirmation by ear.

The CSV and JSON reports explain each decision in `decisionReason`. An excluded copy names its file state. A sole match says `onlyMatch`. Otherwise the keeper shows the rule that beat the runner-up, and each other match shows the rule that favored the keeper over it. When folder numbering is compared, `trackVotes` and `discVotes` count independent votes for names like `01` and `01-01`. Audio quality takes priority.

With the option enabled, `provisionalRank` starts at 1 per group. `provisionalReason` compares each position with the preceding one, and first place with second. The Hub manifest and offline page show this comparison separately from the recommendation. The JSON report records the policy, mode and generation time. Save a copy before rerunning if you need to compare decisions across runs.

### Verify & backfill (`--verify`, `--verify --backfill`)

`--verify` walks an existing `mbxmoods.json`, recomputes each entry's `audioStreamSha256` and writes `mbxmoods-verify.csv` (OK / DRIFT / MISSING / REMOVED / NO_HASH / BACKFILLED / REANALYZE_NEEDED / ERROR). It reports confirmed absences separately and exits 8 on drift, unexpected missing files, or errors. Full verification still checks present files, including confirmed corrupt copies. `--verify --backfill` also fills missing fields in place without running Essentia. Because it rewrites the catalog, it wants the catalog named with `--moods` or found beside the installed exe; with neither, it is refused rather than act on a catalog in the folder you happen to be in. An entry whose audio changed is flagged `REANALYZE_NEEDED` and never modified.

`--backfill-level` picks the tier (default `all`; a word that is not a tier is refused, exit 2):

- `identity` — fast (TagLib and cheap file reads): `audioStreamSha256`, `fingerprint.v1` and its sub-fields, the MP3 LAME tag block, `fileMd5` with `--file-md5`.
- `features` — fills missing `bitUsage` for supported lossless files at 24 bits or more and the high-frequency measurements above 44.1 kHz. FFmpeg decodes up to 30 seconds of audio per window. Both checks share a decode when the windows match. Skipped without FFmpeg.
- `fingerprint` — the Chromaprint fingerprint, for files the store has none for. Needs a store and `fpcalc.exe`; kept in the store, not the catalog. Asking for this level computes them whether or not `--chromaprint` is set.

With a store, a backfill keeps up what the library already holds, as a scan does, with no flag. When the store holds tag readings, it reads every file's tags again. When the store holds SMFM, it reads every file's SMFM. When the store holds fingerprints, it computes the ones that are missing. Tags and SMFM are read by the `identity` tier, and the fingerprints by `all` or `fingerprint`. A capture the store does not hold is passed over unless you give its flag. `--no-tag-capture`, `--no-chromaprint` and `--no-smfm` (or the config key `no-smfm`) each skip theirs, and so does config `tag-capture false` or `chromaprint false`. A backfill makes no edges; those come from a scan.

FLAC entries hashed by builds before mid-2026 are recognized and upgraded in place under `--backfill`. A FLAC whose tags were rewritten before that upgrade is re-keyed during a normal scan, or by `--verify --backfill --accept-flac-tag-drift`.

### The store's log (`--log-max-mb`)

The store keeps a log: one line per file, per tool, per attempt - which tool, which build, when, how it went - and a
stored value points at the line that wrote it, so the log is where a record's provenance comes from. It grows only when
files are analyzed again: one line per file per tool per pass.

`--log-max-mb N` (config `log-max-mb`, default 200, `0` = no cap) caps it. Over the cap, the oldest lines are evicted at
the end of a library or `--folder` scan, oldest first, until it is under. Two kinds of line are never evicted: the
**newest line of a file and tool**, which is the one a value you hold today points at, and a **failed** line, which is
what stops a re-attempt. So the cap governs history only - at worst it loses "this file was also analyzed on these older
dates", never "what wrote this value". An evicted line's pointers are set to nothing rather than moved to a surviving
line, which would make the store claim a run wrote values it never touched, so the rows it was pointing at then record
no run. The scan says what it evicted and how far back the history now reaches.

### Review library data and trim old backups (`--data`)

To see where a library keeps its data and how much space its backups use, put `--data` first and name the MusicBee library folder.

```powershell
truedat --data "D:\MusicBee\Library" --keep-backups 3 --view
```

`--view` opens a temporary offline report in your browser. Search by file name or filter to eligible backups to see why each copy can be removed. Omit `--view` for a text summary, replace it with `--json` for scripts, or use `--html report.html` to save a new file outside the library and its data folders. Reports contain local paths.

The preview reads the installation and library locations, including `locations.json` and `library.json` when available. It distinguishes current data from a proposed destination. It does not scan music, move files, change `--paths` or save a retention setting. Use `truedat --data --help` for installation and data path overrides.

`--keep-backups 3` protects the newest three automatic catalog backups and the newest three store backups. It also protects the newest three in each group that are at least half the size of the largest copy in that group. The default is one. Use `0` to keep everything. A missing or empty live file protects its backups. The preview checks backup structure only. It cannot tell you whether a restore will succeed.

**Cleanup is permanent.** Review every eligible file, close any writers, then run the exact PowerShell command shown under **Backup cleanup**. Filters only change what you see. The command rechecks the plan and refuses a changed backup list, a writer lock or an unfinished move. Run a fresh preview after any change. Snapshots, reset archives, library decisions, music and current data stay in place.

### Backups & snapshots (`--snapshot`, `--restore`, `--keep-backups`)

`--fixup`, `--migrate` and `--duplicates` stop with exit 2 when there is no catalog where they look. So does `--duplicates` when you name no catalog and it finds no library. `--merge-moods` stops with exit 2, and merges nothing, when one of its sources is not a mood catalog or a store. The commands that rewrite the catalog (`--fixup`, `--remap`, `--merge-moods`, `--migrate`) write a timestamped, compressed backup first (`mbxmoods.json.bak.<ts>.zip`). `--keep-backups N` keeps the newest N (default 1; `0` keeps all); older ones are removed only once the rewritten catalog is in place, so a command that cannot write the catalog (exit 5) leaves every earlier backup. The same count applies to whole-store copies (`truedat.db.bak.*`, taken before a schema update, a `--purge`, a `--remap`, a repair or a restore). Saved scan summaries are not rotated — every one is kept; `--no-scan-summary` skips writing one for a run, and the config key `scan-summary` turns them off for an instance. A backup is never written over, is read back before it counts, and is never made from an empty or truncated catalog — the command stops instead. Rotation also keeps the newest N that are at least half the size of the largest, so a run of small backups cannot push the full ones out.

`--snapshot [path]` bundles the catalog, a manifest (track count and SHA-256) and `mbxmoods-exclude.json` into `mbxmoods-snapshot-<ts>.zip`. The path, when given, is the zip to write. `--restore <archive>` rebuilds `mbxmoods.json` from a snapshot, a compressed backup, a `.gz` or a plain catalog (detected automatically), and backs up what it replaces. An archive named by file name alone is looked for beside the catalog. A damaged catalog that a restore replaces is kept as `mbxmoods.json.damaged.<ts>.zip`.

**Output paths.** A command that writes to a path you type never writes over a library XML, a store, an edges file, a mood catalog or the list it reads. It is refused (exit 2) and nothing is written. This covers `--snapshot`, `--manifest`, `--edges-export`, `--prettify <catalog> <out>`, `--output`, `--progress`, `--tag-matrix`, `--transcode-out`, `--store-export` and `--merge-output`. Three may replace what they make: `--edges-export` an edges file, and `--store-export` and `--merge-output` a whole catalog.

**With a store, the snapshot carries the store too**, as a consistent copy with its schema, generation and SHA-256 in the manifest. `--restore` of such an archive restores the store: it stops before replacing anything if the copy will not open, fails its integrity check, or comes from a newer build; it keeps the store it replaces (`truedat.db.bak.<ts>.db`, or `truedat.db.damaged.<ts>.db` when that store is damaged and cannot be copied); and it writes `mbxmoods.json`, the sidecar and `mbxedges.v1.json` from the restored store at a new generation, so MBXHub notices. With a store in use, an archive that carries no store is refused.

### Starting over (`--clear`, `--reset`)

A scan trusts what the catalog holds: an entry with every field present is a cache hit, whichever build measured it. Two commands measure the whole library again:

```
truedat --clear     a clean slate that keeps how you have it set up
truedat --reset     the full reset: your rules and decisions go too
```

Each puts the files it takes into one zip beside the catalog (`mbxmoods-clear-<time>.zip` or `mbxmoods-reset-<time>.zip`), removes them, and runs the normal library scan from nothing. Nothing is removed until the zip has been written and read back. Each lists the files and asks you to type its word (`CLEAR` or `RESET`); `--imeanit` confirms instead when nobody is at the console. Without one or the other it stops and changes nothing.

| | `--clear` | `--reset` |
|---|---|---|
| The catalog and its parts, the sidecar, `mbxedges.v1.json`, the store, `store-*.json`, the error and skip lists, scan summaries, catalog and store backups, the duplicate report files | archived, then removed | archived, then removed |
| The review list | Archived. Active decisions and their history carry into the new list. | Archived and removed, including decisions and history. |
| Your own files: `mbxmoods-exclude.json` (and its backups and playlist), `apply-result.json`, `mbxmoods-duplicates.verdicts.json` | **kept** | archived, then removed |
| The config file (`truedat.config.json`, beside the exe) | kept | archived, then removed (not with `--no-config`); the scan after it runs on the default settings |
| `truedat.log` | kept | archived, then removed |
| Earlier snapshots, clear and reset archives, the field registry | kept | kept |

What to expect:

- No iTunes XML is needed. Without one, the scan takes the tracks the catalog lists. With `--folder <dir>` it takes the files in that folder, new ones included; repeat it for more folders, and add `--moods <mbxmoods.json>` when truedat is not installed beside the library.
- It is a full analysis pass. Until the new scan's first save the library has no catalog.
- If the pass is interrupted, run a plain `truedat` (not `--clear` or `--reset` again): analyzed tracks are served from the new catalog and the rest continue. Without an iTunes XML, use the command the run printed when it started. The track list it names is a `.txt` file beside the zip.
- A library that used the store and edges gets both back from the new scan.
- After `--reset` the scan runs with no exclusion rules, so files your rules kept out are analyzed.
- Each stops before changing anything when the extractor is not found, when part of the library cannot be reached or its files are not on this machine, when another program holds one of the files (the message names it), or when another command is on the same command line. It also stops when a part of a split catalog is missing, when one of the folders you gave cannot be read, and when the scan after it would refuse your exclusion file or playlist (`--no-exclusions` passes over those). `--clear` also stops when it cannot read the review list.
- MBXHub does not watch for either. Close MusicBee first, or use Reload mood data in MBXHub once the scan has finished.
- To go back: `truedat --restore mbxmoods-clear-<time>.zip` (or the reset zip) restores the catalog. If the library had a store, add `--store` so the store is restored and the catalog written from it. A reset archive's rule files and config file are put back as well; if one of them exists now, the restore stops first and names it. The error and skip lists and the review records stay in the zip.

### Filename Check (`--check-filenames`)

Scans the library for file names that cause trouble and reports:

- **Errors** — fullwidth Unicode substitution characters (such as `⧸` `：` `＂`) that are known to make Essentia fail.
- **Warnings** — other non-ASCII characters where no 8.3 short path is available.
- **Suspects** — audio files under 50 KB, which may be truncated.
- **Long paths** — paths at or over 260 characters. The scan handles these through a staged copy, but other tools may not.

### Store (preview)

**`STORE.md` is the reference**: the tables and views, where the file lives, edges, and how to open the file with DB Browser for SQLite or `sqlite3`. This is the summary.

The store is a SQLite file, `truedat.db`, beside the catalog. It holds everything `mbxmoods.json` holds and more: one audio description per recording, one row of file facts per copy, a record of every run and failure, edges, what each file's tags declare, each file's length by source, and an optional Chromaprint fingerprint. It uses the SQLite that ships with Windows 10 and 11 — nothing to install.

**Off by default.** A scan makes or uses a store when you ask: `--store`, `--store-dir`, or `truedat --config store true`. A store that already exists at the default location is used without asking, whatever the config file says. A scan keeps up what the store holds: once it has tag readings, fingerprints or edges, later scans add them for new and changed files with no flag. To turn one off and keep what the store has, set its config key to false: `truedat --config tag-capture false`, `chromaprint false` or `edges false`. When a library already has a catalog, the store is filled from it first (no audio is read), so it never holds only the tracks one run analyzed. `--no-store` / `--no-edges` turn it off for one run. Only a scan makes a store; read and maintenance commands never do, nor does a per-file mode without `--moods`. A `--chunk` scan makes its own store, named for the machine. If SQLite is not available or the first fill fails, the scan runs without a store and says why.

**With a store in use, the store is the authority.** A scan records every change into it and writes `mbxmoods.json`, the `.mbxs` sidecar and `mbxedges.v1.json` from it together, at its five-minute saves and at the end. The catalog-changing commands (`--fixup`, `--remap`, `--verify --backfill`, `--migrate`, `--strip-smfm`, `--prune-entry`, `--prune-excluded`, `--merge-moods`, `--restore`) do the same. A store and a catalog that disagree stop the run and name the command that settles it. Whether MBXHub reads the store or the files is a setting, `truedat.readStore`, under Truedat in MBXHub's settings.

**Where it lives.** Beside the catalog, found the same way the catalog is. A library with a [data folder](#a-library-with-a-data-folder) has its store there. When the catalog folder is a network share, the default is a local per-library path under `%LOCALAPPDATA%\truedat\`; `--store-dir <dir>` (also a config key) moves that elsewhere, and `--store <file.db>` names a store anywhere. A store on a network path is opened with exclusive locking and is not recommended. `--paths` shows which store a run would use.

**`store-result.json`** records each run's outcome (`completed`, `failed`, `interrupted`). A scan writes this record when it has a store or a catalog destination. With a catalog alone, `store` and `export` are null. A `--file-list` scan adds a `list` block: how many paths were listed and how many were analyzed, already current, excluded, skipped, failed, not found or not reached.

A `--folder` scan keeps the `scan` verb and adds a `folder` block. It records the selected `roots` and the same seven counts. They add up to `found`, which includes recognized skips such as DSD files and playlists. Unrelated files such as cover art do not count. If the walk is interrupted, `found` and `notExamined` stay null. A finished walk with no audio reports its skips and leaves the catalog alone.

`folder.outcomes` names up to 1,000 failed, missing, skipped or excluded paths with reasons. Failed and missing paths take priority. `outcomesOmitted` counts the names that did not fit.

`folder.neverScanned` names what the walk passed over and will never scan, up to 1,000, each with its `path`, its `kind` (`folder` or `file`) and its `reason`: a hidden or system item, a macOS resource file, or a folder that could not be read. A passed-over folder is named once, not its contents. `neverScannedOmitted` counts what did not fit. `folder.otherFiles` counts the remaining files by extension, such as cover art, notes, or an audio format truedat does not take. None of these are part of `found`.

```cmd
REM Fill a store from a catalog and the lists beside it; safe to repeat
truedat.exe --store-import "D:\MusicBee\Library\mbxmoods.json" --store "D:\truedat\truedat.db"

REM A mirror of the same library: same recordings, more locations
truedat.exe --store-import "E:\Mirror\Library\mbxmoods.json" --store "D:\truedat\truedat.db" --library-root "E:\Music" --root-role mirror

REM Check the store holds the catalog, entry by entry
truedat.exe --store-roundtrip "D:\MusicBee\Library\mbxmoods.json" --store "D:\truedat\truedat.db"

REM Write a catalog (and .mbxs) somewhere else
truedat.exe --store-export "D:\out\mbxmoods.json" --store "D:\truedat\truedat.db"

REM State and coverage: generation, whether the published files are current, the next command
truedat.exe --store-info

REM A scan with the store
truedat.exe --store
truedat.exe --file-list new.txt --moods "D:\MusicBee\Library\mbxmoods.json" --store

REM Reports answered from the store
truedat.exe --stats --store
truedat.exe --duplicates --store
```

**Edges (`--edges`).** With a store, a scan folds the first and last 30 seconds of each track it analyzes into the store: loudness, beats and tempo, a key vote, texture, fades and silence, and (with ffmpeg) the RMS crest and the transition into silence. Edges come on with a store. `--no-edges` skips one run. Config `edges false` keeps them off until you set it back, and the edges already in the store stay; after that, `truedat --refresh` adds edges for the tracks analyzed in between. They need extractor build `output-x64.5` or later; a typed `--edges` on an older one stops the run, otherwise edges are skipped with a note. Nothing is written to `mbxmoods.json`. By default the store keeps the edge's scalars and chroma; `--edge-arrays` also keeps the series, beats and vectors of the tracks that scan analyzes. It is not a config setting, because they take far more space than the rest of an edge: type it on each scan that is to keep them. What was captured stays until `--purge edge-arrays [--dry-run]`. In `--analyze-file` and `--file-list`, edges need `--moods`.

Edges can only be folded while the extractor reads the audio, so a cache hit folds nothing. **`--refresh`** closes the gap: tracks the store lists without edges are analyzed again by the normal scan. `--budget 90s|30m|2h|1h30m` makes a library scan finish the tracks in hand, save and exit after that long; run the same command again to continue. A run that ends this way with tracks left is a stopped run: its record says `interrupted`, and a post-scan fixup waits for a scan that finishes.

**`mbxedges.v1.json`** carries the edges for a reader that does not open the store: per track, keyed by `audioStreamSha256`, the head and tail rows. It is written from the store after a scan that added edge rows, and by `--edges-export [path]`.

Other store commands: `--store-vacuum` (repack; `--page-size <N>`), `--adopt-store <store or its folder>` (another computer scanned the same music: take its store, with `--remap "<old>=<new>"` when the music is in another folder here), `--machine-adopt` (the library lives on this computer now; a scan does the same by itself), `--export-root <path>` (when a store has several roots), `--store-summary` / `--store-summary-min` (a short block about a library's keys, edges and feature ranges that is safe to paste in public), `--no-publish` (store only; needs a reader that opens the store), `--defer-publish` (one `--analyze-file` run saves to the store and leaves the published files for the next run).

#### Chromaprint signatures (`--chromaprint`)

Truedat can record a Chromaprint signature for each track. It is made from the sound, not the tags, so it can identify a file with wrong or missing tags. AcoustID matches it to MusicBrainz recording IDs.

You need a [store](#store-preview) and `fpcalc.exe`. See [where TrueDat looks for fpcalc](#fpcalc).

```cmd
REM Record signatures for the files this scan analyzes
truedat.exe --store --chromaprint

REM Add them for files analyzed earlier, without analyzing again
truedat.exe --verify --backfill --backfill-level fingerprint --moods "D:\MusicBee\Library\mbxmoods.json"
```

TrueDat skips files shorter than five seconds and leaves them off the failure list. If damage in the first two minutes prevents a complete signature, backfill records the file and the reason in `mbxmoods-no-fingerprint.csv` beside the catalog.

Once the store holds signatures, later scans add them for new and changed files. `--browse` shows a file's signature with `fingerprint`.

The signature covers the first 120 seconds, made with the same `fpcalc` call as MusicBrainz Picard, and the file's length is kept with it. An AcoustID lookup takes those two values. Truedat records them and does not look them up: it sends nothing online. [STORE.md](STORE.md#chromaprint) shows where another program reads them.

#### Looking through the store (`--browse`)

`truedat --browse` opens a prompt over the store. It only reads: nothing is written, and a store from an older build is not updated.

```
truedat --browse
truedat> find kind of blue
truedat> open 3
truedat [03 Blue in Green.flac]> tags
truedat [03 Blue in Green.flac]> lengths
truedat [03 Blue in Green.flac]> exit
```

| Command | Shows |
|---|---|
| `summary` | how many files, and what is held about them |
| `find <text>` | files whose path contains the text, numbered; `more` shows the next page |
| `open <n>` or `open <text>` | opens a file by its number in the last list, or by text only its path contains |
| `show` | the open file at a glance |
| `lengths` | its length from each source: the file's header, the library, the decoded audio |
| `tags` | what its tags declare, and where each value was read |
| `items` | every item in its tags, with the block, declared encoding and size, without the values |
| `found` | what was found in its comments and lyrics (links, ids, who ripped it, lyrics counts, a lyrics file beside it); with no file open, the same across the library |
| `pictures` | the pictures it carries, and how many files carry the same one |
| `fingerprint` | the fingerprint truedat computed, and the one in its tags |
| `names [text]` | the tag fact names, with how many files carry each |
| `values <name>` | the values of one fact, with how many files carry each |
| `where <name>` or `where <name> = <value>` | the files that carry a fact, or one value of it |
| `blocks`, `encodings` | the tag blocks in use, and the text encodings the tags declare |
| `help`, `close`, `exit` | the command list; close the file; leave |

Commands can be piped in, one per line: `echo names | truedat --browse`.

#### Which tags each file has (`--tag-matrix`)

`truedat --tag-matrix tags.csv` writes the store's `tag_presence` view as a spreadsheet: a row per file on disk (path, audio hash, when its tags were read), a column per tag name found in the library, most common first, and a second row counting the files that have each tag. A cell is how many values the file has for that tag. `0` means the tags were read and that tag is not there; a blank cell means the file's tags have not been read by a build that keeps them. It shows which tags are present, not their values.

### Options

`truedat --help` shows the everyday page and **`truedat --help all` is the complete list**. An unknown flag stops the run with a "did you mean" suggestion. The common ones:

```
truedat.exe <path-to-iTunes-Music-Library.xml> [options]

Scanning
  -p, --parallel <N>      Parallel workers (default: cores minus 2; -p max uses all cores)
  --folder <dir>          Scan a folder and its subfolders. Repeat for more folders in the same run
  --analyze-file <path>   Analyze one file (no XML needed); --json-output prints the result as JSON
  --file-list <path>      Analyze the files listed in a text file (one per line, UTF-8, # comments;
                          - reads the list from standard input)
  --moods <path>          The catalog for the per-file modes, --verify and --stats
  --library <folder>      The MusicBee library folder. Any command then uses that library's files
  --musicbee <folder>     The MusicBee the library belongs to, for a truedat kept somewhere else
  --musicbee-storage <folder>  Its storage folder: AppData in a portable MusicBee, %APPDATA%\MusicBee in an installed one
  --retry-errors          Try failed files again, except ones you ignore or marked, and
                          ones truedat gave up on (those wait until the file changes)
  --refresh               Re-analyze entries missing the newest fields; with a store, tracks without edges
  --refresh-chroma        Re-analyze every track analyzed under older rules for saving values (its chromaFold
                          marker is behind): the chroma grouping, the energy fields kept in full, tempo /
                          tempoAgreement, and the averages taken over the sound only (extractor .10). On an
                          older library that is every track; a second run finds nothing. Also a config key.
  --refresh-authenticity  Re-analyze tracks whose bitUsage or HF signals were measured by an older method
  --budget <time>         Library scan: after 90s / 30m / 2h / 1h30m, finish the tracks in hand, save and exit
  --max-duration <secs>   Longest track Essentia is given (default 48000 = 800 min). Longer tracks are
                          skipped and listed in mbxmoods-skipped.csv, not counted as failures.
  --chunk M/N             Split a scan across machines (output mbxmoods.<hostname>.json, and
                          truedat.<hostname>.db with a store; combine with --merge-moods). With
                          --verify it makes a long verify restartable, one slice at a time; with
                          --backfill run the slices one after another.
  --no-stage              Read network and non-ASCII sources directly instead of staging a local copy
  --stage-dir <path>      Where staged copies, downmixes and Essentia's temporary output go
                          (default %TEMP%\.truedat-stage)
  --progress <path>       Write what the scan is doing to <path>, as JSON, for a caller with no console
  --control <path>        Read pause, continue or stop from <path> (see Started by another program)
  --no-quick-cache        Always take the full audio-hash check for a file whose size or time changed
  --no-bitusage           Do not measure bitUsage
  --no-hf-analysis        Do not measure hfEnergyRatio / hfSpectralStructure
  --smfm / --no-smfm      Read Sony SMFM tags (config key smfm). A library that already holds SMFM is read
                          with no flag; for one that holds none, --smfm also reads the files scanned
                          before. --no-smfm (config key no-smfm) wins over both, and is refused
                          beside --refresh-smfm. Values already in the catalog are kept either way.
                          With a store, the whole SMFM payload is kept there too, block by block (view smfm);
                          --verify --backfill fills it for files analyzed earlier.
  --file-md5              Keep the whole-file fileMd5 field (off by default; --migrate strips stored values)
  --allow-sleep           Let the machine sleep during a run (see Power & sleep)
  --pause                 Hold the console open at exit, for double-click launches
  --audit                 Write all console output, and the per-track detail, to truedat.log

Checking and repairing a catalog
  --verify                Recompute audioStreamSha256 per entry and report (writes mbxmoods-verify.csv)
  --verify --quick        Check file metadata only (writes mbxmoods-verify-quick.csv)
  --verify --backfill     Also fill missing fields where the audio is unchanged; no Essentia run
  --backfill-level <name> all (default) | identity | features | fingerprint
  --fixup                 Check and repair paths in mbxmoods.json without analyzing. Stops, changing
                          nothing, when a library root cannot be reached.
  --remap <old>=<new>     With --fixup: swap a path prefix on every entry (no XML needed). A prefix names
                          a whole folder: D:\Music moves D:\Music and leaves D:\Music2 alone. Leave off its
                          last backslash: before a closing quote it takes the quote with it. Example:
                          truedat --fixup --remap "D:\Music=\\nas\share\Music" mbxmoods.json
  --migrate               Strip legacy fields and rename old SMFM keys. Never removes an entry.
  --strip-smfm [path]     Remove the SMFM fields from every entry (the entries stay). --dry-run reports only.
  --prune-excluded [path] Remove entries an exclusion rule now covers. --dry-run lists them.
  --prune-entry <path>    Remove exactly this entry (repeatable). --dry-run reports only.
  --review-corrupt <path> Confirm a failed file until its version changes
  --review-removed <path> Confirm a missing catalog path until it returns
  --review-ignore <path>  Keep ignoring a review record across file changes
  --review-unignore <path> Undo a decision and keep its history
  --resolve-conflicts     With a review switch, explicitly resolve every named conflict
  --merge-moods           Merge catalogs (--merge-source, repeatable; --merge-output)
  --compact [path]        Rewrite a catalog as minimal JSON (the form every save writes)
  --prettify [path] [out] Rewrite it indented; with <out> the source is left alone
  --data [library folder] Preview data locations and automatic backup cleanup (--view, --html or --json)
  --move-data [library folder] Move the library's files to its data folder (--dry-run, --back, --json)
  --keep-backups N        Backups of the catalog and of the store to keep (default 1; 0 = all)
  --keep-runs N           With a store: runs kept per track and producer (default 0 = all)
  --log-max-mb N          With a store: MB its log may take (default 200, 0 = no cap)
  --no-scan-summary       Do not save this scan's summary beside the catalog
  --snapshot [path]       Bundle the catalog (and the store) into a restorable zip. The path is the zip to
                          write; name the catalog with --moods
  --restore <archive>     Restore from a snapshot, backup, .gz or plain catalog
  --clear / --reset       Start over (see Starting over); --imeanit confirms without the typed word

Reports (read-only)
  --stats [path]          Catalog summary: analyzed count, hash coverage, SMFM count, the sidecar's state,
                          and a Recommended block naming the command that closes each gap it found. Also
                          printed at the end of every scan. --stats-detail N lists per-file status for a
                          catalog under N tracks (default 5).
  --paths [--json]        Every path a run would use
  --preview [path]        What a scan would do, and which tracks are worth a look (see Previewing a scan)
  --long-track-mins N     Length that flags a track for review in --preview (default 30)
  --list-review           Show failures, active decisions, and dated history
  --list-speech [path]    Entries whose verdict is speechLikely = yes (writes mbxmoods-speech.csv). The
                          speech verdict is untuned: review before excluding.
  --list-smfm [path]      Every entry's SMFM state with the decoded values (writes mbxmoods-smfm.csv):
                          data (scored), no-data (block present, every score zero), no-smfm (no block)
  --list-missing-smfm [path]  Entries with no SMFM data, with coverage (writes mbxmoods-smfm-missing.csv)
  --list-formats [path]   What the library is made of, by codec, and which folders hold each
                          (writes mbxmoods-formats.csv)
  --duplicates [path]     Duplicate audio: exact groups (same audioStreamSha256) and probable cross-encode
                          candidates. Only matched copies can be keepers. Writes mbxmoods-duplicates.csv + .json.
  --provisional-rank      With --duplicates, compare group members without changing keeper picks or playlists.
  --losers-m3u [path]     With --duplicates, list matched non-keepers in a playlist to review in MusicBee.
  --html [path]           With --duplicates: a self-contained review page
  --manifest [path]       With --duplicates: the review manifest MBXHub's Review page shows. The path is
                          the file to write
  --inspect <file>        Everything one file says about itself: header facts, every tag block and item with
                          its encoding, pictures, a FLAC's audio MD5, a Sony SMFM payload and its blocks,
                          the identity a scan records, and the
                          catalog entry when one is found. --inspect-full prints long values whole;
                          --json writes the same report as one JSON document, every value whole.
  --check-filenames       File names that break Essentia tools

Exclusions
  --exclusions <path>     Use this exclusion file instead of mbxmoods-exclude.json beside the catalog
  --exclude-playlist <path.m3u8>  Also exclude every file in this playlist
  --no-exclusions         Ignore the exclusion file and playlist for this run
  --apply-exclusions <path>  Merge a decisions file (or a playlist) into the exclusion file; writes
                          apply-result.json; exits 2 without writing when either file cannot be parsed

Store
  --store [db] / --no-store, --store-dir <dir>, --edges / --no-edges, --edge-arrays / --no-edge-arrays,
  --chromaprint / --no-chromaprint, --tag-capture / --no-tag-capture,
  --adopt-store <store or its folder> [--remap <old>=<new>] [--dry-run],
  --purge <capture> [--dry-run], --edges-export [path], --store-import, --library-root <path>,
  --root-role primary|mirror|endpoint, --machine-adopt, --store-export <out.json>, --export-root <path>,
  --store-roundtrip <catalog>, --store-info, --store-vacuum [--page-size N], --store-summary,
  --browse, --tag-matrix <csv>, --lyrics-files <list>

Other tools
  --hash-only             Identity only, no Essentia. Needs --level fingerprint|stream, --file-list, --output
  --transcode <input>     ffmpeg-transcode to FLAC; needs --transcode-out. --sample-rate / --bit-depth
                          override the source's
  --self-test             Run the built-in checks and exit
```

The commands that rewrite a catalog (`--compact`, `--prettify`, `--restore`, `--prune-excluded`) never fall back to whatever `mbxmoods.json` is in the current directory. They take a path, `--moods`, the library XML, or a catalog found beside the exe; with none of those they stop and name the file they would have used.

### Large Libraries

A first scan of a large library takes a long time. The scan is built for that:

- **Incremental** — a track already in the catalog with the same path and date is skipped.
- **Tag edits do not cost an analysis** — when a file's date changes but its audio does not, truedat checks the first 64 KB, or recomputes `audioStreamSha256`, and keeps the features. A library-wide retag is followed by a quick rescan, not a new analysis. When `--verify` finds that a file's audio changed, the next scan analyzes it again.
- **Moves and renames** — a file found at a new path with known audio keeps its entry under the new path.
- **Same audio once** — two files with identical audio are analyzed once.
- **Resumable** — progress is saved every 5 minutes. Ctrl+C twice, closing the console, logging off or shutting down saves what has completed before the process ends, and `store-result.json` records that the run was stopped. Only a hard kill falls back to the last save.
- **Long tracks first, within memory** — tracks are ordered and the decode buffer is shared so a few very long files do not exhaust RAM or leave one worker running alone at the end.
- **Progress** — each per-track line shows the count, percent, audio done, estimated time left, cost per track, rate and busy workers. A long track carries its length on its line. The end-of-scan summary gives the throughput and a breakdown by outcome, and is saved beside the catalog.
- **Failures** — a failed track is tried once more in the same scan, then recorded in `mbxmoods-errors.csv` and skipped until the file changes or you run `--retry-errors`.
- **Several machines** — split one large library across two or more machines. `--chunk M/N` means "this is machine M of N". With three machines:
  - Run `truedat --chunk 1/3` on the first, `truedat --chunk 2/3` on the second and `truedat --chunk 3/3` on the third.
  - Each machine analyzes its share and writes it to `mbxmoods.<machine name>.json`. With a store it also writes `truedat.<machine name>.db`.
  - Copy the files to one machine and join them: `truedat --merge-moods --merge-source mbxmoods.PC1.json --merge-source mbxmoods.PC2.json --merge-source mbxmoods.PC3.json --merge-output mbxmoods.json`.
  - Or join the stores, which also brings the edges: `truedat --store --merge-moods --merge-source truedat.PC1.db --merge-source truedat.PC2.db --merge-source truedat.PC3.db --merge-output mbxmoods.json`. This makes `truedat.db` beside `mbxmoods.json`.

  Give every machine the same list of tracks; the order does not matter. Each track goes to one machine by its path, so a track that only one machine lists is skipped when it belongs to another. Join into a new folder the first time: a merge keeps only what its sources hold, so a catalog or store already in the destination loses any track that none of the sources has. Each machine's run history stays on that machine.

```cmd
REM First run, and again after an interruption: it picks up where it left off
truedat.exe "iTunes Music Library.xml" -p 4

REM Repair paths without analyzing (for example after moving files)
truedat.exe "iTunes Music Library.xml" --fixup

REM Re-key a catalog from one root to another
truedat.exe --fixup --remap "D:\Music=\\nas\share\Music" mbxmoods.json

REM Take the finished store of another computer that scanned the same music
truedat.exe --adopt-store "\\other\Library" --remap "E:\music=D:\music"

REM One file
truedat.exe --analyze-file "C:\Music\song.mp3" --json-output

REM A list of files, saved into a catalog
truedat.exe --file-list files.txt --moods C:\Music\mbxmoods.json -p 4

REM Identity only, written to an NDJSON file (each run replaces the file)
truedat.exe --hash-only --level fingerprint --file-list files.txt --output fingerprint.ndjson -p 32
truedat.exe --hash-only --level stream --file-list files.txt --output stream.ndjson -p 8

REM Verify, then fill what is missing
truedat.exe --verify --moods C:\Music\mbxmoods.json
truedat.exe --verify --backfill --moods C:\Music\mbxmoods.json
truedat.exe --verify --backfill --backfill-level identity --moods C:\Music\mbxmoods.json

REM Transcode to FLAC at the source's rate and depth, or at a named one
truedat.exe --transcode "C:\Music\track.opus" --transcode-out "C:\Music\track.flac"
truedat.exe --transcode "C:\Music\track.opus" --transcode-out "C:\Music\track.flac" --sample-rate 44100 --bit-depth 16

REM Duplicates, with a playlist of the redundant copies to review in MusicBee
truedat.exe --duplicates "D:\MusicBee\Library" --losers-m3u

REM Two machines, one library
truedat.exe "iTunes Music Library.xml" --chunk 1/2     REM machine A
truedat.exe "iTunes Music Library.xml" --chunk 2/2     REM machine B
truedat.exe --merge-moods --merge-source mbxmoods.machineA.json --merge-source mbxmoods.machineB.json --merge-output mbxmoods.json
```

**Network libraries.** When the source is on a UNC share or a mapped network drive, or a local path has non-ASCII characters, truedat copies each file once to a local temporary folder and runs every per-track read against the copy, so each track crosses the network once. Tracks served from the cache are not copied. `--no-stage` turns this off and `--stage-dir` moves the folder. If a copy fails the track is read directly, with a one-line note; the summary counts both.

**Hi-res files** (above 44.1 kHz) are converted once to 44.1 kHz with ffmpeg before Essentia reads them, which is much faster; the features differ slightly from an analysis of the original, mostly in the highest band. Identity and the authenticity signals are read from the original file.

**Antivirus.** A scan creates and deletes many short-lived files, and real-time protection scans each one. Staged copies, downmixes and Essentia's temporary output all follow `--stage-dir`, so point it somewhere an exclusion covers. The per-drive `.truedat-tmp` hardlinks cannot be moved (a hardlink must sit on the volume of the file it points at), but they are links, not copies. Excluding the truedat, Essentia and ffmpeg processes covers everything in one step. None of this is required.

**One writer of a library at a time.** While a scan is running, a second scan of the same library stops at once with exit code 5, says what is already running, and changes nothing. So does every command that changes the catalog, the store or the review list, such as `--fixup`, `--clear`, `--restore`, `--store-vacuum` or `--review-ignore`. It works the other way round too: a scan stops while one of those is running. `--dry-run` beside a command that has no dry run is refused (exit 2), so a trial run never changes a file. Two catalogs that share a store count as one library. Commands that only read still run, and so do scans of other libraries.

**Temporary files.** At startup truedat removes temporary files left by earlier runs, and it cannot tell a dead run's leftovers from a running one's. A second truedat on the machine skips that cleanup with a warning, and files touched in the last hour are left alone. Only files with the names truedat gives its own are removed, so other files in a shared `--stage-dir` stay, and a `.truedat-tmp` folder that is a link to another folder is not touched. If you need two runs at once, give each its own `--stage-dir`. To use several machines on one library, use `--chunk M/N`, one part on each machine, and `--merge-moods`.

**Optional tools**, in the tools folder, beside `truedat.exe` or on PATH. truedat looks in that order. The tools folder is `tools` in MusicBee's storage folder: `AppData` beside `MusicBee.exe` for a portable MusicBee, `%APPDATA%\MusicBee` for an installed one. It never takes a tool from the current folder, the library's folder or a music folder, and it passes over a PATH entry that is not a full path (such as `.`) or that is the current folder.

- `ffmpeg.exe` and `ffprobe.exe` — multi-channel downmix (without ffmpeg, multi-channel files are skipped with a warning), a retry for files Essentia cannot decode (for example `.opus`) or crashes on, the bitUsage and HF signals, the hi-res conversion, and `--transcode`.
- <a id="fpcalc"></a>`fpcalc.exe` (from [Chromaprint](https://acoustid.org/chromaprint)) is optional and requires a store. TrueDat checks the MusicBee folder first, followed by the `fpcalc` folder in `locations.json`, the tools folder, the folder beside `truedat.exe`, and PATH. Keep one copy next to `MusicBee.exe` so both programs can use it. Without MusicBee, put it beside `truedat.exe`. The ZIPs omit this tool. With `--chromaprint` (config key `chromaprint`) truedat runs `fpcalc -json -length 120` on each file it analyzes and keeps the fingerprint in the store, and `--verify --backfill` computes it for files analyzed earlier. Once the store holds fingerprints, every scan computes them for new and changed files, and `--verify --backfill` computes the ones still missing. `--verify --backfill --backfill-level fingerprint` computes it without `--chromaprint`. `--no-chromaprint` stops both. Config `chromaprint false` turns it off for scans and a plain backfill, and keeps the fingerprints already in the store. truedat sends it nowhere.

### Started by another program (`--progress`, `--control`)

A scan started by something that cannot see its console — a service, a launcher, MBXHub — can be watched and put off through two files the caller names itself.

```cmd
truedat.exe "iTunes Music Library.xml" --progress C:\caller\scan.json --control C:\caller\scan.control
```

`--progress <path>` is rewritten every few seconds, and left in a final state when truedat exits:

```json
{
  "truedat": "1.0.0.0-v0.5.5.5-DV4",
  "pid": 24180,
  "state": "running",
  "phase": "analyzing",
  "done": 412,
  "total": 1580,
  "analyzed": 120,
  "cached": 290,
  "failed": 2,
  "etaSeconds": 2100,
  "startedUtc": "2026-12-12T19:30:00.0000000Z",
  "updatedUtc": "2026-12-12T19:41:03.0000000Z"
}
```

- `state` is `running`, `pausing`, `paused` or `stopping` while it runs, and `finished`, `stopped` or `failed` once it has exited.
- A scan ended from outside (its window closed, logoff, shutdown, Ctrl+C) saves what it has and leaves `stopped`, or `failed` when that save did not work. A library scan whose `--budget` ran out with tracks left also leaves `stopped`.
- `phase` is which part of the work is running: `preparing`, `analyzing`, `saving`, `publishing`.
- `etaSeconds` is null while the scan has no honest estimate yet — never a guessed zero.
- `updatedUtc` keeps moving while the scan is paused, so a reader can tell a paused scan from one that has died.
- Each line is written to a temporary name and renamed, so a reader never sees half of it.

`--control <path>`: write one word into that file and the scan acts on it within a second or two.

- `pause` — no new track starts; the tracks already running finish and are saved. `state` goes `pausing`, then `paused`.
- `continue` — the scan goes on.
- `stop` — the same drain as `pause`, then the scan saves, publishes and exits. `state` ends at `stopped`.

The file is removed once it has been read, so the caller can write a word and leave at once. A word left in the file by an earlier run is ignored, so a `stop` nobody cleared up cannot end the next scan.

**A stop loses no finished work and parks no track.** What was analyzed is saved and published, and the next scan takes those tracks from the cache and carries on. Nothing is cancelled mid-analysis, so no track is recorded as a failure waiting for `--retry-errors`.

Both are paths belonging to one run, and neither is a config key. An older truedat refuses an option it does not know, so a caller that might meet one should run `truedat --help all` once and look for the flag.

### Power & sleep

While a scan, verify or transcode runs **on AC power**, truedat holds a Windows power request so the machine does not idle into sleep (the display still sleeps; closing a laptop lid still sleeps the machine). It shows in `powercfg /requests` as "truedat: library scan in progress" and is released when the run ends.

- On **battery**, normal sleep applies.
- `--allow-sleep` turns the hold off.
- On Windows 11, truedat opts itself and its subprocesses out of efficiency-mode throttling, except under `--background` / `--cpu-limit`.

Two things no process can override: Windows Update restarts (set active hours) and the Windows 11 power-mode slider (prefer Balanced or better).

## Excluding files from analysis

Truedat decides what to skip from one file: `mbxmoods-exclude.json`, beside `mbxmoods.json`. Nothing else excludes a track for policy reasons. Labels such as genre are evidence you can act on, never something the scanner acts on by itself.

### Exclusion playlists — the easy way to author excludes

Make a playlist named **`mbxmoods-exclude`** in MusicBee and put every track you do not want scanned into it. Every scan looks for `mbxmoods-exclude.m3u8` (or `.m3u`) beside the library XML, then in its `Playlists` folder, and treats each entry as a file exclude rule for that run. Edit the playlist, rescan, and the exclusions follow; the scan header names the playlist in use.

- `--exclude-playlist <path.m3u8>` names one explicitly.
- `truedat --apply-exclusions <playlist.m3u8>` turns its entries into permanent rules in the JSON file.
- `include` rules in `mbxmoods-exclude.json` win over playlist excludes, and `--no-exclusions` bypasses the playlist too.
- Stream URLs and comment lines are ignored; relative entries resolve against the playlist's folder. A playlist that exists but yields no usable entry stops the scan.

### Speech (podcasts, talk): analyze once, then exclude

Truedat does not guess which files are speech and skip them. The only thing that keeps a file out of analysis is a rule you wrote. The order matters: to keep talk out of what AutoQ plays, **analyze first, then exclude**.

AutoQ picks from your MusicBee library, not from `mbxmoods.json`, and it keeps talk out by reading each track's `speechLikely` verdict, which exists only once the track has been analyzed. Excluding speech before it has ever been analyzed removes the signal AutoQ needs.

1. **Scan once**, talk included, so every track gets its verdict.
2. `truedat --preview` — see what a scan would do and which tracks are worth a look.
3. `truedat --list-speech` — review the tracks the verdict flagged.
4. For the ones you never want analyzed again, write a decisions file and apply it:
   `{"schemaVersion":1,"kind":"exclusion-decisions","add":[{"kind":"folder","action":"exclude","pattern":"\\Podcasts\\**"}],"remove":[]}`
   then `truedat --apply-exclusions decisions.json`.

Excluding a folder you never play and never want analyzed is still fine and saves scan time. Those tracks get no `speechLikely` verdict, so AutoQ has nothing to keep them out with.

### The rule file

```jsonc
{
  "schemaVersion": 1,
  "rules": [
    { "kind": "folder", "action": "exclude", "pattern": "\\Podcasts\\**" },
    { "kind": "folder", "action": "include", "pattern": "\\Podcasts\\KEXP Song of the Day\\**" },
    { "kind": "genre",  "action": "exclude", "value": "Podcast" },
    { "kind": "file",   "action": "exclude", "path": "D:\\Music\\setlist-2019.mp3",
      "note": "many songs in one file, so one average describes nothing" }
  ]
}
```

Three rule kinds, each `exclude` or `include`:

- **`folder`** — `pattern` must end in `**`. Written as a fragment starting with a separator (`\Podcasts\**`) it matches under any root; an absolute pattern (`D:\Music\Podcasts\**`) matches that root only. `\Podcasts\**` does not match `\MyPodcastsBackup\`.
- **`genre`** — exact match, case-insensitive, trimmed. `Podcast` does not match `Comedy Podcast`.
- **`file`** — one exact path. An optional `audioStreamSha256` records the audio's identity, so that when the path no longer exists `--preview` can report the rule as moved and name the catalog paths that hold that audio. The rule never starts matching those paths by itself. An optional `note` records why.

**`include` always wins**, whatever the rule order. It does not override structural skips: a missing file, a video, a stream URL, a DSD file or a track over `--max-duration` cannot be analyzed.

Excluding a file does not remove its existing `mbxmoods.json` entry; it only stops future analysis. `--no-exclusions` bypasses the whole file for one run, include rules too.

Edit the file by hand, or merge changes into it with `truedat --apply-exclusions decisions.json`, where the file is `{"schemaVersion":1,"kind":"exclusion-decisions","add":[…],"remove":[…]}`. The previous version is backed up first, and `apply-result.json` beside the exclusion file carries the counts and any error, on failure as well as success. If the exclusion file cannot be parsed, truedat **refuses to scan** rather than analyze everything you thought was excluded.

Every exclusion is listed in `mbxmoods-skipped.csv` with the rule that caused it. A library scan also reports how many tracks each rule matched:

```
  Exclusions: D:\MusicBee\Library\mbxmoods-exclude.json (2 rule(s))
  Exclude playlist: none found (mbxmoods-exclude.m3u8/.m3u)
  Excluded 374 track(s) by rule — listed in mbxmoods-skipped.csv (--audit lists each)
    genre=Podcast: 374 matched
    folder=\Old Shows\**: 0 matched   (stale rule?)
```

`--preview` never prints `(stale rule?)` for a `file` rule whose file has merely moved. It reports `(moved — content now at: …)`, `(moved or deleted — no catalog entry holds this content)`, or `(file not reachable from here — still in the catalog, rule is live)`; in `preview.json` these are the `state` and `candidates[]` fields on each rule.

### Speech signals are evidence, not a filter

The library's labels (`Podcast=true`, `Genre=Podcast`) and markers embedded in a file are read only to fill `reasons` on `--preview`'s review list. The file markers are graded:

- **strong** — ID3v2 `PCST` / MP4 `pcst`: an app stating "this is a podcast".
- **provenance** — ID3v2 `WFED` / `TGID`, MP4 `purl`: "this came from a feed", which says nothing about content.
- **genre text** — ID3v2 `TCON` exactly `Podcast`.

Those are declared evidence. The third source is measured: the [`speechLikely` verdict](#authenticity-verdict-truedat-block), computed from the audio's own features, is the only one that can see a file nobody labeled. It answers one question — is this mostly speech? — and does not tell an audiobook from a lecture or an interview; what separates those is where the file came from, which is not in the audio. Folder layout, genre and feed registration answer that, through rules you write.

### Retiring the entries a rule now covers

A rule only stops future scanning, so a track analyzed before you wrote the rule keeps its catalog entry. `--prune-excluded` removes those:

```
truedat --prune-excluded --dry-run      # list what would go, write nothing
truedat --prune-excluded                # remove them (a backup is written first)
```

`truedat --stats` counts the entries your rules now cover and names this command. It reads the catalog and the rules only — no XML, no audio — so it runs on a machine that does not have the music. `include` rules still win. Removal is decided only by rules you wrote, never by a verdict or a label, and `--no-exclusions` is refused here. An entry removed this way comes back if the file is still in the library and you later drop the rule.

### Removing one specific entry

```
truedat --prune-entry "D:\Music\Artist\Album\03 Track.flac" --dry-run   # report, write nothing
truedat --prune-entry "D:\Music\Artist\Album\03 Track.flac"             # remove it
```

Repeat the flag to remove several. Case and slash direction do not matter, and the report shows the catalog's own spelling of what matched. A path that matches nothing is named and the run exits non-zero. A backup is written first.

**It removes the entry, not the file, and the entry comes back at the next scan** unless a rule excludes the file. For "never again", add a `file` / `exclude` rule with `--apply-exclusions`. It never asks whether the file exists, so it works on entries whose volume is offline.

### Previewing a scan

`truedat --preview` answers "what would a scan do?" without doing it. It finds the library the way a scan does.

```
Scan preview (nothing was analyzed):
  Library:    12,000 tracks
  Analyzed:   11,200   New: 150
  Estimate:   1h40m (catalog-rtf)
  Skipped:       500  streamUrl  (structural — cannot be analyzed)
  Skipped:        40  video      (structural — cannot be analyzed)
  Skipped:        10  missing    (structural — cannot be analyzed)
  Excluded:      100  by rule
    genre=Podcast: 100 matched
    folder=\Old Shows\**: 0 matched   (stale rule?)
  To review:     120
  Ceiling:    800 min (default)   long-track prompt: 30 min
```

(Made-up numbers. The estimate comes from your own catalog — stored analysis times against track lengths — and is left out when nothing has been analyzed yet.)

**What it touches.** It analyzes nothing, writes no `mbxmoods.json` and never changes your exclusion file. It does write two files: `preview.json` (the same data for MBXHub's Review page) and `mbxmoods-preview.html` (a page you can open offline). Both go into the MBXHub review folder of the MusicBee instance that owns the library (`<library root>\AppData\MBXHub\review\`, created if needed). When no instance owns the library they go beside the catalog as `mbxmoods-preview.json` and `.html`. `--preview <path>` chooses the destination; a path is taken as the output only when it looks like one (a directory separator or `.json`), and it will not write over an `.xml` or an existing catalog.

`New` counts only the tracks a scan would analyze, and the estimate covers only those. A speech label alone does not move a track out of `New`; only a matching rule does.

- **Structural skips versus rules.** A missing file, a video, a stream URL, a playlist file, a DSD file or a track over the length limit cannot be analyzed, so it is counted and never offered for review. Everything else is your decision.
- **The long-track threshold is a prompt, not a rule.** It lists long files so you can judge them. An hours-long ambient piece or a DJ set is one thing and analyzes fine; a radio show or a setlist rip is many pieces averaged into one meaningless description.

## What truedat returns

Every run ends with a code that says what happened, so a script or a launcher never has to read the output to find
out. A run that failed also writes one plain sentence into `store-result.json` beside the catalog — in `messages`,
under an id beginning `failure:` — and prints the same sentence.

| Code | Meaning |
|------|---------|
| 0 | It worked. |
| 1 | Something went wrong that none of the codes below covers. The message says what. |
| 2 | It refused before doing anything: an argument or a setting it will not take, a file that is not there or is of the wrong kind, a store it cannot read. |
| 3 | The music or the library could not be reached, so the run is incomplete rather than wrong. `--fixup` returns this instead of treating an offline drive as deleted files. A file or folder you named on a drive or share that does not answer returns this too. |
| 4 | A disk ran out of room. The run names each volume it writes to, what of truedat's sits there and how much room was left when it looked. |
| 5 | It could not write: another truedat is working on the same library, a file is held open, or the folder does not allow it. |
| 6 | The scan finished and some tracks failed analysis. Everything else was saved — `truedat --list-review` lists them. With `--analyze-file`, the one file failed and nothing was saved. `--hash-only`, `--transcode` and `--convert-dir` return this when a file failed. |
| 7 | The library's store could not be used. The message says how to rebuild it. |
| 8 | `--verify` finished and found entries that need you: audio that changed, an unexpected absence, or a file it could not read. They are listed in `mbxmoods-verify.csv`. A `--backfill` still saved what it filled. `--verify --quick` also returns 8 for metadata findings in `mbxmoods-verify-quick.csv`. `--verify-coverage` returns 8 when the receipts do not show the whole catalog was checked, and `--store-roundtrip` when the store and the catalog differ. |
| 130 | Ctrl+C. The analyses that had finished are saved. |

A bug in truedat ends the run with the .NET runtime's own exit code, not one of these. The details go into `truedat.log` beside the catalog.

## Test Tooling

Two utility modes for testing MBXHub at scale or filling mood data without Essentia. Both use a catalog file built from [AcousticBrainz](https://acousticbrainz.org/) and [MusicBrainz](https://musicbrainz.org/) data dumps (`data/synthlib-catalog.jsonl.gz`), built once with `src/catalog-prep.py` (a large one-time download; see the script's docstring).

### `--synthesize` — synthetic library

Generates stub MP3s (3 s of silence) with real ID3 metadata from MusicBrainz, as `{output}/{Artist}/{Album}/{NN} {Title}.mp3`. Every synthetic track is tagged `Grouping = Synthetic` and `Comment = SYNTH:{seed}:{mbid}`.

```cmd
truedat.exe --synthesize --catalog data\synthlib-catalog.jsonl.gz --count 100 --dry-run
truedat.exe --synthesize --catalog data\synthlib-catalog.jsonl.gz --synth-output D:\synthlib --count 100000 --synth-moods C:\Music\mbxmoods.json
```

Flags: `--synthesize`, `--catalog <path>`, `--synth-output <dir>`, `--count <n>` (default 430000), `--album-ratio <r>` (default 0.5), `--synth-moods <path>`, `--seed <n>` (default 42), `--dry-run`.

Without `--synth-moods` the run writes `mbxmoods.json` in the output folder, holding the synthetic entries alone. It is refused (exit 2) when that folder holds a catalog `--synthesize` did not write; add `--synth-moods <that catalog>` to add the entries to it.

### `--seed-moods` — mood seeding from AcousticBrainz

Fills `mbxmoods.json` with pre-computed features matched by normalized artist and title. Seeded entries carry `_confidence: 0.6` / `_source: "ab-metadata"`; an entry from local analysis (`_confidence: 1.0`) is never overwritten.

```cmd
truedat.exe "iTunes Music Library.xml" --seed-moods --seed-catalog data\synthlib-catalog.jsonl.gz
```

Flags: `--seed-moods`, `--seed-catalog <path>`, `--seed-target <path>` (default: next to the library XML).

## Installation

Install the **.NET 10 Runtime for Windows x64** before running this version, including when applying the lightweight update. The .NET Framework included with Windows cannot run it. If startup says “You must install .NET” or asks for a compatible framework, install the x64 .NET 10 runtime and retry `truedat.exe --version`. For an offline PC, bring the runtime installer along with the package. The scanner never downloads it.

Keep `truedat.exe` and its native tools in one folder. The full ZIP includes the tools, except the optional `fpcalc.exe`. Extract the lightweight update over an existing installation to keep its tools and settings. Verify the runtime and tool versions with `truedat.exe --version` before scanning.

Before updating, keep the prior package, configuration and a store snapshot. Use the store snapshot command for a live store so pending transactions in the write-ahead log are included. For rollback to a prior build that supports the same store schema, restore the earlier program files and keep the current data. Restoring an old snapshot can discard later analyses.

**Recommended layout** beside MusicBee: put the truedat folder under your library folder (`<library>\truedat\`). The exe finds the library XML one level up, and the output lands next to the XML.

#### A library with a data folder

A library's files can be in a data folder instead of the library folder: `waxmatter\<library>\truedat\` in MusicBee's storage folder. When the `library.json` in that data folder says `ready`, every command uses the files there, also when you name the old catalog or the old store. While a move is unfinished the old files stay in use. If truedat cannot tell where a library's data is, because a `library.json` cannot be read or two of them claim the library, it stops with exit 2, names the files and changes nothing. truedat moves nothing by itself. `--paths` shows which files a run would use.

A library with no truedat files yet starts in its data folder when truedat is in MusicBee's storage folder, or when you name the folders. The first run that writes makes it; `--moods <file>` keeps the catalog somewhere else.

A truedat that is not in MusicBee's folders finds a library when you name it:

```cmd
truedat.exe --library "D:\MusicBee\Library" --musicbee-storage "D:\MusicBee\AppData"
```

To move a library there, close MusicBee and run the `truedat.exe` in MusicBee's storage folder:

```cmd
truedat.exe --move-data "D:\MusicBee\Library" --dry-run
truedat.exe --move-data "D:\MusicBee\Library"
```

`--dry-run` lists the files, their sizes and the new folder, and changes nothing. The move copies the catalog and all its parts, the store, edges, review list, exclusions, reports and snapshots, and leaves every other file alone. Old logs and automatic backups are not copied. It reads each copy back and compares it, tests the copied store, and only then uses the new files. Nothing is analyzed again. The old files stay until you remove them, so there must be room for a second copy.

- If the move stops for any reason, the old files are still in use. Run the same command again: it keeps the copies that are whole.
- `truedat.exe --move-data "D:\MusicBee\Library" --back` returns to the old place. Files that changed since the move are copied back first. A file that changed in both places is never written over: the command names it and stops. It also stops, with the old files untouched, when the moved store is gone or a file it would copy back is damaged.
- If MBXGO has its own files beside the store, the move stops and gives you the `mbxgo` command that copies them. Run that, then the move again.
- `truedat.exe --move-data "D:\MusicBee\Library" --check` counts the library's tracks and tests its store. Run it before and after the move and compare the counts before you remove the old files. After the move it also lists the old logs and backups, so you can remove those too.
- `--json` prints the result for a script. `--move-data --help` lists the rest.

### Dependencies

Truedat runs these tools as subprocesses. It takes Essentia from beside `truedat.exe`, then from a folder of PATH, and looks for the others in the [tools folder](#large-libraries) before that. A file with a tool's name anywhere else, such as the current folder or a music folder, is never started.

| Tool                                                                           | Enables                                                                                     | License  | Source                                                                                                            |
| ------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------- | -------- | ----------------------------------------------------------------------------------------------------------------- |
| [Essentia](https://essentia.upf.edu/) `essentia_streaming_extractor_music.exe` | Analysis (the default mode)                                                                 | AGPL-3.0 | [Essentia](https://github.com/MTG/essentia) / [this project's build](essentia-build/)                             |
| [FFmpeg](https://ffmpeg.org/) `ffmpeg.exe`                                     | Multi-channel downmix, decode retry, the bitUsage and HF signals, hi-res conversion, `--transcode` | GPL-3.0+ | [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) / [deps](https://github.com/halrad-com/Truedat/tree/truedat-deps) |
| [FFmpeg](https://ffmpeg.org/) `ffprobe.exe`                                    | Matching the source's rate and depth in `--transcode`                                       | GPL-3.0+ | [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) / [deps](https://github.com/halrad-com/Truedat/tree/truedat-deps) |
| [Chromaprint](https://acoustid.org/chromaprint) `fpcalc.exe`                   | The Chromaprint signature for a MusicBrainz lookup, kept in the store with `--chromaprint`   | LGPL-2.1 | [acoustid.org](https://acoustid.org/chromaprint) / [deps](https://github.com/halrad-com/Truedat/tree/truedat-deps) |

All are optional: truedat runs without them and the matching features are unavailable. The identity fields are computed in managed code with no subprocess.

Two data files ship beside the exe, each with a copy built in: `mbxmoods-schema.json` (which catalog fields a scan leaves out) and `truedat-tag-names.json` (the tag names truedat keeps, from MusicBrainz Picard's published tag mapping).

### Essentia Builds

Truedat uses a 64-bit extractor so it can handle files that exceed a 32-bit process's 2 GB address space. `truedat --version` identifies the extractor it found.

`output-x64.11` skips unused silence checks, simplifies onset calculations and reuses frequency factors when measuring pitch. In 12 alternating pairs on FLAC, MP3 and AAC files, extraction took about 12% less time than with `.10`. The comparison timed one extractor at a time. A library scan also spends time on file access, caching and other analysis.

With random noise for silent frames turned off, all 19,452 measured values and 26 frame files matched `.10`. With noise enabled, some fields vary even across repeated runs of the same build. See the [build comparison and output checks](https://github.com/halrad-com/Truedat/blob/main/essentia-build/OUTPUT-BUILDS.md) and [build instructions](https://github.com/halrad-com/Truedat/blob/main/essentia-build/BUILD.md).

### Building from Source

```cmd
build-truedat.cmd
```

Use the .NET 10 SDK on Windows. The script publishes a framework-dependent, single-file Release build for `win-x64` to `dist/truedat/truedat.exe`. A regular `dotnet build` creates a launcher that still needs neighboring files. Distribute the published executable.

For an isolated build, supply both absolute paths. The first receives build and publish files. The second receives the executable and documents. Stage the native tools and `LICENSE` there separately before packaging.

```cmd
build-truedat.cmd --artifacts-root C:\work\artifacts --distribution-root C:\work\package
```

For the separate [DIFFYCAT inventory and comparison tool](tools/diffycat/README.md), run [`build-diffycat.cmd`](build-diffycat.cmd) with the .NET 8 SDK. It tests a Windows x64 single-file build before updating `dist/diffycat/diffycat.exe`. DIFFYCAT uses the installed .NET 8 runtime. Inventory capture uses an existing `truedat.exe`.

## Extracted Features

Truedat writes **features, not an interpretation**. Nothing in `mbxmoods.json` is a mood coordinate; `valence` and `arousal` keys written by much older builds are stripped by `--migrate`.

A fully analyzed track carries:

| Group            | What                                                                                                                 |
| ---------------- | -------------------------------------------------------------------------------------------------------------------- |
| Core             | Always present: 12 numbers, `key` and `mode`, and `mfcc[13]`.                                                        |
| Extended         | Loudness envelope, silence, spectral shape, Bark / ERB / Mel band statistics, rhythm and tonal aggregates.            |
| Tonal/rhythm     | `keyVotes` (3 profiles), tempo-histogram peaks, TempoCNN's `tempo` / `tempoAgreement`, chords, tuning, `averageLoudness`. |
| Harmonic texture | `hpcp12[12]` / `thpcp12[12]` chroma, `dynamicComplexity`, beat-interval summary, within-track spreads, `mfccStdev[13]`. |
| Timbre arrays    | `spectralContrastCoeffs[6]`, `spectralContrastValleys[6]`, `beatsLoudnessBandRatio[6]`, `gfcc[13]`.                   |
| Authenticity     | `bitUsage`, `hfEnergyRatio` + method, `hfSpectralStructure`, where the codec and sample rate make them meaningful.    |

Everything outside Core is nullable: a value Essentia did not produce is left out, not written as zero, and an older entry simply lacks the newer fields. `--refresh` re-analyzes entries missing them.

Which fields are written is set by `mbxmoods-schema.json` beside the exe: a field in its `excluded` block is not written, and `--fixup` strips it from existing catalogs (`bpmHistogram` and `trackId` today). Bringing a cut Essentia field back costs a full rescan, because the extractor's output is not kept.

`chromaFold` on each entry is the marker for the rules its values were saved under (6 today). A track with a lower number was analyzed before a correction, or by an Essentia build truedat does not recognize; `--refresh-chroma` re-analyzes those once a recognized build is installed.

### Core — energy and rhythm

| Feature            | Essentia Path                         | What It Measures                  |
| ------------------ | ------------------------------------- | --------------------------------- |
| BPM                | `rhythm.bpm`                          | Tempo in beats per minute         |
| Onset rate         | `rhythm.onset_rate`                   | Percussive events per second      |
| Loudness           | `lowlevel.loudness_ebu128.integrated` | Perceived loudness (EBU R128, dB) |
| Spectral flux      | `lowlevel.spectral_flux.mean`         | Rate of spectral change           |
| Spectral RMS       | `lowlevel.spectral_rms.mean`          | Raw energy level                  |
| Zero-crossing rate | `lowlevel.zerocrossingrate.mean`      | Noise/distortion indicator        |
| Danceability       | `rhythm.danceability`                 | Rhythmic regularity               |

### Core — tonal and timbre

| Feature            | Essentia Path                         | What It Measures                  |
| ------------------ | ------------------------------------- | --------------------------------- |
| Key                | `tonal.key_edma.key`                  | Musical key (C, D, E...)          |
| Mode               | `tonal.key_edma.scale`                | Major or minor                    |
| Spectral centroid  | `lowlevel.spectral_centroid.mean`     | Brightness (Hz)                   |
| Spectral flatness  | `lowlevel.barkbands_flatness_db.mean` | Tonal vs noise-like, over the Bark bands |
| Dissonance         | `lowlevel.dissonance.mean`            | Harmonic tension                  |
| Pitch salience     | `lowlevel.pitch_salience.mean`        | Harmonic clarity                  |
| Chord changes rate | `tonal.chords_changes_rate`           | Rate of harmonic movement         |
| MFCCs              | `lowlevel.mfcc.mean`                  | 13-coefficient timbre summary     |

### Extended — Loudness envelope (EBU R128)

| JSON key            | Essentia Path                              | What It Measures                                  |
| ------------------- | ------------------------------------------ | ------------------------------------------------- |
| `dynamicRange`      | `lowlevel.loudness_ebu128.loudness_range`  | Loudness range (LRA) in LU                        |
| `loudnessMomentary` | `lowlevel.loudness_ebu128.momentary.mean`  | Mean momentary loudness (400 ms), LU              |
| `loudnessShortTerm` | `lowlevel.loudness_ebu128.short_term.mean` | Mean short-term loudness (3 s), LU                |
| `replayGain`        | `metadata.audio_properties.replay_gain`    | ReplayGain adjustment, dB                         |

### Extended — Silence profile

Fraction of analysis frames below the threshold.

| JSON key          | Essentia Path                     | Threshold |
| ----------------- | --------------------------------- | --------- |
| `silenceRate20dB` | `lowlevel.silence_rate_20dB.mean` | -20 dB    |
| `silenceRate30dB` | `lowlevel.silence_rate_30dB.mean` | -30 dB    |
| `silenceRate60dB` | `lowlevel.silence_rate_60dB.mean` | -60 dB    |

### Extended — Spectral shape

| JSON key                | Essentia Path                                   | What It Measures                                           |
| ----------------------- | ----------------------------------------------- | ---------------------------------------------------------- |
| `spectralRolloff`       | `lowlevel.spectral_rolloff.mean`                | Hz below which 85% of spectral energy sits                 |
| `spectralComplexity`    | `lowlevel.spectral_complexity.mean`             | Count of significant spectral peaks per frame              |
| `spectralEntropy`       | `lowlevel.spectral_entropy.mean`                | Entropy of the normalized spectrum (noise ↔ tone)          |
| `spectralKurtosis`      | `lowlevel.spectral_kurtosis.mean`               | Peakedness of the spectral distribution                    |
| `spectralSkewness`      | `lowlevel.spectral_skewness.mean`               | Asymmetry of the spectral distribution                     |
| `spectralSpread`        | `lowlevel.spectral_spread.mean`                 | Spread around the centroid                                 |
| `spectralStrongPeak`    | `lowlevel.spectral_strongpeak.mean`             | Prominence of the dominant spectral peak                   |
| `spectralDecrease`      | `lowlevel.spectral_decrease.mean`               | Average slope; negative means energy sits at low frequencies |
| `spectralEnergy`        | `lowlevel.spectral_energy.mean`                 | Total spectral energy                                      |
| `spectralEnergyLow`     | `lowlevel.spectral_energyband_low.mean`         | Energy in the low band                                     |
| `spectralEnergyMidLow`  | `lowlevel.spectral_energyband_middle_low.mean`  | Energy in the mid-low band                                 |
| `spectralEnergyMidHigh` | `lowlevel.spectral_energyband_middle_high.mean` | Energy in the mid-high band                                |
| `spectralEnergyHigh`    | `lowlevel.spectral_energyband_high.mean`        | Energy in the high band                                    |
| `hfc`                   | `lowlevel.hfc.mean`                             | High-frequency content: cymbals, sibilance, brightness     |

### Extended — Psychoacoustic bands

The same five statistics over three filterbanks: **Bark** (27 bands), **ERB** (40 bands), **Mel** (40 bands).

| JSON key (per scale)     | Essentia Path                                   | What It Measures                                    |
| ------------------------ | ----------------------------------------------- | --------------------------------------------------- |
| `{bark,erb,mel}Crest`    | `lowlevel.{bark,erb,mel}bands_crest.mean`       | Peak-to-mean ratio                                  |
| `{bark,erb,mel}Flatness` | `lowlevel.{bark,erb,mel}bands_flatness_db.mean` | Geometric/arithmetic mean ratio in dB (noisy ↔ tonal) |
| `{bark,erb,mel}Kurtosis` | `lowlevel.{bark,erb,mel}bands_kurtosis.mean`    | Peakedness of the band distribution                 |
| `{bark,erb,mel}Skewness` | `lowlevel.{bark,erb,mel}bands_skewness.mean`    | Asymmetry of the band distribution                  |
| `{bark,erb,mel}Spread`   | `lowlevel.{bark,erb,mel}bands_spread.mean`      | Spread across the bands                             |

### Extended — Rhythm & tonal aggregates

| JSON key         | Essentia Path                | What It Measures                                                |
| ---------------- | ---------------------------- | --------------------------------------------------------------- |
| `beatsLoudness`  | `rhythm.beats_loudness.mean` | Mean spectrum energy at beat positions (a plain number, not dB) |
| `chordsStrength` | `tonal.chords_strength.mean` | Mean chord-detector confidence                                  |
| `hpcpCrest`      | `tonal.hpcp_crest.mean`      | Crest of the harmonic pitch class profile                       |
| `hpcpEntropy`    | `tonal.hpcp_entropy.mean`    | Entropy of the profile: high is chromatic, low is diatonic      |

### Extended — Tonal/rhythm

| Field                                                                                      | Essentia source                        | Meaning                                                                                              |
| ------------------------------------------------------------------------------------------ | -------------------------------------- | ---------------------------------------------------------------------------------------------------- |
| `keyVotes`                                                                                 | `tonal.key_{krumhansl,temperley,edma}` | All three key-profile votes, each `{key, scale, strength}` (flat `key` / `mode` come from edma)       |
| `bpmFirstPeak` / `bpmFirstPeakWeight` / `bpmFirstPeakSpread`                               | `rhythm.bpm_histogram_first_peak_*`    | The main tempo-histogram peak                                                                        |
| `bpmSecondPeak` / `bpmSecondPeakWeight` / `bpmSecondPeakSpread`                            | `rhythm.bpm_histogram_second_peak_*`   | The second peak: evidence of half- or double-time ambiguity                                          |
| `tempo` / `tempoAgreement`                                                                 | `rhythm.bpm_tempocnn` / `rhythm.bpm_tempocnn_agreement` | TempoCNN's tempo in whole BPM, beside `bpm` (the beat tracker's), and the share of the track that agrees with it. Extractor `output-x64.9` and later; absent when not measured (an older extractor, under about 12 s, or no signal) |
| `tempoHalf` / `tempoHalfStrength`, `tempoDouble` / `tempoDoubleStrength` | `rhythm.bpm_tempocnn_half` / `_half_strength`, `rhythm.bpm_tempocnn_double` / `_double_strength` | The strongest tempo TempoCNN found within 4% of half of `tempo` and of double it, in whole BPM, each with a strength: the network's evidence there divided by its evidence at `tempo`. No threshold is applied and a strength can pass 1. For comparing two tracks across the octave; `tempo` itself is unchanged. A pair is absent when not measured or when it falls outside the network's 30 to 285 BPM range |
| `chordsKey` / `chordsScale`                                                                | `tonal.chords_key` / `chords_scale`    | Tonality from the chords                                                                             |
| `chordsHistogram`                                                                          | `tonal.chords_histogram`               | 24-bin chord distribution                                                                            |
| `chordsNumberRate`                                                                         | `tonal.chords_number_rate`             | How many different chords are used                                                                   |
| `tuningFrequency`                                                                          | `tonal.tuning_frequency`               | Reference tuning in Hz                                                                               |
| `tuningEqualTemperedDeviation` / `tuningDiatonicStrength` / `tuningNontemperedEnergyRatio` | `tonal.tuning_*`                       | Temperament deviation, diatonic strength, non-tempered energy                                        |
| `averageLoudness`                                                                          | `lowlevel.average_loudness`            | A simple 0..1 loudness, separate from the LUFS values                                                |

## Output Format

`mbxmoods.json`:

```json
{
  "version": "1.0",
  "generatedAt": "2026-02-06T...",
  "trackCount": 70000,
  "tracks": {
    "C:\\Music\\Artist\\Song.mp3": {
      "artist": "Artist",
      "title": "Song",
      "album": "Album",
      "genre": "Rock",
      "bpm": 128.0,
      "tempo": 128, "tempoAgreement": 0.93,
      "tempoHalf": 64, "tempoHalfStrength": 0.0412, "tempoDouble": 256, "tempoDoubleStrength": 0.0038,
      "key": "C",
      "mode": "major",
      "spectralCentroid": 2456.3,
      "spectralFlux": 0.2134,
      "loudness": -8.52,
      "danceability": 0.7821,
      "onsetRate": 3.45,
      "zeroCrossingRate": 0.0892,
      "spectralRms": 0.1245,
      "spectralFlatness": 0.2341,
      "dissonance": 0.3456,
      "pitchSalience": 0.6789,
      "chordsChangesRate": 0.8901,
      "mfcc": [-234.5, 45.2, -12.3, 8.7, -3.1, 1.2, -0.8, 0.5, -0.3, 0.2, -0.1, 0.1, -0.05],
      "dynamicRange": 7.3,
      "dynamicRangeSource": "essentia-lra",
      "loudnessMomentary": -11.82, "loudnessShortTerm": -10.47, "replayGain": -8.4,
      "silenceRate20dB": 0.02, "silenceRate30dB": 0.07, "silenceRate60dB": 0.21,
      "spectralRolloff": 4211.5, "spectralComplexity": 14.2, "spectralEntropy": 7.86,
      "spectralKurtosis": 21.1, "spectralSkewness": 3.42, "spectralSpread": 2.18e6,
      "spectralStrongPeak": 1.7, "spectralDecrease": -1.8e-8,
      "spectralEnergy": 0.0041, "spectralEnergyLow": 0.0015, "spectralEnergyMidLow": 0.0012,
      "spectralEnergyMidHigh": 0.0009, "spectralEnergyHigh": 0.0005,
      "hfc": 112.4,
      "barkCrest": 9.4, "barkFlatness": -9.1, "barkKurtosis": 7.3, "barkSkewness": 2.1, "barkSpread": 21.3,
      "erbCrest": 11.2, "erbFlatness": -8.7, "erbKurtosis": 5.8, "erbSkewness": 1.9, "erbSpread": 18.2,
      "melCrest": 10.6, "melFlatness": -8.4, "melKurtosis": 6.1, "melSkewness": 2.0, "melSpread": 19.5,
      "beatsLoudness": 0.027411, "chordsStrength": 0.61, "hpcpCrest": 6.2, "hpcpEntropy": 2.87,
      "keyVotes": {
        "krumhansl": { "key": "C", "scale": "major", "strength": 0.71 },
        "temperley": { "key": "C", "scale": "major", "strength": 0.68 },
        "edma":      { "key": "C", "scale": "major", "strength": 0.74 }
      },
      "bpmFirstPeak": 128.0, "bpmFirstPeakWeight": 0.62, "bpmFirstPeakSpread": 0.91,
      "bpmSecondPeak": 64.0, "bpmSecondPeakWeight": 0.21, "bpmSecondPeakSpread": 1.44,
      "chordsKey": "C", "chordsScale": "major", "chordsNumberRate": 0.021,
      "chordsHistogram": [12.4, 0.8, 3.1, "..."],
      "tuningFrequency": 440.2, "tuningEqualTemperedDeviation": 0.12,
      "tuningDiatonicStrength": 0.58, "tuningNontemperedEnergyRatio": 0.09,
      "averageLoudness": 0.87,
      "hpcp12": [1.0, 0.21, 0.44, "..."],
      "thpcp12": [1.0, 0.33, 0.18, "..."],
      "chromaFold": 6,
      "dynamicComplexity": 3.14,
      "beatsIntervalMean": 0.469, "beatsIntervalStdev": 0.011,
      "beatsIntervalMin": 0.44, "beatsIntervalMax": 0.51,
      "spectralCentroidStdev": 812.4, "spectralEnergyStdev": 0.0022,
      "dissonanceStdev": 0.041, "pitchSalienceStdev": 0.087, "hpcpEntropyStdev": 0.51,
      "zeroCrossingRateStdev": 0.031, "mfccStdev": [41.2, 18.6, "..."],
      "spectralContrastCoeffs": [-0.62, -0.71, "..."],
      "spectralContrastValleys": [-8.1, -8.6, "..."],
      "beatsLoudnessBandRatio": [0.41, 0.22, "..."],
      "gfcc": [-92.1, 41.3, "..."],
      "bitUsage": {
        "lowestNonZeroBit": 8,
        "bottomBitActivity": 0.4123,
        "effectiveBits": 19.47,
        "samplesAnalyzed": 1323000,
        "method": "ffmpeg-s32le-30s-mid-native-v2"
      },
      "hfEnergyRatio": 0.000028,
      "hfEnergyMethod": "managed-fft-radix2-30s-mid-native-v2",
      "hfSpectralStructure": {
        "flatness": 0.1326,
        "peakToMean": 41.8,
        "imagingSymmetry": -0.0408,
        "method": "truedat-v1-fft-rategate-2026-08-28-v2"
      },
      "lastModified": "2025-12-01T00:00:00.0000000Z",
      "analysisDuration": 4.2,
      "fileMd5": "d41d8cd98f00b204e9800998ecf8427e",
      "audioStreamSha256": "3a0be88f7ea54faa66f9e092ac40e0820197377d59a1b2c8c2d3a4b5c6d7e8f9",
      "audioStreamSha256Source": "flac-frames",
      "fingerprint.v1": {
        "fileSize": 8421376,
        "pathTail": "Artist/Album/Song.flac",
        "durationMs": 245123,
        "sampleRate": 96000,
        "channels": 2,
        "bitDepth": 24,
        "codec": "flac",
        "codecRaw": "audio/flac",
        "bitrate": 2745,
        "encoder": "reference libFLAC 1.3.2 20170101",
        "encoderRaw": "reference libFLAC 1.3.2 20170101",
        "audioHead64kMd5": "ab12cd34ef56789012abcdef34567890"
      },
      "truedat": {
        "hiresGenuine": "yes",
        "hiresConfidence": 1.0,
        "lossyTranscodeLikely": "n/a",
        "speechLikely": "no",
        "speechConfidence": 0.91,
        "speechMethod": "truedat-speech-v1.3-untuned-2026-08-13",
        "method": "truedat-v1-fft-rategate-2026-08-28"
      },
      "smfmScores": [22, 41, 8, 130, 95, 12, 4, 7, 88, 33],
      "smfmChannel": 3,
      "smfmBpm": 128.004
    }
  }
}
```

For MP3 entries, `fingerprint.v1` also carries a nested `mp3LameTag` block when the file has a Xing/Info+LAME header:

```json
"fingerprint.v1": {
  "...": "...",
  "codec": "mp3",
  "encoder": "LAME3.100",
  "mp3LameTag": {
    "version": "LAME3.100",
    "vbrMethodCode": 4,
    "vbrMethod": "VBR Method 4 (Two Pass)",
    "lowpassHz": 19500,
    "encoderDelay": 576,
    "encoderPadding": 1656,
    "musicCrc": 12345,
    "infoTagRevision": 0
  }
}
```

### Sony SMFM (12-TONE)

SMFM is off for a library that holds none, until `--smfm`, config `smfm` or `--refresh-smfm` asks. The scan that asks for a library holding none reads every file for it, including ones scanned before. Once a library holds SMFM, every scan reads it for new and changed files with no flag, with or without a store, and `--refresh-smfm` reads the unchanged ones again. `--no-smfm` skips one run, and the config key `no-smfm` keeps it out for good; both win over everything else. Values already in a catalog are kept, so turning it off removes nothing.

When a file carries a Sony SMFM block (embedded by Sony Music Center) and SMFM is on, truedat reads it from the header and writes `smfmScores` (10 raw slot scores, 0–255), `smfmChannel` (the index of the highest slot, not a mood name) and `smfmBpm`. The older `sensme*` key names are still read, and `--migrate` converts them.

Truedat only reads SMFM, so a missing block means the file has not been through Sony's tagger and no rescan adds it. `--list-smfm` reports every entry as `data`, `no-data` or `no-smfm`; `--list-missing-smfm` lists the entries without it; `--strip-smfm` removes the fields. See [`smfm-tools/`](smfm-tools/) for the format.

### `fingerprint.v1.codec`

The names: `mp3`, `aac`, `m4a`, `alac`, `flac`, `wav`, `aiff`, `wma`, `opus`, `vorbis`, `ogg`, `ape`, `mpc`, `wavpack`, and `other` with the container type kept in `codecRaw`. An `.asf` file holding audio is `wma`. An entry from an earlier build that labeled `.asf`, AIFF or WavPack as `other` is renamed from its `codecRaw` whenever the catalog is read and written back, with no new analysis. `wavpack` is lossless unless the file was made in WavPack's hybrid mode.

`wma` covers both WMA and WMA Lossless, and `m4a` covers both AAC and ALAC: the label comes from the file's type, which does not tell those pairs apart. Telling them apart needs ffprobe on the file, which is what `--convert-dir <folder> --wma-lossless-only` does. Entries from before `fingerprint.v1` carry no codec and are reported as `(not recorded)`.

### Identity fields

- **`fileMd5`** — MD5 of the whole file. Written only with `--file-md5`.
- **`audioStreamSha256`** — SHA-256 of the audio region, and the identity MBXHub indexes on. It survives moves, renames and tag edits. `audioStreamSha256Source` is present only when the region is not the default: `flac-frames` for FLAC (only the audio frames are hashed, so a retag does not change it, nor does an ID3v1 or APE tag at the end of the file) or `whole-file` when the audio region could not be located.
- **`fingerprint.v1`** — one flat key whose name contains a dot, **not** a `fingerprint` object with a `v1` child. A cheap composite (file size, path tail, audio properties, 64 KB head MD5) that the quick cache check uses. `bitDepth` and `encoder` let a file's claimed format be checked against its content.

### Authenticity blocks

Three measurements feed the verdict. FFmpeg reads up to 30 seconds at the original sample rate, starting a quarter of the way through tracks longer than a minute and at the beginning of tracks up to a minute long. When the bit-depth and high-frequency checks use the same window, they share those samples. Turning off one check can still leave FFmpeg running for the other.

Truedat omits measurements that do not apply. To fill missing measurements later, run `truedat --verify --backfill --backfill-level features`.

- **`bitUsage`** — FLAC, ALAC, WAV, AIFF and WavPack files reporting 24 bits or more. Truedat counts trailing zero bits per sample. `lowestNonZeroBit` is where the signal actually starts: 16-bit audio padded to 24 starts 8 bits higher than true 24-bit. Also `bottomBitActivity`, `effectiveBits`, `samplesAnalyzed` and `method`.
- **`hfEnergyRatio`** (+ `hfEnergyMethod`) — the share of energy above 22.05 kHz, at the file's own rate, only when that rate is above 44.1 kHz. An upsampler can add plausible low-bit activity but cannot invent energy above the original limit.
- **`hfSpectralStructure`** — `flatness`, `peakToMean`, `imagingSymmetry` from the same pass. An upsampled file shows a few narrow spikes in an otherwise empty band; real high-frequency content is broadband, or peaky but unrelated to the mid band. `imagingSymmetry` is written but not used in the vote.

For MP3, `fingerprint.v1.mp3LameTag.lowpassHz` is the strongest transcode sign: a "320 kbps" MP3 low-passed at 16 kHz was almost certainly made from a low-bitrate source. A re-encode by ffmpeg usually carries no LAME tag at all, which is a weaker sign.

### Authenticity verdict (`truedat` block)

```json
"truedat": {
  "hiresGenuine":            "yes" | "no" | "unknown" | "n/a",
  "hiresConfidence":         0.85,
  "lossyTranscodeLikely":    "yes" | "no" | "unknown" | "n/a",
  "lossyTranscodeConfidence": 0.92,
  "speechLikely":            "yes" | "no" | "unknown" | "n/a",
  "speechConfidence":        0.78,
  "speechMethod":            "truedat-speech-v1.3-untuned-2026-08-13",
  "prov":                    "up44",           // optional: pad16 | tc | up44 | lossy, joined with +
  "content":                 "speech",         // optional: speech | silence | silence?
  "method":                  "truedat-v1-fft-rategate-2026-08-28"
}
```

Each answer is one of four strings, not a yes/no. `"n/a"` means the test does not apply to this file (the hi-res check on a 16-bit or 44.1 kHz file, the transcode check on a FLAC); `"unknown"` means it applies but the signals are weak or disagree. The block is left out when nothing decided `"yes"` or `"no"` and no `prov` / `content` code is set.

- **Hi-res** needs a claim on both axes: lossless at 24-bit and above 44.1 kHz. It combines `bitUsage.lowestNonZeroBit` (weight 0.40), `hfEnergyRatio` (0.40), `bitUsage.effectiveBits` (0.20) and `hfSpectralStructure` (0.35). Padding is still reported as `prov: pad16` at any rate.
- **Transcode** (MP3 only) combines the encoder string (0.30), the LAME tag lowpass (0.35) and whether a LAME tag is present (0.20).
- The signals must together reach 70% of the available weight for a `"yes"` or `"no"`; one strong signal alone gives `"unknown"`.
- **`speechLikely`** votes over `danceability`, `chordsStrength`, `silenceRate60dB`, `zeroCrossingRate`, `bpmFirstPeakWeight` and the EDMA key strength. A `"yes"` also requires the zero-crossing signal to fire and `danceability` below 0.50; otherwise the answer drops to `"unknown"`. The verdict is untuned: review the `"yes"` set with `--list-speech`.

The verdict is computed each time an entry is written, never read back from the file, so a threshold change needs no rescan. The `method` and `speechMethod` tags change whenever the same file could answer differently. `--audit` logs each signal's vote and weight. Treat a verdict as strong evidence, not proof.

### What each check catches, and what it misses

| Check | Measures | Catches | Blind to |
|---|---|---|---|
| `bitUsage.lowestNonZeroBit` | Which bit the signal starts on | 16-bit audio padded into a 24-bit file | An upsample with dither added, which refills the low bits |
| `bitUsage.effectiveBits` | How many bits carry information | A 24-bit label with far fewer bits behind it | The same: dither raises this too |
| `hfEnergyRatio` | Energy above 22.05 kHz | A hi-res file with an empty top octave | Music that never had content up there; never decides alone |
| `hfSpectralStructure` | The shape of that band | Narrow spikes left by a cheap resampler | A good resampler, which leaves none |
| `mp3LameTag.lowpassHz` | The cutoff the encoder chose | "320 kbps" made from a low-bitrate source | Anything not MP3; MP3s with no Xing/LAME header |
| `encoder` string | What wrote the file | ffmpeg re-encodes, which carry no LAME tag | A second LAME pass, which rewrites the tag |

Bit checks run only on lossless files claiming 24-bit, high-frequency checks only above 44.1 kHz, and the transcode checks only on MP3. Outside those the answer is `"n/a"`.

**None of them can tell you where a file has been.** Audio that went through a video site comes back as a real 48 kHz file, whatever went in. Lossy audio re-wrapped in FLAC carries no tag or container evidence; what survives is the encoder's lowpass in the audio itself, and truedat does not look for that today — a FLAC is `"n/a"` for the transcode check whatever it was made from. That case is not covered.

## How Mood Vectors Work

MBXHub places each track on two axes, valence (sad ↔ happy) and arousal (calm ↔ energetic):

```
                    High Arousal
                         |
         Angry/Tense     |     Energetic/Happy
                         |
  Low Valence -----------+----------- High Valence
                         |
         Sad/Melancholy  |     Calm/Relaxed
                         |
                    Low Arousal
```

**Truedat does not compute these.** It writes features; MBXHub turns them into valence and arousal when it runs, so retuning that mapping never needs a rescan. The mapping is described at **[The Audio Features](https://mbxhub.com/12sfaq.htm)** on mbxhub.com.

## Visualization

```cmd
python src/visualize.py mbxmoods.json
```

A scatter plot of your library's mood distribution.

## iTunes Music Library XML

Truedat reads the iTunes Music Library XML format. It is how a scan learns of tracks you added. Without it a scan takes the tracks the catalog already lists, and `--folder` scans a music folder. Only `--preview` and `--seed-moods` need the XML. MusicBee writes it:

1. In MusicBee, go to **Edit > Preferences > Library**
2. Enable **"iTunes Music Library.xml"** export
3. MusicBee writes `iTunes Music Library.xml` to your library folder and keeps it current (it is rewritten when MusicBee exits)

## Integration with MBXHub

[Features - MBXHub](https://mbxhub.com/features.html#autoq) · [The Audio Features - MBXHub](https://mbxhub.com/12sfaq.htm) · [Download - MBXHub](https://mbxhub.com/download.html)

1. **Truedat** scans your library and writes `mbxmoods.json` (and the store, when you use one).
2. **MBXHub** loads it at startup and works out valence and arousal from the features.
3. **AutoQ** uses them for mood-aware shuffle, reactions and influence scoring.

Keep `mbxmoods.json` in your MusicBee Library folder (beside `AppData`) or in `%APPDATA%\MusicBee\MBXHub\`. MBXHub looks in both.

## License

- **truedat.exe**: MIT - Copyright (c) 2026-2027 Halrad LLC
- **System.Text.Json**: MIT - Copyright (c) .NET Foundation (provided by the installed .NET 10 runtime)
- **TagLibSharp**: LGPL-2.1 - [TagLibSharp](https://github.com/mono/taglib-sharp) (bundled in the executable)
- **Essentia tools**: AGPL-3.0 - [Essentia](https://github.com/MTG/essentia) by Music Technology Group, Universitat Pompeu Fabra. The extractor also carries a pre-trained tempo model (TempoCNN); its source and license statements are in `SBOM.md`.
- **FFmpeg tools**: GPL-3.0+ - [FFmpeg](https://ffmpeg.org/) (optional)
- **Chromaprint fpcalc**: LGPL-2.1 - [Chromaprint](https://acoustid.org/chromaprint) (optional)

See [LICENSE](LICENSE) and `SBOM.md` for details.

## Acknowledgments

This software uses [Essentia](https://essentia.upf.edu/), an open-source C++ library for audio analysis developed by the Music Technology Group at Universitat Pompeu Fabra.

If you use this in academic work, please cite:

> Bogdanov, D., Wack N., Gomez E., Gulati S., Herrera P., Mayor O., et al. (2013).
> ESSENTIA: an Audio Analysis Library for Music Information Retrieval.
> International Society for Music Information Retrieval Conference (ISMIR'13).

- [Essentia on GitHub](https://github.com/MTG/essentia)
- [Essentia Documentation](https://essentia.upf.edu/documentation.html)
