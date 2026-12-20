# DIFFYCAT

Experimental offline comparison of two or more music inventories. A reviewer can ask which audio occurs at different paths, which streams have multiple placements in the same library and which paths hold conflicting audio. No keeper selection, renames, merges or deletions.

## Build once and copy to each Windows x64 machine

From the repository root, run [`.\build-diffycat.cmd`](../../build-diffycat.cmd) with the .NET 8 SDK. The command runs `self-test all` on a staged executable. Only a passing build replaces `dist\diffycat\diffycat.exe`. The Truedat build is separate.

Copy just `diffycat.exe` to each machine. It uses the installed x64 .NET 8 runtime. Check for `Microsoft.NETCore.App 8.0.x` with `dotnet --list-runtimes`, or run `.\diffycat.exe self-test all` to check the executable directly. The synthetic examples are embedded. Inventory capture also needs an existing `truedat.exe` through `--truedat`. Use the same Truedat build on all machines when possible.

Put `diffycat.exe` beside `truedat.exe` and open PowerShell in that folder. Set the music root on each machine. The example uses the computer name as the stable ID for one music root per machine. Give each root a distinct ID if you capture more than one.

```powershell
$music = 'D:\Music'
$truedat = '.\truedat.exe'
$id = $env:COMPUTERNAME
$out = Join-Path $env:USERPROFILE ("diffycat-" + $id + "-" + (Get-Date -Format yyyyMMdd-HHmmss))
& ".\diffycat.exe" inventory --id $id --root $music --truedat $truedat --out $out
```

Keep the leading `&` when using a quoted executable path in PowerShell. DIFFYCAT prints the music and output folders first. While Truedat hashes the audio, the console reports files processed, percent and elapsed time every three seconds. Verification follows hashing. Wait for **Saved inventory** and the full path to `inventory.json`. A file counted as unsupported has no verified stream identity. The other verified files can still be compared.

Copy only `inventory.json` from each new output folder to a private review folder on one machine. Rename the three copies to `desktop.json`, `laptop.json` and `archive.json` to keep them separate. From the DIFFYCAT folder, adjust the review folder and run the comparison once.

```powershell
$review = Join-Path $env:USERPROFILE 'LibraryReview'
.\diffycat.exe compare --out "$review\comparison.json" "$review\desktop.json" "$review\laptop.json" "$review\archive.json"
```

Open `comparison.json` in the reader. Use a fresh filename for each comparison. Keep capture and review folders outside all music roots. See [Capture on Windows](#capture-on-windows) for coverage and privacy details.

## Try the synthetic example

From this directory with a .NET 8 SDK, run the following in PowerShell. The harness uses only the runtime libraries. Its build is independent of the Truedat release build.

```powershell
dotnet run -- self-test all
dotnet run -- compare --out example.json fixtures/desktop.json fixtures/laptop.json fixtures/archive.json
dotnet run -- compare --out conflicts.json fixtures/edge-a.json fixtures/edge-b.json
```

Choose a new output file outside the music roots. The comparator opens only the specified inventories and the new report. It refuses existing files. Its diagnostics go to stderr. Set `DIFFYCAT_DEBUG=1` for classification details. Exit codes are 0 for a written report or passing test, 1 for a failure and 2 for invalid command syntax. Inspect coverage even on success.

[The reference report](fixtures/comparison.json) accounts for ten files. Both streams appear in all three libraries. The archive holds Dawn twice under two folder spellings with different file sizes. Three covers remain separate observations. Substitute [laptop-after.json](fixtures/laptop-after.json) for the laptop inventory to get [the second report](fixtures/comparison-after.json). Two laptop audio paths changed. Its cover and both archive placements remain. The examples use invented data.

## Capture on Windows

To capture directly from source, run the following in `tools/diffycat` with the .NET 8 SDK. Use the existing Truedat executable and a separate new output directory for each library. Keep the music tree still during capture. Supply the arguments in the order shown.

```powershell
dotnet run -- self-test inventory
dotnet run -- inventory --id desktop --root D:\Music --truedat ..\..\dist\truedat\truedat.exe --out C:\Reports\run1 --machine Desktop --root-label Music
```

The parent output directory must already exist. Keep it outside all source trees, on a regular local path with no links or drive aliases. Capture checks both the supplied names and the resolved directories before creating output. Use ordinary filesystem paths. Device paths and alternate data streams are rejected for capture destinations and report output. The final two labels are optional as a pair and default to the computer and root folder names. Reuse the same ID across captures. The comparator cannot tell when two IDs represent the same or nested roots. Check for overlap before interpreting duplicates.

The inventory includes hidden and system files. A skipped link or inaccessible subtree goes in the issue list. An inaccessible file stays in the rows. For supported nonempty files the harness runs Truedat's stream hash pass once and checks each result by exact source path, reported size and a second file stat. One failed hash can make Truedat exit 1. Valid results survive. A missing, repeated, changed, whole-file or unrecognized result stays unknown.

An explicit error takes precedence over a success line. Contradictory fingerprint and stream sources withhold verification. A malformed error table or manifest stops capture. Only transfer `inventory.json` for comparison. The file list, error table, logs and raw hash manifest can reveal absolute paths and computer names. They stay in the new output directory.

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
