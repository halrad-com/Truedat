# Truedat dependency surface — what's needed, what breaks if missing

The published Windows x64 `truedat.exe` requires the **.NET 10 Runtime for Windows x64**, including after a lightweight update. If Windows asks for .NET before the program starts, install that runtime first. Truedat does not download it.

Use `truedat --version` to identify the scanner and extractor. The current pair reports `output-x64.11 (current)`. It uses the same analysis rules as `.10`, so replacing `.10` with `.11` alone does not require a refresh. See the [build comparison](../essentia-build/OUTPUT-BUILDS.md).

## Lookup mechanism

All four native helpers (the extractor, `ffmpeg`, `ffprobe`, `fpcalc`) are located by `FindTool(exeName)` in `Program.cs`. The order is: beside `truedat.exe`, then each folder of the PATH environment variable. PATH is read in-process; no `where.exe` and no other child process is started to search it. A PATH entry is passed over when it is empty, when it is not a full path (`.` included), and when it is the current directory. Nothing else is searched: never the current directory, the catalog's or the library's folder, or the folder of the audio file. Result: drop binaries next to `truedat.exe` and they're found; nothing else needs configuration.

`winsqlite3.dll` (the store) is imported from the Windows system folder or from beside `truedat.exe` only (`DefaultDllImportSearchPaths` on every import in `Store/SqliteNative.cs`); the current directory and PATH are not searched for it.

## Dependency matrix

| File | Required? | Used by | Missing-file behavior |
|---|---|---|---|
| **.NET 10 x64 runtime** | Required | All commands, including `--version` | Windows cannot start the framework-dependent executable. |
| **`essentia_streaming_extractor_music.exe`** | Required for analysis | Default scan, `--file-list`, `--analyze-file`, `--folder` | Analysis stops with a missing-extractor error. |
| **`ffmpeg.exe`** | Optional for scanning, required for `--transcode` | Resampling, downmix and codec retries, bit-depth and high-frequency checks, feature backfill | Hi-res analysis uses the original file. Files that need a conversion can fail. FFmpeg measurements are omitted, feature backfill warns and `--transcode` cannot run. |
| **`ffprobe.exe`** | **SOFT** | `--transcode` (source-rate matching) | Lazy. `--transcode` still works without it but loses native-rate matching. Default scan does not call ffprobe. |
| **`fpcalc.exe`** | **SOFT**, and only with a store | A scan with `--chromaprint` and a store, or `--verify --backfill` with `--chromaprint`, or at `--backfill-level fingerprint` without it | Looked for beside the exe, then in the folders of PATH. `--chromaprint` (config key `chromaprint`) is off by default; `--no-chromaprint` stops both uses. Without a request, without `fpcalc.exe`, or without a store, no Chromaprint fingerprint is computed and nothing else changes. A file it fails on is logged and has no fingerprint. |
| **TagLibSharp** | Bundled in the executable | Tags, file properties and audio boundaries | No separate DLL is needed for a published build. |
| **System.Text.Json** | Provided by .NET 10 | Catalog and report JSON | Installed with the runtime. |

The modes `--fingerprint`, `--md5-only`, `--quick-fingerprint` and `--details` do not exist, and neither `essentia_streaming_md5.exe` nor `essentia_standard_chromaprinter.exe` is used. `fpcalc.exe` is used only for the store's fingerprint in the row above. The catalog carries no fingerprint from it.

## Source staging

By default, remote files and files with non-ASCII paths are copied to `%TEMP%\.truedat-stage` before analysis. The workers share one local copy. Its name uses a GUID and an ASCII extension, falling back to `.bin` when the original extension contains non-ASCII characters.

Staging triggers for:

