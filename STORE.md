# The truedat store (preview, v2)

A SQLite database, `truedat.db`, that holds everything `mbxmoods.json` holds and more, keyed by
identity rather than by path. With a store in force it is the authority: every scan and every
catalog-changing verb writes the store, and `mbxmoods.json` — still exactly what MBXHub reads — is
published from it, with the sidecar and the edges companion. The store is also the source for
everything that is not in the catalog: provenance, the edge rows,
the identity history. Nothing in the store changes how a scan without `--store`
behaves, and nothing is installed: truedat uses the SQLite that ships with Windows (`winsqlite3.dll`,
3.40 or newer, checked at open with a plain refusal when missing).

**Store only.** `truedat --config publish false` (or `--no-publish` for one run) makes the store the
only output: no `mbxmoods.json`, sidecar or `mbxedges.v1.json` is written beside it. Files already
there are kept once in `mbxmoods.json.retired.<time>.zip` beside the catalog and removed. Edges still go into the store,
and `--store-export` / `--edges-export` still write files when asked. `--publish` turns publishing back
on for one run. Use it only with a hub that reads the store; a hub that reads the files sees nothing.

**One file, without publishing.** `--analyze-file <file> --moods <catalog> --store --defer-publish` saves that
file's analysis (and its tags, with `--tag-capture`) to the store and leaves the catalog, sidecar and edges file
as they are. It looks up that one track by the store's index and does not load the library, so its time does
not grow with the library's size. The store is then ahead of the files, and the next run without the flag
publishes them. A catalog that
was never published from the store is published anyway, and the run says so: the next run would otherwise compare
the two value by value and refuse.

## Where it lives

