# The truedat store (preview, schema 9)

`truedat.db` is a SQLite database that holds everything `mbxmoods.json` holds and more: one audio description per recording,
one row of file facts per copy, every run and failure, and the edges. It uses the SQLite that ships with Windows
(`winsqlite3.dll`, 3.40 or newer), so there is nothing to install.

**With a store in use, the store is the authority.** Every scan and every command that changes the catalog writes the store,
then publishes `mbxmoods.json`, the `.mbxs` sidecar and `mbxedges.v1.json` from it. Without one, nothing about a scan changes.

- [Turning it on](#turning-it-on) · [Where it lives](#where-it-lives) · [What is in it](#what-is-in-it) · [Reading it](#reading-it)
- [Optional captures](#optional-captures) · [Edges](#edges) · [Upkeep](#upkeep) · [Commands](#commands)
- [Backup, restore, merge, move](#backup-restore-merge-move) · [Queries](#queries) · [Schema history](#schema-history)

## Turning it on

The store is off by default. A scan makes one when asked: `--store`, `--store-dir`, or `truedat --config store true`. Edges
come with it. A store already at the default location is used without asking.

- A library that already has a catalog is loaded into the new store first. No audio is read and nothing is analyzed again;
  those tracks get edges only from `truedat --refresh`.
- Only a scan makes a store. A command that reads never does, nor does `--file-list` / `--analyze-file` without `--moods`.
- A `--chunk M/N` scan keeps its own store, named for the machine: `truedat.<machine>.db`, with `mbxedges.v1.<machine>.json` and
  `store-result.<machine>.json` beside it.
- `--no-store` and `--no-edges` turn it off for one run.
- If SQLite is missing or the first load fails, the scan runs without a store and says so.

**Store only.** `truedat --config publish false` (or `--no-publish` for one run) writes no catalog, sidecar or edges file. Ones
already there are kept once in `mbxmoods.json.retired.<time>.zip` and removed. `--publish` turns publishing back on for one
run. Use this only with a reader that opens the store. The commands that read a library then take its tracks from the store, and
so does a dry run; `--snapshot` puts a catalog written from the store in the archive. `--compact` and `--prettify` work on a
catalog file and need one.

**One file, without publishing.** `--analyze-file <file> --moods <catalog> --store --defer-publish` saves one file to the store
and leaves the published files as they are. It looks up only that track, so it takes the same time in a library of any size.
The next run without the flag publishes. A catalog that was never published from this store is published anyway, and the run
says so.

## Where it lives

- Beside the catalog: `<library>\truedat.db`.
- When the library has a data folder that is ready: `truedat\truedat.db` in it. With MusicBee's storage folder on a network
  drive it is on this computer, in `%LOCALAPPDATA%\truedat\<library-id>\`. The id is the one in the folder's `library.json`, so
  it stays the same when a drive letter changes. `--store` with the old store's path opens this one.
- When the catalog folder is a network share: `%LOCALAPPDATA%\truedat\<library-id>\truedat.db` on this computer.
- `--store-dir <dir>` (also a config key) moves that second layout elsewhere. `--store <file.db>` names a store anywhere. A
  store on a network path has to be named this way, and is opened with exclusive locking.

Beside the store sit `store-result.json` (what the last run did), `store-import-result.json` and `store-info.json`. Edge data
in progress is kept in the stage folder (`--stage-dir`), not here.

**`store-result.json`** is written by every scan. With no store it sits where the store would be, and `store` and `export` are
null. A count not known yet is null, never 0.

| Block | Holds |
|---|---|
| `analysis` | `tracks`: the library's analyzed tracks. `behindThisBuild`: how many `--refresh-chroma` would analyze again with this extractor |
| `list` (a `--file-list` run, verb `scan-list`) | `path`, `listed`, then `analyzed`, `current`, `excluded`, `skipped`, `failed`, `notFound` and `notExamined`, which add up to `listed`. `outcomes` names the failed, missing and skipped paths with their reasons, up to 1,000; `outcomesOmitted` counts the rest |
| `folder` (a `--folder` run, verb `scan`) | `roots`, `found`, then the same seven counts, which add up to `found`; `found` and `notExamined` stay null when the walk did not finish. `outcomes` names failed, missing, skipped and excluded paths, failed and missing first, up to 1,000. `neverScanned` names what the walk passed over (`path`, `kind` `folder` or `file`, `reason`: hidden, system, a macOS resource file, or a folder that could not be read), up to 1,000, with `neverScannedOmitted`; `otherFiles` counts every other file by lower-case extension. Neither is part of `found` |

## What is in it

A recording is one **media** (`file_entity`). Each file that holds it is a **copy** (`track_location`). What is true of the audio
is stored once per media; what is true of the file is stored per copy.

| Table | One row per | Holds |
|---|---|---|
| `file_entity` | media | the id that survives a retag, a move and a re-encode; what kind of media it is |
| `identity_facet` | media, kind, value | content hashes and paths that identify it |
| `library_root`, `machine` | folder on a computer | which computer reads which folder; role `primary`, `mirror` or `endpoint` |
| `track_location` | copy | its path, the catalog's `lastModified`, and whether it is present, missing or retired |
| `track_content` | media | every analyzed value, `bitUsage`, the HF signals |
| `track_copy` | copy | title, artist, album and genre, `fingerprint.v1`, `fileMd5`, SMFM values, `analysisDuration`, when its tags were read, its change number |
| `track_duration` | copy, source | its length by source (see `duration`) |
| `verdict` | copy | the catalog's `truedat` block: hi-res, lossy-transcode and speech verdicts |
| `edge` | audio, head or tail | the edge values (see [Edges](#edges)) |
| `value`, `segment` | audio, field | edge values for the whole track, and the Chromaprint fingerprint |
| `run`, `producer` | attempt | what ran, its version, outcome, time, failed parts and reason |
| `conflict`, `check_result` | event | values that disagreed between runs (`value-drift`), hash collisions, verify results |
| `work_item` | media, producer | review records loaded from the scan's lists |
| `tag_str`, `tag_copy`, `tag_fact_c`, `tag_item_c`, `tag_found_c` | string / copy / row | the tag capture. Read it through its views |
| `tag_fact_name` | tag name | its type, whether a file can hold several, and whether it describes the track or the album |
| `smfm_copy`, `smfm_block` | copy / block | the Sony SMFM payload. Read it through `smfm` |
| `media_type_name` | type | `music`, `podcast`, `audiobook`, `speech`, `stream`, `video`, `image`, `document`, `game`, `file` |
| `store_meta`, `schema_version` | key / version | the generation, the change counter and epoch, the home computer; which schema updates were applied |
| `artifact` | | not used |

## Reading it

**Start with the views.** They do the joins and scaling for you, and they keep their names and columns when the tables change.

| View | One row per | Gives |
|---|---|---|
| `present_copy` | copy on disk | path, media, folder and computer, one audio hash (`audio_sha256`) and its kind, tags-read stamps, `change_seq` |
| `analysis` | copy on disk | `tempo`, `tempoAgreement`, `tempoHalf`, `tempoHalfStrength`, `tempoDouble`, `tempoDoubleStrength`, `bpm`, `key`, `mode`, `loudness`, `danceability`, `chromaFold`, `notMeasured`, as plain numbers |
| `duration` | copy, source | length in ms from `container` (the file's header), `library` (the iTunes XML) and `decoded` (the audio the extractor decoded) |
| `entity_media_type` | media | what kind of media it is, who said so and when |
| `tag_fact`, `tag_fact_typed` | tag value | what the file's tags declare; `_typed` adds `type`, `multi` and `level` |
| `tag_item` | tag item | every item in the file's tags, without its value |
| `tag_found` | finding | what was found in comments and lyrics |
| `tag_presence` | copy, tag name | which tags each copy has, and how many values (`value_count`) |
| `smfm` | copy, block | the SMFM payload, block by block |

**Missing means not known.** A NULL, or a row that isn't there, never means zero.
- `duration`: the sources can differ. The store keeps each one and does not choose.
- `entity_media_type`: no scan decides a type yet, so `media_type` is NULL. Read the view, not `file_entity.media_type`, which
  says `music` for everything. A type set by a person (source `operator`) is only changed by a person.
- `present_copy.audio_sha256`: the current kind of hash when there is one, then the whole-file hash, then the older FLAC hash.

**Numbers in the tables are scaled integers**: the value times 10 to its number of decimal places, so nothing is rounded a
second time. Vectors are int32 blobs scaled the same way, and `bpmHistogram` is a sparse blob. The places per field are in
`Truedat/FieldPrecision.cs`. `--store-export` writes the same bytes a scan would. Two fields are finer here than in the
catalog: `analysisDuration` (6 places) and `smfmBpm` (6).

**Tempo.** `bpm` comes from the beat tracker. `tempo` comes from the TempoCNN network (extractor `output-x64.9` and later), and
`tempoAgreement` is the share of its patches that voted for it. `tempoHalf` and `tempoDouble` are the strongest tempo within 4%
of half and double, each with a strength relative to `tempo`, which can pass 1. They are evidence, not a decision. NULL: an
older extractor, under about 12 seconds of audio, no signal, or outside the network's 30 to 285 BPM.

**`chromaFold`: the rules a track's values were made under.** `--refresh-chroma` analyzes again the tracks below what your
extractor can give. A plain scan leaves them alone.

| Value | Since then |
|---|---|
| NULL | before the marker |
| 2 | chroma grouped on the note |
| 3 | beat energy and the energy fields keep all their places |
| 4 | `.asf`, AIFF and WavPack get a codec name; older entries are relabeled without a new analysis |
| 5 | `tempo` (extractor `output-x64.9`) |
| 6 | averages leave out silence, low bass counts in full in the loudness, `tempo` from the summed output (introduced in `output-x64.10`, unchanged in `output-x64.11`) |

**`notMeasured`: fields holding a stand-in.** Eleven fields always have a value. When the extractor gives none, they get a
placeholder: `bpm` 0, `loudness` -20, `spectralCentroid` 2000, `spectralFlux` 0.1, `danceability` 0.5, and 0 for `onsetRate`,
`zeroCrossingRate`, `spectralRms`, `dissonance`, `pitchSalience` and `chordsChangesRate`. This column lists which ones, comma
separated. Empty means all were measured. NULL means unknown. It is in the store only.

**Following changes.** Each copy has a `change_seq`, the number of its last change: its tags, lengths, facts, location, its
media's description, or its leaving the disk.
- Keep the pair (`change_epoch`, highest `change_seq` seen). Both counters are in `store_meta`.
- Ask `WHERE change_seq > N ORDER BY change_seq, location_id`. Several copies can share a number, so finish a number before
  moving on from it.
- A different epoch means the store was restored: read everything again.
- It does not report every removal. Compare the full `present_copy` list now and then.
- `generation` is a different counter: it moves when the published catalog would change.

## Optional captures

Each is off until you ask, and each has a config key. None of these rows are in `mbxmoods.json`.

A scan keeps up what the store already holds. Once a store has tag readings or fingerprints, every later scan of that library
reads tags or computes fingerprints for new and changed files, with no flag. Edges work the same way. The off flag in the
table skips one run and removes nothing.

To turn one off for longer, set its config key to false: `truedat --config tag-capture false`, `chromaprint false` or
`edges false`. What the store holds stays; scans and backfills leave that capture alone. The config file belongs to the
install, so this covers every library that install scans. A flag typed on the command line still turns the capture on for
that run. Set the key back to true and the next scan reads the tags it missed, `--verify --backfill` computes the missing
fingerprints, and `--refresh` adds the missing edges. To remove what a capture wrote, use `--purge`.

SMFM works the same way, with two differences. A library with no store counts too: a scan reads SMFM when its catalog
already holds SMFM values. And `--no-smfm` is an override: on the command line it skips one run, and as the config key
`no-smfm` it keeps SMFM out of every scan, whatever the library holds.

The edge arrays are different: they are kept only by a scan with `--edge-arrays` typed. There is no config key for them.

`truedat --paths` lists, for one library, what its store holds, what the next scan will keep up, and what this computer can
do. `truedat --paths --json` gives the same under `features`.

| Option | Keeps | Off for one run |
|---|---|---|
| `--tag-capture` | what each file's tags hold | `--no-tag-capture` |
| `--chromaprint` | a Chromaprint fingerprint (requires [fpcalc.exe](README.md#fpcalc)) | `--no-chromaprint` |
| `--smfm` | the whole Sony SMFM payload (the decoded values go in `mbxmoods.json`) | `--no-smfm` |
| `--edge-arrays` | the edges' series and vectors | `--no-edge-arrays` |

To fill them for files already analyzed: `--verify --backfill`, with the option on or with a store that already holds some, or
`--refresh-smfm` for SMFM. Edge arrays
come only from an analysis.

### What each one costs, and removing it

`truedat --store-info` lists what every feature in the store is costing, biggest first, with the switch or verb beside each
line that has one — the answer to why the file is the size it is. The figures are estimates from each feature's rows; the
closing line is everything they do not name, mostly indexes.

`--purge <capture> [--dry-run]` removes what a capture already wrote: `chromaprint`, `tags`, `edges`, `edge-arrays`, `smfm`.
The capture's own bookkeeping goes with it — its runs and its producer row — and for the tag capture the read stamps are
cleared too, so turning the capture back on reads the tags again. A real purge copies the store beside itself first
(`truedat.db.bak.purge-<capture>.<stamp>`) and compacts afterwards, so it needs about twice the store's size free and gives
the space back. `--dry-run` reads the store, says what it would remove
and changes nothing; a store from an earlier schema has to be updated before it can be counted, and it says so. Copies that lose
tags or SMFM blocks get a new `change_seq`. The analysis, the per-file bookkeeping and the run
history are not captures and no spelling of the verb reaches them; the run history is capped with `--keep-runs` instead.
Purging the edges removes what the hub serves, and only a full re-analysis puts them back. When the install's config will have
later scans write the capture again (edges unless the config says `edges false`; each other capture when its key is true:
`chromaprint`, `tag-capture`), the purge says so and gives the `truedat --config <key> false` that
keeps it off. `--purge smfm` removes the SMFM blocks and leaves each track's SMFM values in the catalog, and a library that
holds those values is read for SMFM again, so the purge gives `truedat --config no-smfm true` instead (and
`truedat --config refresh-smfm false` when the config has `refresh-smfm true`, which a scan refuses beside it).

### Tags

A copy's set is replaced whole each time its tags are read. `track_copy.tags_read_utc` says when: NULL means not read, so a
missing tag is not known; a time means a tag with no row is not in the file. If a file changes while the capture is off, the
stamp goes back to NULL, and the next library scan with it on reads the file again.

**`tag_fact`: what the tags declare.** One row per value, as written, unchecked. `source` is where it came from, such as
`ID3v2.3 TXXX:Acoustid Fingerprint`.
- `mapped` 1: a known tag, under one name whatever the file type: `title`, `artist`, `album`, `language`, `isrc`, `barcode`,
  `catalognumber`, `encodersettings`, `musicbrainz_recordingid`, `musicbrainz_albumid`, `acoustid_fingerprint` and others.
  The names and spellings are MusicBrainz Picard's.
- `mapped` 0: any other item, under its own name on disk, such as `TXXX:LOVE RATING`. Values over 1,024 characters are left out.
- `3/12` stays one value, under the first fact's name (`tracknumber`). A frame with several strings gives a row each. An empty
  item is a row with an empty value.
- A rating frame (`POPM:<who>`) reads as `rating N, play count N`.
- Comments, lyrics and pictures are not here; see the next two.
- `acoustid_fingerprint` is what a tagger wrote. The fingerprint truedat computes is in `value`.

**`tag_item`: the inventory.** One row per item, without its value: `block` (`ID3v2.3`, `ID3v2.4`, `ID3v1`, `Vorbis comment`,
`FLAC picture block`, `MP4`, `ASF`, `APE`), `id`, `detail`, `kind` (`text`, `lyrics`, `picture`, `binary`), `encoding`, `bytes`,
and `non_ascii` (1 for single-byte text with a character above 0x7F). A picture adds `mime`, `picture_type`, `width`, `height`
and `content_sha256`, so the same cover on every track has the same hash.

**`tag_found`: comments and lyrics.** Their text is not kept, only what was found in it.

| `source` | Finds |
|---|---|
| `comment` | `url`, `youtube_id`, `amazon_song_id`, `asin`, `ripped_by`, `encoded_by`, `uploaded_by`, `store_named` |
| `lyrics` | `language`, `lines`, `chars`, `timed_lines`, `sha256` |
| `lyrics-file` | the same counts plus `bytes`, for a `.lrc` with the audio file's name. Over 1 MB gives `bytes` alone. `--lyrics-files lrc,txt` adds extensions |

### When a build reads tags better

A release can change what a tag means — a name with a slash in it, an old ID3v1 block, a WAV's own field names. A store already
built keeps what it was told the first time: tags are read for a file the store has no reading for, or whose file has changed, so an
ordinary scan does not read them again.

To read every file's tags again, without analyzing any audio:

```
truedat --verify --backfill --backfill-level identity --tag-capture
```

The walk reads each file in full to check its audio hash, then opens its tags. Nothing is decoded or analyzed. On a library already
analyzed it writes the new reading and says `Tags: what N file(s) declare was updated in the store`. It is the link to the files
that costs, not the CPU. Once the store holds tag readings the flag is not needed: every `--verify --backfill` that runs the
`identity` tier reads the tags again. `--no-tag-capture` skips them for one run.

What a store cannot tell you today is which build read a copy's tags: `track_copy.tags_read_utc` says when, and
`tags_read_run_id` names the run — and so, through `run.tool_version`, the build — only for a read a scan did. A backfill
deliberately records no run, so for those copies the build is not known.

### Chromaprint

Kept in `value` under producer `fpcalc`, one row per audio, field `chromaprint.fingerprint`: the fingerprint is `vec`, the file's
length in seconds is `num`. An AcoustID lookup wants text: URL-safe base64 of `vec`, without `=` at the end. Stores written before
0.5.5.5-EV1 hold that text in `txt` and the length in a second row, `chromaprint.durationSec`, until the next library scan. If `txt`
is not NULL, use it as it is.
It covers the first 120 seconds (`fpcalc -length 120`, the call MusicBrainz Picard makes). `producer_version` gives the tool's
version and that length. `--verify --backfill --backfill-level fingerprint` computes missing ones even with the option off, and a plain
`--verify --backfill` computes them when the store already holds fingerprints. A file under 5 seconds has none, and neither has one
with bad data in the part the fingerprint covers.

### SMFM

`smfm` gives every block in file order: its `tag`, the 12 bytes after it (`head`), `bytes` and `data`. Joined in order they are
the payload, byte for byte.

## Edges

An edge is the first or last 30 seconds of a track, for choosing and timing transitions. The `edge` table has one `head` and one
`tail` row per audio:

- status and window
- key: name, scale, Camelot code, strength, and how many of the three key profiles agree
- tempo from the beats in the window, with their count and regularity
- loudness at the start, end and on average, fade, silence, and (with ffmpeg) RMS crest and the transition into silence
- spectral centroid, dissonance, and the 36-value HPCP
- how far the edge is from the whole track in loudness, texture and harmony

Averages leave out silence. `--edge-arrays` also keeps the loudness series, beats, 10-second parts, and the MFCC and spectral
vectors, in `arrays` (format `edge-row/1`, in `Truedat/Edges/EdgeStore.cs`). A track that has arrays keeps getting them;
`--purge edge-arrays [--dry-run]` removes them.

- **Making them.** Edges can only be made while the extractor reads the audio, so a track served from the catalog gets none.
  `truedat --refresh` analyzes again the tracks without current edges. `--budget 2h` stops a library scan cleanly after that
  long; run it again to continue.
- **Needs** extractor `output-x64.5` or later, and `--moods` with `--file-list` or `--analyze-file`.
- **One version per track.** `producer_version` (`edges@v3;e30;p10`) names the method and settings. New rows replace older ones.
- **A failed edge** is tried again only with `--retry-errors`.

**`mbxedges.v1.json`** carries the same values without the arrays, keyed by `audioStreamSha256`. It is rewritten after a scan that
added edges. A track that isn't in it has no edges yet. `texture` is null unless the track's arrays were kept.

## Upkeep

**Schema updates.** A store from an older build is updated the first time a newer one opens it for writing. A copy is made first.
An older build refuses a newer store. If a store has the current schema number but lacks something added since, it is completed
on open, and the scans after that analyze its older tracks again until none is left.

**Backup copies** are written beside the store:

| Name | Made before |
|---|---|
| `truedat.db.bak.v<N>.<time>` | a schema update from version N |
| `truedat.db.bak.remap.<time>` | `--fixup --remap` |
| `truedat.db.bak.roots.<time>` | merging duplicate library folders |
| `truedat.db.bak.<time>.db` | a restore, or `--adopt-store` |

They are full copies, and `--keep-backups` (default 1) keeps the newest N: the copy just made rotates the older ones out, and every scan rotates what earlier runs left.

**Run history.** Every full scan adds to `run`, and the scan summary prints its size. `--keep-runs N` (config `keep-runs`,
default 0 = all) keeps the newest N per copy and producer. A failed run, and any run a stored row still names, always stay.

**Compaction** happens by itself at the end of a library or `--folder` scan. `--store-vacuum [--page-size N]` does it by hand.

**One writer.** Only one truedat writes to a library at a time; a second one stops with exit code 5. Reading is fine while a scan
runs. Don't write to the store with another tool.

## Commands

| Command | Does |
|---|---|
| `--store-import --moods <catalog>` | loads a catalog and the lists beside it. Safe to repeat. `--library-root <path>`, `--root-role primary\|mirror\|endpoint` |
| `--store-info` | state and coverage: generation, whether the published files are behind and why, what to run next. Also writes `store-info.json` |
| `--browse` | a read-only prompt for looking through it, file by file |
| `--store-summary`, `--store-summary-min` | a short block about keys, edges and feature ranges that is safe to post |
| `--stats --store`, `--duplicates --store` | those reports, answered from the store |
| `--tag-matrix <file.csv>` | which tags each file has: a row per file, a column per tag |
| `--store-roundtrip <catalog>` | checks the store holds the catalog, entry by entry; exit 8 on a difference, `--audit` shows where |
| `--store-export <out.json>` | writes a catalog somewhere else; `--export-root <root>` when there are several. Not needed day to day: every scan publishes. Adds `key-moves.json` when a track's hash was replaced |
| `--edges-export [path]` | writes `mbxedges.v1.json` |
| `--store-vacuum`, `--purge` | see above |

`--store-info`, `--stats --store`, `--duplicates --store` and `--store-roundtrip` only read the store: its bytes stay the same.
A store from another schema is refused with exit 2 and one sentence; a scan updates it, with a backup first. `--stats` and
`--duplicates` read the catalog in that case, and say so.

## Backup, restore, merge, move

**Never copy a live `truedat.db` by hand.** Its current state is spread over `truedat.db`, `-wal` and `-shm`. Use `--snapshot`, or
`sqlite3 -readonly truedat.db "VACUUM INTO 'truedat-copy.db';"`.

- **`--snapshot [path]`** makes one ZIP with the catalog, the exclusion file, a manifest and a consistent copy of the store, with its
  schema, generation and SHA-256. If the store can't be copied, the snapshot fails.
- **`--restore <archive>`** with a store restores the store, then publishes the catalog, sidecar and edges file from it under a new
  generation. It changes nothing if the copy won't open, fails `PRAGMA quick_check` or comes from a newer schema. The store it
  replaces is kept as a backup copy. A store that is damaged and cannot be copied is moved aside as
  `truedat.db.damaged.<time>.db`, with its `-wal` and `-shm`, and the restore goes on; that file is not counted as a backup. A
  store held by another program, or a full disk, still stops the restore. An archive without a store is refused; to load a
  catalog, use `--store-import`. `--restore <a store file>` only reads that file.
- **`--merge-moods`** takes catalogs and other stores as `--merge-source`. Sources that have the same recording at a path (the
  same audio hash) are joined value by value, in the order given, on top of what the store already holds. A later source wins
  only with what it carries: a missing or null field never clears a value, and neither does a field another store holds nothing
  in. A zero or an empty text that a source writes out is a value and replaces what was there. When the audio hashes differ, or
  one of the two entries has none, the later source's entry replaces the earlier source's whole. A path written in other capitals
  or with forward slashes is the same path. A source that brings chroma or beat loudness values without a `chromaFold` leaves
  the track with none, never with the one an earlier source gave for its own values. From another store come descriptions, file facts and edges, not
  its conflicts or run history. Edges are matched by audio hash; a row this store already holds stays as it is, and a copied row
  points at no log line. A track with no audio hash keeps its edges in its own store. To join `--chunk` stores into a new library,
  name the new store with `--store`: when it does not exist and the merge's catalog is empty, the merge makes it. A merge keeps
  only what its sources hold, so a destination that already has tracks must be one of the sources. An older store is read
  through a copy upgraded to the current schema; the source is not changed.
- **`--adopt-store <store or its folder>`** takes the finished store of another computer that scanned the same music, so this one
  need not analyze it again. `--remap "E:\music=D:\music"` names their library folder and the one here, once per library folder;
  every file moves with it, the ones never analyzed included. Their store is only read, and must not be in use by a truedat or
  hold changes in `truedat.db-wal`. It is copied and checked first: it has to open, and at least half of 200 files spread over the
  library have to be on this computer, or nothing changes. Then it replaces this library's store the way a restore does, with the
  old one kept, and the catalog files are published from it. A library with no catalog yet can be named by its XML. `--dry-run`
  does all the checks and stops there. The review list and exclusion rules here stay as they are.
- **Moving to another computer.** Copy the library and scan. The first scan there makes the store that computer's and says so once.
  If the music is at a different path, first run
  `truedat --fixup --remap "<old>=<new>" mbxmoods.json --machine-adopt`, each folder typed with no backslash at its end. Folders
  registered as `mirror` or `endpoint` stay with the computer that added them.

## Queries

Any SQLite client from 3.40 on opens the file. Open it read-only, for example in
[DB Browser for SQLite](https://sqlitebrowser.org), or with `sqlite3 -readonly truedat.db` from [sqlite.org](https://sqlite.org).

```sql
-- tempo and key of every file on disk
SELECT p.display_path, a.tempo, a.bpm, a.key, a.mode, a.loudness
  FROM present_copy p JOIN analysis a ON a.location_id = p.location_id;

-- recordings with more than one copy
SELECT entity_id, count(*) FROM present_copy GROUP BY entity_id HAVING count(*) > 1;

-- what ran, by version and outcome
SELECT producer_key, producer_version, outcome, count(*) FROM run GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;

-- how many tracks each set of rules produced
SELECT chromaFold, count(*) FROM track_content GROUP BY chromaFold;

-- one track's edges
SELECT kind, status, start_ms, end_ms, key_code, bpm, mean_lufs FROM edge
 WHERE content_hash = '<audioStreamSha256>' ORDER BY kind;

-- every file with an ISRC
SELECT p.display_path, f.value FROM tag_fact f
  JOIN present_copy p ON p.location_id = f.location_id WHERE f.name = 'isrc';

-- open conflicts by kind
SELECT kind, count(*) FROM conflict WHERE state = 'open' GROUP BY kind;
```

A lookup by tag name and value uses an index, so write the name exactly; `COLLATE NOCASE` reads every row.

Keep a large reference database, such as MusicBrainz, in its own file and attach it. Run `ANALYZE` on that file once first:

```sql
ATTACH 'musicbrainz.db' AS mb;
SELECT p.display_path, r.name FROM tag_fact f
  JOIN present_copy p ON p.location_id = f.location_id
  JOIN mb.entity r ON r.mbid = f.value AND r.kind = 'recording'
 WHERE f.name = 'musicbrainz_recordingid';
```

## Schema history

The scripts are in `Truedat/Store/Schema/` (`v1.sql` to `v9.sql`).

| Schema | Added |
|---|---|
| 9 | the SMFM blocks (`smfm_block`) in an ordinary table, about half the space; same columns, same `smfm` view |
| 8 | the tag capture keeps each repeated string once, with the old table names as views; `smfm`; `analysis` |
| 7 | lengths by source, the tag capture, `notMeasured`, the tempo columns, tags-read and change stamps, `present_copy`, `entity_media_type` |
| 6 | more places for ten fields: 6 for `beatsLoudness`, `chordsNumberRate`, `zeroCrossingRateStdev`; 9 for `hfEnergyRatio`, `spectralEnergy`, `spectralEnergyLow`, `spectralEnergyMidLow`, `spectralEnergyMidHigh`, `spectralEnergyHigh`, `spectralEnergyStdev` |
| 5 | `chromaFold` |
| 4 | the `edge` and `verdict` tables |
| 3 | numbers held as scaled integers |
| 2 | one description per recording, facts per copy |
| 1 | the first store |
