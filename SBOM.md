# Truedat - Software Bill of Materials (SBOM)

## Project

| Field        | Value                                                                                                                                                                                                         |
| ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Name         | Truedat (Music Mood Extractor & Fingerprinter)                                                                                                                                                                |
| Version      | 1.0.0 (assembly); release v0.5.5.5-EV5.1 — `truedat --version` prints both, e.g. `1.0.0.0-v0.5.5.5-EV5.1`                                                                                                       |
| Date         | 2026-12-25                                                                                                                                                                        |
| License      | MIT                                                                                                                                                                                                           |
| Framework    | .NET Framework 4.8                                                                                                                                                                                            |
| Output       | `truedat.exe` (single file, ILRepack merged)                                                                                                                                                                  |
| Code signing | `truedat.exe` and `essentia_streaming_extractor_music.exe` (modified and built by this project) are Authenticode-signed by **Halrad LLC** (SHA-256, RFC3161 timestamp from Sectigo) via `dist/sign.cmd` and `dist/sign-essentia.cmd`. The other binaries shipped beside them (`ffmpeg.exe`, `ffprobe.exe`, `fpcalc.exe`) are not signed by Halrad. |

## Components

### truedat.exe

| Component                    | Version                        | License                | Purpose                                                                                                                                                                                                                                                                                                               |
| ---------------------------- | ------------------------------ | ---------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| .NET Framework               | 4.8                            | MIT                    | Runtime (ships with Windows 10/11)                                                                                                                                                                                                                                                                                    |
| System.Security.Cryptography | 4.8 (BCL)                      | MIT                    | MD5 and SHA-256 used by file-MD5, audio-head MD5 (`fingerprint.v1`), and audio-stream SHA-256 (`audioStreamSha256`); SHA-NI hardware-accelerated on supported CPUs (framework assembly reference)                                                                                                                     |
| System.Text.Json             | 8.0.5                          | MIT                    | JSON serialization (merged into exe via ILRepack)                                                                                                                                                                                                                                                                     |
| Microsoft.Bcl.AsyncInterfaces | 8.0.0                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.Buffers               | 4.5.1                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.Memory                | 4.5.5                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.Numerics.Vectors      | 4.5.0                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.Runtime.CompilerServices.Unsafe | 6.0.0                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.Text.Encodings.Web    | 8.0.0                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.Threading.Tasks.Extensions | 4.5.4                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| System.ValueTuple            | 4.5.0                          | MIT                    | Needed by System.Text.Json (merged into exe via ILRepack)                                                                                                                                                                                                                                                             |
| winsqlite3.dll               | OS-provided (Windows 10 1803+) | Public Domain (SQLite) | The store, via `DllImport("winsqlite3.dll")` — no SQLite binary is shipped or built, and no NuGet provider is used. Probed at store open; a missing or too-old library refuses with a message instead of crashing (minimum 3.40). Compile options differ per OS build, so optional features are probed, never assumed |
| TagLibSharp                  | 2.3.0                          | LGPL-2.1               | ID3 tag writing for synthetic library generation; audio-property parsing and `InvariantStartPosition/EndPosition` locator for Phase 2 identity signals (merged into exe via ILRepack)                                                                                                                                 |

**Build tools:**

| Tool     | Version                                  | Purpose                                                       |
| -------- | ---------------------------------------- | ------------------------------------------------------------- |
| ILRepack | 2.0.34.2                                 | Merge assemblies into single exe                              |
| signtool | Windows SDK (via VS 2022 `VsDevCmd.bat`) | Authenticode-sign `truedat.exe` after each build (`dist/sign.cmd`) and the extractor once per extractor build (`dist/sign-essentia.cmd`) |

### essentia_streaming_extractor_music.exe (Built from Source)

The extractor is built from an Essentia source fork in `essentia-build/` targeting 64-bit Windows. The official Essentia builds are 32-bit only, which hits a 2GB memory limitation on large audio files. This fork cross-compiles x64 static binaries using MinGW on WSL2.