- Beside a local catalog: `<library>\truedat.db`. When the catalog folder is a network share the store
  goes to a local per-library path under `%LOCALAPPDATA%\truedat\<library-id>\` instead; `--store-dir
  <dir>` (also a config key) relocates that layout. SQLite on SMB is refused unless you name it with an
  explicit `--store <path>`, and then it opens with exclusive locking.
- The store is off by default; a scan makes one only when `--store`, `--store-dir` or config `store true` asks, with edges, and then a new library therefore gets its
  edges in its first and only full analysis. An existing catalog is seeded into the new store first (an
  import: no audio read) and the catalog is published from it, so the store never holds only the tracks one
  run analysed — and nothing is re-analysed: tracks already in the catalog get edges only under an explicit
  `truedat --refresh`. A store that already exists is used. Only a scan makes a store (never a read or
  maintenance verb), and never a `--chunk` shard or a per-file mode without `--moods`. `--no-store` /
  `--no-edges` turn it off for one run, config `store false` / `edges false` for an instance. A default
  never makes a scan refuse: no SQLite on the machine or a failed seed means a scan without a store and a
  note; an extractor older than `.5` skips edges with a note.
- Beside the store: `store-result.json`, `store-import-result.json`, `store-info.json`.
- `store-result.json` is written by every scan, store or no store. With no store in force it sits where the
  store would be and its `store` and `export` are null. A list scan's record has verb `scan-list` and a `list`
  block: `path`, `listed`, then `analyzed`, `current`, `excluded`, `skipped`, `failed`, `notFound` and
  `notExamined`, which add up to `listed`; `outcomes` names the failed and not-found paths (up to 1,000, with
  `outcomesOmitted` for the rest). A count not known yet is null, never 0.
- Not beside the store: the in-flight edge stashes. They are transient — written during a scan, consumed by
  the flush that commits their rows, deleted — so they live in `pending\` under the stage directory and move
  with `--stage-dir`. Leftovers from an interrupted scan are swept.

## What is in it

One row of file facts per copy, one audio description per media:

| Table | One row per | Holds |
|---|---|---|
| `file_entity` | media (UUIDv7) | the anchor that survives retag, move and re-encode |
| `identity_facet` | (entity, kind, value) | content hashes by algorithm, canonical paths; primary flag, scheme precedence |
| `library_root`, `machine` | root on a machine | which box can read which paths; roles primary / mirror / endpoint |
| `track_location` | copy | path (relative, canonical, display), the catalog's `lastModified`, present / missing / retired |
| `track_content` | media | every Essentia descriptor, bitUsage, the HF signals, the content key — once however many copies |
| `track_copy` | copy | tags as found in the copy, `fingerprint.v1`, `fileMd5`, SMFM, `analysisDuration` |
| `track_duration` | (copy, source) | a file's lengths with where each came from (below); the view `duration` lists them with the container's |
| `tag_fact` (view) | (copy, fact, order found) | what the copy's own tags declare, under one name per fact (below); held in `tag_fact_c` |
| `tag_fact_name` | fact name | what is declared about each name: its type, whether a file can hold several, track or album |
| `tag_found` (view) | (copy, order found) | what was found in the copy's comments and lyrics, never the text (below); held in `tag_found_c` |
| `tag_item` (view) | (copy, order found) | the inventory of the copy's tags: every item on disk, without its value (below); held in `tag_item_c` |
| `tag_str` | string | every name, source, block, item key, detail, kind, encoding, mime type, picture type and origin of the tag capture, once each (schema v8) |
| `tag_copy` | copy | when the copy's tag facts were written (schema v8; the v7 `updated_utc` of each fact) |
| `analysis` (view) | (present copy) | the copy's media's analysis as plain numbers, no scale to apply: `tempo` with `tempoAgreement`, `tempoHalf` / `tempoDouble` with their strengths, the beat tracker's `bpm`, `key`, `mode`, `loudness`, `danceability`, `chromaFold` and `notMeasured`; NULL = not computed (schema v8) |
| `smfm` (view) | (copy, block order) | the copy's SMFM payload, every block in file order with its tag, the 12 bytes after the tag, its size and its data: kept when SMFM is read (`--smfm` / config `smfm`) and a store is in force, so the blocks the catalog does not decode can be studied without reading the files again; joined back in order they give the payload byte for byte; held in `smfm_copy` / `smfm_block` (schema v8) |
| `tag_fact_c`, `tag_item_c`, `tag_found_c` | as the views | the tag capture's rows, each string as its `tag_str` id, a picture hash that is 64 lower-case hex characters as its 32 bytes (schema v8) |
| `run` | attempt | producer + version, entity, content hash, location, outcome, duration, failed components, reason, source |
| `producer` | producer | key, current version, kind |
| `edge` | (content key, producer version, head / tail) | the typed edge row (below): scalars + the edge's HPCP; the opt-in arrays when captured. One version per track: when a fold at the current producer version lands, the track's rows at every other version (`edge`, `segment`, whole-track `value`) are pruned, and every scan sweeps the store for residue an earlier version bump left — the `run` rows are the history. Every library scan and `--folder` scan ends with a routine compaction (a plain VACUUM in WAL mode, safe with the hub attached), so the file shrinks on its own; per-file runs (`--file-list`, `--analyze-file`) leave it to the next one; `--store-vacuum` is for changing the page size |
| `value`, `segment` | content key (+ segment) | the edge's whole-track words (status, duration, extractor, head-vs-tail divergence) and windows; any future measurement that is a function of the audio |
| `verdict` | copy | the catalog's `truedat` block, derived from the stored rows (below) — a row iff the catalog writes the block |
| `artifact` | (content key, build) | where the compressed extractor output sits, bytes, sha |
| `work_item` | (entity, producer) | review records imported from the scan ledgers (review state, attempts) |
| `conflict`, `check_result` | event | drift between runs, sha collisions, split disagreements; checks |

Schema changes are forward-only scripts (`Truedat/Store/Schema/v1.sql` … `v8.sql`); an older store migrates
forward on first open by a newer build (backup first), and an older build refuses a newer store.

**Schema v8 (2026-12-11): the tag capture holds each repeating string once.** The rows are the same as v7's; names, sources
and the rest are numbers into `tag_str`, so the capture takes a little over half the bytes. `tag_fact`, `tag_item` and
`tag_found` are views with v7's names and columns over `tag_fact_c`, `tag_item_c` and `tag_found_c`, and `tag_fact_typed` and
`tag_presence` keep their names and columns, so SQL written against v7 still runs; a reader that wants speed reads the `_c`
tables and joins `tag_str` once for the strings it needs. A v7 store is converted on its first open by this build: backup
first, every row copied, and the capture read back through the v7 names must match the original exactly or nothing is
changed. A string no row uses any more is removed at the end of a library or `--folder` scan, before the compaction.

**A file's lengths, each with its source (schema v7, 2026-12-05).** A file has more than one length, and they can differ.
The store keeps each one beside where it came from:

| `source` | What it is | Written |
|---|---|---|
| `container` | what the file's own header states (the catalog's `fingerprint.v1.durationMs`) | with the copy's other facts; held in `track_copy`, not copied |
| `library` | what the music library (the iTunes XML) states for the file | by every library scan, for every file the library lists |
| `decoded` | how much audio the extractor decoded when it analyzed the copy | only by an analysis; replaced by the next one |

`track_duration` (schema v7) holds the `library` and `decoded` rows (`location_id`, `source`, `ms`, the measuring `run_id` for a decoded
length, `updated_utc`). The view `duration` lists all three in one shape: `SELECT source, ms FROM duration WHERE location_id = ?`.
A source with nothing to say has no row, so an absent row means "no length from this source" and never zero. The values are
kept as read; the store does not compare them or pick one. Neither the library's length nor the decoded length is in
`mbxmoods.json`, so a scan with no store keeps neither, and a file analyzed before v7 has no decoded row until it is analyzed
again. A store at v6 gains the table when it is opened, after a backup (`truedat.db.bak.v6.<time>`).

**The Chromaprint fingerprint (no schema change, 2026-12-05; asked for since 2026-12-10).** Off by default: `--chromaprint`
(config key `chromaprint`) turns it on, and `--no-chromaprint` turns it off for one run. Turning it off stops new
fingerprints; the ones a store holds stay. When it is on and `fpcalc.exe` sits beside truedat, every file a scan
analyzes is also given to `fpcalc -json -length 120` (the first 120 seconds, the call MusicBrainz Picard makes), and the
result is kept in `value` under the audio's content key, producer `fpcalc`:

| `field` | Column | Holds |
|---|---|---|
| `chromaprint.fingerprint` | `txt` | the fingerprint as fpcalc prints it |
| `chromaprint.durationSec` | `num` | the file's length as fpcalc reports it, in seconds |

`producer_version` is the tool's version and the length asked for (`1.6.2;len120`). There is one fingerprint per audio: a
write at one tool version removes the rows of any other. `--verify --backfill` (the `fingerprint` tier, part of the default)
computes it for present files whose audio has none, under one run row with source `backfill`. It is what truedat computed,
not what a file's tags say, and it is not in `mbxmoods.json`. A file with no row was not fingerprinted: fingerprints off, no fpcalc, analyzed
before this, or fpcalc gave nothing.

**The tag capture is asked for (2026-12-10).** `tag_fact`, `tag_item` and `tag_found` below are filled only when
`--tag-capture` (config key `tag-capture`, off by default) is set; `--no-tag-capture` turns it off for one run. Without it
a scan reads no tags for the store and these tables stay as they are: empty in a new store, unchanged in one that already
holds rows (those rows then describe the tags as they were at `tags_read_utc`).

**What a file's own tags declare (schema v7, 2026-12-05).** `tag_fact` holds, per copy, the facts read from the file's tags
(`location_id`, `name`, `seq`, `value`, `source`, `mapped`, `updated_utc`). Every tag item with a reading is a fact. `source` is
the block and item the value came from (`ID3v2.3 TXXX:Acoustid Fingerprint`); a fact a file states twice has two rows, in the
order found. The values are what the file says and nothing checks them.

`tag_fact_c` is indexed by `(name_id, value)`, so "which copies carry this id" and a join from another database on an id
(a MusicBrainz recording id, an ISRC, a barcode) look up only the matching rows, through the view as well: `name = 'isrc'`
finds the name in `tag_str`, then the index. The compare is exact: `name = 'ISRC' COLLATE NOCASE` reads every fact.

- **Named facts (`mapped` = 1).** An item a known spelling names is kept under one name whatever the container: `title`,
  `artist`, `album`, `language`, `isrc`, `barcode`, `catalognumber`, `encodersettings`, `musicbrainz_recordingid`,
  `musicbrainz_albumid`, `acoustid_fingerprint` and the rest. The names are MusicBrainz Picard's tag names, and the spellings follow
  Picard's published tag mapping (read 2026-12-05). Where one item carries two facts, such as `3/12`, it is the first one's
  (`tracknumber`). ID3v2's people-list frames keep their own names. An MP4 atom that holds a number is read as
  that number (`trkn` gives `tracknumber` `3/12`, `tmpo` gives `bpm` `120`).
- **An item's own name (`mapped` = 0).** An item no spelling names is kept under its on-disk name: `TXXX:LOVE RATING`,
  `ZuneMediaID`, `UFID:<owner>`, a Vorbis field's name. Such a value longer than 1,024 characters is not a fact; `tag_item`
  still lists the item.
- **A value is kept as written.** A value that joins two things (`3/12`, two codes with a comma) stays joined. A frame that
  holds several strings gives a row for each. An item that is present and empty is a row with an empty value; no row means
  the file has no such item.
- **Not facts.** Comments and lyrics (free text), pictures, and bytes with no reading. `tag_item` lists them, and `tag_found`
  holds what was found in the comments and lyrics.
- **A rating frame's value** (`POPM:<who>`) is truedat's reading of the frame, `rating N, play count N`.

`tag_fact_name` lists the named facts (`name`, `type`, `multi`, `level`): the type is `text`, `id`, `code`, `date` or `int`;
`multi` says a file can hold several; `level` says whether the fact describes the track or the album it is on. It is a
statement for readers. A stored value is never changed to fit it, so a `date` row can hold `1995-03-21` or `1995`.

One of the named facts is `acoustid_fingerprint`, read from ID3v2 `TXXX:Acoustid Fingerprint`, Vorbis and APE
`ACOUSTID_FINGERPRINT`, MP4 `----:com.apple.iTunes:Acoustid Fingerprint` and ASF `Acoustid/Fingerprint`.

This is the fingerprint a tagger wrote into the file. The fingerprint truedat computes is the `fpcalc` rows of `value`
(above): what is in the file and what truedat measured are two things, in two places. A copy's set is replaced whole each
time its tags are read: when it is analyzed, when a scan finds its tags or times changed, and by `--verify --backfill`
(identity tier). A copy with no rows declares none, or has not been read by a build that keeps them. Not in `mbxmoods.json`.

**What is found in comments and lyrics (schema v7, 2026-12-06).** Comment and lyrics text is not copied into the store.
`tag_found` holds, per copy, a row for each thing found in it (`location_id`, `seq`, `source`, `name`, `value`, `origin`).
`origin` is the tag item (`ID3v2.3 COMM`) or the file's name. Every value is text; a count is its digits.

- `source` `comment`: each match of a declared pattern in a comment or description item. `url` (as written), `youtube_id`,
  `amazon_song_id`, `asin`, `ripped_by` / `encoded_by` / `uploaded_by` (the rest of that line), and `store_named` (a store
  or service the comment names, from a fixed list). A comment that holds none of them has no row. The same thing found
  twice in one item is one row.
- `source` `lyrics`: lyrics in the tags. `language` when an ID3v2 lyrics frame declares one, `lines` (lines that hold
  something), `chars`, `timed_lines` (lines that begin with a time stamp such as `[01:02.50]`; every line of a synchronized
  lyrics frame), and `sha256` of the text.
- `source` `lyrics-file`: a `.lrc` beside the audio file with the audio file's name. `bytes`, `lines`, `chars`,
  `timed_lines`, and `sha256` of the file's bytes. A file over 1 MB gives `bytes` alone. `--lyrics-files` (also a config
  key, default `lrc`) names other extensions to read the same way, such as `lrc,txt`; a file under any of them is recorded
  whatever it holds, and nothing checks that it is lyrics.

Nothing here judges what it finds, and none of it is in `mbxmoods.json`. A scan writes the rows for each file it analyzes
or whose tags changed; `--verify --backfill --backfill-level identity --store` writes them for files analyzed earlier.

**The inventory of a file's tags (schema v7, 2026-12-05).** `tag_item` holds, per copy, one row for every item in the file's
tags, in the order found, and no values (`location_id`, `seq`, `block`, `id`, `detail`, `kind`, `encoding`, `bytes`,
`non_ascii`, `mime`, `picture_type`, `width`, `height`, `content_sha256`).

- `block` is where the item sits: `ID3v2.3`, `ID3v2.4`, `ID3v1`, `Vorbis comment`, `FLAC picture block`, `MP4`, `ASF`, `APE`.
  A file with two blocks has rows from both.
- `id` is the item's own id (`TIT2`, `TITLE`, `APIC`); `detail` is what the item carries beside its value (a user frame's
  description, a lyric's language, an identifier's owner).
- `kind` is `text`, `lyrics`, `picture` or `binary`. `bytes` is the item's size.
- `encoding` is the text encoding the item declares (`Latin-1`, `UTF-16`, `UTF-8`, `none declared` for ID3v1). `non_ascii` is
  1 for single-byte text that holds a character above 0x7F.
- A picture's row has its declared type and MIME type, the width and height read from the image, and the SHA-256 of its
  data, so one cover carried by every track of an album has one hash.

Whether a file has lyrics, which blocks and encodings it uses, and how many pictures it carries and how large, are all
queries on this table. It is written from the same read as `tag_fact`, at the same times, and is not in `mbxmoods.json`.
A tag block that holds no items has no row.

`truedat --browse` shows all of the above per file at a prompt, read-only (see the README).

**More decimal places for ten fields (schema v6, 2026-11-29).** `beatsLoudness`, `chordsNumberRate` and
`zeroCrossingRateStdev` hold six places (they held two, four and four); `spectralEnergy`, `spectralEnergyLow`,
`spectralEnergyMidLow`, `spectralEnergyMidHigh`, `spectralEnergyHigh`, `spectralEnergyStdev` and `hfEnergyRatio` hold nine
(they held six). Each is a scaled integer, the value times 10^places, so a reader divides by the new power of ten once the
store is at v6 and by the old one below it (`Truedat/Store/Schema/v6.sql` lists both). A store at v5 is rescaled when it is
opened, after a backup (`truedat.db.bak.v5.<time>`); no value changes. A value already stored does not gain digits — only a
track analyzed again does, and the marker below says which tracks those are.

**The marker (schema v5, 2026-11-21).** `track_content.chromaFold` (the catalog's `chromaFold`) is the number of the rules
the track's saved values were produced under: 2 = the corrected chroma grouping, 3 = the fields above kept at their full
places, 4 = `.asf` audio, AIFF and WavPack get a codec name (`wma`, `aiff`, `wavpack`) instead of `other` (an older entry is
relabeled from the type it records when read, so no new analysis is needed for 4), 5 = `tempo` and `tempoAgreement` (below)
from extractor output-x64.9 — read from the output's own build id, so an analysis by an older extractor carries 4. NULL means the track was described before the marker existed. `--refresh-chroma` re-analyzes every track below the
current number. A store at v4 gains the column when it is opened, after a backup (`truedat.db.bak.v4.<time>`; see *Backups
of the store* below). The marker is never taken from a different source than the values it speaks for: an arrival that
carries chroma or beat energy keeps its own marker, a missing one included. A track analyzed again under a different marker
takes the new values and writes no `value-drift` rows to `conflict`: those rows are for two measurements under the same
rules that disagree.

**Tempo by TempoCNN (schema v7, 2026-12-08).** `track_content.tempo` (scaled by 10, like `bpm`) and `track_content.tempoAgreement`
(scaled by 10^4) are the catalog's `tempo` and `tempoAgreement`: the tempo extractor output-x64.9's TempoCNN gives the track, in
whole BPM, and the share of its patches that voted for it. They sit beside `bpm`, which stays the beat tracker's value. NULL means
not measured: an older extractor, a track under one TempoCNN patch (about 12 s), or no patch with any signal.

**The tempo's half and double (schema v7, 2026-12-09).** `track_content.tempoHalf` and `tempoDouble` (scaled by 10) are the
strongest tempo TempoCNN found within 4% of half of `tempo` and of double it; `tempoHalfStrength` and `tempoDoubleStrength`
(scaled by 10^4) are the network's evidence there divided by its evidence at `tempo`. No threshold is applied, nothing is
chosen, and a strength can pass 1. A pair is NULL together: not measured, or outside the network's 30 to 285 BPM range.

**A store from an earlier build of the same schema.** A store made before lines were added to a schema's script (the tempo
columns above, the per-copy columns, a view) is completed when it is opened: what the script adds and the store lacks is made,
and a line says which fields were added. Nothing else in it changes and no copy is made, because no row is rewritten. The store
is then marked (`store_meta` key `rescan.pending`), and while it is, every scan analyzes again the tracks analyzed before the
update, as `--refresh-chroma` does, so they gain the new values, and a line says how many are left. The mark is removed when
none is left in the catalog, whichever scans did the work: a scan of one folder, a scan `--budget` stopped and a scan with
failed tracks each move it forward and none of them ends it. Only a store missing a column that no script line adds is
refused, with the command that rebuilds it from its catalog.

**What was not measured (schema v7).** When the extractor gives no value for one of eleven always-present fields, the
saved value is a stand-in that reads like a measurement: `bpm` 0, `loudness` -20, `spectralCentroid` 2000, `spectralFlux`
0.1, `danceability` 0.5, and 0 for `onsetRate`, `zeroCrossingRate`, `spectralRms`, `dissonance`, `pitchSalience` and
`chordsChangesRate`. `track_content.notMeasured` lists the ones that hold a stand-in, by their column names, comma-separated,
in that order. `bpm` is listed for no tempo either way: none given, or fewer than two beats found. Three states:
- a list: those fields were not measured;
- `''` (empty): every one was measured;
- NULL: unknown. The description was written before the column existed, or by something that measured nothing (a catalog
  import).
The list belongs to the eleven values it describes. An analysis writes its own. Anything else that writes the description (a
catalog import, a store-backed verb's edit, a merge, a re-key) keeps a list only from a source whose eleven values are exactly
the ones written, and otherwise writes NULL: a list describing other values would be false, and unknown is honest. A change in
the list is not a measurement that drifted and makes no `conflict` row. The list cannot be recovered for a track analyzed
before it existed (the extractor's output is deleted at parse), so NULL rows become known only as tracks are analyzed again.
Store only: the catalog never carries it, and no saved value changes, so `chromaFold` is unchanged.

**Per copy: tags read, and what changed since (schema v7).** `track_copy` carries three stamps:
- `tags_read_utc` and `tags_read_run_id`: when the copy's tags were last read, and the run that read them (NULL run = read by
  `--verify --backfill`, which records no run). With them a reader can tell three cases apart: no stamp means the tags were not
  read by a build that keeps them; a stamp and no `tag_fact` rows means read, declaring none; a stamp and rows means read,
  declaring these.
  When a file changes while the tag capture is off, both go back to NULL: the rows kept are the earlier file's tags, and the
  next library scan with the capture on reads the file again.
- `change_seq`: the number of the last change to the copy. These are changes: its tags, the tag inventory, what was found in
  comments and lyrics, its lengths, its copy facts or location, the description of its media (which gives every copy of that
  media the same number), its tags being read for the first time (not known became known, even when no tags were found), and
  the copy leaving the disk (retired: the row stays, `track_location.state` says so, and it leaves `present_copy`). A copy
  arriving unchanged keeps its number.

How a reader follows changes:
- The numbers come from `store_meta` key `change_seq` and only go up within an epoch, `store_meta` key `change_epoch`. Keep the
  pair (epoch, highest number seen). A different epoch means the store was restored and its numbers can repeat ones you saw for
  another state: read everything again.
- Ask `WHERE change_seq > N ORDER BY change_seq, location_id`. Several copies can share one number (one description change),
  so when reading in pages, finish each number before moving the kept N to it.
- It is not a deletion feed. A copy whose location row is removed outright (two locations folded into one) leaves no row to
  carry a number; a reader that must know every removal compares the full `present_copy` list now and then.
- It is not the generation: the generation moves when what the catalog shows moves, and the hub reloads on it.

Three views, so a reader does not write these queries for itself:
- `present_copy`: one row per copy present on disk (`track_location.state = 'present'`), whatever the state of its media
  (`entity_state`), with its path, the machine and root it sits under, the three stamps, and exactly one audio hash: the
  media's primary audio-stream hash (`audio_sha256`) and which kind it is (`audio_sha256_kind`), ranked as the resolver ranks
  them (the current hash, then the whole-file fallback, then the pre-2026-07-21 FLAC region hash). NULL when the media has none.
- `tag_fact_typed`: every `tag_fact` row with the `type`, `multi` and `level` that `tag_fact_name` declares for its name. A
  name kept under its own on-disk spelling (`mapped` = 0) has no declaration and stays, with those three NULL.
- `tag_presence`: which tags each copy has, for every copy, on disk or not (join `present_copy` for the ones on disk now). A
  row per copy and tag name it holds, with `value_count` and `mapped`; no row for a tag it does not have. Whether no row means
  "not there" or "not known" is the copy's `tags_read_utc`: set, the tags were read and the tag is not there; NULL, not read,
  so not known. `--tag-matrix <file.csv>` writes it for the copies on disk as a sheet, a row per file and a column per tag name.

**What a media is.** `media_type_name` lists the types a media can be: `music`, `podcast`, `audiobook`, `speech` (spoken
word that is neither of those two), `stream`, `video`, `image`, `document`, `game`, `file`. Each media has a type with where
it came from and when (`file_entity.media_type`, `media_type_source`, `media_type_utc`), and the view `entity_media_type`
gives it per media: `entity_id`, `media_type`, `source`, `updated_utc` (join `present_copy` on `entity_id` for the copies on
disk). `media_type` is NULL in the view until the media has been typed: the column itself defaulted to `music` from the first
schema on with nothing setting it, so a reader takes the view, never the column. A source of `operator` is a person's choice
and nothing else replaces it. Setting or clearing a type numbers every copy of the media (`change_seq`). This is the place
only: no scan decides a type yet, so every media is untyped until that lands.

**Edges and verdicts (schema v4, 2026-10-16).** The edge is a typed `edge` row per edge. By default it holds
the scalars the readers use — status, window, key name / scale / code / strength / agreement / votes, bpm with
beats and regularity, start / end / mean LUFS, fade, silence and its source, RMS crest and transition, the
edge's three divergences, spectral centroid and dissonance — plus the edge's whole-summary HPCP (36 × float32);
values are the fold's float32 widened to `REAL`, nothing rounded on the way in. `--edge-arrays` (config key
`edge-arrays`, off by default) also keeps the arrays — the EBU series, beats, the 10 s sub-window summaries
and the MFCC / spectral vectors — in the row's `arrays` column as the `edge-row/1` blob (`arrays_dtype`).
Capture is sticky per track: a row that holds arrays keeps getting them on every later write whatever the
flag says, and only `--edge-arrays-drop [--dry-run]` removes them (the scalar row stays). The `verdict` table
is the catalog's `truedat` block, keyed per copy (the verdict reads the copy's codec, bit depth, sample rate
and LAME tag as well as the media's description), computed by the same function the catalog writer uses from
the rows as stored; the build's two algorithm tags are kept in `store_meta`, and when either differs at open
every row is re-derived, no audio read. A v3 store migrates on open: each packed `edge.row` becomes a typed
row with its blob kept as the arrays (a v3 store captured them), and the verdicts are derived.

**Precision and types (schema v3, 2026-10-15).** Every numeric field has one declared precision
(`FieldPrecision`: the decimal places the catalog writer renders), and the store holds it exactly at
that precision: a fixed-decimal scalar as a scaled `INTEGER` (`round(value × 10^dp)`, read back as the
double `Math.Round(value, dp)` produced), a fixed-decimal vector as an int32 `×10^dp` blob, and
`bpmHistogram` — about 94 % zeros — as a self-describing sparse blob (length, count, then bin + value per
non-zero). Integers stay integers. Nothing is rounded a second time: the former six-significant-figure
rule is gone, and `--store-export` writes the same bytes the scan writer would, so
`--store-roundtrip` is a byte comparison of the same writer on both sides. Two fields are held finer
than the writer renders them, because a scan sets them from an unrounded source: `analysisDuration`
(six places in the store, one in the catalog) and `smfmBpm` (six and three). A v2 store migrates on
first open by a v3 build — backup first (`truedat.db.bak.v2.<stamp>`, via `VACUUM INTO`, after a
free-space check), every value preserved exactly; a v2 value the typed column could not hold exactly
makes the migration refuse and roll back, naming the column, rather than round it.

**Backups of the store.** Every copy the store makes of itself before a change — a migration's
`truedat.db.bak.v<N>.<stamp>`, an open-time repair's `.bak.roots.<stamp>`, a remap's `.bak.remap.<stamp>`,
a restore's `truedat.db.bak.<ts>.db` — is written beside the store. `--keep-backups` rotation counts them
there, and in the folder 0.5.5.4-EV6.2 used until the next scan moves them back.

**Run history (`--keep-runs`).** Every analysis, edge fold and cache-hit write is a row in `run`, and each full scan
pass adds one per track for each producer, so the history grows with every pass. At the end of a library or `--folder`
scan the summary prints its size: `[run history: <runs>, <MB> (<bytes> a run); this scan added <n> (about <MB>)]`.
The bytes come from SQLite's page accounting (`dbstat`); a Windows build of SQLite without it gets the counts and is
told the bytes were not measured. `--store-info` prints the same, and how many runs a stored row still names, and
`store-info.json` carries them under `runHistory`. `--keep-runs N` (config key `keep-runs`, default 0 = keep all) keeps,
per copy and producer, the newest N runs and removes the older ones before the store is compacted, so the same scan gives
the space back. It never removes a failed run (a failure is what stops a re-attempt), a run with no copy (an imported
ledger), or a run any stored row names — the description, a copy, edge rows, values, a length, a conflict or the
tags-read stamp. The removal is one transaction, checked before it commits: if any stored row would be left naming a
run that is gone, nothing is removed.

## Verbs

| Verb | Does |
|---|---|
| `--store-import` with `--moods <catalog>` | loads the catalog and its ledgers (the errors, skipped and verify lists and receipts beside the catalog — or, before the next scan has moved them back, in the folder 0.5.5.4-EV6.2 used — and the review ledger), idempotently, in batches; `--library-root <path>`, `--root-role primary|mirror|endpoint`, `--machine-adopt` |
| a scan, with a store in force | commits every entry it touched — analysed ones as producer `essentia@<build>` with one run row each, cache hits as copy facts — at each checkpoint and at the end, then publishes the catalog, sidecar and companion from the store; failures become failed runs. A stop (second Ctrl+C, console closed, logoff, shutdown) commits and publishes what has completed before the process ends |
| `--store-export <out.json>` (`--export-root <root>`) | a catalog from the store through the unchanged writer — the same bytes a scan would write; `key-moves.json` beside it when a content hash was superseded |
| `--store-roundtrip <catalog>` | per-entry byte equality of store against catalog, both through the catalog writer; exit 1 on any difference; `--audit` prints where the first difference is |
| `--store-info` | bytes per track, analysis speed, failure rate by component, coverage by wave, shared content, key moves, conflicts by kind and edges coverage — plus the **state**: the store's generation, the generation the published catalog carries, whether the files are behind it and why, how many descriptions hold the opt-in edge arrays, and the one command that closes the gap; `store-info.json` beside the store carries the same under `state` |
| `--snapshot [path]` with a store | the catalog, the manifest, the exclusion file **and the store** in one restorable ZIP — the store as a `VACUUM INTO` copy, so it is consistent even while a scan reads it |
| `--restore <archive>` with a store | restores the **store** from a snapshot that carries one, then republishes the catalog, sidecar and companion from it at a new generation; an archive without a store still refuses |
| `--merge-moods` with a store | merges catalogs **and other stores**: another store's live entries, read across every root, carry its descriptions, copy facts and the fields the catalog writer cuts — not its edge rows, identity aliases or run history. The merged result is written into the store exactly and the files republished from it |
| `--store-vacuum [--page-size N]` | repacks the file (16 KB pages by default) |
| `--stats --store`, `--duplicates --store` | the existing reports answering from the store instead of the catalog |

## Edges — the splicing layer (`--edges`, `--refresh`, `--edges-export`)

The hub splices tracks on their edges, so the store holds a compact *edge row* per media: the first
and last 30 s folded from a binary frames file the `output-x64.5` extractor writes beside its main
output (`--frames-bin`, a curated descriptor list; the file is deleted after the fold). Per edge: the
EBU momentary and short-term loudness series at 10 per second (int16 centi-dB), the beats inside the
window, tempo from their intervals, a key vote per edge and per 10 s sub-window (the extractor's own
Key algorithm over the window's chroma), MFCC and spectral means and spreads (the averages of a window are over
the frames that have sound in them), fade and silence, and
from a short ffmpeg PCM pass the RMS crest and the transition into silence. The fold computes all of
it; the store keeps the typed default row (scalars + HPCP; measured about 1.6 KB per track in a vacuumed
store) and, only with `--edge-arrays`, the arrays as well (`edge-row/1`, documented in
`Truedat/Edges/EdgeStore.cs`; about 11.5 KB per track with the scalar row), with an `edges` run row
carrying the fold and PCM time. Producer version `edges@v3;e30;p10` carries the
algorithm generation and the settings; a fold-rule change is a new version and old rows stay
attributable. Rows under an older version (`v2`: the edge key estimated without the extractor's
preprocessing) are not served: they count as lacking, `--refresh` re-folds them from the audio, and
the companion carries only current-version tracks until then (`--store-info` and `--stats` show the
count).

- `--edges` on any scan with `--store`: fold every analysed track. Refuses plainly without `--store`,
  on an extractor older than `.5`, and in `--analyze-file` / `--file-list` without `--moods`.
- `--refresh` with the store and edges on: a track the store lists as lacking edge rows at the current
  version is stale to the scan's cache gate, so the scan re-analyses it with its own workers, progress and
  ETA, and the store hand-off writes the edges. The store saves at the scan's five-minute checkpoint and at
  the end. A failed fold is not retried until `--retry-errors`. `--budget 90s|30m|2h|1h30m` stops the
  library scan cleanly (save and exit) once that long has passed; run it again to continue.
- `mbxedges.v1.json` beside `mbxmoods.json`: the hub-facing companion, keyed by `audioStreamSha256`,
  scalars only (status, window, key, bpm, loudness, texture, divergences, rms), about 1.8 KB per track,
  compact. `texture` is written only for a track whose arrays were captured; a default-row track writes
  `texture: null`, which the v1 reader accepts. Rewritten after any `--edges` scan that added rows, and on demand by
  `--edges-export [path]`. Media without a sha are counted and omitted. Absent means not yet.

## Snapshot, transfer, restore

The catalog is derived; the store is the authority. So archiving the catalog and archiving the store
are different acts, and only the second one is a backup of the thing the files come from.

**Carrying a library to another computer.** A store records the computer it calls home. Opened on another one,
reading works as it is. The first scan there makes the store that computer's, for good: the store's recorded
computer and the library's own folders change to it, where it was first made is kept, and one line says so. If
the music sits at a different path on the new computer, run `truedat --fixup --remap "<old>\=<new>\" mbxmoods.json`
first; before any scan that command stops and asks for `--machine-adopt`, which does the same thing as the scan
would. Either way it is asked once at most. A mirror or endpoint folder stays with the computer that registered it.

