# Truedat — notes for coding agents

Claude Code loads this file for sessions in this repo. It holds the rules that must not break. Reference material is in
`README.md`, `STORE.md` and `SBOM.md`. Local working notes go in `docs/`, which is gitignored; never link to it from a file
that ships.

## What this is

A Windows .NET command-line tool. It analyzes a music library's audio and writes `mbxmoods.json` (moods, Essentia
features, identity, authenticity). MBXHub's AutoQ reads it.

- Build with `build-truedat.cmd` and the .NET 10 SDK. The script publishes a framework-dependent Windows x64
  single-file Release build to `dist/truedat/truedat.exe`. Edit documents and JSON resources at the root.
  The script copies them to the distribution folder. For isolated builds pass both `--artifacts-root` and
  `--distribution-root` with absolute private directories. Signing and packaging are separate steps.
- Run with the .NET 10 x64 runtime. Launch `truedat.exe` directly. Use `ExecutableHost` for install paths and
  self-launch. Bundled assemblies have no usable file location.
- TagLibSharp 2.3.0 is the only direct runtime package. It must be included in the bundle. System.Text.Json
  and code-page support come from .NET 10. No new runtime dependency without asking.
- Tools. Each is looked for in the installation's tools folder (`<storage>\tools`, not for the extractor, which belongs to
  a truedat build), beside the exe, then in the folders of PATH, and nowhere else (`Program.FindTool`, the one
  lookup for all four): never the current folder, the catalog's, the library's or the audio file's folder, and never
  through `where` or another child process. A PATH entry that is empty, not a full path, or the current folder is
  passed over.
  - `essentia_streaming_extractor_music.exe`: required for a scan. Built from `essentia-build/` (WSL2/MinGW; do not run
    its scripts from PowerShell).
  - `ffmpeg.exe`: optional. Multi-channel downmix, decode retry for codecs the extractor lacks (such as `.opus`) and
    for files it crashes on, the bitUsage and HF authenticity checks, `--transcode`. `ComputeCompanions` shares a
    native-rate decode when both checks use the same window. The conversion to 44.1 kHz for Essentia is separate.
  - `ffprobe.exe`: optional. Source rate and depth for `--transcode`.
  - `fpcalc.exe`: optional. Looked for first in the MusicBee folder, then in the folder `locations.json` names for it, then
    like the others (`Program.FindFpcalc`). Used only with a store: when `--chromaprint` is on, or when `--verify --backfill
    --backfill-level fingerprint` asks for it by name. `--no-chromaprint` stops both. Its fingerprint goes in the store's
    `value` table (producer `fpcalc`, the data in `vec`, the length in `num`; a reader takes `txt` when present). Never a
    catalog field. `Truedat/Fpcalc.cs`, `Store/ChromaprintStore.cs`.
- Identity hashing is managed code; no subprocess.
- `winsqlite3.dll` is imported from the Windows system folder or from beside the exe only: every import in
  `Store/SqliteNative.cs` carries `DefaultDllImportSearchPaths(From)`, and a new import must too (pinned by a self-test).
- The sweeps of leftover temporary files delete only files whose whole name is one truedat writes (`IsStageFileName`
  for the stage folder, `IsLinkFileName` for a `.truedat-tmp` link folder). A new file name in either folder is added
  to its test, or it is never swept. A `.truedat-tmp` that is a link to another folder is not swept
  (`IsLinkToAnotherFolder`).

## The store

`STORE.md` documents the SQLite store: tables, views, location, how to open it. Rules that hold across it:

- **Off by default.** A scan makes a store only when `--store`, `--store-dir` or config `store true` asks. Edges ride a
  store. `EnsureDefaultStore` runs at a scan's entry only, never in argument parsing, so no read or maintenance verb can
  create a store. A new store over an existing catalog is seeded from it (`ImportCommand`, no audio read) and the catalog
  is published from it; nothing is analyzed again. If SQLite is unavailable or the seed fails, the scan runs without a
  store and says so; a failed seed deletes its half-built files. `--no-store` / `--no-edges` skip one run. Config
  `store false` is only the default for a library with no store; a `--store` typed on the run makes one. Never in a
  per-file mode without `--moods`. A `--chunk` library scan uses its own store:
  `StoreLocation.ShardSuffix` (`ShardSuffixFor`, set once every argument is read) names it `truedat.<host>.db`, and its
  edges file and run record carry the same suffix, so a shard never writes the library's files. `--verify --chunk`
  keeps the library's names; `--folder --chunk` is refused (exit 2).