Source: [Essentia](https://essentia.upf.edu/) by Music Technology Group, Universitat Pompeu Fabra

| Component              | Version        | License      | Purpose                                                                                                             |
| ---------------------- | -------------- | ------------ | ------------------------------------------------------------------------------------------------------------------- |
| Essentia               | 2.1-beta6-dev  | AGPL-3.0     | Audio feature extraction (100+ features)                                                                            |
| FFmpeg                 | 7.1.1          | LGPL-2.1+    | Audio file decoding                                                                                                 |
| FFTW3                  | 3.3.2          | GPL-2.0+     | FFT computation                                                                                                     |
| Eigen3                 | 3.3.7          | MPL-2.0      | Linear algebra (header-only)                                                                                        |
| LAME                   | 3.100          | LGPL-2.0     | MP3 encoding                                                                                                        |
| libsamplerate          | 0.1.8          | BSD-2-Clause | Audio resampling                                                                                                    |
| zlib                   | 1.2.12         | zlib         | Compression                                                                                                         |
| TagLib                 | 1.11.1         | LGPL-2.1     | Audio metadata reading                                                                                              |
| libyaml                | 0.1.5          | MIT          | YAML/JSON output                                                                                                    |
| TempoCNN model weights | deeptemp-k16-3 | see below    | Tempo estimation (`rhythm.bpm_tempocnn` and the keys beside it), compiled into the extractor from `output-x64.9` on |

**TempoCNN model:** the extractor carries the weights of one pre-trained network, deeptemp-k16-3 (Schreiber and Müller, "A Single-Step Approach to Musical Tempo Estimation Using a Convolutional Neural Network", ISMIR 2018). They are taken from the frozen graph Essentia publishes at https://essentia.upf.edu/models/ and are kept in this repository as `essentia-build/tempocnn/deeptemp.bin` (SHA-256 `a3e8e4dc7045c862268ad262f73cfd2eb1108eaa8202e222a5b010b717a51469`); the build generates the compiled table from that file. No TensorFlow is linked. The authors' repository, https://github.com/hendriks73/tempo-cnn, states that its source code and models can be licensed under AGPL-3.0. Essentia's models page states that the models created by the MTG are licensed under CC BY-NC-SA 4.0 and are available under a proprietary license on request; it gives no separate statement for TempoCNN.

**Licensing:** Essentia is AGPL-3.0 for non-commercial use, with commercial licensing available from UPF. See https://essentia.upf.edu/licensing_information.html for full details including third-party dependency licenses.

**Build environment:**

| Tool          | Version   | Purpose                               |
| ------------- | --------- | ------------------------------------- |
| Ubuntu (WSL2) | 24.04 LTS | Build host                            |
| MinGW g++     | 13        | x86_64 cross-compiler (win32 threads) |
| Python        | 3.12      | WAF build system                      |
| CMake         | 3.28      | TagLib, Eigen builds                  |
| NASM          | 2.16      | FFmpeg SIMD assembly                  |

**Build documentation:** `essentia-build/bringup.md` (full step-by-step), `essentia-build/tools-summary.md` (all 53 built tools)

**Pre-built dependencies:** `essentia-build/3rdparty-x64-deps.tar.gz` contains all 9 third-party libraries as static x64 `.a` files, enabling a build without recompiling dependencies from source.

### Built Tools

| File                                     | Architecture | Build           | Source                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| ---------------------------------------- | ------------ | --------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `essentia_streaming_extractor_music.exe` | x64          | `output-x64.10` | Built from `essentia-build/` — mood analysis. `.5` added the binary frame-level output (`--frames-bin`, `framesInclude`) that `--edges` folds, and a build id in the output. `.6` fixed the decoder (large-block FLAC crashed, and APE, WMA Lossless and WMA Pro were cut short) and added the scan profile, which computes only the statistics truedat reads. `.7` decodes each track once into RAM and replays it to the later passes (capped per track; truedat sets the cap from the RAM available and the worker count), computes the chords and tuning HPCP in one pass, and no longer holds the whole track for danceability and dynamic complexity; its output is identical to `.6` apart from the build id. `.8` is the `.7` source and compiler flags built profile-guided with link-time optimization: the same output, about 2% less extractor time. `.9` adds TempoCNN's tempo (`rhythm.bpm_tempocnn`, `rhythm.bpm_tempocnn_agreement`) beside `rhythm.bpm`, computed without TensorFlow from the audio the extractor already decoded; every other output is `.8`'s, and it costs about 3% more extractor CPU. The last `.9` binary also writes the tempo's half and double, each with a strength (`rhythm.bpm_tempocnn_half`, `_half_strength`, `_double`, `_double_strength`); the tempo, its agreement and `rhythm.bpm` are the same as the earlier `.9` binaries'. The 2/3-argument invocations are unchanged. `.10` averages the spectral values over the sound only, counts low bass in full in the loudness, and takes the tempo from TempoCNN's summed output. |

The running build is identified by the MD5 it had before signing and named in `truedat --version` / the scan's tool check
(`KnownExtractors` in `Truedat/Program.cs`); `--edges` refuses an older one rather than silently
skipping the fold.

| File, before signing                                       | MD5                                | SHA-256                                                            |
| ---------------------------------------------------------- | ---------------------------------- | ------------------------------------------------------------------ |
| `essentia_streaming_extractor_music.exe` (`output-x64.10`) | `d74641d3e7ebe23821603c1e44e2959f` | `35b833c8958e4cfe6dcc1c71ed42ed5dcbdfe90e5b04826ff69a4cbdaa71b10d` |

The copy in `dist/truedat/` is signed, so its own hash differs from these and changes each time it is signed. To check
that copy, look at its digital signature (Halrad LLC, valid) and run `truedat --version`: it works out the hash from
before signing and shows `output-x64.10 (current)`.

Place it in the same folder as `truedat.exe`.

### Data files shipped beside truedat.exe

| File                     | Source                                                                                            | Purpose                                                                                                      |
| ------------------------ | ------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------ |
| `mbxmoods-schema.json`   | This project                                                                                      | The field registry: which catalog fields a scan leaves out. A copy is embedded in the exe.                   |
| `truedat-tag-names.json` | MusicBrainz Picard's published tag mapping (Appendix A: Tag Mapping), read 2026-12-05; names only | The reference tag name map: the tag fields truedat keeps and their spellings. A copy is embedded in the exe. |

### FFmpeg (Optional Dependency)

Truedat can optionally use FFmpeg for the hi-res resample to 44.1 kHz before analysis (with its libsoxr), multi-channel audio downmixing, opus decode retry, the bitUsage / HF-analysis authenticity signals, and the standalone `--transcode` utility. FFmpeg is a separate download, not built by this project. Pre-built Windows binaries are available from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/).

