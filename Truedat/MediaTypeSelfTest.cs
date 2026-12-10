using System;
using System.Collections.Generic;
using System.IO;
using Truedat.Store;

namespace Truedat
{
    /// <summary>Store schema v7: what a media is (file_entity.media_type with its source, the declared list media_type_name,
    /// the view entity_media_type). The place only: nothing here decides a type.</summary>
    internal static class MediaTypeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "mediatype-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet()) Place(assert, root);
            }
            catch (Exception ex) { assert(false, "media-type: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static string Q(string store, string sql)
        {
            using var db = SqliteDb.Open(store, create: false);
            return db.ExecScalar(sql) ?? "NULL";
        }

        static void Place(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "m"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac"), c = Path.Combine(music, "c.flac");
            var store = Path.Combine(root, "l", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "l"));
            TrackEntry E(char sha) => new TrackEntry
            {
                Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Danceability = 0.5 },
                AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
                LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            };
            // a and b are two copies of one media; c is another.
            ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [a] = E('a'), [b] = E('a'), [c] = E('c') },
                music, "primary", true, "essentia", "mediatype-selftest", "fixture", null, null);

            string listed = Q(store, "SELECT group_concat(name, ',') FROM (SELECT name FROM media_type_name ORDER BY name);");
            var want = new List<string>(); foreach (var n in MediaTypes.Names) want.Add(n.Name); want.Sort(StringComparer.Ordinal);
            assert(listed == string.Join(",", want) && want.Contains("audiobook") && want.Contains("music") && want.Contains("podcast"),
                $"media-type: the store lists the types a media can be ({listed})");

            string undecided = Q(store, "SELECT count(*) || ':' || count(media_type) || ':' || count(source) FROM entity_media_type;");
            assert(undecided == "2:0:0", $"media-type: a media nobody has typed shows no type, not 'music' (rows:typed:sourced {undecided}, want 2:0:0)");

            string Seq(string path) => Q(store, $"SELECT coalesce(c.change_seq, 'NULL') FROM track_copy c JOIN track_location l ON l.id = c.location_id WHERE l.display_path = '{path}';");
            string View(string path) => Q(store, "SELECT coalesce(t.media_type, 'NULL') || '/' || coalesce(t.source, 'NULL') FROM entity_media_type t " +
                                                 $"JOIN track_location l ON l.entity_id = t.entity_id WHERE l.display_path = '{path}';");
            string entityA = Q(store, $"SELECT entity_id FROM track_location WHERE display_path = '{a}';");
            long a0 = long.Parse(Seq(a)), b0 = long.Parse(Seq(b)), c0 = long.Parse(Seq(c));

            bool set, again, measuredOver, unknownRefused = false; string unknownSaid = "";
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            {
                using (var tx = os.Db.BeginTransaction()) { set = MediaTypes.Set(os.Dal, entityA, "audiobook", MediaTypes.SourceOperator, "2026-12-09T00:00:00Z"); tx.Complete(); }
                using (var tx = os.Db.BeginTransaction()) { again = MediaTypes.Set(os.Dal, entityA, "audiobook", MediaTypes.SourceOperator, "2026-12-09T00:00:01Z"); tx.Complete(); }
                using (var tx = os.Db.BeginTransaction()) { measuredOver = MediaTypes.Set(os.Dal, entityA, "music", "measured", "2026-12-09T00:00:02Z"); tx.Complete(); }
                try { using (var tx = os.Db.BeginTransaction()) { MediaTypes.Set(os.Dal, entityA, "audio book", MediaTypes.SourceOperator, "2026-12-09T00:00:03Z"); tx.Complete(); } }
                catch (StoreException ex) { unknownRefused = true; unknownSaid = ex.Message; }
            }
            long a1 = long.Parse(Seq(a)), b1 = long.Parse(Seq(b)), c1 = long.Parse(Seq(c));
            assert(set && View(a) == "audiobook/operator" && View(b) == "audiobook/operator" && View(c) == "NULL/NULL",
                $"media-type: a type set for a media shows on every copy of it and on no other (a {View(a)}, b {View(b)}, c {View(c)})");
            assert(a1 > a0 && b1 > b0 && a1 == b1 && c1 == c0,
                $"media-type: setting it is a change for every copy of that media and for no other (a {a0}->{a1}, b {b0}->{b1}, c {c0}->{c1})");
            assert(!again && !measuredOver && View(a) == "audiobook/operator",
                $"media-type: the same type again writes nothing, and a measured type never replaces the operator's (again {again}, measured {measuredOver}, now {View(a)})");
            assert(unknownRefused && unknownSaid.Contains("audiobook") && View(a) == "audiobook/operator",
                $"media-type: a type the store does not list is refused, naming the ones it does ({unknownSaid})");

            bool cleared;
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            using (var tx = os.Db.BeginTransaction()) { cleared = MediaTypes.Clear(os.Dal, entityA, "2026-12-09T00:00:04Z"); tx.Complete(); }
            assert(cleared && View(a) == "NULL/NULL" && long.Parse(Seq(a)) > a1, $"media-type: clearing it returns the media to untyped, as a change ({View(a)})");
        }
    }
}
