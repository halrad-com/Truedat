# DIFFYCAT

Experimental offline comparison of two or more music inventories. A reviewer can ask which audio occurs at different paths, which streams have multiple placements in the same library and which paths hold conflicting audio. No keeper selection, renames, merges or deletions.

## Compare your computers in File Explorer

1. Copy `diffycat.exe` beside `truedat.exe` on each Windows x64 computer. A `diffycat.exe` in a `tools` folder also finds `truedat.exe` in the `truedat` folder next to it. DIFFYCAT requires the x64 .NET 8 runtime. Capturing with Truedat 0.5.5.5-EV6 also requires the x64 .NET 10 runtime. Comparing existing inventories only requires DIFFYCAT and its runtime. Use the same Truedat build on each computer when possible.
2. Double-click `diffycat.exe`. Press Enter for the suggested Music folder, paste or drag another folder into the prompt, or type Q to cancel. You can also drop a music folder directly onto the EXE to start immediately.
3. Look for **Saved inventory**. A computer named `Desktop` creates `%USERPROFILE%\diffycat-Desktop\Desktop.json`. The next run uses `diffycat-Desktop-2`, keeping the first capture intact. Only copy the machine's JSON file. Leave the private logs and file list behind.
4. Collect the JSON files in one private folder outside your music library. Select two or more together and drop them onto `diffycat.exe`. Open the saved `comparison.json` in the reader. Later comparisons get a number if that name is taken. Comparison works without Truedat.

The console shows the destination, files processed, percentage and elapsed time. Progress updates every three seconds during hashing. Verification follows hashing. Unsupported files have no verified stream identity. You can still compare the verified audio.

## Command hints

Run these commands in the DIFFYCAT folder. Paths with spaces need quotes.

```cmd
diffycat --help
diffycat --help all
diffycat --help inventory
diffycat --help compare
diffycat "D:\Music"
diffycat compare Desktop.json Laptop.json Archive.json
diffycat self-test all
```

Use `--truedat <exe>` to select a scanner elsewhere. For several libraries on one computer, give each a stable `--id` and keep their files in separate folders or give each a distinct `--machine` label. The label sets the displayed machine and filename. Use `--out` for a new inventory directory or a new comparison file. DIFFYCAT can still read earlier inventories named `inventory.json`.

## Build from source

Run [`build-diffycat.cmd`](../../build-diffycat.cmd) from the repository root with the .NET 8 SDK. Only a passing single-file build replaces `dist\diffycat\diffycat.exe`. In this layout DIFFYCAT also looks for `dist\truedat\truedat.exe`. The two builds are independent.

## Try the synthetic example

From this directory with a .NET 8 SDK, run the following in PowerShell. The harness uses only the runtime libraries. Its build is independent of the Truedat release build.

```powershell
dotnet run -- self-test all
dotnet run -- compare --out example.json fixtures/desktop.json fixtures/laptop.json fixtures/archive.json
dotnet run -- compare --out conflicts.json fixtures/edge-a.json fixtures/edge-b.json
```

Choose a new output file outside the music roots. The comparator opens only the specified inventories and the new report. It refuses existing files. Progress and saved paths go to stdout. The comparison summary and errors go to stderr. Set `DIFFYCAT_DEBUG=1` for classification details. Exit codes are 0 for a written report or passing test, 1 for a failure and 2 for invalid command syntax. Inspect coverage even on success.

[The reference report](fixtures/comparison.json) accounts for ten files. Both streams appear in all three libraries. The archive holds Dawn twice under two folder spellings with different file sizes. Three covers remain separate observations. Substitute [laptop-after.json](fixtures/laptop-after.json) for the laptop inventory to get [the second report](fixtures/comparison-after.json). Two laptop audio paths changed. Its cover and both archive placements remain. The examples use invented data.

## Capture on Windows

To capture directly from source, run the following in `tools/diffycat` with the .NET 8 SDK. Use the existing Truedat executable and a separate new output directory for each library. Keep the music tree still during capture.

```powershell
dotnet run -- self-test inventory
dotnet run -- inventory --id desktop --root D:\Music --truedat ..\..\dist\truedat\truedat.exe --out C:\Reports\run1 --machine Desktop --root-label Music
```

The parent output directory must already exist. Keep it outside all source trees, on a regular local path with no links or drive aliases. Capture checks both the supplied names and the resolved directories before creating output. Use ordinary filesystem paths. Device paths and alternate data streams are rejected for capture destinations and report output. The optional labels default to the computer and root folder names. Reuse the same ID across captures. The comparator cannot tell when two IDs represent the same or nested roots. Check for overlap before interpreting duplicates.

The inventory includes hidden and system files. A skipped link or inaccessible subtree goes in the issue list. An inaccessible file stays in the rows. For supported nonempty files the harness runs Truedat's stream hash pass once and checks each result by exact source path, reported size and a second file stat. A failed hash makes Truedat end with exit code 6 (1 in older builds). Valid results survive. A missing, repeated, changed, whole-file or unrecognized result stays unknown.