- **A store keeps the mood data by default; everything else is opt-in.** The fingerprint (`--chromaprint`) and the tag
  capture (`--tag-capture`: `tag_fact`, `tag_item`, `tag_found`) are off unless asked for (`Program.ResolveOptIn`; gates
  in `AttachStoreFacts`, `ReadTagsInto`, `TagsReadIndexForScan` and the backfill tiers). `--no-chromaprint` /
  `--no-tag-capture` are one-run overrides and never config keys. Turning a capture off never removes what a store holds.
  Any new store-only capture is off by default.
- **A scan keeps up what the library's store holds** (`Store/LibraryFeatures.cs`). A store that is there is used whatever
  the config says. At every scan's entry `Program.ContinueWhatTheLibraryHolds` turns on tag reading and fingerprints
  when the store already holds some, and edges for any store in use. A flag or config key turns a capture on for a
  library that holds none; a `--no-` flag skips one run. Config `edges false`, `tag-capture false` or `chromaprint false`
  keeps that capture off for every library the install scans, whatever a store holds, and removes nothing
  (`LibraryFeatures.Keeps` / `KeepsEdges`); a typed flag wins over it. `--purge` is the only thing that removes a
  capture. The config file is the only setting: never store one with a library, where it could disagree with the data.
  SMFM follows the
  data too: it is read when the store holds SMFM values or blocks, or, with no store, when the catalog holds
  `smfmScores` (`LibraryFeatures.CatalogHoldsSmfm`). `--no-smfm` and the config key `no-smfm` are its override and win
  over everything (`Program._smfmExcluded`). Edge arrays are not part of this: only a run with `--edge-arrays`
  typed adds them, and the config has no key for them (`TruedatConfig.FlagOnly`). A per-file scan reads
  an unchanged file's tags only where the store lacks them (`PerFileHitReadsTags`), and opens it for SMFM only then or
  under `--refresh-smfm` (`PerFileHitReadsSmfm`), as a library scan does. SMFM asked for (`--smfm` or config `smfm`)
  on a library that holds none reads unchanged files too (`Program.SmfmReadsEveryHit`), so the listing's `turnOn`
  reaches a library scanned before. A store-backed `--verify --backfill` takes
  the same answer for the captures it can make (`Program.ContinueForBackfill`: tag readings, fingerprints, SMFM): one
  that is on is read by the walk, one that is off is passed over. A backfill makes no edges.
- **`--purge <capture> [--dry-run]` is the only way to remove a capture** (`chromaprint`, `tags`, `edges`, `edge-arrays`,
  `smfm`; `Store/PurgeCommand.cs`). What a capture owns comes from `StoreSize.Map`, the same table `--store-info`'s
  size-by-feature block reads; a new table must be placed in a feature or the self-test fails. The capture's runs and
  producer row go with it; the tag read stamps are cleared. A real purge copies the store first and compacts after.
  `--edge-arrays-drop` stays as an alias.
- **The store is the authority when in force.** Every catalog-changing verb runs through `RunStoreBackedVerb`: publish
  from the store, run the verb, write the result into the store in one transaction, publish again. Every scan publishes
  the catalog, sidecar and companion from the store at checkpoints and at the end. When the files are behind the store,
  the remedy is a scan (`StoreScan.ScanPublishes`), never `--store-export` / `--edges-export`. Two exceptions: with
  `--no-publish` (config `publish false`) nothing is published, and files already there are kept once in a
  `.retired.<time>.zip` and removed; with `--analyze-file --defer-publish` the files are left alone, unless the catalog
  was never published from this store, and then it is published anyway.
- **A library may have its store and no catalog files** (`StoreCatalog`). A command that needs the library's tracks asks
  `StoreCatalog.For(catalog)` before it refuses a missing catalog, and loads through `StoreCatalog.Load`; a search for a
  library asks `StoreCatalog.Derived`. Under `--no-store` both answer null. With publication off no line may say that files
  were published.
- **`--snapshot`** bundles the store as a `VACUUM INTO` copy (never a file copy) with schema, generation and SHA-256 in
  the manifest. **`--restore`** of such an archive checks the store opens, passes `quick_check` and is not from a newer
  schema before replacing anything, snapshots the one it replaces, and publishes at a new generation. A store it
  replaces that SQLite cannot read (`StoreTransfer.IsDamaged`) is moved aside as `<store>.damaged.<time>.db`, never a
  backup that rotates; a held store or a full disk stays a refusal. A store file given to `--restore` is opened
  read-only.
