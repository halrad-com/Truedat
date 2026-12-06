using System;
using System.Collections.Generic;
using System.IO;
using Truedat.Store;

namespace Truedat
{
    /// <summary>Store schema v7, track_content.notMeasured: the always-present fields whose saved value is a stand-in because the
    /// extractor gave none (danceability 0.5, loudness -20 and the rest). A comma-separated list of the store's own column names in a
    /// fixed order; empty when every one was measured; NULL when the description was written before the column existed or by
    /// something that measured nothing (a catalog import). Store only: the catalog never carries it.</summary>
    internal static class NotMeasuredSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "notmeasured-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet())
                {
                    Parse(assert);
                    Rows(assert, root);
                    Migration(assert, root);
                }
            }
            catch (Exception ex) { assert(false, "not-measured: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        const string All = "bpm,loudness,spectralCentroid,spectralFlux,danceability,onsetRate,zeroCrossingRate,spectralRms,dissonance,pitchSalience,chordsChangesRate";

        static void Parse(Action<bool, string> assert)
        {
            var empty = Program.ParseEssentiaOutput("{}");
            assert(empty?.NotMeasured == All, $"not-measured: an extractor output with none of the fields lists all eleven, in the declared order ({empty?.NotMeasured ?? "null"})");
            assert(empty?.Danceability == 0.5 && empty?.Loudness == Program.LoudnessWhenNotMeasured, "not-measured: the stand-in values themselves are unchanged");

            const string full = "{\"rhythm\":{\"bpm\":120.5,\"danceability\":1.2,\"onset_rate\":3.1},"
                + "\"lowlevel\":{\"loudness_ebu128\":{\"integrated\":-9.5},\"spectral_centroid\":{\"mean\":1500},\"spectral_flux\":{\"mean\":0.08},"
                + "\"zerocrossingrate\":{\"mean\":0.05},\"spectral_rms\":{\"mean\":0.0},\"dissonance\":{\"mean\":0.4},\"pitch_salience\":{\"mean\":0.6}},"
                + "\"tonal\":{\"chords_changes_rate\":0.1}}";
            var measured = Program.ParseEssentiaOutput(full);
            assert(measured?.NotMeasured == "", $"not-measured: every field supplied gives an empty list, and a supplied 0 (spectralRms) counts as measured ({measured?.NotMeasured ?? "null"})");

            var noTempo = Program.ParseEssentiaOutput(full.Replace("\"bpm\":120.5", "\"bpm\":0"));
            assert(noTempo?.NotMeasured == "bpm", $"not-measured: a bpm of 0 (fewer than two beats found) is no tempo measured ({noTempo?.NotMeasured ?? "null"})");

            var cat = new TrackEntry { Features = new TrackFeatures { Artist = "A", Title = "t", NotMeasured = "danceability" } };
            var ms = new MemoryStream();
            using (var jw = new System.Text.Json.Utf8JsonWriter(ms)) { jw.WriteStartObject(); Program.WriteTrackEntryForStore(jw, "x.flac", cat); jw.WriteEndObject(); }
            string json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            assert(json.Length > 10, $"not-measured: the writer wrote the entry ({json.Length} bytes)");
            assert(json.IndexOf("measured", StringComparison.OrdinalIgnoreCase) < 0, "not-measured: the catalog writer never emits it");
        }

        static TrackEntry Entry(char sha, string? notMeasured, double dance = 0.5) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Danceability = dance, Mfcc = new[] { 1.5, -2.25 }, NotMeasured = notMeasured },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "notmeasured-selftest" : "1", "fixture", null, null);

        static string Held(string store, string path)
        {
            using var db = SqliteDb.Open(store, create: false);
            return db.ExecScalar($"SELECT coalesce(c.notMeasured, 'NULL') FROM track_content c JOIN track_location l ON l.entity_id = c.entity_id WHERE l.display_path = '{path.Replace("'", "''")}';") ?? "no row";
        }

        static void Rows(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac"), c = Path.Combine(music, "c.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));

            Scan(store, music, a, Entry('a', "danceability"));
            Scan(store, music, b, Entry('b', ""));
            Scan(store, music, c, Entry('c', null), producer: "import");
            assert(Held(store, a) == "danceability", $"not-measured: a flagged field is stored by its column name ({Held(store, a)})");
            assert(Held(store, b) == "", $"not-measured: a description with every field measured stores an empty list ({Held(store, b)})");
            assert(Held(store, c) == "NULL", $"not-measured: a description from something that measured nothing stays NULL, unknown ({Held(store, c)})");

            Scan(store, music, a, Entry('a', null), producer: "import");
            assert(Held(store, a) == "danceability", $"not-measured: a later arrival that measured nothing keeps what the analysis recorded ({Held(store, a)})");
            Scan(store, music, a, Entry('a', "", dance: 1.4));
            assert(Held(store, a) == "", $"not-measured: a new analysis replaces the list with its own ({Held(store, a)})");
        }

        static void Migration(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music2"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac");
            var store = Path.Combine(root, "lib2", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib2"));
            Scan(store, music, a, Entry('a', "bpm"));
            using (var db = SqliteDb.Open(store, create: false)) db.Exec("ALTER TABLE track_content DROP COLUMN notMeasured;");
            using (var db = SqliteDb.Open(store, create: false)) SchemaMigrator.CompleteCurrent(db);
            assert(Held(store, a) == "NULL", $"not-measured: a schema 7 store from an earlier build gains the column, its rows unknown ({Held(store, a)})");
        }
    }
}
