# Truedat — LLM Session Context

This file is loaded automatically by Claude Code / Claude Agent sessions scoped to this repo. Keep it short and decision-making-focused; deep reference material belongs in `README.md` and `SBOM.md`. Internal design notes and session journals live in the local `docs/` directory, which is gitignored — never reference them from any file that ships in the repo.

## What this project is

Truedat is a Windows .NET command-line tool that analyses a music library's audio and writes `mbxmoods.json` (mood + Essentia features + identity + authenticity). The output file is consumed by MBXHub's AutoQ engine (separate repo).

- Build: `build-truedat.cmd` (requires .NET SDK 8.0+). Single-file output at `dist/truedat/truedat.exe` (~1 MB, ILRepack-merged).
- Runtime deps: `essentia_streaming_extractor_music.exe` (required for default scan), plus optional `ffmpeg.exe` (multi-channel downmix, `Unsupported codec` retry — e.g. `.opus`, since this essentia build lacks libopus — the bitUsage/HF authenticity signals, and the standalone `--transcode` utility) and `ffprobe.exe` (matching source rate/depth in `--transcode`). The legacy fingerprint pipeline (`--fingerprint` / `--md5-only` / `--quick-fingerprint` / `--details` and the `essentia_streaming_md5.exe` / `fpcalc.exe` binaries) was removed 2026-07-11 (v5.4.0) — identity is pure-managed. `fpcalc.exe` came back 2026-12-05 as an optional tool, used if found and only when `--chromaprint` asks, for one thing only: the Chromaprint fingerprint a scan with a store keeps in the store's `value` table (producer `fpcalc`; kept since 2026-12-13 as the data its text encodes, in `vec`, with the length in `num` of the same row; a row an earlier build wrote as text is converted by the next library scan, and a reader takes `txt` when it is there; `Truedat/Fpcalc.cs`, `Store/ChromaprintStore.cs`; `--verify --backfill` fills it for files analyzed earlier). It is never a catalog field: the legacy `chromaprint` catalog key stays stripped. Store schema v8 (2026-12-11, operator: "keep the SQL") holds the tag capture with each repeating string once (`tag_str`; rows in `tag_fact_c` / `tag_item_c` / `tag_found_c`, the facts' time per copy in `tag_copy`; the v7 table names are views with v7's columns; a v7 store converts on open, `SchemaV8Migration`, refusing unless the capture reads back identical; unused strings are reclaimed at a scan's end, `TagStrings.Reclaim`). The repair-on-open for an earlier build's store reads every script from v7 to the current one (`SchemaMigrator.RepeatableDeclarations`), a later script's definition of a name replacing an earlier one's. Store schema v7 (2026-12-05) also keeps, per copy and store-only: a file's lengths by source (`track_duration`, view `duration`), what its tags declare (`tag_fact`, names from Picard's published mapping in `TagFacts.Spellings`, declared in `tag_fact_name`; an unnamed item under its own on-disk name; comments and lyrics text are not kept), the inventory of its tag items without values (`tag_item`), which always-present fields hold a stand-in because the extractor gave none (`track_content.notMeasured`, store-only; `''` = all measured, NULL = unknown; operator ruling via restfulbee 2026-12-06 that it ships inside v7; no chromaFold change since no saved value changes), and what is found in comments and lyrics (`tag_found`, `Truedat/TagMining.cs`: a declared pattern list for comments, counts and a hash for lyrics, and a `.lrc` of the audio file's name beside it (`--lyrics-files` / config `lyrics-files` adds extensions such as `txt` without a build; `.txt` parked by the operator 2026-12-06 until known to be needed) — operator 2026-12-06: "we dont need to replicate the comments or the lyrics. we should mine both. record what is found"). **What a store keeps beyond the analysis is asked for (operator 2026-12-10: "the default is just get the mood data. the other things are options"; "we cant blow out someones db for features they dont use"):** the fingerprint (`--chromaprint`, config key `chromaprint`) and the tag capture (`tag_fact`, `tag_item`, `tag_found`; `--tag-capture`, config key `tag-capture`) are each off unless asked for (`Program.ResolveOptIn`; the gates are in `AttachStoreFacts`, `ReadTagsInto`, `TagsReadIndexForScan` and the backfill tiers). `--no-chromaprint` / `--no-tag-capture` override for one run and are never config keys. Off stops the capture and the work it costs; it never removes what a store already holds. **What a store already holds leaves only by `--purge <capture> [--dry-run]`** (2026-12-13, operator: "we need a purge verb for all of the things that can be enabled and disabled" ... "probably just remove it all"): `Store/PurgeCommand.cs`, one of `chromaprint`, `tags`, `edges`, `edge-arrays`, `smfm`. What a capture owns is derived from `StoreSize.Map` — the same table `--store-info`'s size-by-feature block reads — so the line that says what a feature costs and the verb that removes it cannot come to disagree, and a new table must be placed in a feature or the self-test fails. Chained: the capture's runs, the failed ones included, and its producer row go with it, and the tag capture's read stamps are cleared so turning it back on reads the tags again. The analysis, the per-file bookkeeping and the run history name no capture, so no spelling of the verb reaches them. A real purge copies the store beside itself first and compacts after. `--edge-arrays-drop` stays as the published alias and keeps its own verb name in the record. A fingerprint tier asked for by name (`--backfill-level fingerprint`) is asking. Any later store-only capture follows the same rule: off by default. **A store an earlier build of the current schema made is not refused (operator 2026-12-09: "it should treat it as optional like no edges, no worse than before but once rescanned or migrated then its better"):** the current schema's script is run on it again on open (`SchemaMigrator.CompleteFromCurrentScript`: the `ADD COLUMN` lines of columns it already has are left out, and everything else in the script is `CREATE … IF NOT EXISTS`; no backup, since no row is rewritten), and the store is marked (`store_meta` `rescan.pending`) so that every scan analyzes again the tracks analyzed before the upgrade, as `--refresh-chroma` does, until none is left (operator: "detect DV1 and upgrade it to DV2 and force a rescan"). **Whether any is left is counted from the catalog a scan has just loaded (`Program.NoteRescanPending`), never taken from how a scan ended:** a scan of one folder, a scan stopped by a budget and a scan with failed tracks all leave tracks behind, and ending the work on any of them left those tracks cached for good (review 2026-12-09). A scan whose load covered one mirror root only (`LoadResult.PartOfLibrary`, the catalog of `--store-export --export-root`) never lifts the mark, whatever it counts. Only a column the row mapper needs that no script line adds still refuses the store. So the current script may hold only `ADD COLUMN` and `CREATE … IF NOT EXISTS` statements (pinned by a self-test), and a column added to an unreleased script in place must be an `ADD COLUMN` line, never an edit to a `CREATE TABLE`. Every message that tells someone to rebuild a store names that run's own store file and gives the import with that run's catalog and store (`StoreScan.RebuildAdvice`), never a bare `--store-import`. **How the schema changes (operator 2026-12-06):** before a schema's first build ships, its script (`vN.sql`) is edited freely and scratch stores are deleted, never upgraded — no code upgrades an unreleased shape. After it ships, a new or changed table, column or VIEW is a new schema number with its own script: `CREATE VIEW IF NOT EXISTS` never replaces a view a store already has, so a store opened for writing has each view whose text differs from the current script's dropped and made again (`SchemaMigrator.ViewsBehindCurrentScript` / `ReplaceViews`, 2026-12-10; no rows change, so no backup, no notice and no rescan). That carries an unreleased schema's view edits to stores already made; a shipped schema's view still changes only under a new number, because a reader pins the number. A table edited in a script still reaches no existing store. Every view gets a test that reads it, its `STORE.md` entry, and a note to its readers (restfulbee, MBXGO). Per copy, `track_copy` also carries `tags_read_utc` / `tags_read_run_id` (when the tags were read; absent = not read) and `change_seq` (`Store/CopyChange.cs`; numbered from `store_meta` `change_seq`, only goes up, a reader asks `change_seq > N`; deliberately NOT the generation, which moves only when the catalog's view moves and makes the hub reload; numbered within `store_meta` `change_epoch`, re-minted on restore; a first tags read and a retirement are changes; not a deletion feed), and v7 publishes the views `present_copy`, `tag_fact_typed` and `tag_presence` (which tags each copy has; `--tag-matrix` writes it as a CSV — operator: the view is the default, the sheet an extra output) (operator 2026-12-06, at MBXGO's ask, to close v7). `--browse` (`Store/StoreBrowser.cs`) is the read-only prompt over all of it; it never migrates a store. **What a media is has a place in v7, and nothing fills it yet (2026-12-09):** `file_entity.media_type` defaulted to `music` from schema 1 with nothing setting it, so an audiobook was recorded as music. v7 adds the list of types (`media_type_name`, the same list as `Store/MediaTypes.cs`), the type's source and time on the entity, and the view `entity_media_type`, which shows no type until a media has been typed; a reader takes the view, never the column. A source of `operator` is replaced only by a person. The place and the detection are separate (operator): no scan decides a type, and no verb sets one yet.
- Framework: **.NET Framework 4.8**. No .NET 6/8 APIs, no `ValueTask`, no `init` setters on public types. Use `System.Text.Json` (merged via ILRepack).
- The v2 SQLite store (preview; the store is **off by default** since 2026-10-26 (a scan makes one only when `--store`, `--store-dir` or config `store true` asks; edges ride a store in force) — it was on by default from 2026-10-18 — operator: "make it the default… if there is no store… a rescan is an opt in". Off-by-default made a fresh install analyse its library twice, because edges can only be folded while the extractor reads the audio. `EnsureDefaultStore` runs at each SCAN's entry — never in the arg block — so no read or maintenance verb can create a store: no store FILE → make one; an existing catalog is SEEDED first (`ImportCommand`, no audio read) and the catalog published from it (`StoreScan.Publish`, which rebinds a catalog an earlier, now-deleted store published — without it T18i refuses "another store state"); nothing is re-analysed, so existing tracks get edges only under an explicit `--refresh`. Never under `--chunk` or a per-file mode without `--moods`; `--no-store`/`--no-edges` or config `store false`/`edges false` turn it off; SQLite unavailable or a failed seed = a scan without a store and a note, never a refusal, and a failed seed deletes its half-built files so the next run cannot adopt them. The 2026-10-13 off ruling was about a store ~15× the catalog — the `main` artifact and untyped columns, both gone; it is ~2× now. `ShouldAdoptExistingStore` still adopts a store already at the resolved location, with edges. The scan no longer writes the `main` artifact; `--store`, `--edges`, `--edges-export`; `--refresh` fills missing edges) is documented in `STORE.md` — tables, location rules, the typed columns (schema v3, 2026-10-15: every numeric field held at the precision `FieldPrecision` declares — scaled INTEGER, int32 vectors, a sparse histogram — no six-figure rewrite anywhere on the store path; a v2 store migrates on open with a backup first and refuses rather than round), the typed `edge` table and the per-copy `verdict` projection (schema v4, 2026-10-16: default edge row = scalars + HPCP; the arrays only under `--edge-arrays`, sticky per track, removed only by `--purge edge-arrays`; verdict rows derived by the catalog writer's own function from the stored rows, a row iff the block, re-derived at open when either algorithm tag changes), and how to open the file. The scan's catalog writer and `mbxmoods.json` bytes are untouched by it, and a store export writes the same bytes the scan would.
  **With a store in force the store is the authority, so every state-moving verb moves the store, not the derived files** (2026-10-16): all nine catalog-changing verbs run through one write path (`RunStoreBackedVerb` — publish from the store, run the verb unchanged, write its result into the store exactly in one transaction, republish); `--snapshot` bundles the store as a `VACUUM INTO` copy (never a file copy — a live WAL store's committed state spans three files) with its schema/generation/SHA-256 in the manifest; `--restore` of such an archive restores the STORE (validating it opens, passes `quick_check` and is not from a newer schema before replacing anything, snapshotting the one it replaces) and republishes the triple from it at a NEW generation, because a restore is a consumer-visible mutation even when the restored bytes are older; a catalog-only archive still refuses. `--merge-moods` takes another store as a `--merge-source` (a store minted on another machine; a `--chunk` shard itself runs without a store — a store-backed shard is refused — so a shard's input is its catalog), read across **every** root — a store from another box names its own, so reading only the primary would drop that machine's share. The merge's null rule (2026-10-24): the later source wins a path with what it *carries* — absent and `null` never clear a stored value, a supplied zero or empty string lands, the writer-cut fields follow the winner by content identity, a failed merge supplies nothing. `--adopt-store <their store>` (2026-12-13, `Store/AdoptStore.cs`) is the restore path with another computer's live store as its source: the two steps that differ (copy it as a file, never opening SQLite on it, refusing while a writer holds it or its log is not empty; move its library folders by `--remap` in the staged copy and refuse unless half of a sample of the files is on this computer) both run before anything here is replaced, and its record's verb is `adopt-store`. `--store-info` reports the state the hub's OOBE half needs: generation, the published catalog's generation, whether the files are behind it and why, edge-array capture, and the one command that closes the gap — and that command is a SCAN (`truedat`), never `--store-export` / `--edges-export`: every scan publishes the catalog, sidecar and companion from the store at its checkpoints and at the end, analysed entries or not (operator 2026-10-20: "it happens automatically"); `StoreScan.ScanPublishes` is the one remedy string every files-behind message carries, and the export verbs stay only for a deliberate export elsewhere.
  **Routine maintenance rides the scan (operator 2026-10-22: "prune, we don't want to keep dead wood")**: a fold at the current edge producer version prunes the track's rows at every other version (`EdgeStore.PruneSupersededVersions`; the run rows stay as history), every scan sweeps the store for the residue an earlier version bump left, and after the final publication a library scan or `--folder` scan compacts the file with a plain WAL-mode VACUUM every time (`VacuumCommand.Compact` — not `--file-list` / `--analyze-file`, which would rewrite the whole store per autoscan call; no free-page gate, which missed the half-empty pages that hold most reclaimable space — never the verb's journal-mode switch, which fails while the hub holds the store). **The log has a size cap** (`--log-max-mb N`, config `log-max-mb`, **default 200**, 0 = no cap; operator 2026-12-13: "im less
concerned with count as i am with size", "200MB was my default gut"). One line per file per tool per attempt, and a stored value
points at the line that wrote it, so the log is where provenance comes from and it is not freely deletable: another agent reads it
to establish a record's provenance. It grows only when files are analysed again (~50 MB a full rescan of 72k tracks; a library
rescanned six times was measured carrying twelve lines a file). Over the cap, `Store/LogQuota.Enforce` evicts oldest first at the
end of a library or `--folder` scan, before the compaction that gives the pages back. **Two kinds of line are never evicted: the
newest line of a file and tool, and a failed line** - so a cap governs HISTORY only, and can never cost a current value its
provenance. An evicted line's pointers are set to NULL (that row records no run), never re-pointed at a surviving line, which
would make the store claim a run wrote values it never touched; every pointer column is nullable, so none of this is a schema
change. Bytes are `StoreSize`'s row-payload measurement - the same one the size-by-feature block prints, so the line that says what
the log costs and the rule that trims it cannot disagree, and unlike page accounting (`dbstat`) it is present on every Windows
build of winsqlite3. `--keep-runs N` (config `keep-runs`, default 0 = all; operator 2026-12-11) trims the run history at that same point, before the compaction: per copy and producer the newest N runs stay, and a failed run, a run with no copy and any run a stored row names never go (`Store/RunHistory.cs`; the columns that name a run are found in the store, not listed). The scan prints the history's runs, bytes a run and what it added. The store summary and `store-result.json` account for every entry in exactly one outcome bucket (described / re-keyed / edited / remeasured / confirmed / drift / replaced / filled / copy facts only / unchanged / stale / unrooted / unstorable; `ImportReport.Accounted == Entries`, pinned); a fresh measurement from a different producer that agrees within noise *confirms* the description (fresh values, the measuring run), so a seeded description becomes the scan's once the scan has measured it.