- **`--merge-moods`** reads a store `--merge-source` across every root. Into a store, sources that have one recording
  at a path are joined value by value (`TrackEntryMapper.OverlayCarried`), and so is the result with the library's own
  entry. A later source wins only with what it carries: absent or `null` never clears a value, a supplied zero or empty
  string does, a failed merge supplies nothing. Two sources have one recording only when both carry the same audio hash
  of the same kind (`Program.SameContentIdentity`); otherwise, an entry with no hash included, the later source's entry
  stands whole. A path written in other capitals or with forward slashes is the same path (`PathComparer`), with or
  without a store, and keeps the spelling its first source gave it. The chroma marker stays with the values it speaks
  for: a source that carries `hpcp12`, `thpcp12` or `beatsLoudness` and no `chromaFold` leaves the joined entry with no
  marker (`OverlayCarried`, the rule of `KeepsOwnChromaMarker`).
  With no store the result is the last source's whole entry. A store's own NULLs count as absent, in a
  source store and in the catalog published from the library's store: the entries show them as 0 or empty, so the
  merge goes by `TrackEntry.StoreHoldsContent` / `StoreHoldsCopy` (`Program._mergeHeld`), and a value nobody supplied
  is stored as NULL. A supplied zero or empty string is written also where the store holds NULL and its entry shows
  the same (`TrackEntryMapper.CarriesWhereNotHeld`).
  A store source also gives its edges (`Store/EdgeMerge.cs`): appended by audio hash, a row already held stands,
  copied rows have no run, `entity:` rows stay behind. A merge makes its store only when it was named on the command
  line, does not exist and the catalog is empty (`ShouldMergeCreateStore`).
- **`--adopt-store <their store>`** (`Store/AdoptStore.cs`) restores from another computer's live store: copy as a file
  without opening SQLite on it (refuse while a writer holds it or its log is not empty), `--remap` the library folders in
  the staged copy, and refuse unless half of a sample of the files is on this computer. All before replacing anything.
- **Maintenance rides the scan.** A fold at the current edge version prunes the track's rows at other versions
  (`EdgeStore.PruneSupersededVersions`). After the final publication, a library or `--folder` scan compacts the file
  with a plain VACUUM (`VacuumCommand.Compact`); `--file-list` and `--analyze-file` do not.
- **The log has a size cap** (`--log-max-mb`, default 200, 0 = no cap; `Store/LogQuota.Enforce`). A stored value points
  at the log line that wrote it, so the log is its provenance. Oldest lines go first. Never evicted: the newest line per
  file and tool, and any failed line. An evicted line's pointers are set to NULL, never re-pointed at another line. Bytes
  are measured by `StoreSize`, the same as the size-by-feature block. `--keep-runs N` (default 0 = keep all;
  `Store/RunHistory.cs`) removes successful runs past the newest N per copy and producer. It never removes a failed or
  skipped run, a run with no copy, or a run a stored row names.
- **Every entry lands in exactly one outcome bucket** in the store summary and `store-result.json`
  (`ImportReport.Accounted == Entries`, pinned).

### How the schema changes

- Before a schema's first build ships, its script (`vN.sql`) is edited freely and scratch stores are deleted, never
  upgraded.
- After it ships, a new or changed table, column or view is a new schema number with its own script. A store opened for
  writing has each view whose text differs from the current script's dropped and made again
  (`SchemaMigrator.ViewsBehindCurrentScript` / `ReplaceViews`); a reader pins the schema number, so a shipped view
  still changes only under a new number.
- A store an earlier build of the current schema made is completed, not refused: the current script is run on it again
  (`SchemaMigrator.CompleteFromCurrentScript`), and it is marked (`store_meta` `rescan.pending`) so scans analyze again
  the tracks analyzed before the upgrade. Whether any are left is counted from the loaded catalog
  (`Program.NoteRescanPending`), never from how a scan ended. A scan of one mirror root (`LoadResult.PartOfLibrary`)
  never lifts the mark.
- So the current script holds only `ADD COLUMN` and `CREATE … IF NOT EXISTS` statements (pinned by a self-test). A
  column added to an unreleased script is an `ADD COLUMN` line, never an edit to a `CREATE TABLE`.
- Repair-on-open reads every script from v7 to the current one (`SchemaMigrator.RepeatableDeclarations`); a later
  script's definition of a name wins.
- A new store column: `Later(n, …)` at the end of the mapper's column list, a delta script `vN.sql`, and older migration
  steps left reading the columns of their own time.
- Every view gets a test that reads it, a `STORE.md` entry, and a note to its downstream readers.
- A message that tells someone to rebuild a store names that run's store and catalog (`StoreScan.RebuildAdvice`).
- `file_entity.media_type` is not read; a reader takes the view `entity_media_type`. No scan decides a media type yet.
  A source of `operator` is replaced only by a person.
