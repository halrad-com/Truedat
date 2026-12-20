# DIFFYCAT

Experimental offline comparison of two or more music inventories. A reviewer can ask which audio occurs at different paths, which streams have multiple placements in the same library and which paths hold conflicting audio. No keeper selection, renames, merges or deletions.

## Try the synthetic example

From this directory with a .NET 8 SDK, run the following in PowerShell. The harness uses only the runtime libraries. Its build is independent of the Truedat release build.

```powershell
dotnet run -- self-test compare
dotnet run -- compare --out example.json fixtures/desktop.json fixtures/laptop.json fixtures/archive.json
```

Choose a new output file outside the music roots. The comparator opens only the specified inventories and the new report. It refuses existing files. Its diagnostics go to stderr. Set `DIFFYCAT_DEBUG=1` for classification details. Exit codes are 0 for a written report or passing test, 1 for a failure and 2 for invalid command syntax. Inspect coverage even on success.

[The reference report](fixtures/comparison.json) accounts for ten files. Both streams appear in all three libraries. The archive holds Dawn twice under two folder spellings with different file sizes. Three covers remain separate observations. Substitute [laptop-after.json](fixtures/laptop-after.json) for the laptop inventory to get [the second report](fixtures/comparison-after.json). Two laptop audio paths changed. Its cover and both archive placements remain. The examples use invented data.

## JSON v1

A document is one UTF-8 JSON object. Field names are case sensitive. Reject unsupported kinds or versions, duplicate keys, missing required fields and unknown inventory fields. Preserve raw relative names. Only use path keys for comparison. Replace backslashes with forward slashes, normalize to Unicode NFC and compare with .NET ordinal case insensitivity. Do not resolve these names on the reviewing machine.

An inventory has `kind` equal to `diffycat.inventory`, integer `version` equal to 1, one `library` object and a `rows` array. See [desktop.json](fixtures/desktop.json).

* Each library has a stable, case-sensitive `id` for one machine and root, display labels `machine` and `root`, UTC `capturedUtc`, `coverage`, observed file `count` and `issues`. IDs must be distinct across the input set. Multiple roots on one machine are valid.
* A complete enumeration has `coverage` of `complete` and an empty issues array. Both `partial` and `unavailable` require issues with relative `scope` (or `.` for the root) and `reason`. An unavailable library has zero rows. Incomplete coverage cannot establish absence. Coverage describes enumeration. A complete inventory can still have unknown audio.
* Each row requires the original relative `path`, `sizeBytes`, UTC `modifiedUtc` and `state`. Use ISO 8601 timestamps ending in Z. A raw path occurs once per library. Empty components, drive letters, absolute paths, dot segments and control characters are invalid.
* A `verified` row is nonempty with a fresh stream `sha256` (64 hexadecimal digits) and `source` of `flac-frames` for FLAC or `invariant` for other supported formats. A hash verifies stream identity only. It says nothing about health, completeness, tags or equivalent audio in another encoding.
* `companion` covers nonempty files outside the supported extensions. `zeroLength` covers any empty file. `unknown` requires a `reason` and permits null size or time when unreadable. Only verified inventory rows carry source and hash. These four states must account for the full observed count.

A comparison has `kind` equal to `diffycat.comparison`, integer `version` equal to 1 and four arrays.

| Array | Contract |
| --- | --- |
| `libraries` | All source descriptors, including issues, even when a library contributes zero rows. |
| `rows` | One row per observation with a report-local unique `id`, its `library` ID, original path, size, time, state and any reason. Stream identities move to the groups. |
| `audioGroups` | One group per compatible `source` and lowercase `sha256`. The `members` array references every corresponding row ID, including singleton and repeated placements. Every verified row belongs to exactly one group. |
| `conflicts` | Each entry has `reason` and row IDs in `members`. A `pathCollision` lists the rows sharing a canonical path in one library. A `differentAudio` conflict lists the verified rows at a canonical path with multiple stream identities. Both findings can coexist. |

A match does not pick a preferred spelling or imply that a copy is redundant. Row IDs are local to a report. Compare reports using library ID, original path and stream evidence, never row ID alone. Inventories and reports may contain private names and paths. Keep real captures out of source control.
