using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>The Chromaprint fingerprint: reading fpcalc's output, and where the store keeps it.</summary>
    internal static class FpcalcSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Output(assert);
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "fpcalc-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet()) Stored(assert, root);
            }
            catch (Exception ex) { assert(false, "chromaprint: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static void Output(Action<bool, string> assert)
        {
            string v = Fpcalc.ParseVersion("fpcalc version 1.6.0 (FFmpeg Lavc62.11.100 Lavf62.3.100 SwR6.1.100)\r\n");
            assert(v == "1.6.0", $"chromaprint: the tool's version is read from its version line ({v})");
            assert(Fpcalc.ParseVersion("") == "unknown" && Fpcalc.ParseVersion(null) == "unknown", "chromaprint: no version line reads as unknown");
            string pv = Fpcalc.ProducerVersionOf("1.6.0");
            assert(pv == "1.6.0;len" + Fpcalc.LengthSec && Fpcalc.LengthSec == 120, $"chromaprint: the producer version names the tool version and the 120 seconds asked for ({pv})");

            var r = Fpcalc.Parse("{\"duration\": 3600.00, \"fingerprint\": \"AQADtFGS\"}", pv);
            assert(r != null && r.Fingerprint == "AQADtFGS" && r.DurationSec == 3600.0 && r.ProducerVersion == pv,
                $"chromaprint: fpcalc's output gives the fingerprint and the file's length ({r?.Fingerprint}, {r?.DurationSec})");
            assert(Fpcalc.Parse("{\"duration\": 12.5, \"fingerprint\": \"\"}", pv) == null, "chromaprint: an empty fingerprint is no result");
            assert(Fpcalc.Parse("ERROR: could not open the input file", pv) == null && Fpcalc.Parse(null, pv) == null && Fpcalc.Parse("{\"duration\": 1}", pv) == null,
                "chromaprint: output that is not a fingerprint is no result");
        }

        static TrackEntry Entry(char sha, Fpcalc.Result? fp) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            Chromaprint = fp,
        };

        static Fpcalc.Result Fp(string text, double sec, string tool = "1.6.0") => new Fpcalc.Result { Fingerprint = text, DurationSec = sec, ProducerVersion = Fpcalc.ProducerVersionOf(tool) };

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "fpcalc-selftest" : "1", "fixture", null, null);

        static string Rows(string store)
        {
            var parts = new List<string>();
            using (var db = SqliteDb.Open(store, create: false))
            using (var st = db.Prepare("SELECT substr(content_hash, 1, 1), field, coalesce(txt, CAST(num AS TEXT)), producer_version FROM value WHERE producer_key = 'fpcalc' ORDER BY content_hash, field;"))
                while (st.Step()) parts.Add(st.GetString(0) + ":" + st.GetString(1) + "=" + st.GetString(2) + "@" + st.GetString(3));
            return string.Join(" ", parts);
        }

        static void Stored(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var catalog = Path.Combine(root, "lib", Program.MoodsFileName);

            Scan(store, music, a, Entry('a', Fp("AQAAfirst", 200.5)));
            Scan(store, music, b, Entry('b', null));
            string rows = Rows(store);
            assert(rows == "a:chromaprint.durationSec=200.5@1.6.0;len120 a:chromaprint.fingerprint=AQAAfirst@1.6.0;len120",
                $"chromaprint: an analyzed file's fingerprint and the length fpcalc reported are kept under its audio, by tool version; a file with none has no row ({rows})");
            string producer;
            using (var db = SqliteDb.Open(store, create: false)) producer = db.ExecScalar("SELECT kind || ':' || version FROM producer WHERE key = 'fpcalc';") ?? "";
            assert(producer == "analysis:1.6.0;len120", $"chromaprint: fpcalc is a named producer in the store ({producer})");

            var lacking = ChromaprintStore.Lacking(store);
            assert(lacking.Count == 1 && lacking.Contains(b), $"chromaprint: the store lists the files whose audio has no fingerprint ({string.Join(", ", lacking.Select(Path.GetFileName))})");

            // An arrival with no fingerprint (a cache hit, an import) removes none.
            Scan(store, music, a, Entry('a', null), "import");
            assert(Rows(store) == rows, $"chromaprint: an arrival that carries no fingerprint removes none ({Rows(store)})");

            // A newer tool: one fingerprint per audio, the older tool's rows go.
            Scan(store, music, a, Entry('a', Fp("AQAAsecond", 200.5, "1.7.0")));
            string newer = Rows(store);
            assert(newer == "a:chromaprint.durationSec=200.5@1.7.0;len120 a:chromaprint.fingerprint=AQAAsecond@1.7.0;len120",
                $"chromaprint: a fingerprint from another tool version replaces the earlier one ({newer})");

            // The backfill: by path, outside an analysis.
            int wrote = ChromaprintStore.WriteByPath(store, new Dictionary<string, Fpcalc.Result>(PathComparer.Instance)
            {
                [b] = Fp("AQAAbackfill", 61, "1.7.0"), [Path.Combine(music, "not-stored.flac")] = Fp("AQAAnowhere", 1, "1.7.0"),
            }, "backfill");
            string after = Rows(store);
            assert(wrote == 1 && after.Contains("b:chromaprint.fingerprint=AQAAbackfill@1.7.0;len120") && !after.Contains("AQAAnowhere"),
                $"chromaprint: a backfilled fingerprint is written for a file the store holds and for no other ({wrote} written; {after})");
            assert(ChromaprintStore.Lacking(store).Count == 0, "chromaprint: and then no file lacks one");
            string run;
            using (var db = SqliteDb.Open(store, create: false))
                run = db.ExecScalar("SELECT r.producer_key || ':' || r.outcome || ':' || r.source FROM value v JOIN run r ON r.id = v.run_id WHERE v.txt = 'AQAAbackfill';") ?? "";
            assert(run == "fpcalc:ok:backfill", $"chromaprint: the backfill's rows name its own run ({run})");

            // Neither the schema nor the catalog changes for it.
            assert(StoreSchema.CurrentVersion == 8, $"chromaprint: the store's schema is not raised for the fingerprint; v8 is the compact tag tables ({StoreSchema.CurrentVersion})");
            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Contains("a.flac") && !text.Contains("AQAA") && !text.Contains("hromaprint"), "chromaprint: the fingerprint is not in the catalog");
        }
    }
}