- `track_copy.change_seq` (`Store/CopyChange.cs`) only goes up, numbered within `store_meta` `change_epoch`; it is not
  the generation and not a deletion feed.
- `--browse` (`Store/StoreBrowser.cs`) is read-only and never migrates a store. So are `--store-info`,
  `--store-roundtrip` and `--stats` / `--duplicates` with a store (`OpenStore.OpenToRead`): a store of another schema,
  or one the current script would complete, is refused with one sentence (exit 2). `--stats` and `--duplicates` then
  read the catalog, which holds what the store last published, and say so (`Program.ReadsCatalogInstead`). A new verb
  that only reports opens the store this way.
- A table or column name read from a store (`sqlite_master`, a PRAGMA) goes into SQL text through
  `SqliteDb.QuoteName`.
- An open looks through `track_content` for flatness values to convert once; `store_meta`
  `spectralFlatness.converted` records it. `StoreDal.UpsertContent` keeps `spectralFlatness` equal to `barkFlatness`
  on every write, so nothing clears the key. A new writer of `track_content` goes through it.

## Schema invariants

The field-by-field schema is the `truedat-schema` skill.

- **Four surfaces stay in sync:** `AnalyzeWithEssentiaCore` (extract), `WriteTrackEntry` (write), `LoadExistingMoods`
  via `ParseTrackFeaturesFromJson` (read), `RebuildCacheEntryCore` (cache reuse). A new field touches all four.
- **A fifth decides whether a field is written:** `FieldPolicy` loads `mbxmoods-schema.json` from beside the exe. A field
  in its `excluded` block is skipped by the writer and stripped by `--fixup`. Cut today: `bpmHistogram` and `trackId`;
  do not document either as output. Cutting is cheap; un-cutting needs every track analyzed again, because the
  extractor's raw output is deleted at parse.
- **`fingerprint.v1` is one flat property name with a dot in it**, not an object (`WriteFingerprintV1`). MBXHub reads it
  that way. Old `audioMd5` / `chromaprint` / `chromaprintDuration` keys are ignored on read and stripped by `--migrate`.
- **`chromaFold` is the one marker for how a build turns extractor output into saved values**, and the hub reads it.
  `Program.ChromaFoldCurrent` is 6. Recognized `.10` and `.11` extractors both give 6, `.9` gives 5 and earlier
  builds give 4 (`ChromaFoldForBuild`). The speed changes in `.11` leave `.10` entries current. A build missing
  from the recognition list gives 5 at most because only known builds run `ChromaOverSound`.
  `--refresh-chroma` checks for a marker below what the installed extractor can produce and for missing
  half/double tempo values when applicable. Raise the marker when a change makes a newly analyzed track's saved values
  differ from what the previous build would have saved. Never add a second marker. A track analyzed again across a
  marker change writes no value-drift rows (`TrackEntryMapper.MarkerChanged`). The store holds it in
  `track_content.chromaFold`.
- **An extractor build is known by the MD5 it had before signing** (`Program.ExtractorMd5`). Signing it again needs no
  new entry in the build tables; a new build does. Any other change to the file makes it unknown, on purpose. Pinned by
  `ExtractorIdentitySelfTest`.
- **`KnownAnswerSelfTest`** checks loudness and the spectral values against answers known beforehand, through the real
  command line. Extend it for any field whose computation changes.

## Rounding

Every saved number is rounded to a count of decimal places declared once in `FieldPrecision`
(`Truedat/FieldPrecision.cs`). Before setting or changing one, read what the extractor's source says the value is;
never go by the field's name.

- 1 place: Hz and bpm.
- 2 places: dB and LU, and numbers from about one upward (`hfc`, `hpcpCrest`, `spectralComplexity`).
- 4 places: the default. Ratios and strengths in 0..1, shape statistics, vectors.
- 6 places: values in the hundredths or thousandths (`zeroCrossingRate`, `spectralRms`, `beatsLoudness`,
  `chordsNumberRate`, `zeroCrossingRateStdev`).
- 9 places: energies and the HF energy share (`spectralEnergy*`, `hfEnergyRatio`).
- 12 places: `spectralDecrease`.

Changing a count is a new store schema version, a change on the hub's side (it keeps its own copy of the table), and a
raised `chromaFold`. The store holds each field as value × 10^places, so stores are rescaled on open (`SchemaV6Migration`
is the pattern). Lost digits come back only by analyzing the audio again.

## What MBXHub depends on

MBXHub runs truedat as an external tool. Everything below is a contract with it; changing any of it needs a heads-up to
the hub's maintainers first.

