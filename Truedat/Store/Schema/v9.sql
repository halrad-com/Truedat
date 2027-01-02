-- truedat store schema v9: the SMFM blocks move to an ordinary table. Same columns, same rows, same view. In a table kept in
-- its key's order SQLite gives a block of more than a quarter of a page its own pages, and most of each such page stays empty;
-- an ordinary table fills its pages.
--
-- On a store that has v8's table this script changes nothing by itself: SchemaV9Migration sets the old table aside, runs the
-- script again and copies the rows.
--
-- This script is run again on every open of a store an earlier build made, so it holds only ADD COLUMN lines and
-- CREATE ... IF NOT EXISTS statements.

CREATE TABLE IF NOT EXISTS smfm_block (
  location_id INTEGER NOT NULL REFERENCES smfm_copy(location_id),
  seq         INTEGER NOT NULL,
  tag         TEXT NOT NULL,          -- GBPM, STMO, STBF, STHF, STSA, STMM, …; '' for an unreadable part
  head        BLOB NOT NULL,          -- the 12 bytes between the tag and the length
  data        BLOB NOT NULL,
  PRIMARY KEY (location_id, seq)
);

CREATE VIEW IF NOT EXISTS smfm AS
  SELECT b.location_id, c.carrier, c.read_utc, b.seq, b.tag, length(b.data) AS bytes, b.head, b.data
  FROM smfm_block b JOIN smfm_copy c ON c.location_id = b.location_id;
