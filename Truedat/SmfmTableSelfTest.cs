using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Store schema 9: the SMFM blocks sit in an ordinary table, which holds blocks of this size in about half the room. A schema 8
    /// store converts on open with every block the same, or, when the step fails, stays at schema 8 exactly as it was.
    /// </summary>
    internal static class SmfmTableSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: schema 9 keeps the SMFM blocks in an ordinary table; a schema 8 store converts on open, block for block");
            Convert(assert, fail: false);
            Convert(assert, fail: true);
        }

        const int Tracks = 24;

        /// <summary>A payload of three blocks, sized like the ones a tagger writes, and two bytes at its end that are no block.</summary>
        static byte[] Payload(int track)
        {
            var bytes = new List<byte>();
            var head = SmfmCaptureSelfTest.Payload().AsSpan(4, 12).ToArray();   // what a reader knows a block by
            foreach (var (tag, size) in new[] { ("GBPM", 4), ("STSA", 0), ("STMM", 6000 + track) })
            {
                bytes.AddRange(Encoding.ASCII.GetBytes(tag));
                bytes.AddRange(head);
                bytes.AddRange(new[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size });
                bytes.AddRange(Enumerable.Range(0, size).Select(i => (byte)(i * 7 + track)));
            }
            bytes.Add(9); bytes.Add(0);
            return bytes.ToArray();
        }

        static string Path_(int track) => $@"D:\music\{track:D2}.flac";
        static string Kind(SqliteDb db) => (db.ExecScalar("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'smfm_block';") ?? "").Contains("WITHOUT ROWID") ? "keyed" : "ordinary";

        static void Convert(Action<bool, string> assert, bool fail)
        {
            string label = fail ? "schema 9 failed conversion" : "schema 9 conversion";
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "smfmtable-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                var entries = new Dictionary<string, TrackEntry>(PathComparer.Instance);
                for (int i = 0; i < Tracks; i++)
                    entries[Path_(i)] = new TrackEntry
                    {
                        Features = new TrackFeatures { Artist = "A", Title = "t" + i, Bpm = 120 },
                        LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = i.ToString("x2") + new string('c', 62),
                        SmfmRead = true, SmfmPayload = Payload(i), SmfmCarrier = "flac",
                    };
                ImportCommand.ExecuteEntries(store, entries, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

                string before; long room;
                using (var db = SqliteDb.Open(store, false))
                {
                    if (!fail) assert(SchemaMigrator.ReadVersion(db) == 9 && Kind(db) == "ordinary", $"schema 9: a new store is at 9 and its SMFM blocks are in an ordinary table ({SchemaMigrator.ReadVersion(db)}, {Kind(db)})");
                    // Back to the shape a schema 8 build leaves: its own script makes the table and the view.
                    db.Exec("DROP VIEW smfm; ALTER TABLE smfm_block RENAME TO held;");
                    db.Exec(SchemaMigrator.LoadScript(8));
                    db.Exec("INSERT INTO smfm_block SELECT location_id, seq, tag, head, data FROM held ORDER BY location_id, seq; DROP TABLE held;");
                    db.Exec("DELETE FROM schema_version WHERE version > 8;");
                    db.Exec("VACUUM;");
                    assert(SchemaMigrator.ReadVersion(db) == 8 && Kind(db) == "keyed" && db.ExecScalar("SELECT count(*) FROM smfm;") == (Tracks * 4).ToString(),
                        $"{label}: the fixture is a schema 8 store ({SchemaMigrator.ReadVersion(db)}, {Kind(db)}, {db.ExecScalar("SELECT count(*) FROM smfm;")} blocks)");
                    before = Content(db);
                    room = Pages(db);
                }

                string? error = null;
                SchemaV9Migration.FailAfterCopyForTest = fail;
                try { using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")); }
                catch (Exception ex) { error = ex.Message; }
                finally { SchemaV9Migration.FailAfterCopyForTest = false; }

                using (var db = SqliteDb.Open(store, false))
                {
                    int version = SchemaMigrator.ReadVersion(db);
                    assert(Content(db) == before, $"{label}: every block reads back the same through smfm");
                    assert(db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE name LIKE 'smfm_block_%';") == "0", $"{label}: no working table is left");
                    if (fail)
                    {
                        assert(error != null && error.Contains("test seam") && version == 8 && Kind(db) == "keyed", $"{label}: the open fails and the store is still schema 8 ({version}, {Kind(db)}; {error})");
                        return;
                    }
                    assert(error == null && version == 9 && Kind(db) == "ordinary", $"{label}: the store is at 9 with an ordinary table ({version}, {Kind(db)}; {error ?? "no error"})");
                    assert(SchemaMigrator.MissingFromCurrentScript(db).Count == 0 && SchemaMigrator.ViewsBehindCurrentScript(db).Count == 0, $"{label}: nothing of the current schema is missing");
                    using (var st = db.Prepare("PRAGMA foreign_key_check;")) assert(!st.Step(), $"{label}: every block still names its copy");
                    db.Exec("VACUUM;");
                    long held = long.Parse(db.ExecScalar("SELECT sum(length(data)) FROM smfm_block;") ?? "0");
                    assert(held > 0 && room - Pages(db) > held, $"{label}: after a compaction the store is smaller by more than the blocks it holds ({room:N0} -> {Pages(db):N0} bytes, {held:N0} in blocks)");
                }
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    long loc = long.Parse(os.Db.ExecScalar($"SELECT id FROM track_location WHERE display_path = '{Path_(5)}';") ?? "0");
                    assert(SmfmStore.Held(os.Dal, loc, out var carrier)?.SequenceEqual(Payload(5)) == true && carrier == "flac", $"{label}: a track's blocks still join to its payload");
                    bool wrote;
                    using (var tx = os.Db.BeginTransaction()) { wrote = SmfmStore.Write(os.Dal, loc, Payload(6), "flac", "t"); tx.Complete(); }
                    assert(wrote && SmfmStore.Held(os.Dal, loc, out _)?.SequenceEqual(Payload(6)) == true, $"{label}: a changed payload is written to the new table");
                }
                assert(Directory.GetFiles(dir, "truedat.db.bak.v8.*").Length == 1, $"{label}: the schema 8 store was kept first, once");
            }
            catch (Exception ex) { assert(false, label + ": " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static long Pages(SqliteDb db) => long.Parse(db.ExecScalar("SELECT (SELECT page_count FROM pragma_page_count) * (SELECT page_size FROM pragma_page_size);") ?? "0");

        static string Content(SqliteDb db)
        {
            var sb = new StringBuilder();
            using var st = db.Prepare("SELECT location_id, seq, tag, bytes, hex(head), hex(data), carrier, read_utc FROM smfm ORDER BY location_id, seq;");
            while (st.Step()) { for (int i = 0; i < 8; i++) sb.Append(st.GetString(i)).Append('|'); sb.Append('\n'); }
            return sb.ToString();
        }
    }
}