- **Quick verification.** `--verify --quick` reports file metadata in `mbxmoods-verify-quick.csv` beside the catalog.
  Exit 3 means a library root, or the catalog's own drive, was unavailable. Exit 8 means the pass finished with
  findings, including individual file errors. Neither the report nor its matches are evidence for audio verification
  or coverage. REMOVED and CORRUPT acknowledge active decisions without reading audio or changing the ledger.
  A returned file or changed metadata reports UPDATED pending a scan. Full verification still checks present audio.
  A review list that cannot be read stops neither `--verify --quick` nor a `--verify` with no backfill: each goes on,
  applies no decision and says so in one line (`Program.ReviewDecisionsNotApplied`). `--duplicates`, a backfill, a scan
  and the deciding verbs refuse (exit 2) and name the file.
- **Duplicate review.** Each `kind:dupes` manifest row has `fileState` (matched, updated, missing, unavailable,
  error, unknown). Exactly one matched row is recommended if any match exists. Otherwise no row is a keeper.
  Filter active corrupt and removed decisions before grouping, including provisional ranks and playlists.
  Older readers can fall back to the first row when none qualifies.
- **Exit codes:** 0 worked; 1 a bug in truedat; 2 refused (`Failure.RefusedExit`; a named file or folder that is not
  there is 2, or 3 when its drive does not answer: `Program.MissingExit`); 3 source unreachable; 4 out of disk space; 5 could not write
  (another truedat on the library, a file held open, access denied); 6 tracks failed; 7 store unusable; 8 `--verify`
  found entries that need a person (`VerifyFoundExit`; not a failure, and a store-backed backfill records it as
  completed; also `--verify-coverage` without full coverage and `--store-roundtrip` with a difference); 130 Ctrl+C.
  A missing file in a list scan is a skip (exit 0, in `mbxmoods-skipped.csv`), not a failure.
- **Every failure writes one sentence** into `store-result.json` messages under an id starting `failure:` (`DiskFull.Family`).
  The hub admits the family by that prefix. A full disk is recognized by `DiskFull.Is` (Windows 112 / 39, SQLITE_FULL 13)
  and reported with each volume, what of truedat's sits on it, and the free space at the time it was read.
- **A store this build cannot read** is a refusal at load (exit 2). A store error nothing else handled ends in `Main` with
  one sentence (`CrashReport.StoreErrorLine`). Other unexpected errors keep the runtime's ending, and their details go to
  `truedat.log` beside the catalog (`CrashReport`).
- **`store-result.json` is written by every scan**, with or without a store. With no store it sits where the store would
  be, with `store` and `export` null. A count not known yet is null, never 0.
  - A `--file-list` run has verb `scan-list` and a `list` block. Its counts (`analyzed`, `current`, `excluded`,
    `skipped`, `failed`, `notFound`, `notExamined`) add up to `listed`. Every site that decides a listed path's fate
    tells `StoreResult.List`; one that does not shows up as `notExamined`.
  - A `--folder` run keeps verb `scan` and has a `folder` block: `roots`, `found` and the same seven counts adding up to
    `found` (`found` and `notExamined` null until the walk finishes), `outcomes` (failed and missing first, up to
    1,000), `neverScanned` (`path`, `kind`, `reason`; up to 1,000, then `neverScannedOmitted`) and `otherFiles` (by
    extension). The walk skips hidden and system items and `._` files, and names a folder it cannot list and goes on;
    the selected folder unreadable, or its drive gone, ends the run with exit 3. A selected folder that is not
    there ends the run before any walk, with nothing read or written: exit 3 when its drive or share does not
    answer, exit 2 when it does (`Program.AbsentKind`).
  - `analysis` has `tracks` and `behindThisBuild` (`Program.AnalysisCounts`), null when not known.
  - A `--defer-publish` run that left the files alone says `export.performed` false with message
    `publication-deferred`. One that published anyway (the catalog was never published from this store) records the
    publication like any other run.
  - Every record has `workFolder`, absent until the run settles its library; it is the catalog folder.
  - Not written: a run with no catalog target, and a `--chunk` shard with no store. A shard with a store writes
    `store-result.<host>.json`.
- **The hub checks `--help all` for the line `--folder <dir> [--folder <dir> ...]`** to know a build takes several
  folders (pinned by a self-test). Rewording it sends the hub back to one folder a run.