- **Never copy a live store as a file.** Under WAL the committed state lives across `truedat.db`,
  `truedat.db-wal` and `truedat.db-shm`; copying the first alone captures a torn read of whatever was
  in flight. Every copy truedat makes — the snapshot member, the pre-restore backup, the pre-migration
  backup — goes through SQLite's `VACUUM INTO`, which runs against a read snapshot and writes one
  consistent, already-compacted database. Use the same thing by hand:
  `sqlite3 -readonly truedat.db "VACUUM INTO 'truedat-copy.db';"`.
- **`--snapshot` with a store in force** puts that copy into the archive as `truedat.db` and records
  its schema, generation, live-location count and SHA-256 in `manifest.json` — so a transfer between
  machines is verifiable by hash the way the catalog already was. A store that cannot be copied
  consistently fails the whole snapshot rather than quietly producing a catalog-only archive under a
  store snapshot's name.
- **`--restore <archive>` with a store in force** restores the store when the archive carries one. It
  refuses *before* replacing anything if the extracted store does not open, fails
  `PRAGMA quick_check`, or comes from a newer schema than this build reads. The store being replaced
  is itself snapshotted first (`truedat.db.bak.<ts>.db`, rotated by `--keep-backups`; see *Backups of the store*), so undoing a
  restore is the same command. The replaced store's stale WAL pair is removed with it.
