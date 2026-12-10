-- truedat store — schema v7 (2026-12-05). Forward-only; applied on top of v6 by SchemaMigrator inside one transaction,
-- after a VACUUM INTO backup of the v6 file. One added table, one added view, no data step.
--
-- A file's lengths, each with where it came from. Three sources exist today:
--
--   container   what the file's own header states, as the tag library reads it. Already held as
--               track_copy.fingerprint_v1_durationMs (the catalog's fingerprint.v1.durationMs), so it is NOT copied here;
--               the view below lists it beside the others.
--   library     what the music library (the iTunes XML) states for the file. Written by a library scan for every file the
--               library lists; removed when the library states none.
--   decoded     how much audio the extractor decoded when it analyzed this copy. Written only by an analysis, replaced by
--               the next one, removed when the path comes to hold different audio.
--
-- A source with nothing to say has NO row: an absent row means "no length from this source", never zero. The values are
-- kept as they were read; nothing here compares them or picks one.
--
-- `source` is free text on purpose: a later source (a reference database's length, say) is a new value, not a new schema.
-- Neither the library's length nor the decoded length is in the catalog (mbxmoods.json): they exist only in a store.
--
-- IF NOT EXISTS: applying this script to a store that already has the table and the view changes nothing.

CREATE TABLE IF NOT EXISTS track_duration (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  source      TEXT NOT NULL,
  ms          INTEGER NOT NULL,
  run_id      INTEGER REFERENCES run(id),   -- the analysis that measured it (decoded); NULL for a length that was read, not measured
  updated_utc TEXT NOT NULL,
  PRIMARY KEY (location_id, source)
) WITHOUT ROWID;

CREATE VIEW IF NOT EXISTS duration AS
  SELECT location_id, 'container' AS source, fingerprint_v1_durationMs AS ms, run_id, updated_utc
    FROM track_copy WHERE fingerprint_v1_durationMs IS NOT NULL
  UNION ALL
  SELECT location_id, source, ms, run_id, updated_utc FROM track_duration;

-- What a copy's own tags declare, under one name per fact whatever the container (the names are MusicBrainz Picard's tag
-- names). Per copy: two copies of one recording can be tagged differently. A fact a file states more than once has a row
-- per value, in the order found. `source` is the block and item it was read from. The values are what the file says;
-- nothing checks them. A copy with no rows either declares none or has not had its tags read by a build that keeps them.
-- `name` is free text on purpose: reading another fact is a new value, not a new schema.
--
-- First fact kept: acoustid_fingerprint, the fingerprint a tagger wrote into the file. The fingerprint truedat computes
-- itself is elsewhere (value, producer 'fpcalc'): what is in the file and what truedat measured are two things.
CREATE TABLE IF NOT EXISTS tag_fact (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  name        TEXT NOT NULL,
  seq         INTEGER NOT NULL,
  value       TEXT NOT NULL,
  source      TEXT NOT NULL,
  mapped      INTEGER NOT NULL DEFAULT 1,   -- 1: name is one of tag_fact_name's; 0: the item's own on-disk name
  updated_utc TEXT NOT NULL,
  PRIMARY KEY (location_id, name, seq)
) WITHOUT ROWID;

-- What is declared about each name a tag fact can carry: the kind of value (text, id, code, date, int), whether a file can
-- hold several, and whether it describes the track or the album. For readers; a stored value is never changed to fit it.
CREATE TABLE IF NOT EXISTS tag_fact_name (
  name  TEXT PRIMARY KEY,
  type  TEXT NOT NULL,
  multi INTEGER NOT NULL,
  level TEXT NOT NULL
) WITHOUT ROWID;

-- The inventory of each copy's tags: one row per item on disk, in the order found. No values. block is where the item sits
-- (ID3v2.3, ID3v1, Vorbis comment, MP4, ASF, APE, FLAC picture block); kind is text, lyrics, picture or binary; encoding is
-- what the item declares; non_ascii marks single-byte text holding characters above 0x7F. The picture columns are NULL for
-- anything else; content_sha256 is the hash of the picture's data.
CREATE TABLE IF NOT EXISTS tag_item (
  location_id    INTEGER NOT NULL REFERENCES track_location(id),
  seq            INTEGER NOT NULL,
  block          TEXT NOT NULL,
  id             TEXT NOT NULL,
  detail         TEXT NOT NULL,
  kind           TEXT NOT NULL,
  encoding       TEXT,
  bytes          INTEGER NOT NULL,
  non_ascii      INTEGER NOT NULL,
  mime           TEXT,
  picture_type   TEXT,
  width          INTEGER,
  height         INTEGER,
  content_sha256 TEXT,
  PRIMARY KEY (location_id, seq)
) WITHOUT ROWID;

-- What was found in each copy's comments and lyrics. The text itself is not kept. source is where it was found: `comment`
-- (a row per thing a declared pattern finds: url, youtube_id, asin, amazon_song_id, ripped_by, encoded_by, uploaded_by,
-- store_named), `lyrics` (the lyrics in the tags: language when the frame declares one, lines, chars, timed_lines, sha256
-- of the text), or `lyrics-file` (a .lrc or .txt beside the audio file with its name: bytes, lines, chars, timed_lines,
-- sha256 of the file). origin is the tag item or the file's name. Values are text; a count is its decimal digits.
-- `name` is free text on purpose: a later pattern is a new value, not a new schema.
CREATE TABLE IF NOT EXISTS tag_found (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  seq         INTEGER NOT NULL,
  source      TEXT NOT NULL,
  name        TEXT NOT NULL,
  value       TEXT NOT NULL,
  origin      TEXT NOT NULL,
  PRIMARY KEY (location_id, seq)
) WITHOUT ROWID;

-- Which always-present fields of the description hold a stand-in because the extractor gave none (danceability 0.5, loudness
-- -20 and the rest): a comma-separated list of this table's column names, in a fixed order. '' = every one measured; NULL =
-- unknown, a description written before this column or by something that measured nothing (a catalog import). Store only.
ALTER TABLE track_content ADD COLUMN notMeasured TEXT;

-- TempoCNN's tempo (extractor output-x64.9 and later; the catalog's `tempo`, whole BPM, scaled by 10 like bpm) and the share of
-- its patches that voted for it (`tempoAgreement`, 0..1, scaled by 10^4). `bpm` stays the beat tracker's value. NULL = not
-- measured: an older extractor, a track under one TempoCNN patch (about 12 s), or no patch with any signal.
ALTER TABLE track_content ADD COLUMN tempo INTEGER;
ALTER TABLE track_content ADD COLUMN tempoAgreement INTEGER;

