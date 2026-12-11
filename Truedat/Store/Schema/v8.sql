-- truedat store schema v8: the tag capture keeps each repeating string once (operator 2026-12-11: "keep the SQL i think that is
-- the goal"). Same rows as v7's tag_fact, tag_item and tag_found; every name, source, block, item id, detail, kind, encoding,
-- mime, picture type and origin is a number into tag_str; the time a copy's facts were written is held once per copy
-- (tag_copy); a picture hash that is 64 lower-case hex characters is held as its 32 bytes. Nothing a v7 store held is lost:
-- SchemaV8Migration copies every row and checks that the capture reads back the same before the v7 tables go.
--
-- The v7 names stay as views with the v7 columns, so any SQL written against them still runs, and tag_fact_typed and
-- tag_presence keep their names and columns. A reader that wants speed reads the tables below; through the views a query
-- joins tag_str for every string it returns.
--
-- This script is run again on every open of a v8 store (SchemaMigrator.CompleteFromCurrentScript), so it may hold only
-- CREATE ... IF NOT EXISTS statements. On a v7 store the three views below cannot be made while the v7 tables of the same
-- names exist; the data step drops those tables and runs this script again.

CREATE TABLE IF NOT EXISTS tag_str (
  id INTEGER PRIMARY KEY,
  s  TEXT NOT NULL UNIQUE
);

-- One row per copy that has tag facts: when they were written. A copy whose tags were read and declare nothing has no row here;
-- that it was read is track_copy.tags_read_utc, as in v7.
CREATE TABLE IF NOT EXISTS tag_copy (
  location_id       INTEGER PRIMARY KEY REFERENCES track_location(id),
  facts_updated_utc TEXT
);

CREATE TABLE IF NOT EXISTS tag_fact_c (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  name_id     INTEGER NOT NULL REFERENCES tag_str(id),
  seq         INTEGER NOT NULL,
  value       TEXT NOT NULL,
  source_id   INTEGER NOT NULL REFERENCES tag_str(id),
  mapped      INTEGER NOT NULL,   -- 1: name is one of tag_fact_name's; 0: the item's own on-disk name
  PRIMARY KEY (location_id, name_id, seq)
) WITHOUT ROWID;

-- content_sha256: 32 bytes for a hash that is 64 lower-case hex characters, otherwise the text as it was found.
CREATE TABLE IF NOT EXISTS tag_item_c (
  location_id     INTEGER NOT NULL REFERENCES track_location(id),
  seq             INTEGER NOT NULL,
  block_id        INTEGER NOT NULL REFERENCES tag_str(id),
  id_id           INTEGER NOT NULL REFERENCES tag_str(id),
  detail_id       INTEGER NOT NULL REFERENCES tag_str(id),
  kind_id         INTEGER NOT NULL REFERENCES tag_str(id),
  encoding_id     INTEGER REFERENCES tag_str(id),
  bytes           INTEGER NOT NULL,
  non_ascii       INTEGER NOT NULL,
  mime_id         INTEGER REFERENCES tag_str(id),
  picture_type_id INTEGER REFERENCES tag_str(id),
  width           INTEGER,
  height          INTEGER,
  content_sha256  BLOB,
  PRIMARY KEY (location_id, seq)
) WITHOUT ROWID;

CREATE TABLE IF NOT EXISTS tag_found_c (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  seq         INTEGER NOT NULL,
  source_id   INTEGER NOT NULL REFERENCES tag_str(id),
  name_id     INTEGER NOT NULL REFERENCES tag_str(id),
  value       TEXT NOT NULL,
  origin_id   INTEGER NOT NULL REFERENCES tag_str(id),
  PRIMARY KEY (location_id, seq)
) WITHOUT ROWID;

CREATE INDEX IF NOT EXISTS ix_tag_fact_c_name_value ON tag_fact_c(name_id, value);

CREATE VIEW IF NOT EXISTS tag_fact AS
SELECT f.location_id, n.s AS name, f.seq, f.value, s.s AS source, f.mapped, c.facts_updated_utc AS updated_utc
FROM tag_fact_c f JOIN tag_str n ON n.id = f.name_id JOIN tag_str s ON s.id = f.source_id LEFT JOIN tag_copy c ON c.location_id = f.location_id;

CREATE VIEW IF NOT EXISTS tag_item AS
SELECT i.location_id, i.seq, b.s AS block, d.s AS id, t.s AS detail, k.s AS kind, e.s AS encoding, i.bytes, i.non_ascii,
       m.s AS mime, p.s AS picture_type, i.width, i.height,
       CASE WHEN typeof(i.content_sha256) = 'blob' THEN lower(hex(i.content_sha256)) ELSE i.content_sha256 END AS content_sha256
FROM tag_item_c i JOIN tag_str b ON b.id = i.block_id JOIN tag_str d ON d.id = i.id_id JOIN tag_str t ON t.id = i.detail_id
JOIN tag_str k ON k.id = i.kind_id LEFT JOIN tag_str e ON e.id = i.encoding_id LEFT JOIN tag_str m ON m.id = i.mime_id
LEFT JOIN tag_str p ON p.id = i.picture_type_id;

CREATE VIEW IF NOT EXISTS tag_found AS
SELECT f.location_id, f.seq, s.s AS source, n.s AS name, f.value, o.s AS origin
FROM tag_found_c f JOIN tag_str s ON s.id = f.source_id JOIN tag_str n ON n.id = f.name_id JOIN tag_str o ON o.id = f.origin_id;

-- Every tag fact with what tag_fact_name declares about its name. A name kept under its own on-disk spelling (mapped = 0) has
-- no declaration, and stays, with type, multi and level NULL. Same columns as v7.
CREATE VIEW IF NOT EXISTS tag_fact_typed AS
SELECT f.location_id, n.s AS name, f.seq, f.value, s.s AS source, f.mapped, d.type, d.multi, d.level, c.facts_updated_utc AS updated_utc
FROM tag_fact_c f JOIN tag_str n ON n.id = f.name_id JOIN tag_str s ON s.id = f.source_id
LEFT JOIN tag_copy c ON c.location_id = f.location_id LEFT JOIN tag_fact_name d ON d.name = n.s;

-- Which tags each copy has: a row per copy and tag name it holds, with how many values and whether the name is one of
-- tag_fact_name's. No row for a tag the copy does not have; whether that means 'not there' or 'not known' is the copy's
-- tags_read_utc (present_copy). Same columns as v7. --tag-matrix writes this as a sheet.
CREATE VIEW IF NOT EXISTS tag_presence AS
SELECT f.location_id, n.s AS name, count(*) AS value_count, max(f.mapped) AS mapped
FROM tag_fact_c f JOIN tag_str n ON n.id = f.name_id GROUP BY f.location_id, f.name_id;

-- The SMFM payload (Sony's analysis, written into the file by its tagger), per copy, kept when SMFM is read (--smfm / config
-- smfm) and a store is in force. Every block, in file order, byte for byte: the catalog decodes only GBPM and STMO, and the
-- rest are kept so they can be studied without reading the files again. Joining each block's tag, head, 4-byte big-endian
-- length of data and data, in seq order, gives the payload back exactly; a row with an empty tag and head is a part the walk
-- could not read as a block, kept as data alone. A copy read with no payload has no rows. Readers use the view smfm.
CREATE TABLE IF NOT EXISTS smfm_copy (
  location_id INTEGER PRIMARY KEY REFERENCES track_location(id),
  carrier     TEXT NOT NULL,          -- flac | mp3 | m4a | wma
  bytes       INTEGER NOT NULL,       -- the payload's length
  read_utc    TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS smfm_block (
  location_id INTEGER NOT NULL REFERENCES smfm_copy(location_id),
  seq         INTEGER NOT NULL,
  tag         TEXT NOT NULL,          -- GBPM, STMO, STBF, STHF, STSA, STMM, …; '' for an unreadable part
  head        BLOB NOT NULL,          -- the 12 bytes between the tag and the length
  data        BLOB NOT NULL,
  PRIMARY KEY (location_id, seq)
) WITHOUT ROWID;

CREATE VIEW IF NOT EXISTS smfm AS
  SELECT b.location_id, c.carrier, c.read_utc, b.seq, b.tag, length(b.data) AS bytes, b.head, b.data
  FROM smfm_block b JOIN smfm_copy c ON c.location_id = b.location_id;

-- The analysis of each present copy's media, as plain numbers (the stored integers divided by their scale, so a reader needs no
-- table of places): TempoCNN's tempo with the share of patches that voted for it and its two octave relatives with their
-- evidence, the beat tracker's bpm beside it (the two can disagree; both are facts), key and mode, loudness (LUFS) and
-- danceability. chromaFold says which build's rules made the values; notMeasured names the always-present fields that hold a
-- stand-in. NULL = not computed for this media.
CREATE VIEW IF NOT EXISTS analysis AS
SELECT l.id AS location_id, l.entity_id,
       t.tempo / 10.0 AS tempo, t.tempoAgreement / 10000.0 AS tempoAgreement,
       t.tempoHalf / 10.0 AS tempoHalf, t.tempoHalfStrength / 10000.0 AS tempoHalfStrength,
       t.tempoDouble / 10.0 AS tempoDouble, t.tempoDoubleStrength / 10000.0 AS tempoDoubleStrength,
       t.bpm / 10.0 AS bpm, t.key, t.mode, t.loudness / 100.0 AS loudness, t.danceability / 10000.0 AS danceability,
       t.chromaFold, t.notMeasured
FROM track_location l
JOIN track_content t ON t.entity_id = l.entity_id
WHERE l.state = 'present';