- **The generation advances on a restore.** A restore is a consumer-visible mutation even when the
  restored bytes are older than what the hub cached, so the catalog, sidecar and companion are
  republished from the restored store at a new generation through the one publication path — never
  installed from the archive.
- **An archive with no store cannot restore one.** That case still refuses, and names the archive that
  would have worked. To put a catalog's entries into a store, `--store-import` seeds or extends it;
  that is not a restore and it never removes store entries the catalog lacks.
- **Merging across machines** works on stores as well as catalogs: another store can be a
  `--merge-source`. Its live entries are read across *every* root — a store minted on another machine
  names its own, and reading only the primary root would drop exactly that machine's share — and
  rendered through the same catalog writer, so a store source and a catalog source merge identically;
  the fields the writer cuts come across from the store itself. What does not come across: the source
  store's edge rows, identity aliases, conflicts and run history — a store source carries descriptions
  and copy facts. The later source wins a path, and what it wins with is what it **carries**: a field
  the winning entry does not carry — absent, or JSON `null`, the same thing — never clears a stored
  value (a supplied zero or empty string is a value and lands); the fields the catalog writer cuts
  follow the winner by content identity (same `audioStreamSha256` and hash kind) and never cross
  identities; a merge that fails partway supplies nothing; a copy merged in from another library has
  no `trackId` (the ids are library-local), while an existing copy keeps its own. `--chunk` shards run without a store (a store-backed shard is refused), so a shard
  merge is a merge of catalogs.