-- The tempo's octave relatives (a later output-x64.9, 2026-12-09): the strongest tempo TempoCNN found within 4% of half the
-- tempo and of double it (`tempoHalf`, `tempoDouble`, whole BPM scaled by 10), and each one's evidence against the tempo's own
-- (`tempoHalfStrength`, `tempoDoubleStrength`, scaled by 10^4; no threshold is applied and a strength can pass 1). Nothing is
-- chosen: these are for a reader comparing two tracks across the octave. A pair is NULL together: not measured (an extractor
-- from before them), or the relative is off the network's 30-285 BPM scale.
ALTER TABLE track_content ADD COLUMN tempoHalf INTEGER;
ALTER TABLE track_content ADD COLUMN tempoHalfStrength INTEGER;
ALTER TABLE track_content ADD COLUMN tempoDouble INTEGER;
ALTER TABLE track_content ADD COLUMN tempoDoubleStrength INTEGER;

-- Per copy: when its tags were last read and by which run (NULL run = read by --verify --backfill, which records no run), and
-- the number of the last change to anything kept for the copy: its tags, the inventory, what was found in comments and lyrics,
-- its lengths, its copy facts, or the description of its media (a description change numbers every copy of that media). The
-- numbers come from store_meta 'change_seq', which only goes up, so "WHERE change_seq > N" is exactly what changed after a
-- reader saw N. It is not the generation: the generation moves when what the catalog shows moves, and the hub reloads on it.
-- tags_read_utc NULL = the tags were not read by a build that keeps them; set with no tag_fact rows = read, declaring none.
ALTER TABLE track_copy ADD COLUMN tags_read_utc TEXT;
ALTER TABLE track_copy ADD COLUMN tags_read_run_id INTEGER;
ALTER TABLE track_copy ADD COLUMN change_seq INTEGER;
CREATE INDEX IF NOT EXISTS ix_copy_change_seq ON track_copy(change_seq);

-- Lookups by what a tag declares: "which copies carry this MusicBrainz recording id / ISRC / barcode", and a join from a
-- reference table (MusicBrainz, Discogs) on an id. Keyed by location alone, each such lookup read every fact in the store.
-- Exact (binary) compare, as ids are compared; a case-blind compare of the name cannot use it.
CREATE INDEX IF NOT EXISTS ix_tag_fact_name_value ON tag_fact(name, value);
-- A run by the copy it measured. Folding one location into another (a remap or a root fold that finds a copy stored under
-- both paths) moves that location's runs and deletes the location, and the foreign key from run makes the delete look for
-- runs too: without this, both read the whole run table once per folded copy.
CREATE INDEX IF NOT EXISTS ix_run_location ON run(location_id);

