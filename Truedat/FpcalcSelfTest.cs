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
                using (StoreLog.Quiet()) { Stored(assert, root); Packed(assert, root); }
                Limited(assert, root);
                Damaged(assert, root);
            }
            catch (Exception ex) { assert(false, "chromaprint: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool QueryInformationJobObject(IntPtr job, int infoClass, byte[] info, int size, IntPtr returned);

        /// <summary>fpcalc runs in the job that holds the CPU limit, as every other tool does.</summary>
        static void Limited(Action<bool, string> assert, string root)
        {
            if (Fpcalc.Path == null) { Console.WriteLine("  NOT RUN  chromaprint: the CPU limit needs fpcalc.exe beside the test binary"); return; }
            var tone = Path.Combine(root, "tone.wav");
            SafeWriteSelfTest.WriteTone(tone);
            var was = Program._jobHandle;
            var info = new byte[48];   // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION: four 8-byte times, then page faults, then processes ever in the job
            try
            {
                Program._jobHandle = Program.CreateJobObject(IntPtr.Zero, null);
                Fpcalc.Run(tone, out _);
                bool read = QueryInformationJobObject(Program._jobHandle, 1, info, info.Length, IntPtr.Zero);
                assert(read && BitConverter.ToInt32(info, 36) >= 1, $"chromaprint: fpcalc runs under the CPU limit ({BitConverter.ToInt32(info, 36)} processes in the limited job)");
            }
            finally { Program._jobHandle = was; }
        }

        /// <summary>fpcalc ends with an error when it meets bad data, also when it has the whole fingerprint by then. A whole one is
        /// kept; one that stops at the damage is not, and the reason says where.</summary>
        static void Damaged(Action<bool, string> assert, string root)
        {
            var ffmpeg = Path.Combine(ExecutableHost.BaseDirectory, "ffmpeg.exe");
            if (Fpcalc.Path == null || !File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  chromaprint: damaged files need fpcalc.exe and ffmpeg.exe beside the test binary"); return; }
            var good = Path.Combine(root, "good.mp3");
            SmfmCaptureSelfTest.Child(ffmpeg, root, "-v error -f lavfi -i \"aevalsrc=0.4*sin(2*PI*t*(220+40*floor(mod(t*2\\,12)))):d=60:s=44100\" -b:a 128k -y good.mp3", out _, out _);
            var bytes = File.ReadAllBytes(good); var noise = new byte[6000]; new Random(1).NextBytes(noise);
            string Make(string name, byte[] b) { var p = Path.Combine(root, name); File.WriteAllBytes(p, b); return p; }
            var hit = (byte[])bytes.Clone(); Array.Copy(noise, 0, hit, bytes.Length / 2, noise.Length);
            var whole = Fpcalc.Run(good, out var why);
            var junk = Fpcalc.Run(Make("junk.mp3", bytes.Concat(noise).ToArray()), out var junkWhy);
            assert(whole != null && junk != null && junk.Fingerprint == whole.Fingerprint, $"chromaprint: junk after the end of the sound does not cost a file its fingerprint ({why}{junkWhy})");
            var cut = Fpcalc.Run(Make("hit.mp3", hit), out var cutWhy);
            assert(cut == null && (cutWhy ?? "").Contains("bad data at 0:"), $"chromaprint: a fingerprint that stops at bad data is not kept, and the reason says where ({cut?.Fingerprint.Length}; {cutWhy})");
            Fpcalc.Run(Make("noise.mp3", noise), out var noiseWhy);
            assert((noiseWhy ?? "").StartsWith("could not be read"), $"chromaprint: a file that is not sound says so ({noiseWhy})");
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
            using (var st = db.Prepare("SELECT substr(content_hash, 1, 1), field, txt, producer_version, vec, CAST(num AS TEXT) FROM value WHERE producer_key = 'fpcalc' ORDER BY content_hash, field;"))
                while (st.Step()) parts.Add(st.GetString(0) + ":" + st.GetString(1) + "=" + ChromaprintStore.Text(st.GetString(2), st.GetBlob(4)) + "/" + st.GetString(5) + "@" + st.GetString(3));
            return string.Join(" ", parts);
        }

        /// <summary>The fingerprint is kept as the data fpcalc's text encodes, with its length in the same row, and comes back as the same
        /// text. One an earlier build kept as text is turned into that by the next scan; one that would not come back exactly stays text.</summary>
        static void Packed(Action<bool, string> assert, string root)
        {
            var raw = new byte[600]; new Random(7).NextBytes(raw); raw[0] = 1;
            string real = Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            assert(ChromaprintStore.Pack(real)?.SequenceEqual(raw) == true && ChromaprintStore.Text(null, raw) == real, "chromaprint: the text packs to the data it encodes and comes back the same");
            foreach (var odd in new[] { "AQAAfirst", "AQAAsecond", "AQ==", "AQ AA", "", null })
                assert(ChromaprintStore.Pack(odd) == null, $"chromaprint: text that would not come back exactly is not packed ({odd ?? "null"})");

            var dir = Path.Combine(root, "packed"); Directory.CreateDirectory(dir);
            string store = Path.Combine(dir, "truedat.db"), a = Path.Combine(dir, "a.flac"), b = Path.Combine(dir, "b.flac"), c = Path.Combine(dir, "c.flac");
            Scan(store, dir, a, Entry('a', Fp(real, 200.5)));
            Scan(store, dir, b, Entry('b', null)); Scan(store, dir, c, Entry('c', null));
            string One(string sql) { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar(sql) ?? ""; }
            string shape = One("SELECT group_concat(field || ':' || coalesce(length(txt), '-') || ':' || coalesce(length(vec), '-') || ':' || coalesce(num, '-') || coalesce(unit, '-') || ':' || coalesce(dtype, '-'), ' ') FROM value WHERE producer_key = 'fpcalc';");
            assert(shape == "chromaprint.fingerprint:-:600:200.5s:chromaprint", $"chromaprint: one row holds the data and the length ({shape})");

            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
            using (var tx = os.Db.BeginTransaction())   // as the builds before this one wrote them
            {
                foreach (var (key, text, sec) in new[] { ('b', real, 61.0), ('c', "AQAAfirst", 5.0) })
                {
                    string hash = new string(key, 64);
                    os.Dal.UpsertValue(hash, "content_hash:audio-stream-sha256", 0, ChromaprintStore.FingerprintField, "fpcalc", "1.6.0;len120", null, null, text, null, null, null);
                    os.Dal.UpsertValue(hash, "content_hash:audio-stream-sha256", 0, "chromaprint.durationSec", "fpcalc", "1.6.0;len120", null, sec, null, null, null, "s");
                }
                tx.Complete();
            }
            long changed;
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) changed = ChromaprintStore.PackStored(os.Dal);
            string after = One("SELECT group_concat(x, ' ') FROM (SELECT substr(content_hash, 1, 1) || ':' || coalesce(txt, '-') || ':' || coalesce(length(vec), '-') || ':' || coalesce(num, '-') AS x FROM value WHERE producer_key = 'fpcalc' ORDER BY content_hash, field);");
            assert(changed == 2 && after == "a:-:600:200.5 b:-:600:61.0 c:AQAAfirst:-:5.0", $"chromaprint: the rows an earlier build wrote become one row each; what would not come back exactly stays text ({changed}; {after})");
            using (var db = SqliteDb.OpenReadOnly(store))
            using (var st = db.Prepare("SELECT txt, vec FROM value WHERE producer_key = 'fpcalc' AND substr(content_hash, 1, 1) = 'b' AND field = 'chromaprint.fingerprint';"))
                assert(st.Step() && st.GetString(0) == null && ChromaprintStore.Text(st.GetString(0), st.GetBlob(1)) == real, "chromaprint: a converted fingerprint reads back as the text fpcalc gave");
            using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) changed = ChromaprintStore.PackStored(os.Dal);
            assert(changed == 0, $"chromaprint: a converted store is not gone through again ({changed})");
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
            assert(rows == "a:chromaprint.fingerprint=AQAAfirst/200.5@1.6.0;len120",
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
            assert(newer == "a:chromaprint.fingerprint=AQAAsecond/200.5@1.7.0;len120",
                $"chromaprint: a fingerprint from another tool version replaces the earlier one ({newer})");

            // The backfill: by path, outside an analysis.
            int wrote = ChromaprintStore.WriteByPath(store, new Dictionary<string, Fpcalc.Result>(PathComparer.Instance)
            {
                [b] = Fp("AQAAbackfill", 61, "1.7.0"), [Path.Combine(music, "not-stored.flac")] = Fp("AQAAnowhere", 1, "1.7.0"),
            }, "backfill");
            string after = Rows(store);
            assert(wrote == 1 && after.Contains("b:chromaprint.fingerprint=AQAAbackfill/61.0@1.7.0;len120") && !after.Contains("AQAAnowhere"),
                $"chromaprint: a backfilled fingerprint is written for a file the store holds and for no other ({wrote} written; {after})");
            assert(ChromaprintStore.Lacking(store).Count == 0, "chromaprint: and then no file lacks one");
            string run;
            using (var db = SqliteDb.Open(store, create: false))
                run = db.ExecScalar("SELECT r.producer_key || ':' || r.outcome || ':' || r.source FROM value v JOIN run r ON r.id = v.run_id WHERE v.producer_key = 'fpcalc' AND substr(v.content_hash, 1, 1) = 'b';") ?? "";
            assert(run == "fpcalc:ok:backfill", $"chromaprint: the backfill's rows name its own run ({run})");

            // Neither the schema nor the catalog changes for it.
            assert(StoreSchema.CurrentVersion == 8, $"chromaprint: the store's schema is not raised for the fingerprint; v8 is the compact tag tables ({StoreSchema.CurrentVersion})");
            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Contains("a.flac") && !text.Contains("AQAA") && !text.Contains("hromaprint"), "chromaprint: the fingerprint is not in the catalog");
        }
    }
}