## Looking inside

Any SQLite client of version 3.40 or newer opens the file. The store runs in WAL mode, so a read-only
browser can look while truedat runs (do not write to it from another tool while a scan is
running; truedat is the single writer by design).

- **DB Browser for SQLite** (sqlitebrowser.org): free, open source, Windows installer; open the file
  read-only, browse tables, run the queries below.
- **`sqlite3.exe`** (sqlite.org, the official shell): `sqlite3 -readonly truedat.db`.

Some questions and their queries:

```sql
-- descriptions, copies, media with several copies
SELECT (SELECT count(*) FROM track_content), (SELECT count(*) FROM track_copy),
       (SELECT count(*) FROM (SELECT entity_id FROM track_location GROUP BY entity_id HAVING count(*) > 1));

-- what ran, by producer and outcome
SELECT producer_key, producer_version, outcome, count(*) FROM run GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;

-- edges coverage by version (the current version is what --store-info prints)
SELECT producer_version, txt, count(*) FROM value
 WHERE producer_key = 'edges' AND field = 'edges.status' AND segment_id = 0 GROUP BY 1, 2;

-- review records imported from the scan ledgers, by state
SELECT state, count(*) FROM work_item GROUP BY state;

-- a track's edge windows
SELECT kind, status, start_ms, end_ms, key_code, bpm, mean_lufs, arrays IS NOT NULL AS has_arrays FROM edge
 WHERE content_hash = '<audioStreamSha256>' ORDER BY kind;

-- open conflicts by kind
SELECT kind, count(*) FROM conflict WHERE state = 'open' GROUP BY kind;
```

A large reference database (MusicBrainz, Discogs) is best kept in its own file and attached read-only rather than copied in:
the store stays the size of the library. Join on exact ids, which both sides index. Whatever loads the reference file should
run `ANALYZE` on it once, before it is attached: both files are open read-only below, and `ANALYZE` is a write (truedat keeps
the store's own statistics current as it closes):

```sql
ATTACH 'musicbrainz.db' AS mb;   -- under sqlite3 -readonly, both files open read-only
SELECT p.display_path, r.name FROM tag_fact f
  JOIN present_copy p ON p.location_id = f.location_id
  JOIN mb.entity r ON r.mbid = f.value AND r.kind = 'recording'
 WHERE f.name = 'musicbrainz_recordingid';
```

The edge rows' scalars are plain columns of `edge`; the opt-in arrays' binary layout is `edge-row/1`
(`arrays_dtype`), and `--edges-export` renders the scalars.

## What stays frozen

`mbxmoods.json` and `.mbxs` bytes, every existing flag and exit code, `apply-result.json`,
`preview.json`, `ruleId`. The store is additive: a box without `--store` runs exactly as before.