- **`--paths --json`** writes nothing: beside a verb that changes files (`Program.PathsRefusedWith` after the parse, and
  `ConfigBesidePaths` before the config verb) it is refused with exit 2. A saved `fixup-after-scan` is not such a verb; typed, it is. It publishes `analysis.neverAnalyzed`, the extensions a scan refuses by name
  (`NeverAnalyzedExtensions`), and `features`: one object for each of `store`, `edges`, `tag-capture`, `chromaprint`
  and `smfm`, in that order, with `key`, `held` (null for a store capture with no store; never null for `store` or
  `smfm`), `enabled`, `why` (`library`, `asked`, `default`, `off`, `skipped`, `needs-store`), `possible`, `whyNot`,
  `turnOn` and `turnOff` (`LibraryFeatures.Json`). `turnOff` is a `--purge` command, except for `smfm`, where it is
  `--no-smfm`. A capture the store holds and the config turns off has `held` true, `enabled` false and `why` `off`. The field names and the `why` words are fixed.
- **`--progress <path>` and `--control <path>`.** The progress document's field names and states (`running`, `pausing`,
  `paused`, `stopping`, `finished`, `stopped`, `failed`) and the control words (`pause`, `continue`, `stop`) are fixed.
  `etaSeconds` is null when there is no honest estimate. `updatedUtc` keeps moving while paused. Each write goes to a
  temp name and is renamed; the file is left in a final state on every exit path. A stop that ends the process (console
  closed, logoff, Ctrl+C) writes `stopped`, or `failed` when its save failed, before it returns (`ScanStop.Fire`,
  `Program.EndProgressForStop`); a library scan its `--budget` ended with tracks left is `stopped` too, recorded as
  `interrupted`, with no post-scan fixup. The control file is read once and
  removed; a word older than the process is ignored. Pause and stop drain: no new tracks start, running ones finish and
  save (`ScanGate.Apply`). Neither flag may become a config key.
- **One writer per library** (`WriterLock`, exit 5). Every scan and every verb that changes the catalog, the store or the
  review list calls `Program.TakeLibrary` before writing anything. The lock is `<file>.writer.lock` beside the catalog
  and the store, held open. A new writing verb must call it and join the table in `WriterLockSelfTest`. A run that starts
  another truedat on the same library calls `ReleaseLibrary` first. Not locked: read verbs, `--dry-run`,
  `--apply-exclusions`.
- **`--apply-exclusions` writes `apply-result.json`** beside the exclusion file on every path, and on an invalid
  document exits 2 without writing the exclusion file. Never add a path that skips writing it.
- **Where a library's catalog is has one answer, `LibraryHome.Catalog`** (from `InstallationLocations` and
  `LibraryLocations`). A library whose `library.json` is `ready` is used from its data folder, whatever old path was typed or
  saved; an unfinished move keeps the old place; an answer that cannot be given is exit 2 before anything is read or
  written. A new command takes its catalog from `ResolveMoodsCatalog` or `CatalogBeside`, never from the XML's folder.
  `--library`, `--musicbee` and `--musicbee-storage` are settled first (`LibraryHome.Name`); the hub passes them on every
  run, and reads `--help all` for `--musicbee-storage` to know that it can.
- **A library with no files yet starts in its data folder** when truedat runs from the storage folder or `--library` names it
  (`LibraryHome.StartsIn`, `Name`), unless `--moods` or `--store` names a place. `LibraryHome.Make` makes the folder and its
  `library.json` before the first write; `TakeLibrary` calls it. A command that writes there without the lock calls
  `MakeDataFolder`, and one that only reads never does.
- **No command asks for an iTunes XML it can do without** (`Program.CatalogWithoutXml`). With none, a scan takes the tracks
  the catalog lists (`TracksWithoutXml`), as a list scan, and `--fixup`, `--migrate`, `--duplicates`, `--check-filenames`,
  `--apply-exclusions` and `--moods library` go by the catalog. `--preview` and `--seed-moods` need the XML's genres and
  titles. A setting typed with a value (`--tag-capture true`) is refused with the `--config` command that saves it
  (`SettingTypedWithValue`), never taken for a library.