Source: [FFmpeg](https://ffmpeg.org/)

| Component   | Version                                                | License  | Purpose                                                                                |
| ----------- | ------------------------------------------------------ | -------- | -------------------------------------------------------------------------------------- |
| ffmpeg.exe  | 9.1 `9.1-full_build` from gyan.dev (gcc 16.2.0, MSYS2) | GPL-3.0+ | Hi-res resample, audio downmixing, decode retry, bitUsage / HF analysis, `--transcode` |
| ffprobe.exe | 9.1 `9.1-full_build` from gyan.dev (gcc 16.2.0, MSYS2) | GPL-3.0+ | `--transcode` source-property matching                                                 |

**Binaries:** the exact copies used are carried on the repo's `truedat-deps` branch (Git LFS), with a SHA-256 recorded per file in its `README.md`:

| File          | SHA-256                                                            |
| ------------- | ------------------------------------------------------------------ |
| `ffmpeg.exe`  | `3ab4a9c404504ebff6662d6a48661db952f88ee7fb7d5949a711cad7a763b2cf` |
| `ffprobe.exe` | `ff181a5b52664aae7a9f673c3a718440706b33511e8a3e38064ff4f21f1a7bed` |

Verified equal: the copies in `dist/truedat/` hash to the same values, so the shipped files are
the recorded ones. (The extractor on that branch is **not** current — it is MD5
`6f47bdfcaadfd4f510c5e1621c07945d`, `output-x64.5`, older than the `output-x64.10` shipped here.)

**Licensing:** This FFmpeg build is compiled with `--enable-gpl`, making the resulting binaries GPL-3.0+. See https://ffmpeg.org/legal.html for full details.

**Note:** FFmpeg is an optional external dependency. Without it, a multi-channel file, or a file in a codec the extractor cannot read, fails, and its error ends with `(install ffmpeg on PATH to auto-downmix)` or `(install ffmpeg on PATH to auto-transcode)`. Hi-res files are analyzed without the resample, and the bitUsage / HF-analysis fields are omitted. Truedat itself (MIT) does not link against FFmpeg — it invokes the executables as subprocesses.

### Chromaprint fpcalc (Optional Dependency)

With `--chromaprint` (config key `chromaprint`, off by default), `fpcalc.exe` beside `truedat.exe` or on PATH, and a store in force, truedat runs it on each file it analyzes and keeps the Chromaprint fingerprint in the store. It is not built by this project: the unmodified Windows x86-64 binary from the Chromaprint project's release.

Source: [Chromaprint](https://acoustid.org/chromaprint) ([acoustid/chromaprint](https://github.com/acoustid/chromaprint))

| Component  | Version                                               | License  | Purpose                                    |
| ---------- | ----------------------------------------------------- | -------- | ------------------------------------------ |
| fpcalc.exe | 1.6.2 (`chromaprint-fpcalc-1.6.2-windows-x86_64.zip`) | LGPL-2.1 | Chromaprint fingerprint, kept in the store |

**Binary:** the exact copy used is carried on the repo's `truedat-deps` branch (Git LFS):

| File         | SHA-256                                                            |
| ------------ | ------------------------------------------------------------------ |
| `fpcalc.exe` | `1fff0e00387ae96eb461f9913511e3adfd4f634cf80c67c761fc88f69027251e` |

**Licensing:** Chromaprint's own source is MIT; it includes parts of FFmpeg, and the binary links FFmpeg's libraries, so the binary as a whole is LGPL-2.1. Truedat itself (MIT) does not link against it — it invokes the executable as a subprocess.

**Note:** Without `--chromaprint`, without `fpcalc.exe`, or without a store, no fingerprint is computed and nothing else changes. truedat sends the fingerprint nowhere.

## Output Files

Everything truedat writes for a library is written beside its catalog: the catalog, its sidecar, the edges file, the
store, the `store-*.json` records, the error and skipped lists, scan summaries, the log, backups and archives.

### Analysis Mode

| File                                                  | Description                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| ----------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `mbxmoods.json`                                       | Mood vectors and the raw Essentia feature set per track (core always present, later waves nullable for back-compat; README's *Extracted Features* section carries the exact counts and how to re-measure them), plus identity fields `fileMd5` (maintained only with `--file-md5`), `fingerprint.v1`, `audioStreamSha256` (each nullable, omitted when missing); all hashes run concurrently with Essentia per track and are pure-managed (no subprocess). Legacy `audioMd5` / `chromaprint` keys from old scans are ignored on read and stripped by `--migrate`. |
| `mbxmoods.<host>.json`                                | Output of `--chunk M/N` — hostname-suffixed shard. Each machine in a chunked scan writes its own shard; combine with `--merge-moods` for a unified file.                                                                                                                                                                                                                                                                                                                                                                                                          |
| `mbxmoods-errors.csv`                                 | Failed tracks with error reasons (mood analysis). Suffixed `mbxmoods-errors.<host>.csv` under `--chunk`. A file's row is removed when a later scan puts it in the catalog.                                                                                                                                                                                                                                                                                                                                                                                        |
| `mbxmoods-review.json`                                | Review ledger: the files that failed, with the reason, and the files you decided about with `--review-corrupt`, `--review-removed`, `--review-ignore` or `--review-unignore`. It keeps the history of those decisions, with the name of the computer each was made on. Skipped and excluded files are in `mbxmoods-skipped.csv` instead. Beside the catalog; an earlier version's, in MusicBee's `AppData\MBXHub\review`, is moved here. A `tags` failure names what TagLib threw or returned. A file's record is removed when a later scan puts it in the catalog, when the library no longer lists the file, or by `--fixup` once the file is gone. Listed by `--list-review`.                    |
| `mbxmoods.mbxs`                                       | Binary sidecar written beside the catalog on every save — the same entries in a compact record layout. A player boots from this and falls back to the JSON.                                                                                                                                                                                                                                                                                                                                                                                                       |
| `mbxmoods-skipped.csv`                                | Every file a scan skipped and why (structural: missing / video / stream URL / non-audio / DSD / over `--max-duration`; or an `mbxmoods-exclude.json` rule). Suffixed per host under `--chunk`.                                                                                                                                                                                                                                                                                                                                                                    |
| `mbxmoods-verify.csv`                                 | Output of `--verify` — per-entry integrity report (status: OK / DRIFT / MISSING / NO_HASH / ERROR). Tab-separated. Excludes OK rows to keep size small.                                                                                                                                                                                                                                                                                                                                                                                                           |
| `mbxmoods-verify-quick.csv`                           | Output of `--verify --quick` — one row per catalog path: status, path and detail. It compares size and modification time only and never opens the audio. Comma-separated.                                                                                                                                                                                                                                                                                                                                                                                         |
| `mbxmoods-verify[.<host>.<M>of<N>].receipt.json`      | Coverage receipt per completed `--verify` pass: the slice walked and an order-independent XOR fold of those paths, so `--verify-coverage` can prove a sharded pass covered the catalog exactly once.                                                                                                                                                                                                                                                                                                                                                              |
| `truedat.log`                                         | Console output log (when `--audit` is used). A run that ends on an unexpected error adds a crash report to it, and a run that moves working files back beside the catalog adds the list of what it moved.                                                                                                                                                                                                                                                                                                                                                         |
| `mbxmoods-scan-<date>-<n>.txt`                        | The end-of-scan summary as printed, saved after each library scan (config `scan-summary`, on by default). Every one is kept — a few KB, and the record that a scan happened.                                                                                                                                                                                                                                                                                                                                                                                      |
| `mbxmoods.json.writer.lock`, `truedat.db.writer.lock` | Held open while one truedat writes to the library, so a second one stops with exit code 5. Holds the process id, the start time, the build and what it is doing. Removed when the run ends; one left by a run that was killed is harmless and is replaced by the next.                                                                                                                                                                                                                                                                                            |
| the path given to `--progress`                        | What the scan is doing (state, done, total, time left, process id), rewritten every few seconds and left in a final state. Written only when asked for. The file given to `--control` is written by the caller; truedat reads it and removes it.                                                                                                                                                                                                                                                                                                                  |

### Store and Edges (`--store`, `--edges` — preview)

Written only when a store is in force. Nothing creates one unasked; once a store exists at the
resolved location an ordinary scan uses it. See `STORE.md` for the schema and location rules.

| File                                                                                                          | Description                                                                                                                                                                                                                                                                                                                                                                                                                         |
| ------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `truedat.db`                                                                                                  | The SQLite store (schema 8) beside the catalog, or under `%LOCALAPPDATA%\truedat\<library-id>\` when the catalog folder is a share. With a store in force it is the authority: the scan records into it and the catalog and sidecar are published from it.                                                                                                                                                                          |
| `truedat.db-wal`, `truedat.db-shm`                                                                            | SQLite write-ahead log and shared-memory index. A live store's committed state spans all three files, which is why `--snapshot` bundles a `VACUUM INTO` copy rather than a file copy.                                                                                                                                                                                                                                               |
| `truedat.db.bak.v<N>.<ts>`, `.bak.remap.<ts>`, `.bak.roots.<ts>`, `.bak.purge-<capture>.<ts>`, `.bak.<ts>.db` | A whole copy of the store, taken before truedat changes it in bulk or replaces it (`--restore`, `--adopt-store`): before a schema update (a store from an earlier release is brought to schema 8 the first time this build opens it), before `--fixup --remap`, before a duplicate-folder repair, and before `--purge`. The newest `--keep-backups` (default 1) are kept: rotated when a copy is made and at the end of every scan. |
| `mbxedges.v1.json`                                                                                            | Edge companion for a player's transition logic: per-track head and tail rows (key and its agreement, tempo, loudness and fade shape, centroid, dissonance, chroma, texture, and each edge's divergence from the whole track). Rewritten after any scan that added edge rows, or by `--edges-export`.                                                                                                                                |
| `store-result.json`, `store-import-result.json`, `store-info.json`                                            | Machine-readable records of the last store write, import and info run — read by a launcher instead of scraping stdout.                                                                                                                                                                                                                                                                                                              |
| `pending\` in the staging folder                                                                              | In-flight edge data while a scan runs, under `%TEMP%\.truedat-stage` or `--stage-dir`; consumed when the scan writes the store.                                                                                                                                                                                                                                                                                                     |
| `mbxmoods.json.bak.<ts>.zip`                                                                                  | Compressed rotated backup taken before any catalog-mutating verb (`--keep-backups N`, default 1).                                                                                                                                                                                                                                                                                                                                   |
| `mbxmoods.json.imported.<hash>.zip`                                                                           | The catalog exactly as it was when a store was first seeded from it. Kept; `--keep-backups` never removes it.                                                                                                                                                                                                                                                                                                                       |
| `mbxmoods-clear-<ts>.zip`, `mbxmoods-reset-<ts>.zip`                                                          | The archive `--clear` or `--reset` writes before it removes anything: every file it takes for the library. `--restore` brings the catalog back, the store when one is in force, and — from a reset archive — your exclusion rules and duplicate verdicts.                                                                                                                                                                           |
| `mbxmoods-snapshot-<ts>.zip`                                                                                  | `--snapshot`: the catalog (and the store as a `VACUUM INTO` copy) plus a manifest carrying track count, schema, generation and SHA-256. `--restore` validates it opens and passes an integrity check before replacing anything.                                                                                                                                                                                                     |

### Synthetic Library Mode (`--synthesize`)

| File                                | Description                                                                                                                          |
| ----------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------ |
| `{output}/**/*.mp3`                 | Stub MP3 files with real ID3 metadata (artist, album, genre, year, BPM)                                                              |
| `{output}/mbxmoods.json`            | Mood entries with the core Essentia features for all generated tracks (the later nullable waves are only populated by live analysis) |
| `{output}/.synthetic-manifest.json` | Manifest for idempotent reruns (tracks generated, seed, settings)                                                                    |

### Analyze Mode (`--analyze-file`, single-track)

| File          | Description                                                                                                             |
| ------------- | ----------------------------------------------------------------------------------------------------------------------- |
| stdout (JSON) | Single track's Essentia feature set as JSON (nullable beyond the core; counts in README's *Extracted Features* section) |

### Batch Mode (`--file-list`)

| File          | Description                                                                                              |
| ------------- | -------------------------------------------------------------------------------------------------------- |
| stdout (JSON) | Summary with processed/failed counts, elapsed time, and error details (when `--json-output` or failures) |

### Hash-Only Mode (`--hash-only --level fingerprint\|stream`)

Identity-only passes (no Essentia). Requires `--file-list` + `--output <ndjson>`. Appends one identity envelope per file as NDJSON to the manifest path.

| File                          | Description                                                                |
| ----------------------------- | -------------------------------------------------------------------------- |
| `<output>`                    | NDJSON manifest, one identity envelope per line                            |
| `mbxhub-hash-only-errors.csv` | Failed tracks, tab-separated `path\terror` (written next to the file list) |
| stderr                        | `[OK]` / `[FAIL]` / `[SKIP]` per file + run summary                        |

Each envelope carries `identity.fingerprint.v1` (composite: pathTail + fileSize + audio props + 64 KB invariant-region MD5) in both levels; `identity.audioStreamSha256` (streaming SHA-256 over the audio region) in `--level stream` only.

### Catalog Prep (`src/catalog-prep.py`, developer tool)

| File                             | Description                                                      |
| -------------------------------- | ---------------------------------------------------------------- |
| `data/synthlib-catalog.jsonl.gz` | Gzipped JSON Lines catalog of track metadata + acoustic features |
| `data/downloads.json`            | Download manifest with SHA-256 integrity hashes                  |

## Developer Tools (Python, not shipped)

| Script                | Purpose                                                                      | Dependencies              |
| --------------------- | ---------------------------------------------------------------------------- | ------------------------- |
| `src/catalog-prep.py` | Build synthetic library catalog from MusicBrainz + AcousticBrainz data dumps | zstandard, requests, tqdm |
| `src/analyze.py`      | Direct Essentia analysis via Python bindings                                 | essentia, numpy           |
| `src/visualize.py`    | Scatter plot of mood distribution from mbxmoods.json                         | matplotlib                |
| `src/libscan.py`      | Library scanning and statistics                                              | (stdlib only)             |

Python dependencies for catalog-prep are listed in `src/requirements-catalog.txt`.

## Platform Support

| Platform           | Status    |
| ------------------ | --------- |
| Windows 10 (1903+) | Supported |
| Windows 11         | Supported |

## Security Considerations

- No network access at runtime
- Reads audio files (read-only) and iTunes Music Library XML
- Writes the JSON catalog and its binary sidecar next to the input XML file, and — when a store is
  in force — a SQLite database beside them (or under `%LOCALAPPDATA%` when that folder is a share;
  a network path is refused unless named explicitly, and then opened with exclusive locking)
- SQLite comes from the OS (`winsqlite3.dll`) via P/Invoke; no database engine is shipped, and the
  library is version-probed at open rather than assumed
- No telemetry or external services
- Child process arguments (ffmpeg, ffprobe, Essentia, fpcalc) are sanitized via `PathHelper.QuoteArg()` to prevent command injection from malicious file paths in the iTunes XML
- iTunes XML parser uses `DtdProcessing.Ignore` to prevent XXE entity expansion
- Video files and structurally non-analyzable inputs (DSD, remote stream URLs) are filtered out before processing; speech content (podcasts, talk) is analyzed by default and skipped only by an explicit exclusion rule
