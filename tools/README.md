# tools/

Scripts and helpers that sit alongside the truedat exe but ship outside it.

## verify-audiosha-determinism.ps1

Cross-machine sanity rig for `audioStreamSha256`. Verifies that two machines
holding the same audio bytes produce the same `audioStreamSha256` — useful
whenever you need to confirm the hash is content-stable across volumes,
filesystems, or TagLib versions.

### How it works

The script enumerates audio files under a directory, writes a temp file-list,
and runs:

```text
truedat.exe --hash-only --level stream --file-list <tmp> --output <manifest>
```

The `--output <path>` flag makes truedat write one identity envelope per file
as NDJSON to `<manifest>`. Each run replaces the manifest; it does not append.
No HTTP server required — the rig is fully offline.

Each NDJSON line carries `identity.audioStreamSha256` and, when the hash is not
the default kind, `identity.audioStreamSha256Source`. The values are:

- **`invariant`** (left out): the hash covers TagLib's audio region, so a tag
  edit does not change it.
- **`flac-frames`**: a FLAC file, hashed from its first audio frame to the end.
  A tag edit does not change it either.
- **`whole-file`**: TagLib found no audio region, so the hash covers the whole
  file. A tag edit changes it.

The catalog and this manifest use the same labels for the same hash.

### Two-machine verification protocol

1. **Pick a small representative directory.** ~20 files mixing FLAC, MP3, M4A,
   OGG. Include some edge cases: a file with embedded cover art, a file with
   extensive ID3v2 tags, an untagged WAV, a FLAC with custom Vorbis comments.
2. **Copy that directory byte-for-byte to both machines.** Use `robocopy /MIR`
   or equivalent. Verify with `Get-FileHash` after copy that file MD5s match
   on both sides — this rules out copy corruption masquerading as hash drift.
3. **Run the rig on each machine:**

   ```powershell
   pwsh -File tools/verify-audiosha-determinism.ps1 `
       -InputDir D:\test-corpus `
       -OutputManifest C:\out\manifest-machineA.ndjson
   ```

4. **Diff the manifests.** Every `audioStreamSha256` should match. Every
   `audioStreamSha256Source` should also match — if one machine falls back to
   `"whole-file"` and the other doesn't, that's a TagLib environmental
   difference worth investigating before declaring determinism verified.
5. **Tag-edit invariance check.** Edit a tag on one machine (e.g. change a
   title in MP3Tag), re-run the rig on that machine, and diff the new
   manifest against the original from the other machine:
   - Files where `audioStreamSha256Source` is `"invariant"` (the omit-default)
     should still match — the audio region didn't change.
   - Files where `audioStreamSha256Source` is `"flac-frames"` should still
     match too: the hash starts at the first audio frame, so a tag edit does
     not reach it.
   - Files where `audioStreamSha256Source` is `"whole-file"` will diverge
     for the edited file. This is the pass criterion: the source signal is
     meaningful and consumers can trust it.

### Exit codes

The script exits 0 on success and 1 if truedat returns non-zero or the manifest
isn't produced. Per-file failures are written to `mbxhub-hash-only-errors.csv`
adjacent to the file-list (truedat's existing convention).

## init-dedupe-verdicts.ps1

Creates or updates the verdicts file for a `--duplicates` report.

```powershell
pwsh -File tools/init-dedupe-verdicts.ps1 `
    -Manifest mbxmoods-duplicates.json `
    -Verdicts mbxmoods-duplicates.verdicts.json
```

It adds one entry per duplicate group, keyed by the group's `key`, with an
empty `verdict`. An exact group gets its keeper filled in; a probable group
does not. A verdict you already wrote is never replaced, so an `expected`
verdict survives every new report. Entries for groups no longer detected are
kept.

## apply-dedupe-verdicts.ps1

Moves the losers of each `resolve` group into a quarantine folder. It never
deletes a file.

```powershell
pwsh -File tools/apply-dedupe-verdicts.ps1 `
    -Manifest mbxmoods-duplicates.json `
    -Verdicts mbxmoods-duplicates.verdicts.json `
    -ManifestRoot <root the report was made on> `
    -Root <library root to act on> `
    [-QuarantineRoot <folder>] [-Apply] [-LogCsv <path>]
```

- Without `-Apply` it only prints the plan. With `-Apply` it moves the files.
- Paths are moved from `-ManifestRoot` to `-Root`, so one verdicts file works
  on any copy of the library. A path that leaves the root with `..` is passed
  over.
- The quarantine folder defaults to `<Root>-quarantine`. When `-Root` is a
  whole drive or share, name one with `-QuarantineRoot`.
- It skips `expected` groups and groups with no verdict. A group whose keeper
  is missing is skipped. A move whose target already exists is refused.
- Running it again is safe: a loser already in quarantine is reported, not
  moved.
- `-LogCsv` appends each plan line to a CSV as it is decided, and a move once
  it is made, so a run that stops part way has a record of what it moved.

## tests/

- `tests/test-dedupe-verdicts.ps1` tests the two scripts above on files it
  makes in the temp folder. No arguments.
- `tests/test-review-ledger.ps1` runs a truedat build against small files it
  makes, and checks the review list it writes. `-TruedatExe` defaults to
  `dist\truedat\truedat.exe`.
- `tests/test-json-audit.ps1` checks that a JSON scan prints exactly one JSON
  value, using a short FLAC clip from `tests/edges/fixtures`. It needs
  PowerShell 7 and the Essentia extractor beside the exe, and it refuses to run
  while another truedat is running. `-TruedatExe` defaults to
  `dist/truedat/truedat.exe`; `-OutputDirectory` sets where it keeps its
  evidence.

Each exits 1 on any failure.
