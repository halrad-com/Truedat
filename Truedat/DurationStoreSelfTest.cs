using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Truedat.Store;

namespace Truedat
{
    /// <summary>Store schema v7, lengths: a file's lengths are kept per copy with the source of each. The container's length is the
    /// copy row's own fingerprint field; the library's length and the decoded length are rows of track_duration; the view
    /// <c>duration</c> lists all three. A source with nothing to say has no row.</summary>
    internal static class DurationStoreSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "duration-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet())
                {
                    Rows(assert, root);
                    Migration(assert, root);
                }
            }
            catch (Exception ex) { assert(false, "duration-store: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static TrackEntry Entry(char sha, int? containerMs, double? decodedSec) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 }, AnalyzedLengthSec = decodedSec },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            FingerprintV1 = containerMs.HasValue ? new Program.FingerprintV1 { DurationMs = containerMs.Value, FileSize = 1000, Codec = "flac" } : null,
        };

        static string Dump(SqliteDb db, string sql)
        {
            var parts = new List<string>();
            using (var st = db.Prepare(sql))
                while (st.Step()) parts.Add(st.GetString(0) + "=" + st.GetInt64(1));
            return string.Join(",", parts);
        }

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "duration-selftest" : "1", "fixture", null, null);

        static void Rows(Action<bool, string> assert, string root)
        {
            assert(StoreSchema.CurrentVersion >= 7, $"duration-store: the store's schema is version 7 or later, the one that added the lengths ({StoreSchema.CurrentVersion})");

            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string all = Path.Combine(music, "all.flac"), none = Path.Combine(music, "none.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var catalog = Path.Combine(root, "lib", Program.MoodsFileName);
            const string table = "SELECT d.source, d.ms FROM track_duration d JOIN track_location l ON l.id = d.location_id WHERE l.display_path = '{0}' ORDER BY d.source;";
            const string view = "SELECT d.source, d.ms FROM duration d JOIN track_location l ON l.id = d.location_id WHERE l.display_path = '{0}' ORDER BY d.source;";

            Scan(store, music, all, Entry('a', 12350, 12.345));
            Scan(store, music, none, Entry('b', null, null));
            var first = DurationStore.WriteLibrary(store, new Dictionary<string, int>(PathComparer.Instance) { [all] = 12400, [none] = 0, [Path.Combine(music, "not-stored.flac")] = 777 });
            string allTable, allView, noneView, runOk;
            using (var db = SqliteDb.Open(store, create: false))
            {
                allTable = Dump(db, string.Format(table, all));
                allView = Dump(db, string.Format(view, all));
                noneView = Dump(db, string.Format(view, none));
                runOk = db.ExecScalar("SELECT group_concat(d.source || ':' || coalesce(r.producer_key, 'none'), ',') FROM (SELECT * FROM track_duration ORDER BY source) d LEFT JOIN run r ON r.id = d.run_id;") ?? "";
            }
            assert(allTable == "decoded=12345,library=12400", $"duration-store: an analyzed file's decoded length and its library's length are each a row, in milliseconds ({allTable})");
            assert(allView == "container=12350,decoded=12345,library=12400", $"duration-store: the view lists the container's length beside them ({allView})");
            assert(noneView == "", $"duration-store: a source with nothing to say has no row ({noneView})");
            assert(runOk == "decoded:essentia,library:none", $"duration-store: the decoded length names the analysis that measured it; the library's length names no run ({runOk})");
            assert(first.Written == 1 && first.Removed == 0, $"duration-store: the library pass writes a row only for a stored file the library gives a length ({first.Written} written, {first.Removed} removed)");
            var second = DurationStore.WriteLibrary(store, new Dictionary<string, int>(PathComparer.Instance) { [all] = 12400 });
            assert(second.Written == 0 && second.Removed == 0, $"duration-store: a length the store already holds is not written again ({second.Written} written, {second.Removed} removed)");

            // A later arrival that measured nothing (a catalog import of the same file) keeps what was measured.
            Scan(store, music, all, Entry('a', 12350, null), "import");
            string kept;
            using (var db = SqliteDb.Open(store, create: false)) kept = Dump(db, string.Format(table, all));
            assert(kept == "decoded=12345,library=12400", $"duration-store: an arrival that carries no length removes none ({kept})");

            // Analyzed again: the new measurement replaces the old one.
            Scan(store, music, all, Entry('a', 12350, 12.5));
            string again;
            using (var db = SqliteDb.Open(store, create: false)) again = Dump(db, string.Format(table, all));
            assert(again == "decoded=12500,library=12400", $"duration-store: a file analyzed again holds the new decoded length ({again})");

            // Different audio at the same path: lengths of the audio that was there do not stay.
            Scan(store, music, all, Entry('c', 9000, null));
            string replaced;
            using (var db = SqliteDb.Open(store, create: false)) replaced = Dump(db, string.Format(view, all));
            assert(replaced == "container=9000,library=12400", $"duration-store: when a path holds different audio, the length decoded from the earlier audio goes; what the library states stays ({replaced})");
            var gone = DurationStore.WriteLibrary(store, new Dictionary<string, int>(PathComparer.Instance) { [all] = 0 });
            string afterGone;
            using (var db = SqliteDb.Open(store, create: false)) afterGone = Dump(db, string.Format(table, all));
            assert(gone.Removed == 1 && afterGone == "", $"duration-store: a file the library now gives no length loses its library row ({gone.Removed} removed, left '{afterGone}')");

            // A length of zero or less is no length: a header that states one, or a decode that measured none, has no row.
            var neg = Path.Combine(music, "negative.wma"); var zero = Path.Combine(music, "zero.mp3");
            Scan(store, music, neg, Entry('c', -1579, -0.5));
            Scan(store, music, zero, Entry('d', 0, 0.0));
            string negView, zeroView;
            using (var db = SqliteDb.Open(store, create: false)) { negView = Dump(db, string.Format(view, neg)); zeroView = Dump(db, string.Format(view, zero)); }
            assert(negView == "" && zeroView == "", $"duration-store: a negative or zero length from the header or the decode is not a length and has no row ('{negView}', '{zeroView}')");

            // The catalog is unchanged by any of it.
            Scan(store, music, none, Entry('b', 5000, 5.001));
            DurationStore.WriteLibrary(store, new Dictionary<string, int>(PathComparer.Instance) { [none] = 5100 });
            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Contains("\"durationMs\": 5000") || text.Contains("\"durationMs\":5000"), $"duration-store: (fixture) the catalog publishes with the container's length ({publishError?.Message})");
            // As a JSON number value only: a bare substring also matched a timestamp or machine id that happened to hold the digits.
            var leaked = System.Text.RegularExpressions.Regex.Match(text, @":\s*(5001|5100)(?![0-9.])");
            assert(text.Length > 0 && !leaked.Success, $"duration-store: the decoded and library lengths are not in the catalog ({(leaked.Success ? leaked.Value : "none")})");
        }

        static void Migration(Action<bool, string> assert, string root)
        {
            var old = Path.Combine(root, "old", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "old"));
            using (var db = SqliteDb.Open(old, create: true))
            {
                SchemaMigrator.Apply(db, "selftest", 6);
                db.Exec("INSERT INTO store_meta(key, value) VALUES ('selftest.kept', 'yes');");
            }
            string kept, version, hasTable, hasView;
            using (var os = OpenStore.Open(old, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
            {
                kept = os.Dal.MetaGet("selftest.kept") ?? "";
                version = os.Db.ExecScalar("SELECT max(version) FROM schema_version;") ?? "";
                hasTable = os.Db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'track_duration';") ?? "";
                hasView = os.Db.ExecScalar("SELECT count(*) FROM sqlite_master WHERE type = 'view' AND name = 'duration';") ?? "";
            }
            assert(version == StoreSchema.CurrentVersion.ToString() && hasTable == "1" && hasView == "1",
                $"duration-store: a version 6 store is brought to the current version with the lengths table and view when opened (version {version}, table {hasTable}, view {hasView})");
            assert(kept == "yes", "duration-store: and what it held is still there");
            assert(Directory.GetFiles(Path.Combine(root, "old"), "truedat.db.bak.v6.*").Length == 1, "duration-store: with a backup of the version 6 store beside it first");
        }
    }
}
