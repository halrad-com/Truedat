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