- **`--move-data`** (`MoveData.cs`) copies a library's files to its data folder and switches by setting `state` in `library.json`.
  A move never changes or removes an old file, and the old place stays in use until every copy is read back, the copied stores
  pass `quick_check` and no old file changed. Only `--back` writes in the old place: files that changed since, never over one
  that changed there too. A file's row is saved before the file gets its real name. A new kind of file truedat writes beside
  the catalog must be one `MoveData.Files` finds, or a move leaves it behind, as it does with logs and automatic backups on
  purpose (`IsByproduct`); `--check` names those in `oldByproducts`, so that they are removed with the old files. The switch
  waits for MBXGO's files, but not for a catalog MBXGO names in `rebuild` of `library.json`. `--back` tests every file it would
  put over an old one, each split catalog as a whole set, and that the moved store is there, before it changes anything (`CheckBack`). A library that went back has
  no `movedFrom.startedUtc`, and `--dry-run` and `--check` say `wentBack`. A store is kept on this computer when the data folder
  is on a network drive (`StoreFolder`); where MusicBee's settings are does not matter, and MBXGO and the hub follow the same rule. Rows and fields it did not write stay as they
  are. The `--json` field names (`state`, `dataFolder`, `files`, `bytes`, `mbxgo`, `problems`) are read by other programs.
  `--check` reads only and takes no lock. Its answer (`library`, `state`, `id`, `dataFolder`, `tracks`, `catalog`, `store`,
  `oldByproducts`, `problems`) decides whether old files may be removed, so a count it could not read is null, never 0 and never the catalog's
  count in place of a store's.
- **Every file truedat writes for a library lives beside that library's catalog.** `WorkFolder` only moves back what an
  older build left beside the exe; `WorkFolder.IsWorkingFile` defines which files are working files.
- **`--preview`** writes `preview.json` (the review manifest the hub serves) and the page into the review folder. It
  never analyzes and never writes `mbxmoods.json`; do not call it read-only. `review[].reasons` text is rendered, not
  parsed.
- **The `kind` string** of every JSON file written to the hub's review folder (`preview`, `dupes`,
  `exclusion-apply-result`) is fixed. A new file there needs a heads-up.
- **There is no `purge` mode for catalog entries, and there must not be one.** Nothing removes an entry on a
  classification. Three verbs can remove entries, each on its own ground truth:
  - `--prune-entry <path>` removes exactly the entries named on the command line. Guarded by `--dry-run` and a backup.
  - `--prune-excluded` removes entries matching the operator's own rules in `mbxmoods-exclude.json`. `include` wins.
    Guarded by `--dry-run`, a rotated backup, and a refusal under `--no-exclusions`. A request to prune by a heuristic
    is answered by writing a rule and running this, never by teaching it to classify.
  - `--fixup` removes an entry when the file is gone, and only after probing each library root
    (`ProbeRootReachable`): an unreachable root refuses the whole run (exit 3), the root is probed again at each gone
    decision, and a run that would orphan more than 20% of the catalog (above 50 entries) refuses. `--force-clean` is
    the only override.
- **`--clear` and `--reset` start over** (`ResetCommand`, keep-list `ResetCommand.Keeps`). Both archive what they take
  into a zip beside the catalog, read it back before removing anything, and run a scan from nothing. Both keep
  snapshots, earlier archives, the field registry and the exclusion lock. `--clear` also keeps the config file,
  `truedat.log` and the operator's own files (`ResetCommand.IsOperatorFile`), and carries the review list's `ignore`
  records over. `--reset` takes all of it and reads no config for the scan after; with `--no-config` it leaves the
  config file where it is (`ResetCommand.ConfigToTake`). Each needs the typed word or
  `--imeanit`; none of the three may become a config key. Each refuses unless the scan after it can run: the extractor
  is there, every root and every selected folder can be read, the parts of a split catalog hold as many tracks as they
  declare, and the exclusion file and playlist that scan loads are usable, read with its own loaders. Neither
  needs an iTunes XML (`Program.SettleStartOver`): with `--folder` the scan takes those folders, and with neither it
  takes the tracks the catalog lists, from a list file written beside the archive. `--restore` of
  a reset archive puts the operator files and config back, refusing to overwrite.