-- One row per copy present on disk (track_location.state = 'present'), whatever the state of its media (entity_state), with
-- the media's audio hash and its kind, the machine and root the copy sits under, and its stamps. Exactly one hash per copy: the
-- media's primary audio-stream hash, in the resolver's rank (FacetKinds.Rank): frame-anchored FLAC or the TagLib invariant region
-- (content_hash:audio-stream-sha256), then the whole-file fallback (:whole-file), then the pre-2026-07-21 FLAC region hash
-- (:taglib-region), then the lowest facet id; audio_sha256_kind says which. NULL hash and kind = the media has no audio-stream hash.
CREATE VIEW IF NOT EXISTS present_copy AS
SELECT l.id AS location_id, l.display_path, l.entity_id, e.state AS entity_state,
       (SELECT f.value FROM identity_facet f WHERE f.entity_id = l.entity_id AND f.is_primary = 1 AND f.kind LIKE 'content_hash:audio-stream-sha256%'
        ORDER BY CASE f.kind WHEN 'content_hash:audio-stream-sha256' THEN 0 WHEN 'content_hash:audio-stream-sha256:whole-file' THEN 1
                             WHEN 'content_hash:audio-stream-sha256:taglib-region' THEN 2 ELSE 3 END, f.id LIMIT 1) AS audio_sha256,
       (SELECT f.kind FROM identity_facet f WHERE f.entity_id = l.entity_id AND f.is_primary = 1 AND f.kind LIKE 'content_hash:audio-stream-sha256%'
        ORDER BY CASE f.kind WHEN 'content_hash:audio-stream-sha256' THEN 0 WHEN 'content_hash:audio-stream-sha256:whole-file' THEN 1
                             WHEN 'content_hash:audio-stream-sha256:taglib-region' THEN 2 ELSE 3 END, f.id LIMIT 1) AS audio_sha256_kind,
       m.id AS machine_id, m.hostname, r.id AS root_id, r.path AS root_path, r.role AS root_role,
       l.last_modified_utc, l.last_seen_utc, c.tags_read_utc, c.tags_read_run_id, c.change_seq
FROM track_location l
JOIN file_entity e ON e.id = l.entity_id
JOIN library_root r ON r.id = l.root_id
JOIN machine m ON m.id = r.machine_id
LEFT JOIN track_copy c ON c.location_id = l.id
WHERE l.state = 'present';

-- Every tag fact with what tag_fact_name declares about its name. A name kept under its own on-disk spelling (mapped = 0) has
-- no declaration, and stays, with type, multi and level NULL.
CREATE VIEW IF NOT EXISTS tag_fact_typed AS
SELECT f.location_id, f.name, f.seq, f.value, f.source, f.mapped, n.type, n.multi, n.level, f.updated_utc
FROM tag_fact f LEFT JOIN tag_fact_name n ON n.name = f.name;

-- Which tags each copy has, present or not (join present_copy for the copies on disk now): a row per copy and tag name it holds, with how many values (value_count) and whether the name is
-- one of tag_fact_name's (mapped). No row for a tag the copy does not have. Whether that means 'not there' or 'not known' is
-- the copy's tags_read_utc (present_copy): set = its tags were read, so the tag is not there; NULL = not read, so not known
-- (a copy read by an earlier v7 build before the stamp, but holding tag rows, was read). --tag-matrix writes this as a sheet.
CREATE VIEW IF NOT EXISTS tag_presence AS
SELECT location_id, name, count(*) AS value_count, max(mapped) AS mapped FROM tag_fact GROUP BY location_id, name;

-- What a media is. file_entity.media_type has been there since schema 1 with the default 'music', and nothing ever set it:
-- the word was a stand-in, never a finding. These give it a meaning. media_type_name lists the types a media can be (a
-- reader's list; the code holds the same one). media_type_source says where a media's type came from: 'operator' (a person
-- set it, and nothing else replaces it), or the name of whatever decided it ('declared', 'measured'). NULL source = nobody
-- has typed this media, and the view below shows no type for it. The place only: nothing in a scan decides a type yet.
CREATE TABLE IF NOT EXISTS media_type_name (
  name TEXT PRIMARY KEY,
  note TEXT NOT NULL
) WITHOUT ROWID;
ALTER TABLE file_entity ADD COLUMN media_type_source TEXT;
ALTER TABLE file_entity ADD COLUMN media_type_utc TEXT;

-- One row per media: its type, where the type came from and when. media_type is NULL until someone or something has typed
-- the media. Join present_copy on entity_id for the copies on disk.
CREATE VIEW IF NOT EXISTS entity_media_type AS
SELECT e.id AS entity_id,
       CASE WHEN e.media_type_source IS NULL THEN NULL ELSE e.media_type END AS media_type,
       e.media_type_source AS source, e.media_type_utc AS updated_utc
FROM file_entity e;