## Schema invariants (always loaded)

The field-by-field schema is the `truedat-schema` skill. These four rules hold whatever you touch:

Four I/O surfaces must stay in sync: `AnalyzeWithEssentiaCore` (extract), `WriteTrackEntry` (write), `LoadExistingMoods` (read via `ParseTrackFeaturesFromJson`), and `RebuildCacheEntryCore` (cache-reuse copy). Adding a field means touching all four.

**A fifth surface decides whether the field reaches the file at all: the emission registry.** `FieldPolicy` (`Truedat/FieldPolicy.cs`) loads `mbxmoods-schema.json` from beside the exe — exclude-default, so anything NOT listed is emitted — and a field in its `excluded` block is skipped by the writer AND stripped from existing catalogs by `--fixup`. One registry shared by both so scan-time emission and cleanup cannot drift. A built-in default matching the committed schema applies when the file is missing, so a cut stays deterministic. **Cut today: `bpmHistogram`** (~94% zeros, write-only — the bpm peaks are separate fields) **and `trackId`** (iTunes-XML-local numbering, no consumer — the hub skips it — churns on every XML re-export and is meaningless across merged libraries). Do not document either as part of the output; a current scan emits neither. **Cutting is cheap, un-cutting is a multi-day re-analysis** — the raw extractor JSON is deleted at parse, so there is no parse-only route back.