- **UNC paths** (`\\server\share\…`) — method `staged`.
- **Mapped network drives** (a drive letter where `DriveInfo.DriveType == Network` — e.g. `Z:\` mapped to `\\server\share`) — method `staged`. Per-root memoized; one `DriveInfo` lookup per unique drive letter, then cached for the rest of the scan.
- **Local non-ASCII paths** — method `staged-fallback`. Covers the case where the existing `TryCreateHardlink` mitigation can't help (hardlinks don't help paths on volumes that don't host hardlinks).
- Local ASCII-only paths on local NTFS pass through directly — no copy.

The cache hierarchy is stage-aware and is tiers **1, 1.5, 2, and 4**. There is no tier 3. Tier-1 (path + mtime equality) and tier-1.5 (path match + mtime drift + a 64 KB head-hash check, `--no-quick-cache` to disable) do NOT open a staging handle — tier-1.5 reads only the first 64 KB from the original path. Tier-2 (path + audioStreamSha256), tier-4 (cross-SHA), and the cache-miss worker fan-out all route their body reads through one lazily-opened staged copy via `EnsureStagedSrc()` — opened on first body read, reused for every subsequent read, disposed in `finally`. So a tier-1 or tier-1.5 hit on a UNC library track stays free (or nearly free); a tier-2/4 hit or cache miss copies once and reuses the copy for later reads.

`SourceHandle.SourceLastWriteUtc` captures the source's mtime inside `OpenStagedSource` immediately after `File.Copy`. The scan modes record `TrackEntry.LastModified` from this snapshot instead of re-stat'ing at end-of-work, so a tag touch between the copy and the entry being persisted can't make the recorded mtime newer than the analyzed audio.

## Shared FFmpeg decode

`RunSourceWorkers` runs the identity and authenticity checks alongside Essentia. It reads tags separately when the library XML has not supplied them. `ComputeCompanions` requests up to 30 seconds of native-rate mono audio for bit depth and high frequencies. For example, on a typical 24-bit, 96 kHz FLAC the same samples feed both checks. Different windows require separate decodes. Any conversion to 44.1 kHz for Essentia is independent of these measurements.

## Staging and measurement flags

- `--no-stage` — disable staging; workers read source directly (pre-staging behavior).
- `--stage-dir <path>` — override the scratch dir used for staged source copies **and** the multi-channel downmix WAVs (default `%TEMP%\.truedat-stage`). Validated writable at startup; per-track stage failures fall back to direct read with a `  Warning:` stderr line. Giving two truedat runs different stage dirs keeps them apart for two of the three sweep targets, not all three; see the sweep-scope note below.
- `--no-bitusage` omits `bitUsage`.
- `--no-hf-analysis` omits `hfEnergyRatio`, `hfEnergyMethod` and `hfSpectralStructure`. Either check can still need FFmpeg when the other is disabled. Turning off both skips the authenticity decode.
- `--no-quick-cache` — disable the tier-1.5 head-64k quick-cache check. Relevant here because tier 1.5 is the one cache tier that does **not** open a staged copy on a mtime-drifted hit (it reads just the first 64 KB from the original path); disabling it pushes those hits down to tier 2, which does stage the whole file. On a UNC/mapped-drive library this flag trades a cheaper check for a full network copy on every tag-touched track, so it interacts with the staging cost even though it isn't a staging flag itself.

End-of-scan summary: `EmitStagingSummary` prints the lines from `StagingSummaryLines` to stdout, so they land in the run log:

- `Staging:    N staged from the network (one local copy per track)`, or `…, M direct-fallback (P% fell back)` when reads fell back to the source.
- `N local copies for non-ASCII file names`, with `(no network source)` when nothing came over the network.
- `source link slow or unstable — M of T reads bypassed staging`, when more than 5% of network stages fell back.
- `N staged file(s) briefly locked by another process — retried OK (see [stage-lock] lines; --stage-dir to relocate)`.
- `X MB pulled over the source link @ R MB/s while copying`.

No new dist dependencies; staging is pure-managed `File.Copy`. Orphans from killed scans are swept at next startup by `CleanupOrphanedFiles`.

**Startup sweep scope.** The sweep deletes aged-out (60+ minute old) leftovers from three places: staged copies, multi-channel downmix WAVs, and per-drive `<drive>\.truedat-tmp` hardlink scratch. In each place it deletes only a file whose whole name is one truedat writes there (`IsStageFileName`, `IsLinkFileName`: a new GUID in lowercase hex with truedat's own prefix and extension), so another program's files in a shared `--stage-dir` stay. A `.truedat-tmp` that is a junction or a symbolic link to another folder is not swept. `DownmixToStereo` writes into `--stage-dir`, so **two of the three** sweep targets (staged copies, downmixes) are isolated by giving each invocation its own `--stage-dir`. The third, `<drive>\.truedat-tmp` hardlinks, **cannot be relocated by `--stage-dir`** — a hardlink must live on the same volume as its source, so there is no directory to redirect. That target instead relies on two runtime guards, which apply to all three targets as the backstop: the sweep refuses entirely (with a stderr warning naming `--chunk` as the supported alternative) when `CountSiblingTruedatProcesses()` finds another truedat process on the machine, and separately spares any file touched within the last 60 minutes regardless of process visibility (covering a sibling on another machine, or a blocked process-enumeration call). Truedat is still single-instance by design and the supported cross-machine scaling path is `--chunk M/N` plus `--merge-moods`, not concurrent runs against one library — the guards make an accidental second run *safe* (it won't delete the first run's live files), not *supported*.

## Failure-mode summary

1. Without the x64 .NET 10 runtime, no command starts. Check this first if `truedat --version` fails to launch.
2. Without the music extractor, a scan cannot analyze tracks. Check `truedat --version` for the detected build.
3. Without FFmpeg, the scan can still analyze supported files. It cannot resample, downmix, retry unsupported codecs through FFmpeg or compute the bit-depth and high-frequency measurements. The verdict may report `"unknown"` with less evidence. `--transcode` requires FFmpeg. FFprobe is optional.

## Quick reference: dependency on/off matrix for the default scan

| `truedat library.xml` (default scan) | essentia ext. | ffmpeg | ffprobe | Result |
|---|---|---|---|---|
| All present | ✓ | ✓ | ✓ | Full feature set (see README's *Extracted Features* section for the measured field counts — deliberately not repeated here, since a hand-maintained number goes stale the moment a field is added) + verdict |
| ffprobe missing | ✓ | ✓ | ✗ | Same (ffprobe not used here) |
| FFmpeg missing | ✓ | ✗ | — | No bit-depth or high-frequency measurements. Files requiring conversion can fail. |
| Essentia missing | ✗ | — | — | Abort with error |
| All present, `--no-bitusage` | ✓ | ✓ | ✓ | No `bitUsage`. High-frequency analysis can still run. |
| All present, `--no-hf-analysis` | ✓ | ✓ | ✓ | No high-frequency measurements. Bit-depth analysis can still run. |
| All present, `--no-stage` | ✓ | ✓ | ✓ | Same output as "all present"; UNC / mapped-network / non-ASCII-local sources are read directly instead of via local copy |
