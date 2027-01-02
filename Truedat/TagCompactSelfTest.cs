using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Store schema 8: the tag capture keeps each repeating string once, the v7 names read the same through views, and a v7 store
    /// converts on open with nothing lost — a mapped and an unmapped name, a hex and a non-hex picture hash, a copy read with no
    /// tags, a copy with tags and no read stamp — or, when the step fails, stays at v7 exactly as it was.
    /// </summary>
    internal static class TagCompactSelfTest
    {
        static readonly string[] FactTypedColumns = { "location_id", "name", "seq", "value", "source", "mapped", "type", "multi", "level", "updated_utc" };
        static readonly string[] PresenceColumns = { "location_id", "name", "value_count", "mapped" };

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: schema 8 keeps each tag string once; a v7 store converts on open, reading back the same");
            TestFreshStore(assert);
            TestWriters(assert);
            TestConvert(assert, fail: false);
            TestConvert(assert, fail: true);
            TestConvert(assert, fail: false, absent: "tag_found");   // an earlier v7 build's store
            TestConvert(assert, fail: false, absent: "tag_item");
            TestConvert(assert, fail: true, absent: "tag_found");
            TestConvertFirstV7(assert);
            TestReclaim(assert);
            TestReclaimAcrossRuns(assert);
        }

        /// <summary>The cleanup is decided by the store, not the process: rows replaced by one run, closed, are
        /// cleaned by the next run's end-of-scan step though that run changes no tags; a store with no mark is not swept.</summary>
        static void TestReclaimAcrossRuns(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = Entry("a", 'a') },
                    @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                TagFacts.Fact F(string name) => new TagFacts.Fact { Name = name, Value = "v", Source = "TXXX:" + name };
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    long loc = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location LIMIT 1;") ?? "0");
                    using (var tx = os.Db.BeginTransaction()) { TagFactStore.Write(os.Dal, loc, new List<TagFacts.Fact> { F("first") }, "t1"); tx.Complete(); }
                    using (var tx = os.Db.BeginTransaction()) { TagFactStore.Write(os.Dal, loc, new List<TagFacts.Fact> { F("second") }, "t2"); tx.Complete(); }
                }
                string Count(string s) { using var db = SqliteDb.OpenReadOnly(store); using var st = db.Prepare("SELECT count(*) FROM tag_str WHERE s = ?;"); st.Bind(1, s); st.Step(); return st.GetString(0) ?? ""; }
                Program.ReclaimTagStrings(store);   // a later run, which changed no tags itself
                using (var db = SqliteDb.OpenReadOnly(store))
                    assert(Count("first") == "0" && Count("second") == "1" && !TagStrings.ReclaimPending(db),
                        "tag strings: a later run's cleanup removes what an earlier run left unused, and clears the mark");
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    os.Db.Exec("INSERT INTO tag_str(s) VALUES ('left with no mark');");
                Program.ReclaimTagStrings(store);
                assert(Count("left with no mark") == "1", "tag strings: with no mark the cleanup does not run (an unchanged scan reads no tag rows)");
            }
            catch (Exception ex) { assert(false, "tag strings across runs: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tagcompact-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        static List<string> Columns(SqliteDb db, string view)
        {
            var r = new List<string>();
            using (var st = db.Prepare($"PRAGMA table_info({view});")) while (st.Step()) r.Add(st.GetString(1) ?? "");
            return r;
        }

        static void TestFreshStore(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                using var os = OpenStore.Open(store, create: true, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                assert(SchemaMigrator.ReadVersion(os.Db) == StoreSchema.CurrentVersion, $"schema 8: a new store is at the current schema ({SchemaMigrator.ReadVersion(os.Db)})");
                assert(Columns(os.Db, "tag_fact_typed").SequenceEqual(FactTypedColumns), $"schema 8: tag_fact_typed keeps v7's columns ({string.Join(", ", Columns(os.Db, "tag_fact_typed"))})");
                assert(Columns(os.Db, "tag_presence").SequenceEqual(PresenceColumns), $"schema 8: tag_presence keeps v7's columns ({string.Join(", ", Columns(os.Db, "tag_presence"))})");
                foreach (var v in new[] { "tag_fact", "tag_item", "tag_found" })
                    assert(os.Db.ExecScalar($"SELECT type FROM sqlite_master WHERE name = '{v}';") == "view", $"schema 8: {v} is a view with v7's name");
                long a = TagStrings.Id(os.Dal, "TITLE"), a2 = TagStrings.Id(os.Dal, "TITLE"), b = TagStrings.Id(os.Dal, "title");
                assert(a == a2 && a != b, $"schema 8: a string has one id, and case makes a different string ({a}, {a2}, {b})");
                var hex = new string('a', 32) + new string('0', 32);
                assert(TagStrings.HashBytes(hex)?.Length == 32, "schema 8: a 64-character lower-case hex hash is held as 32 bytes");
                assert(TagStrings.HashBytes(hex.ToUpperInvariant()) == null && TagStrings.HashBytes("not-a-hash") == null,
                    "schema 8: an upper-case or non-hex hash is kept as its text, never changed");
            }
            catch (Exception ex) { assert(false, "schema 8 fresh store: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // The writers hold names, sources and the rest by string id, the time once per copy, a hex picture hash as bytes, and read
        // back through the v7 names exactly what they were given.
        static void TestWriters(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = Entry("a", 'a') },
                    @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                long loc = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location LIMIT 1;") ?? "0");
                const string stamp = "2026-12-11T01:02:03.0000000Z";
                var hex = new string('b', 32) + new string('1', 32);
                var facts = new List<TagFacts.Fact> { new TagFacts.Fact { Name = "title", Value = "T", Source = "ID3v2.3 TIT2" }, new TagFacts.Fact { Name = "My Tag", Value = "v", Source = "ID3v2.3 TXXX:My Tag", Mapped = false } };
                var items = new List<TagItems.Row> { new TagItems.Row { Block = "ID3v2.3", Id = "APIC", Detail = "", Kind = "picture", Bytes = 10, Mime = "image/jpeg", PictureType = "FrontCover", Sha256 = hex, Width = 2, Height = 3 } };
                var found = new List<TagMining.Found> { new TagMining.Found { Source = "comment", Name = "url", Value = "http://x", Origin = "ID3v2.3 COMM" } };
                bool wrote;
                using (var tx = os.Db.BeginTransaction())
                {
                    wrote = TagFactStore.Write(os.Dal, loc, facts, stamp) & TagItemStore.Write(os.Dal, loc, items) & TagFoundStore.Write(os.Dal, loc, found);
                    tx.Complete();
                }
                assert(wrote, "schema 8 writers: a new set of facts, items and found rows is written");
                assert(TagStrings.ReclaimPending(os.Db), "schema 8 writers: a write that replaces a copy's rows marks the store, so the next scan's string cleanup runs whichever process it is");
                string Q(string sql) => os.Db.ExecScalar(sql) ?? "(null)";
                assert(Q("SELECT group_concat(name || '|' || value || '|' || source || '|' || mapped || '|' || updated_utc, ';') FROM (SELECT * FROM tag_fact ORDER BY name);")
                       == $"My Tag|v|ID3v2.3 TXXX:My Tag|0|{stamp};title|T|ID3v2.3 TIT2|1|{stamp}",
                    $"schema 8 writers: tag_fact reads back each fact with its name, source, mapped flag and the time it was written ({Q("SELECT group_concat(name || '|' || updated_utc, ';') FROM tag_fact;")})");
                assert(Q("SELECT content_sha256 || '|' || picture_type || '|' || width || 'x' || height FROM tag_item;") == hex + "|FrontCover|2x3"
                       && Q("SELECT typeof(content_sha256) FROM tag_item_c;") == "blob",
                    "schema 8 writers: a picture's hash is held as bytes and reads back as the same hex, with its type and size");
                assert(Q("SELECT source || '|' || name || '|' || value || '|' || origin FROM tag_found;") == "comment|url|http://x|ID3v2.3 COMM", "schema 8 writers: a found row reads back as given");
                using (var tx = os.Db.BeginTransaction())
                {
                    assert(!TagFactStore.Write(os.Dal, loc, facts, "2026-12-12T00:00:00.0000000Z") && !TagItemStore.Write(os.Dal, loc, items) && !TagFoundStore.Write(os.Dal, loc, found),
                        "schema 8 writers: the same set again writes nothing");
                    assert(TagFactStore.Write(os.Dal, loc, new List<TagFacts.Fact>(), stamp), "schema 8 writers: an empty set replaces the facts");
                    tx.Complete();
                }
                assert(Q("SELECT count(*) FROM tag_fact;") == "0" && Q("SELECT count(*) FROM tag_copy;") == "0", "schema 8 writers: a copy whose tags now declare nothing holds no fact and no time");
                long orphan = long.Parse(Q("SELECT count(*) FROM tag_item_c i LEFT JOIN tag_str s ON s.id = i.block_id WHERE s.id IS NULL;"));
                assert(orphan == 0, "schema 8 writers: every string an item names is in tag_str");
            }
            catch (Exception ex) { assert(false, "schema 8 writers: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestConvert(Action<bool, string> assert, bool fail, string? absent = null)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            string label = (fail ? "schema 8 failed conversion" : "schema 8 conversion") + (absent != null ? $" of a v7 store without {absent}" : "");
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = Entry("a", 'a'), [@"D:\music\b.flac"] = Entry("b", 'b'), [@"D:\music\c.flac"] = Entry("c", 'c'),
                }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

                // Make it the v7 shape: the v8 tables and views gone, v7's tables back, as a v7 build left them.
                using (var db = SqliteDb.Open(store, false))
                {
                    db.Exec("DROP VIEW tag_fact_typed; DROP VIEW tag_presence; DROP VIEW tag_fact; DROP VIEW tag_item; DROP VIEW tag_found;");
                    db.Exec("DROP TABLE tag_fact_c; DROP TABLE tag_item_c; DROP TABLE tag_found_c; DROP TABLE tag_copy; DROP TABLE tag_str;");
                    db.Exec(SchemaMigrator.LoadScript(7).Split(new[] { "ALTER TABLE" }, StringSplitOptions.None)[0]);   // v7's CREATE TABLE statements come before its first ALTER
                    db.Exec("CREATE INDEX IF NOT EXISTS ix_tag_fact_name_value ON tag_fact(name, value);");
                    var v7 = SchemaMigrator.LoadScript(7);
                    foreach (var head in new[] { "CREATE VIEW IF NOT EXISTS tag_fact_typed", "CREATE VIEW IF NOT EXISTS tag_presence" })
                    {
                        int from = v7.IndexOf(head, StringComparison.Ordinal);
                        db.Exec(v7.Substring(from, v7.IndexOf(';', from) - from + 1));   // from the statement's start to its own end (v7's comments hold semicolons)
                    }
                    db.Exec("DELETE FROM schema_version WHERE version >= 8;");
                    long a = long.Parse(db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%a.flac';") ?? "0");
                    long b = long.Parse(db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%b.flac';") ?? "0");
                    long c = long.Parse(db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%c.flac';") ?? "0");
                    const string t = "2026-12-01T10:00:00.0000000Z";
                    db.Exec($"INSERT INTO tag_fact VALUES ({a}, 'title', 0, 'Song A', 'TIT2', 1, '{t}'), ({a}, 'artist', 0, 'X', 'TPE1', 1, '{t}'), ({a}, 'artist', 1, 'Y', 'TPE1', 1, '{t}'), " +
                            $"({a}, 'My Own Tag', 0, '', 'TXXX:My Own Tag', 0, '{t}');");
                    db.Exec($"INSERT INTO tag_fact VALUES ({c}, 'title', 0, 'Song C', 'TITLE', 1, '2026-11-01T00:00:00.0000000Z');");
                    db.Exec($"INSERT INTO tag_item VALUES ({a}, 0, 'ID3v2.3', 'TIT2', '', 'text', 'UTF-16', 14, 0, NULL, NULL, NULL, NULL, NULL), " +
                            $"({a}, 1, 'ID3v2.3', 'APIC', '', 'picture', NULL, 5000, 0, 'image/jpeg', 'FrontCover', 500, 500, '{new string('a', 32) + new string('0', 32)}'), " +
                            $"({a}, 2, 'ID3v2.3', 'APIC', 'back', 'picture', NULL, 900, 0, 'image/png', 'BackCover', 10, 10, 'NOT-HEX');");
                    db.Exec($"INSERT INTO tag_found VALUES ({a}, 0, 'comment', 'url', 'http://x', 'COMM'), ({a}, 1, 'lyrics', 'lines', '12', 'USLT');");
                    // b was read and declares nothing; c holds a fact and no read stamp (an early v7 build).
                    db.Exec($"UPDATE track_copy SET tags_read_utc = '{t}' WHERE location_id IN ({a}, {b});");
                    db.Exec($"UPDATE track_copy SET tags_read_utc = NULL WHERE location_id = {c};");
                    if (absent != null) db.Exec($"DROP TABLE {absent};");
                }

                string before; string[] stampsBefore;
                using (var db = SqliteDb.Open(store, false))
                {
                    assert(SchemaMigrator.ReadVersion(db) == 7, $"{label}: the fixture is a v7 store ({SchemaMigrator.ReadVersion(db)})");
                    before = SchemaV8Migration.CaptureHash(db);
                    stampsBefore = Stamps(db);
                }

                SchemaV8Migration.FailAfterCopyForTest = fail;
                string? error = null;
                try { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } }
                catch (Exception ex) { error = ex.Message; }
                finally { SchemaV8Migration.FailAfterCopyForTest = false; }

                using (var db = SqliteDb.Open(store, false))
                {
                    if (fail)
                    {
                        assert(error != null && error.Contains("test seam"), $"{label}: the open fails with the step's message ({error})");
                        assert(SchemaMigrator.ReadVersion(db) == 7 && db.ExecScalar("SELECT type FROM sqlite_master WHERE name = 'tag_fact';") == "table",
                            $"{label}: the store is still v7, its tag tables still tables");
                        assert(SchemaV8Migration.CaptureHash(db) == before, $"{label}: the v7 capture is unchanged");
                        return;
                    }
                    assert(error == null, $"{label}: the open converts without error ({error})");
                    assert(SchemaMigrator.ReadVersion(db) == StoreSchema.CurrentVersion, $"{label}: the store is at the current schema ({SchemaMigrator.ReadVersion(db)})");
                    assert(SchemaV8Migration.CaptureHash(db) == before, $"{label}: every fact, item and found row reads back the same through the v7 names");
                    assert(Stamps(db).SequenceEqual(stampsBefore), $"{label}: every copy's tags-read stamp is unchanged, the read-and-empty copy and the unstamped copy included");
                    if (absent != "tag_item")
                        assert(db.ExecScalar("SELECT typeof(content_sha256) FROM tag_item_c WHERE seq = 1;") == "blob"
                            && db.ExecScalar("SELECT content_sha256 FROM tag_item_c WHERE seq = 2;") == "NOT-HEX",
                            $"{label}: the hex hash is held as bytes, the non-hex one as its text");
                    foreach (var v in new[] { "tag_fact", "tag_item", "tag_found" })
                        assert(db.ExecScalar($"SELECT type FROM sqlite_master WHERE name = '{v}';") == "view", $"{label}: {v} is a view afterwards");
                    assert(db.ExecScalar("SELECT count(*) FROM tag_fact WHERE name = 'My Own Tag' AND mapped = 0;") == "1",
                        $"{label}: an unmapped name keeps its exact spelling");
                    assert(Directory.GetFiles(dir, "truedat.db.bak.v7.*").Length == 1, $"{label}: the v7 store was backed up first");
                    long orphan = long.Parse(db.ExecScalar("SELECT count(*) FROM tag_fact_c f LEFT JOIN tag_str s ON s.id = f.name_id WHERE s.id IS NULL;") ?? "0");
                    assert(orphan == 0, $"{label}: every fact's name id is in tag_str");
                }
            }
            catch (Exception ex) { assert(false, label + ": " + ex.GetType().Name + ": " + ex.Message); }
            finally { SchemaV8Migration.FailAfterCopyForTest = false; try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The first schema 7 script that held tags, statement for statement: tag_fact with no
        /// <c>mapped</c>, no inventory, no found rows, no read stamps. Kept as it was, so the conversion is tested on the shape such
        /// a store really has and not on the current v7.</summary>
        const string FirstV7WithTags = @"
CREATE TABLE IF NOT EXISTS track_duration (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  source      TEXT NOT NULL,
  ms          INTEGER NOT NULL,
  run_id      INTEGER REFERENCES run(id),
  updated_utc TEXT NOT NULL,
  PRIMARY KEY (location_id, source)
) WITHOUT ROWID;
CREATE VIEW IF NOT EXISTS duration AS
  SELECT location_id, 'container' AS source, fingerprint_v1_durationMs AS ms, run_id, updated_utc
    FROM track_copy WHERE fingerprint_v1_durationMs IS NOT NULL
  UNION ALL
  SELECT location_id, source, ms, run_id, updated_utc FROM track_duration;
CREATE TABLE IF NOT EXISTS tag_fact (
  location_id INTEGER NOT NULL REFERENCES track_location(id),
  name        TEXT NOT NULL,
  seq         INTEGER NOT NULL,
  value       TEXT NOT NULL,
  source      TEXT NOT NULL,
  updated_utc TEXT NOT NULL,
  PRIMARY KEY (location_id, name, seq)
) WITHOUT ROWID;";

        // A store made by that build has no "mapped" column. It must open and convert, not fail with "no such column: mapped".
        static void TestConvertFirstV7(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            const string label = "schema 8 conversion of the first v7 store";
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = Entry("a", 'a') },
                    @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                using (var db = SqliteDb.Open(store, false))
                {
                    // Back to schema 6: everything the scripts from 7 on add is dropped, then the original script runs.
                    db.Exec("PRAGMA foreign_keys=OFF;");
                    var later = SchemaMigrator.LoadScript(7) + "\n" + SchemaMigrator.LoadScript(8);
                    later = System.Text.RegularExpressions.Regex.Replace(later, @"--[^\r\n]*", "");
                    foreach (var kind in new[] { "VIEW", "INDEX", "TABLE" })
                        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(later, @"CREATE\s+" + kind + @"\s+IF\s+NOT\s+EXISTS\s+(\w+)"))
                        {
                            var held = db.ExecScalar($"SELECT type FROM sqlite_master WHERE name = '{m.Groups[1].Value}';");
                            if (held != null) db.Exec($"DROP {held.ToUpperInvariant()} {m.Groups[1].Value};");
                        }
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(later, @"ALTER\s+TABLE\s+(\w+)\s+ADD\s+COLUMN\s+(\w+)"))
                        db.Exec($"ALTER TABLE {m.Groups[1].Value} DROP COLUMN {m.Groups[2].Value};");
                    db.Exec(FirstV7WithTags);
                    db.Exec("DELETE FROM schema_version WHERE version > 7;");
                    long a = long.Parse(db.ExecScalar("SELECT id FROM track_location;") ?? "0");
                    db.Exec($"INSERT INTO tag_fact VALUES ({a}, 'title', 0, 'Song A', 'TIT2', '2026-12-05T10:00:00.0000000Z'), ({a}, 'musicbrainz_recordingid', 0, 'id-1', 'UFID', '2026-12-05T10:00:00.0000000Z');");
                    assert(SchemaMigrator.ReadVersion(db) == 7 && !Columns(db, "tag_fact").Contains("mapped") && !Columns(db, "track_copy").Contains("tags_read_utc"),
                        $"{label}: the fixture is that store (v{SchemaMigrator.ReadVersion(db)})");
                }
                string? error = null;
                try { using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } }
                catch (Exception ex) { error = ex.Message; }
                using (var db = SqliteDb.Open(store, false))
                {
                    assert(error == null, $"{label}: it opens ({error})");
                    assert(SchemaMigrator.ReadVersion(db) == StoreSchema.CurrentVersion, $"{label}: the store is at the current schema ({SchemaMigrator.ReadVersion(db)})");
                    if (error != null) return;
                    assert(db.ExecScalar("SELECT group_concat(name || '=' || value || '|' || source || '|' || mapped || '|' || updated_utc, ';') FROM (SELECT * FROM tag_fact ORDER BY name);")
                           == "musicbrainz_recordingid=id-1|UFID|1|2026-12-05T10:00:00.0000000Z;title=Song A|TIT2|1|2026-12-05T10:00:00.0000000Z",
                        $"{label}: both facts read back, each a mapped name, which is all that build kept ({db.ExecScalar("SELECT group_concat(name || '|' || mapped, ';') FROM tag_fact;")})");
                    assert(SchemaMigrator.MissingFromCurrentScript(db).Count == 0, $"{label}: nothing of today's schema is missing ({string.Join(", ", SchemaMigrator.MissingFromCurrentScript(db))})");
                    assert(db.ExecScalar("SELECT count(*) FROM present_copy WHERE tags_read_utc IS NULL;") == "1", $"{label}: when its tags were read is not known, so the next capture reads them");
                }
            }
            catch (Exception ex) { assert(false, label + ": " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // Strings no row names any more are removed; a string still in use stays; every reference still resolves.
        static void TestReclaim(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = Entry("a", 'a'), [@"D:\music\b.flac"] = Entry("b", 'b'),
                }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);
                using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                long a = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%a.flac';") ?? "0");
                long b = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%b.flac';") ?? "0");
                TagFacts.Fact F(string name, string source) => new TagFacts.Fact { Name = name, Value = "v", Source = source };
                TagMining.Found M(string origin) => new TagMining.Found { Source = "lyrics-file", Name = "lines", Value = "3", Origin = origin };
                using (var tx = os.Db.BeginTransaction())
                {
                    TagFactStore.Write(os.Dal, a, new List<TagFacts.Fact> { F("title", "TIT2"), F("only on a", "TXXX:only on a") }, "t1");
                    TagFactStore.Write(os.Dal, b, new List<TagFacts.Fact> { F("title", "TIT2") }, "t1");
                    TagFoundStore.Write(os.Dal, a, new List<TagMining.Found> { M("old name.lrc") });
                    TagItemStore.Write(os.Dal, b, new List<TagItems.Row> { new TagItems.Row { Block = "APEv2", Id = "Only Item Key", Detail = "", Kind = "text", Bytes = 3 } });
                    tx.Complete();
                }
                using (var tx = os.Db.BeginTransaction())
                {
                    TagFactStore.Write(os.Dal, a, new List<TagFacts.Fact> { F("title", "TIT2") }, "t2");
                    TagFoundStore.Write(os.Dal, a, new List<TagMining.Found> { M("new name.lrc") });
                    TagItemStore.Write(os.Dal, b, new List<TagItems.Row> { new TagItems.Row { Block = "APEv2", Id = "Title", Detail = "", Kind = "text", Bytes = 3 } });
                    tx.Complete();
                }
                bool Has(string str) { using var st = os.Db.Prepare("SELECT count(*) FROM tag_str WHERE s = ?;"); st.Bind(1, str); return st.Step() && st.GetInt64(0) == 1; }
                assert(Has("only on a") && Has("old name.lrc"), "tag strings: a replaced capture's strings are still in the list before the reclaim");
                assert(TagStrings.ReclaimPending(os.Db), "tag strings: the replaced capture left the store marked for the cleanup");
                long removed = TagStrings.Reclaim(os.Db);
                assert(!TagStrings.ReclaimPending(os.Db), "tag strings: a cleanup that succeeds clears the mark");
                assert(removed == 4 && !Has("only on a") && !Has("TXXX:only on a") && !Has("old name.lrc") && !Has("Only Item Key"),
                    $"tag strings: the four strings no row names any more are removed, an item's among them ({removed})");
                assert(Has("title") && Has("TIT2") && Has("new name.lrc") && Has("lyrics-file") && Has("lines") && Has("APEv2") && Has("Title") && Has(""),
                    "tag strings: every string still in use stays, an item's block, key and empty detail included");
                assert(os.Db.ExecScalar("SELECT group_concat(name || '=' || value) FROM tag_fact;") == "title=v,title=v" && os.Db.ExecScalar("SELECT origin FROM tag_found;") == "new name.lrc",
                    "tag strings: every fact and found row still reads back by name");
                assert(TagStrings.Reclaim(os.Db) == 0, "tag strings: a second reclaim removes nothing");
                using (var st = os.Db.Prepare("PRAGMA foreign_key_check;")) assert(!st.Step(), "tag strings: no row names a string that is gone (foreign_key_check is empty)");
                assert(os.Db.ExecScalar("PRAGMA foreign_keys;") == "1", "tag strings: foreign keys are on again after the reclaim");
            }
            catch (Exception ex) { assert(false, "tag strings: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static string[] Stamps(SqliteDb db)
        {
            var r = new List<string>();
            using (var st = db.Prepare("SELECT location_id || ':' || coalesce(tags_read_utc, '-') FROM track_copy ORDER BY location_id;")) while (st.Step()) r.Add(st.GetString(0) ?? "");
            return r.ToArray();
        }

        static TrackEntry Entry(string name, char hash) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = name, Bpm = 120 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(hash, 64),
        };
    }
}