- **The review list (`mbxmoods-review.json`) lives beside the catalog**, and a shard's catalog has its own
  (`mbxmoods-review.PC1.json` for `mbxmoods.PC1.json`). A command takes it from `ReviewLedgerOf(catalog)`, never from the
  folder. `--clear` and `--reset` leave the list of another catalog in the folder alone. It holds
  failures and operator decisions. `--analyze-file` is never stopped by it, but a file it names keeps its analysis only
  when the whole audio hash is the entry's (`ReviewListNames`). Scans never create a record for a policy skip. `--review-removed` can create a
  marker for a missing catalog or store path on a reachable root. `--review-corrupt` requires a failed record and
  readable file. `--review-ignore` stays in effect across versions. `--review-unignore` restores the previous state or
  drops a removal marker. Validate the entire batch under the library writer lock and save it atomically.
  Keep dated evidence and outcomes in `decisions` even when there are no active records. A stale shard must
  never restore an ended decision. Preserve history through `--clear`.
  `ReviewMerge.cs` combines event IDs and parent links per path. Each decision or ending records its source.
  An ending is a row of `decisions` with the action `undo`, never a section of its own: a build that knows only
  `decisions` keeps every member of each row it read and drops any other section. A choice such a build added has no
  `id`; on read it follows every ending its list holds for that path.
  Use UTC only for audit and display of decisions. Concurrent incompatible choices are counted in `counts.conflicts`
  and `needsReview`. Keep their ignore records and expose `conflictingEventIds`. Only an explicit
  `--resolve-conflicts` command can close them. A retry requested this way must bypass old cache hits and errors.
  Filter conflicts and pending retries before duplicate grouping. Quick verification reports CONFLICT or UPDATED
  for these paths and keeps access errors and unavailable drives visible.
  On XML and list/folder scans, reconsider returned paths and changed corrupt files before cached results or
  prior failures can block a retry. Compare size and exact UTC timestamp, then whole-file SHA-256 if both match.
  Hash only confirmed corrupt paths for this check. An unavailable root gives no evidence of a change.
  A failed record nobody decided on holds `size` and `modifiedUtc` of the file that failed. A scan tries the file again
  when either differs (`ReviewLedgerRules.AnotherVersion`), whatever truedat concluded about the old one. A record
  without them, from an earlier build, holds until `--retry-errors`, truedat's own conclusion (`auto`) included; the
  retry judges it again and saves both. An `auto` record that has them holds until the file changes. A plain ignore
  holds always.
  At its end a scan ends each corrupt or retry decision whose file is gone, with outcome `gone`, and drops its record and its row
  in `mbxmoods-errors.csv` (`Program.EndDecisionsOfGoneFiles`): a library scan for every path, a list or folder
  scan for what it was given. The drive must answer. Confirmed removals and plain ignores stay. `--fixup` uses the same
  outcome. A decision's `sha256` is lowercase hex.
  `RetireNotListed` preserves ignore records. Explicit `--fixup` may retire confirmed absences after root checks.
  A list with no `records` array is an empty list. A decision whose `action` this build does not know is kept as
  written, with every member this build has no name for (`ReviewDecision.Other`): its record stays on ignore, nothing
  on disk ends it, and only `corrupt` and `removed` (`ReviewDecision.AboutFile`) are reported by name or left out of
  duplicates. A new action word is therefore safe to add; a new rule for the known words is not. A list with no
  `decisions` section was last written by a build from before decisions, which writes it back without them; saving a
  corrupt or removed decision into such a list says so once (`Program.EarlierBuildDropsDecisions`).
- **`ruleId`** in the review list is 64-bit FNV-1a over `ExclusionRule.Identity()`, 16 lowercase hex characters. Nothing
  reads it today; keep the format anyway.

## Conventions

- Offline: no network at runtime, no CDN, no cloud.
- A flag that writes to a path typed after it goes in the output list before the verbs in `MainCore`
  (`Program.OutputPathRefusal`), so it never writes over a library XML, a store, an edges file, a catalog or a list.
- Never push, never change repo visibility, never mark a status ("stable", "production ready").
- Never add Co-Authored-By lines to commits.
- Commits: `feat(scope):`, `fix(scope):`, `docs:`, `build:` (exe rebuilds only). Short message; the body says why.
- A report on a library (`--stats`, `--duplicates`) adds to `truedat.log` under `--audit` and runs without the log when
  it cannot be opened (`TeeWriter.TryAppend`): a scan may hold it. A scan and `--verify --quick` start the log over.
- Do not rebuild `dist/truedat/truedat.exe` unless asked.
- This repo is public: no quotes, names, dates, private repo names, hostnames, drive letters or measurements from a
  person's library in any committed file or commit message.

## Not what they look like

- `ITunesParser.cs` reads iTunes `Music Library.xml`, the library input.
- `PathSanitizer.cs` serves `--synthesize`, not the scan path.

## Skills

Longer reference, loaded when a task touches the area (`.claude/skills/`):

- `truedat-schema`: `mbxmoods.json` fields, nullability, SMFM, the verdict block.
- `truedat-scan-pipeline`: worker fan-out, resample-once, staging, cache tiers, scan health.
- `truedat-exclusions`: exclusions, playlists, the speech taxonomy, `--preview`.
- `truedat-chunk-verify-backup`: `--chunk`, `--verify` / `--backfill`, backups, `--snapshot` / `--restore`.
- `truedat-duplicates`: the `--duplicates` report.
- `truedat-catalog-discovery`: which catalog a bare command means.
- `truedat-authenticity`: authenticity signals and the verdict's known gaps.