`fingerprint.v1` is **one flat property name containing a dot**, not a `fingerprint` object with a `v1` child (`WriteFingerprintV1`, `Program.cs:21199`). MBXHub reads it that way too (`MoodCache.ReadTrackEntry`, `CatalogSpanIndex`). The README drew it nested for months and nobody noticed, because the only consumer was written against the bytes rather than the doc. Legacy `audioMd5` / `chromaprint` / `chromaprintDuration` keys in old files are ignored on read and stripped by `--migrate`.

**`chromaFold` is THE marker for how a build turns the extractor's output into saved values — the only one, and a contract
with the hub** (2026-11-21; made the general marker 2026-11-29). The name is from its first use. Every analyzed track carries
`Program.ChromaFoldCurrent` (6 today: 2 = the corrected chroma grouping, 3 = beat energy and the energy fields kept at their
full places, 4 = `.asf` audio, AIFF and WavPack named `wma` / `aiff` / `wavpack` instead of `other` — an older entry is relabeled
from its recorded `codecRaw` when the catalog is read, so marker 4 needs no new analysis; 5 = `tempo` / `tempoAgreement`
(and, from the 2026-12-09 binary of the same build id, `tempoHalf` / `tempoDouble` with their strengths: no new marker, so a
track analyzed by an earlier .9 binary lacks them; `--refresh-chroma` analyzes such a track again too, when the installed binary writes them: it has a tempo and neither relative, which a binary that writes them never produces (`Program.BehindThisBuild`)),
TempoCNN's tempo beside `bpm`, from extractor output-x64.9 — the first marker that depends on the extractor, so it is read from
the output's own build id (`ChromaFoldForBuild`: .10 on gives 6, .9 gives 5, older gives 4) and `--refresh-chroma` re-analyzes only below
what the installed extractor can produce (`_chromaFoldReachable`), never looping on an older one; 6 = extractor output-x64.10: the spectral averages and the momentary /
short-term loudness averages leave out silence, low bass counts in full in the loudness, and `tempo` is the peak of TempoCNN's
summed output; with it truedat takes `hpcpEntropy`, `hpcpEntropyStdev` and `hpcpCrest` over the frames that have sound (`ChromaOverSound`,
from two frame series the extractor writes on every analysis), since the extractor still averages a silent frame's zeros in. The rescan a store's upgrade forces stops at 5 (`_refreshMarkerCap`), so a raised marker never starts it over).
`KnownAnswerSelfTest` holds loudness and the spectral values to answers known beforehand (EBU signals, tones, noise, silence)
through the real command line: extend it with any field whose computation changes. **Raise it whenever a change makes a newly analyzed track's saved values differ from what an earlier build
would have saved for the same audio** — a fold, a count of decimal places, which key a field is read from — **and never add
a second marker beside it.** A track without the current number was analyzed before such a change; `--refresh-chroma`
(opt-in, also a config key) re-analyzes those. A marker per fix was the mistake this replaces: the chroma fix got its own
field and store version, and the next fix would have needed another. A track analyzed again across a marker change takes
the new values and writes **no** value-drift history rows (`TrackEntryMapper.MarkerChanged`): the values differ because
the rules did, and a row per changed value per track is store growth for nothing. The store holds it as `track_content.chromaFold`
(schema v5). Adding any later store column follows the same shape: `Later(n, …)` at the end of the mapper's column list, a
delta script `vN.sql`, and the older migration steps left reading the columns of their own time.