An explicit error takes precedence over a success line. Contradictory fingerprint and stream sources withhold verification. A malformed error table or manifest stops capture. Only transfer `<machine>.json` for comparison. The file list, error table, logs and raw hash manifest can reveal absolute paths and computer names. They stay in the new output directory.

The [conflict example](fixtures/edge-comparison.json) includes case collisions, different audio, unreadable and empty copies, artwork of unequal size, a second encoding and repeated padding tracks. Two placements in a folder can legitimately contain the same stream. Count distinct groups when evaluating a possible folder match.

## Experimental JSON v1

A document is one UTF-8 JSON object without a byte order mark. Field names are case sensitive. Inventory and comparison readers should reject unsupported kinds or versions, duplicate keys, missing required fields and unknown fields. This experimental contract requires a new version for schema changes once adopted. Preserve raw relative names. The producer replaces backslashes with forward slashes, normalizes to Unicode NFC and compares with .NET ordinal case insensitivity. Consumers use the exported path groups directly. Never resolve these names on the reviewing machine.

An inventory has `kind` equal to `diffycat.inventory`, integer `version` equal to 1, one `library` object and a `rows` array. See [desktop.json](fixtures/desktop.json).

* Each library has a stable, case-sensitive `id` for one machine and root, display labels `machine` and `root`, UTC `capturedUtc`, `coverage`, observed file `count` and `issues`. IDs must be distinct across the input set. Multiple roots on one machine are valid.
* A complete enumeration has `coverage` of `complete` and an empty issues array. Both `partial` and `unavailable` require issues with relative `scope` (or `.` for the root) and `reason`. An unavailable library has zero rows. Incomplete coverage cannot establish absence. Coverage describes enumeration. A complete inventory can still have unknown audio.
* Each row requires the original relative `path`, `sizeBytes`, UTC `modifiedUtc` and `state`. Use ISO 8601 timestamps ending in Z. A time is recorded as the file system gave it, and the comparator never compares times. Equal size and time do not prove equal bytes, and a copy on another file system can differ by up to two seconds. A raw path occurs once per library. Empty components, drive letters, absolute paths, dot segments and control characters are invalid.
* A `verified` row is nonempty with a fresh stream `sha256` (64 hexadecimal digits) and `source` of `flac-frames` for FLAC or `invariant` for other supported formats. A hash verifies stream identity only. It says nothing about health, completeness, tags or equivalent audio in another encoding.
* `companion` covers recognized nonempty sidecars such as images, playlists and notes. Their content equality is unproven. `zeroLength` covers any empty file. `unknown` includes unsupported media and unrecognized extensions, requires a `reason` and permits null size or time when unreadable. Only verified inventory rows carry source and hash. These four states must account for the full observed count.
* Each library's `capture` records `method` (`fresh-stream`), `harnessVersion`, `truedatSha256` of the executable and the exact `audioExtensions` list. See [Format.cs](Format.cs) for the allowed audio and companion extensions. Catalog values cannot count as verified. The examples use a synthetic executable digest.

Timestamps retain up to seven fractional digits, depending on the source filesystem. The capture timestamp marks the start. Equal file sizes and times do not establish byte equality. A file modified and restored between observations can evade the size and time check.

A comparison has `kind` equal to `diffycat.comparison`, integer `version` equal to 1 and five arrays.

| Array | Contract |
| --- | --- |
| `libraries` | All source descriptors, including issues, plus `inventorySha256` over the exact input bytes and `absenceProvable` for each library. |
| `rows` | One row per observation with a report-local unique `id`, its `library` ID, original path, size, time, state and any reason. Stream identities move to the groups. |
| `pathGroups` | One `members` array per canonical relative path. Every row ID belongs to exactly one path group, including singletons, companions and unreadable files. |
| `audioGroups` | One group per compatible `source` and lowercase `sha256`. The `members` array references every corresponding row ID, including singleton and repeated placements. Every verified row belongs to exactly one group. |
| `conflicts` | Each entry has a `reason` and row IDs in `members`. More than one reason can apply to the same path. |

The four conflict reasons are defined as follows.

* `pathCollision` lists the rows sharing a canonical path within one library.
* `differentAudio` lists all verified rows at a canonical path with multiple stream identities.
* `stateMismatch` includes every row at a path with more than one state, including a verified copy opposite an unreadable or empty file.
* `differentCompanionSize` lists all companions at a path with more than one companion size.

Only a complete inventory with zero unknown rows sets `absenceProvable` to true. Even then the claim is limited to the absence of a particular supported stream identity in that snapshot. A different encode may exist. Mixed builds generate a warning. The report has no creation timestamp. Reordering input files yields identical bytes. Editing a file, including reordering its rows, changes its inventory digest.

A match does not pick a preferred spelling or imply that a copy is redundant. Row IDs are local to a report. Bind saved decisions to library ID, original path, source and full hash. Inventories and reports may contain private names and paths. Keep real captures out of source control.

## Synthetic replay

`self-test replay` reads only example documents. It checks the two-library memberships against the three-library run, reverses the input order, withholds absence claims for incomplete evidence and reproduces all three reference reports. The ten-file example retains two groups of four and three verified placements plus three companions. The separate conflict example has five findings. These tests do not establish a production interface or a file operation policy.
