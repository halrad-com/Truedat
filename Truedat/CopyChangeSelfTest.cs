using System;
using System.Collections.Generic;
using System.IO;
using Truedat.Store;

namespace Truedat
{
    /// <summary>Store schema v7, per copy: when its tags were read and by which run (track_copy.tags_read_utc / tags_read_run_id),
    /// and the number of the last change to anything kept for it (track_copy.change_seq, from store_meta 'change_seq'), so a reader
    /// can ask exactly which copies changed since a number it kept. Plus the views present_copy and tag_fact_typed.</summary>
    internal static class CopyChangeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "copychange-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet())
                {
                    Stamps(assert, root);
                    Migration(assert, root);
                }
            }
            catch (Exception ex) { assert(false, "copy-change: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static TrackEntry Entry(char sha, double dance, string? title = "t", bool tagsRead = true) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = title, Bpm = 120, Danceability = dance, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagFacts = tagsRead ? new List<TagFacts.Fact>() : null,
            TagItems = tagsRead ? new List<TagItems.Row>() : null,
            TagFound = tagsRead ? new List<TagMining.Found>() : null,
        };

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "copychange-selftest" : "1", "fixture", null, null);

        static string Q(string store, string sql)
        {
            using var db = SqliteDb.Open(store, create: false);
            return db.ExecScalar(sql) ?? "NULL";
        }

        static string Seq(string store, string path) => Q(store, $"SELECT coalesce(c.change_seq, 'NULL') FROM track_copy c JOIN track_location l ON l.id = c.location_id WHERE l.display_path = '{path}';");

        static void Stamps(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac"), a2 = Path.Combine(music, "copy of a.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));

            Scan(store, music, a, Entry('a', 0.5));
            Scan(store, music, b, Entry('b', 0.7, tagsRead: false), producer: "import");
            string readA = Q(store, $"SELECT (c.tags_read_utc IS NOT NULL) || ':' || (r.producer_key) FROM track_copy c JOIN track_location l ON l.id = c.location_id JOIN run r ON r.id = c.tags_read_run_id WHERE l.display_path = '{a}';");
            string readB = Q(store, $"SELECT coalesce(c.tags_read_utc, 'NULL') FROM track_copy c JOIN track_location l ON l.id = c.location_id WHERE l.display_path = '{b}';");
            assert(readA == "1:essentia", $"copy-change: a copy whose tags were read carries when and the run that read them ({readA})");
            assert(readB == "NULL", $"copy-change: a copy whose tags were not read has no stamp, so a reader can tell 'not read' from 'read, declares none' ({readB})");

            long sa = long.Parse(Seq(store, a)), sb = long.Parse(Seq(store, b));
            assert(sa > 0 && sb > sa, $"copy-change: each changed copy takes the next change number ({sa}, {sb})");
            string counter = Q(store, "SELECT value FROM store_meta WHERE key = 'change_seq';");
            assert(counter == sb.ToString(), $"copy-change: the store keeps the last number given ({counter})");

            Scan(store, music, a, Entry('a', 0.5));
            assert(Seq(store, a) == sa.ToString(), $"copy-change: the same copy arriving unchanged keeps its number ({Seq(store, a)})");

            Scan(store, music, a2, Entry('a', 0.5));
            long s2 = long.Parse(Seq(store, a2));
            Scan(store, music, a, Entry('a', 1.4));
            long sa3 = long.Parse(Seq(store, a)), s2b = long.Parse(Seq(store, a2));
            assert(sa3 > s2 && s2b == sa3, $"copy-change: a new description of the media changes every copy of it ({sa3}, the other copy {s2b})");
            string since = Q(store, $"SELECT group_concat(location_id) FROM (SELECT location_id FROM track_copy WHERE change_seq > {s2} ORDER BY location_id);");
            assert(since.Split(',').Length == 2, $"copy-change: 'changed since N' finds exactly the copies changed after N ({since})");

            string view = Q(store, $"SELECT display_path || '|' || audio_sha256 || '|' || entity_state || '|' || (hostname IS NOT NULL) || '|' || root_role FROM present_copy WHERE display_path = '{b}';");
            assert(view == $"{b}|{new string('b', 64)}|active|1|primary", $"copy-change: present_copy lists a copy with its audio hash, media state, machine and root ({view})");
            string count = Q(store, "SELECT count(*) FROM present_copy;");
            assert(count == "3", $"copy-change: present_copy has one row per present copy ({count})");

            using (var db = SqliteDb.Open(store, create: false))
            {
                var loc = db.ExecScalar($"SELECT id FROM track_location WHERE display_path = '{a}';");
                db.Exec($"INSERT INTO tag_fact(location_id, name, seq, value, source, mapped, updated_utc) VALUES ({loc}, 'isrc', 0, 'X', 'ID3v2.4 TSRC', 1, 'now'), ({loc}, 'DISCOGS_RELEASE_ID', 0, '9', 'ID3v2.4 TXXX', 0, 'now');");
            }
            string typed = Q(store, "SELECT group_concat(name || ':' || coalesce(type, 'NULL') || ':' || mapped, ',') FROM (SELECT * FROM tag_fact_typed ORDER BY name);");
            assert(typed == "DISCOGS_RELEASE_ID:NULL:0,isrc:code:1", $"copy-change: tag_fact_typed gives each fact its declared type and keeps a name with none ({typed})");
        }

        static void Migration(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music2"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac");
            var store = Path.Combine(root, "lib2", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib2"));
            Scan(store, music, a, Entry('a', 0.5));
            using (var db = SqliteDb.Open(store, create: false))
            {
                db.Exec("DROP VIEW present_copy; DROP VIEW tag_fact_typed; DROP INDEX ix_copy_change_seq;");
                db.Exec("ALTER TABLE track_copy DROP COLUMN change_seq; ALTER TABLE track_copy DROP COLUMN tags_read_utc; ALTER TABLE track_copy DROP COLUMN tags_read_run_id;");
            }
            using (var db = SqliteDb.Open(store, create: false)) SchemaMigrator.CompleteCurrent(db);
            string got = Q(store, "SELECT count(*) || ':' || coalesce(max(change_seq), 'NULL') || ':' || coalesce(max(tags_read_utc), 'NULL') FROM present_copy;");
            assert(got == "1:NULL:NULL", $"copy-change: a schema 7 store from an earlier build gains the columns and views, its copies unstamped ({got})");
        }
    }
}