## Rounding convention

Every saved number is rounded to a count of decimal places declared once, in `FieldPrecision` (`Truedat/FieldPrecision.cs`);
the parser, the catalog writer and the store all read it. **A count of decimal places is right only for a number whose size
is known. Before setting or changing one, read what the extractor's source says the value IS — never go by the field's
name.** `beatsLoudness` was kept at 2 places from 2026-04-18 to 2026-11-29 because of its name; Essentia defines it as the
spectrum energy of a beat, a plain number near 0.03, so one digit survived, in a live mood-model input. `spectralDecrease`
(~1e-9) was rounded to zero the same way until `8c06ec2`. Both came from one commit that assigned counts by name, and the
two later precision reworks (the registry, the typed store) copied the counts under a "no saved value changes" proof, which
cannot find a count that was already wrong.

- 1 place: Hz and bpm.
- 2 places: dB / LU values, and plain numbers that run from about one upward (`hfc`, `hpcpCrest`, `spectralComplexity`).
- 4 places: the default — ratios and strengths in 0..1, shape statistics, the vectors.
- 6 places: values in the hundredths or thousandths (`zeroCrossingRate`, `spectralRms`, `beatsLoudness`, `chordsNumberRate`,
  `zeroCrossingRateStdev`).
- 9 places: energies and the HF energy share (`spectralEnergy*`, `hfEnergyRatio`) — an energy has no fixed size.
- 12 places: `spectralDecrease`.

**Changing a count is a store schema version and a hub change, not a tidy-up.** The store holds each fixed-place field as an
integer (value × 10^places), so existing stores must be rescaled on open (`SchemaV6Migration` is the pattern: record the old
places in a `StoreDpBeforeVn` table in `FieldPrecision`, multiply, never edit an earlier table), the hub keeps its own copy of
the table (`MBXH/Core/Store/StoreFieldPrecision.cs`), and `ChromaFoldCurrent` goes up with it. Saved values cannot gain
digits afterwards: the extractor's output is deleted at parse, so only analyzing the audio again restores them.

## What an external launcher depends on (cross-repo surface)

MBXHub drives truedat as a managed external tool (its Tool Lifecycle Service; the contract
lives in **restfulbee** at `docs/reference/TOOL-LIFECYCLE-SERVICE.md` — read it there, do
not copy it here, it is theirs and a duplicate would drift). truedat is its first customer.
What matters on **our** side is that the following are a CONTRACT, not incidental behaviour.
Changing any of them is a cross-repo decision that needs a heads-up to restfulbee, not a
local tidy-up:

- **Exit codes on the scan paths.** The autoscan plugin pipes paths to `truedat --file-list -`
  and reads the exit code. A missing file is a *skip* (exit 0, ledgered to
  `mbxmoods-skipped.csv`), not a failure — changed 2026-07-26 to match MoodsMode; if anything
  ever moves back the other way the plugin's notion of "something went wrong" moves with it.
- **A store this build cannot read never ends a run as an unhandled error** (2026-12-09). A scan's load of it is a
  refusal (exit 2, `StoreScan.LoadAuthoritative`, nothing scanned); a store error no nearer code handled ends the run
  in `Main` with one sentence and exit 1 (`CrashReport.StoreErrorLine`; `store-result.json` reason "the store could not
  be used: …"). Anything else unexpected keeps the runtime's own ending and exit code, and its message, stack, build and
  command line are added to `truedat.log` beside the catalog (`CrashReport`), because the console text is lost when the
  window scrolls or closes.
- **`--apply-exclusions` writes `apply-result.json`** beside the exclusion file on **every**
  path it reaches — success, not-found, unreadable, merge-error — and exits 1 on an invalid
  document *without writing the exclusion file*. The hub reads that file rather than stdout
  because its runner keeps only a bounded async tail, so a scraped summary can silently
  truncate. **Never make a path that skips writing it**: the caller cannot distinguish "no
  result" from "stale result from the previous run" without a freshness check, and it had to
  add one after we shipped a case where truedat could die before writing.
- **`store-result.json` is written by every scan, with or without a store, and a list scan's `list` block is the hub's
  account of what it asked for** (2026-11-21). With no store in force the record sits where the store would be
  (`StoreLocation.Resolve` from the catalog) with `store` and `export` null — null, not empty objects, because
  `export.performed false` beside a store means "the files are behind it". A `--file-list` run has verb `scan-list` and a
  `list` block whose counts (`analyzed`, `current`, `excluded`, `skipped`, `failed`, `notFound`, `notExamined`) add up to
  `listed`; a count not known yet is null. The field names are the hub's. Every site in the list scan that decides a
  listed path's fate tells `StoreResult.List` — a new skip or failure site that does not will show up as `notExamined`.
  A `--folder` run keeps verb `scan` and has a `folder` block: `roots`, `found` and the same seven counts adding up to
  `found` (`found` and `notExamined` null until the walk finishes), `outcomes` (failed and missing first, up to 1,000),
  `neverScanned` (what the walk passed over: `path`, `kind`, `reason`; up to 1,000, then `neverScannedOmitted`) and
  `otherFiles` (other files by extension). The walk passes over hidden and system items and `._` files, and names a
  folder it cannot list and goes on; the selected folder unreadable, or its root gone, still ends the run with exit 3.
  The hub learns that a build takes several `--folder` values from the help line `--folder <dir> [--folder <dir> ...]`
  in `--help all` (pinned by a self-test): rewording it sends the hub back to one folder a run.
  `--paths --json` publishes `analysis.neverAnalyzed`, the extensions a scan refuses by name (`NeverAnalyzedExtensions`).
  A `--defer-publish` run (one `--analyze-file`, 2026-12-12, at MBXGO's ask) says `export.performed` false with the message
  `publication-deferred`: the files are behind on purpose and the next run publishes; over a catalog with no origin it
  publishes instead, since the next scan's value-by-value comparison would refuse.
  Not written: a run with no catalog target (nowhere a reader would look), and a `--chunk` shard with no store.
  A scan's record also has `analysis` (2026-12-12, additive): `tracks`, the analyzed tracks of the whole library, and
  `behindThisBuild`, those `--refresh-chroma` would analyze again with the extractor beside truedat (`Program.AnalysisCounts`,
  the gate's own question). Both null when not known (while it runs, refused, one file's entry loaded, a mirror's part), never 0.
  The hub shows it as a plain fact; a library behind works fine, so nothing here calls it stale or starts a rescan (operator).
  Every record also carries top-level `workFolder` (2026-11-21, additive, no version change), written by every record
  from the moment the run settles its library and **absent** (not empty, not null) before that. Since the relocation
  was removed it is always the catalog folder; it stays so a reader of the field keeps working.
- **A caller with no console drives a scan through two files it names: `--progress <path>` and `--control <path>`**
  (2026-12-12, at restfulbee's ask for the Workbench; the operator: "yes build the progress and control files").
  The progress document's field names and its state words (`running`, `pausing`, `paused`, `stopping`, `finished`,
  `stopped`, `failed`) are a contract, as is the control file's vocabulary (`pause`, `continue`, `stop`); `etaSeconds`
  is null when the scan has no honest estimate, never a guessed zero, and `updatedUtc` keeps moving while paused so a
  reader can tell a paused scan from a dead one. Each line is written to a temp name and renamed, and the file is left
  in a final state on every exit path, the crash path included (`Program._progressActive`). The control file is read
  once and removed — the caller may write a word and leave at once — and a word older than the process is an earlier
  run's, never acted on, so a stale `stop` cannot end the next scan; one written since, while the catalog is still
  loading, is acted on as soon as the scan watches the file. **Pause and stop DRAIN, they never cancel**
  (`ScanGate.Apply`): new tracks stop starting, the in-flight analyses finish and save, and only then does the scan end.
  A cancel mid-analysis is what records those tracks as failed "Cancelled", which later scans then skip until
  `--retry-errors` — which is also why the headless Ctrl+C path is NOT the stop to offer a launcher. Both are one run's
  paths and neither may become a config key. Wired into the library scan and `--file-list` / `--folder`.
- **Exit code 4 = a disk ran out of room** (2026-12-15, `DiskFull`; operator: "i dont want to see 1 for out of disk space
  got it"). Four runs on a nearly full library volume ended "exited with code 1", with the cause only in the record's
  prose, so the code now says it: wherever a run meets a full disk — the catalog write, the publication from the store,
  the store flush — it ends with 4, a report naming each volume, what of truedat's sits on it and how much room was
  left **when it was read** (a point-in-time figure read minutes before a person sees it, so it is stamped), and a
  `failure:disk-full` message in `store-result.json`, which is the channel a hub renders. Every kind of failure
  carries an id under the one `failure:` prefix (`DiskFull.Family`), so a hub admits the family once instead of
  being told about each kind as it is added. `DiskFull.Is` is the checkpoint
  path's own recognizer (Windows 112 / 39, SQLITE_FULL 13), so one cause cannot read as a full disk in one place and
  an unexpected error in another. Changing the code or the message id is a cross-repo decision.
- **Exit code 5 = another truedat is writing to this library** (2026-12-12, `WriterLock`; operator: "only one writer").
  Every scan and every verb that changes the catalog, the store or the review list calls `Program.TakeLibrary` with its
  catalog and its store, **before** anything is written or moved, the run record included (`store-result.json` sits where
  the running one's does). A refused run writes nothing, so a launcher learns of it from the exit code alone. The lock is
  `<file>.writer.lock` beside the catalog and beside the store, held open: the handle is the lock, so a dead run leaves
  nothing to clean up, and the file existing does not mean a run is alive. A lock that cannot be made never stops a run.
  **A new verb that writes any of those files must call it, and join the table in `WriterLockSelfTest`.** A run that
  starts another truedat on the same library calls `ReleaseLibrary` first (`--fixup-after-scan`). Not locked: verbs that
  read, a `--dry-run`, and `--apply-exclusions`, which writes only the rule file and has that file's own lock.
- **Every file truedat writes for a library lives beside that library's catalog** (2026-11-22, operator: "if you have
  multiple libraries the files dont make sense in 1 location"). 0.5.5.4-EV6.2 moved the working files (ledgers,
  summaries, logs, backups, snapshots, clear/reset archives, list reports) to a folder by the exe; that is removed —
  no `--work-dir`, no config `work-dir`, no `truedat-work-folder.json`. What is left in `WorkFolder` is the move BACK:
  a writing run's first use of a library (`BeginWork`) moves what that build left in `<exe>` (exe in the catalog
  folder's child) or `<exe>\libraries\<StoreLocation.LibraryId>` back beside the catalog, never writing over a file
  (the older copy kept as `.moved-<time>`), then removes that folder's `.truedat-work-owner.json` and the locator. A
  folder whose owner marker names another library — or cannot be read — is never read or emptied for this one. A
  reading run moves nothing and reads beside the catalog first, the old folder second. `WorkFolder.IsWorkingFile` is
  still the one definition of which files are working files.
- **`--preview` emits both `preview.json` and the page**, and `preview.json` **is** the review
  manifest the hub serves (its filename stem is the route id). The hub's asset route serves
  only `.html` and no route serves an arbitrary sibling JSON, which is why the plan payload
  rides inside the manifest envelope rather than beside it.
- **`--preview` is not read-only in the filesystem sense.** It writes the manifest and the page
  into the review folder. What it never does is analyze, or write `mbxmoods.json`. Say the
  precise thing; "read-only" invites the wrong assumption.
- **There is no `purge` mode, and there must not be one.** Nothing in truedat removes a catalog
  entry on a **classification** — that whole class was deleted in the Heuristics → Evidence arc.
  **Exactly two modes can cost an operator an entry, and each acts on a different ground truth.**
  `--prune-excluded` (2026-08-15) acts on **operator-written rules**: it removes entries matching
  `mbxmoods-exclude.json`, closing the gap that a rule gates future scanning but never retired the
  entries scanned before it existed. That is emphatically **not** the deleted class — it prunes on
  the same authored authority as any `include`/`exclude` rule, `include` still wins, and no verdict,
  genre heuristic or embedded marker is consulted. Its guardrails are `--dry-run` (exact removal
  list, writes nothing), a compressed rotated backup before the atomic swap, sidecar regeneration,
  and a refusal (not obedience) when `--no-exclusions` is passed, since that would bypass the very
  authority it acts on. Deliberately a separate verb rather than a branch of `--fixup`: fixup needs
  the XML and reconciles paths, this needs neither, and growing a second removal class onto an
  existing destructive verb would change what `--fixup` costs without the operator typing anything
  new. **If a future request is "prune the speech-likely entries" or "prune by genre heuristic",
  that is the deleted class wearing this verb's clothes — the answer is to write a rule and run
  this, not to teach it to classify.**
  `--fixup` is the other, and it does so on filesystem ground truth
  (`File.Exists` says the file is gone), not inference — and only once it has proven the file's
  *volume* is reachable. A bare `File.Exists`/`Directory.Exists` false cannot tell "file deleted"
  from "share offline", so before reconciling, `--fixup` probes each distinct library root once
  with `ProbeRootReachable` (`File.GetAttributes`, which surfaces the OS error a downed share
  throws instead of swallowing it to false) and **refuses the whole run** (exit 3, nothing written,
  no backup churned) if any root is unreachable — an unmounted NAS must never read as a mass
  deletion. The probe is **root-level, not file-level, on purpose**: network-down is a volume-wide
  condition, so one probe of the share answers "is the NAS up right now" for every file on it, and
  a healthy root always answers (so *any* error = unreachable, free of the file-level
  deleted-vs-offline ambiguity). It also **re-probes the root at each gone-decision** so a NAS that
  drops *mid-reconcile* aborts on the first file it touches after the drop, not just one that was
  offline at start. A `MassOrphanImplausible` backstop refuses when a run would orphan more than
  `MassOrphanFraction` (0.20) of the catalog above a floor (50) — the flaky-link / bulk-delete case
  a per-volume probe can't see. `--force-clean` is the sole, deliberate override for all three
  (unreachable-at-start, unreachable-mid-run, mass-orphan), for purging entries on a volume the
  operator KNOWS is gone. Their contract briefly listed a `purge` mode for truedat; it was removed
  on our correction. Do not implement one to satisfy a doc — `--force-clean` acts on ground truth
  (the volume is unreachable *and* the operator asserted it), not on a classification.
- **`--clear` and `--reset` are not a third way to lose an entry on a classification — they are the operator starting
  over** (2026-11-20; split in two 2026-11-21, operator: "clear keeps what you have but clears the truedat db / reset is a
  full reset"). One implementation (`ResetCommand`, `RunReset(verb, …)`); the verbs differ only in `ResetCommand.Keeps`,
  the one keep-list, pinned as a table. Each archives what it takes into `mbxmoods-clear-<time>.zip` /
  `mbxmoods-reset-<time>.zip` beside the catalog, removes it, and runs the library scan from nothing. The file set
  (`ResetCommand.Collect`) is whatever the scan summary's size block counts — beside the catalog, everything
  `ClassifySideFile` (one definition of "ours") names; in a folder the EV6.2 build used and no scan has emptied yet, what
  `WorkFolder.IsWorkingFile` names, under `work/` in the archive; and the review ledger, which since 2026-11-30 sits
  beside the catalog and so is already one of those — less `Keeps`. **Both keep** snapshots, every earlier clear or reset archive, the field registry and the
  exclusion file's lock. **`--reset` takes the config file** (`truedat.config.json` beside the exe, archived as
  `config/truedat.config.json`; operator 2026-11-22: "im not seeing a reset reset the truedat config") unless the run has
  `--no-config`, and a `--reset` run reads no config at all (`Program.ConfigApplies`), so the scan after it runs on the
  defaults; `--restore` of a reset archive puts it back beside the exe and refuses while one is there. `--clear` also
  keeps `truedat.log` (operator: "clear should leave the log but reset is reset").
  **`--clear` keeps the config file and the operator's own files** (`ResetCommand.IsOperatorFile`: `mbxmoods-exclude*` — the
  rules, their backups, the exclusion playlist — `apply-result.json` and `mbxmoods-duplicates.verdicts.json`) and
  carries the review list's `ignore` records into a fresh list, unchanged, written by the scan's own writer
  (operator: "give me a clean slate but i dont want to resetup how its working now"); a review list it cannot read
  refuses the run. **`--reset` takes all of it**, `ignore` decisions included — a change to a shipped destructive verb,
  so its confirmation says on its own line before the prompt that it removes the exclusion rules and duplicate verdicts,
  names the files it found, and points to `--clear`. Nothing is removed until the archive has been written and read
  back (no flag skips it); a file another program holds stops it before the archive is written (so it refuses while the
  hub holds the store); and it refuses unless the scan after it can run — extractor found, library roots answering, at
  least half of a sample of the library's files on this machine. It needs the typed word (`CLEAR` / `RESET`) or
  `--imeanit`; **none of the three flags may ever become a config key** (pinned by the self-test), and each verb is
  refused beside any other verb, the other one included. A store that was in force is recreated by the scan that follows
  (`ResetCommand.StoreAfterReset`, decided while the file still exists). `--restore <archive>` brings the catalog back,
  and the store when the restore run has a store in force (`--store`); without one it restores the catalog alone and
  says the archive holds a store. A reset archive's operator files (top-level entries `IsOperatorFile` names, in an
  archive with no snapshot manifest — a snapshot's bundled exclusion file still stays in the archive) are put back
  beside the catalog byte for byte, and a restore that would write over one that exists now refuses before changing
  anything, naming it. The store's write-ahead log is folded into its main file before archiving
  (`ResetCommand.FoldStoreLog`), because `--restore` takes only the main file out of an archive. The new store's
  generation starts over (operator: "reset means reset"); a hub left running reloads with Reload mood data. One point
  is the architect's, not yet the operator's ruling: the archive always comes before removal.
- **Reason strings in `preview.json`'s `review[].reasons`** are rendered by the hub, not parsed
  by it — confirmed on their side. Enriching the text is safe; the shape is not.
- **The `kind` string in every JSON artifact written to the hub's review folder is a contract** (2026-11-20).
  The hub lists that folder and decides from `kind` which files are something a person acts on. Three land
  there: `preview`, `dupes`, and `exclusion-apply-result` (bookkeeping). Renaming one, or writing a new
  artifact into that folder, needs a heads-up to restfulbee.
- **The review ledger lives BESIDE THE CATALOG, and is not a hub artifact** (2026-11-30). It used to be the
  fourth file in the hub's review folder, at a path guessed from the catalog's parent
  (`<catalog's parent>\AppData\MBXHub\review`). That guess assumes every catalog sits at
  `<instance root>\Library`: a SECOND library in the same tree wrote into the FIRST library's hub folder and
  the two shared one `mbxmoods-review.json`, and the hub reads its own configured data folder, so writer and
  reader agreed only by luck (operator: "that for sure is next to the catalog", "the hub cant find it is the
  bigger issue"). It is truedat's own state — the record of what failed, which is the only thing that stops a
  re-attempt — and it describes one catalog, so it belongs with that catalog. `ResolveReviewLedgerPath` is the
  one seam; a run that WRITES the ledger moves an earlier build's one across first, a reading verb
  (`--stats`, `--list-review`) moves nothing and reads it where it still is, and a legacy file never
  overwrites the one beside the catalog. What the hub SERVES by route still goes to its folder via
  `ResolveManifestDest` — that is the line: truedat's own state sits with the catalog, what the hub renders
  sits with the hub.
- **`--review-ignore` / `--review-unignore` are the only things that write a review decision** (2026-11-30).
  Until then every `ReviewLedger.SetState` call site was a self-test and `--list-review` was read-only, so the
  ledger recorded and suppressed while the only surface that could answer it was the hub's Review page — which
  is why no decision had ever been made in one. Both verbs are repeatable, take the path exactly as
  `--list-review` prints it, and match it with `PathComparer` so it can be pasted back. Every path is resolved
  BEFORE any state is set: one path that is not in the list refuses the whole call with exit 2 and leaves the
  file untouched, because a mistyped path must not read as success. `ignore` stops the attempt whatever the
  disposition, `unignore` returns the record to `review` and lets the next run's automatic conclusion decide it
  again. Re-deciding what is already decided says so and writes nothing.
- **The review list holds only what does something: a FAILURE, or the operator's `ignore`** (2026-11-30).
  `ReviewLedgerRules.Earns` is exactly the two clauses of `StopsAttempt`, derived from it rather than
  deciding it again, so the two cannot come to disagree. A structural or policy skip (video, stream URL,
  non-audio, DSD, short file) and an exclusion match earn nothing: they stop no attempt, their rule is
  evaluated for every unrecorded file every run anyway, and `mbxmoods-skipped.csv` lists them already.
  They arrived in the hundreds, so on a real instance all but a handful of records were these — a list
  whose signal is a fraction of its rows is not one anyone reads (operator: "i cant see how anything
  related works and think its clutter"). `RecordReviewSkip` therefore creates no new record for a skip,
  and every writing run (a scan's `FlushRunLedger`, `--fixup`'s reconcile) drains the ones earlier builds
  left and says how many. **A skip never converts an existing FAILURE record** (`ReviewLedger.Upsert`):
  a scan has no reachability probe, so one scan with the share offline reads every file as missing, and
  converting each failure to a skip would then let the drain delete the library's whole failure history.
  Retiring a record for a file that is really gone is `--fixup`'s job, which probes the root first.
- **A review-ledger record leaves in four ways, and only a failure record stops an attempt** (2026-11-20).
  It is cleared when its file is analyzed; retired at the end of a library scan when the library no longer
  lists its path (the operator's `ignore` is kept); retired by `--fixup` when its file is gone on a volume
  that answers, or is no longer listed; and dropped by any writing run when it never earned a place
  (above). Before this a record could only be cleared by a successful analysis, so a deleted or too-short
  file stayed in the review list for good. A policy, structural or
  exclusion record never stops the attempt — its rule is decided again each run, which is what lets
  `--enableshortfiles` or a raised `--max-duration` take effect on a file already recorded
  (`ReviewLedgerRules.StopsAttempt`). The scan checks that a file exists BEFORE it consults the record.
- **`ruleId` in `mbxmoods-review.json` is a KEY, and its format is a contract.** 64-bit
  FNV-1a over `ExclusionRule.Identity()`, rendered as **16 lowercase hex chars**. The hub
  pins it, persists it, and keys an irreversible action (undo-an-exclusion) on it, and it has
  deliberately declined to re-normalize on its side — a second normalization is how two
  components come to disagree about the same key, and the one gating an unrecoverable action
  is the worst place for that. So: **lowercase-hex-only is load-bearing, and changing the
  width or the encoding is a breaking change that needs a heads-up to restfulbee, not a
  silent bump.** There is deliberately no mapping between id widths — a consumer holding an
  old one re-reads, never translates. The id is derived, never stored, so
  `mbxmoods-exclude.json` is untouched by any of this; that is the property that made
  widening from 32 to 64 bits cost a rebuild instead of a migration, and it is worth keeping.
  Note and sha stay out of `Identity()` so annotating a rule does not renumber it; changing
  kind, action or target does, because that is a different rule.
  **DORMANT as of 2026-12-02, confirmed by restfulbee: nothing reads it.** The consumer described above
  does not exist. Measured: `ruleId` is emitted in exactly one place, `ReviewLedger.ToJson`, and a
  search of the whole hub repo finds no reader and no undo-an-exclusion — only the comment in
  `MBXH/Core/ReviewManifestRules.cs`, which keeps `kind: review` OUT of the Review page listing, so the
  hub never rendered the ledger at all. Their answer: no undo-an-exclusion is planned (their review plan
  puts it out of scope), and if it is ever built it takes the id from **`preview.json`'s rule report**,
  where the producer would publish it, not from the ledger. So the format above stays as written — it
  costs nothing and a dormant contract is cheaper than a renegotiated one — but it is **not** a live
  cross-repo dependency, and the ledger is not where a future undo gets its id. Since the list now holds
  only failures and ignores, a `ruleId` survives there only on an exclusion record the operator ignored.

## Conventions

- **Offline-first.** No runtime network calls. No CDN-fetched assets, no cloud dependencies. Truedat reads files, runs subprocess tools, writes files.
- **No new runtime dependencies** without discussion. `System.Text.Json` and `TagLibSharp` are the only NuGet refs; both merged into the single exe via ILRepack.
- **Never push.** Never change repo visibility. Never mark project status as "Production Ready" / "Stable" / etc. — those are user-only decisions.
- **Never add Co-Authored-By lines to commits.** This is a hard rule in the user's global CLAUDE.md.
- **Commit convention:** `feat(scope):`, `fix(scope):`, `docs:`, `build:` (for exe rebuilds). Keep messages short; body explains *why* not *what*.
- **Don't rebuild `truedat.exe`** unless the user asks — the solo-dev workflow handles rebuilds in separate "build: update truedat.exe" commits.
- **Local code reviews, plans, and other working notes go under the local `docs/` directory (gitignored).** Short console summary back to the user is fine. Never commit these.

## Things that aren't what they look like

- `ITunesParser.cs` reads iTunes `Music Library.xml` — that's the library input source, even though the output goes to MBXHub.
- `PathSanitizer.cs` is for the synthetic-library generation path (`--synthesize`), not the scan path.
- `essentia-build/` is a WSL2/MinGW cross-compile environment; don't try to run its scripts from PowerShell.
- `ReferenceCode/` (sibling repo) has legacy MBX code — read-only, don't modify.

## When in doubt

Read the local (gitignored) `docs/plans/` and `docs/reviews/` before touching the scan pipeline. Every non-trivial change in recent history has a plan or review doc capturing the design rationale.

## Deep-dive skills (lazy-loaded)

The long reference sections that used to live here are skills under `.claude/skills/` — loaded only when the task touches that
area, so a session pays for them only when it needs them (moved verbatim 2026-10-22; the invariants and "never" rules stayed here):

- `truedat-schema` — the mbxmoods.json field waves, nullability, SMFM, the verdict block.
- `truedat-scan-pipeline` — worker fan-out, resample-once, staging, hash-only, cache tiers + re-extract gate, scan health.
- `truedat-exclusions` — exclusions, playlists, the merge discipline, the speech taxonomy (no podcast detector), --preview.
- `truedat-chunk-verify-backup` — --chunk, --verify / --backfill, receipts, backups, --snapshot / --restore.
- `truedat-duplicates` — the --duplicates report and its emitters.
- `truedat-catalog-discovery` — which catalog / library a bare command means.
- `truedat-authenticity` — the authenticity sprint state and the verdict's known gaps.
