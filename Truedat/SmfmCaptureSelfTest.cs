using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Schema 8: a copy's SMFM payload is kept block by block, every byte, when SMFM is read and a store is in force — the
    /// blocks the catalog decodes and the ones not yet understood alike, so they can be studied without reading the files again.
    /// </summary>
    internal static class SmfmCaptureSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: the SMFM payload is kept block by block, byte for byte");
            TestSplit(assert);
            TestStore(assert);
            TestCapture(assert);
            TestAnalysisView(assert);
        }

        /// <summary>The analysis view gives each present copy its media's values as plain numbers: what was imported comes back,
        /// so every divisor in the view matches the scale the store wrote at.</summary>
        static void TestAnalysisView(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                var e = Entry(false, null);
                var f = e.Features;
                f.Bpm = 112.7; f.Tempo = 155; f.TempoAgreement = 0.1556; f.TempoHalf = 78; f.TempoHalfStrength = 0.4321; f.TempoDouble = 226; f.TempoDoubleStrength = 1.2345;
                f.Key = "A"; f.Mode = "minor"; f.Loudness = -9.87; f.Danceability = 1.2345; f.ChromaFold = 5;
                Import(store, e);
                using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                string row = os.Db.ExecScalar("SELECT tempo || '|' || tempoAgreement || '|' || tempoHalf || '|' || tempoHalfStrength || '|' || tempoDouble || '|' || tempoDoubleStrength || '|' || bpm || '|' || key || '|' || mode || '|' || loudness || '|' || danceability || '|' || chromaFold FROM analysis;") ?? "";
                assert(row == "155.0|0.1556|78.0|0.4321|226.0|1.2345|112.7|A|minor|-9.87|1.2345|5", $"analysis view: each value as imported, at its own scale ({row})");
                assert(os.Db.ExecScalar("SELECT count(*) FROM analysis;") == "1", "analysis view: one row per present copy");
            }
            catch (Exception ex) { assert(false, "analysis view: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static readonly byte[] Magic = Encoding.ASCII.GetBytes("STAEMMLW");

        static byte[] Block(string tag, byte[] data, byte unknown = 7)
        {
            var b = new List<byte>(Encoding.ASCII.GetBytes(tag));
            b.AddRange(Magic);
            b.AddRange(new byte[] { 0, 0, 0, unknown });
            int n = data.Length;
            b.AddRange(new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n });
            b.AddRange(data);
            return b.ToArray();
        }

        static byte[] Bytes(int n, int seed) => Enumerable.Range(0, n).Select(i => (byte)(i * 31 + seed)).ToArray();

        /// <summary>A payload in the shape a tagger writes: GBPM, STMO, the blocks not decoded, a tag given twice, and a tail.</summary>
        internal static byte[] Payload(byte[]? tail = null)
        {
            var gbpm = BitConverter.GetBytes(120.5f); Array.Reverse(gbpm);
            var p = new List<byte>();
            p.AddRange(Block("GBPM", gbpm));
            p.AddRange(Block("STMO", Bytes(160, 3)));
            p.AddRange(Block("STBF", Bytes(36, 5)));
            p.AddRange(Block("STHF", Bytes(160, 9)));
            p.AddRange(Block("STSA", Bytes(8, 1)));
            p.AddRange(Block("STMM", Bytes(3000, 2)));
            p.AddRange(Block("STMM", Bytes(4, 4), unknown: 9));
            if (tail != null) p.AddRange(tail);
            return p.ToArray();
        }

        static void TestSplit(Action<bool, string> assert)
        {
            var payload = Payload(tail: new byte[] { 1, 2, 3 });
            var blocks = SmfmReader.SplitBlocks(payload);
            assert(string.Join(",", blocks.Select(b => b.Tag)) == "GBPM,STMO,STBF,STHF,STSA,STMM,STMM,", $"smfm: every block in file order, a tag given twice kept twice, an unreadable tail last ({string.Join(",", blocks.Select(b => b.Tag))})");
            assert(SmfmReader.JoinBlocks(blocks).SequenceEqual(payload), "smfm: the blocks join back to the payload byte for byte");
            assert(blocks[6].Head[11] == 9 && blocks[5].Head[11] == 7, "smfm: each block keeps the bytes between its tag and its length");
            var odd = new byte[] { (byte)'X', (byte)'X', 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 };
            var oddBlocks = SmfmReader.SplitBlocks(odd);
            assert(oddBlocks.Count == 1 && oddBlocks[0].Tag == "" && SmfmReader.JoinBlocks(oddBlocks).SequenceEqual(odd), "smfm: a payload with an unknown writer is kept whole as one part");
            var cut = Payload().Take(Payload().Length - 10).ToArray();
            assert(SmfmReader.JoinBlocks(SmfmReader.SplitBlocks(cut)).SequenceEqual(cut), "smfm: a block whose length runs past the end is kept as data, nothing lost");
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "smfm-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        static TrackEntry Entry(bool read, byte[]? payload) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = "t", Bpm = 120 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string('c', 64),
            SmfmRead = read, SmfmPayload = payload, SmfmCarrier = payload != null ? "flac" : null,
        };

        static void Import(string store, TrackEntry e) => ImportCommand.ExecuteEntries(store,
            new Dictionary<string, TrackEntry>(PathComparer.Instance) { [@"D:\music\a.flac"] = e }, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

        static void TestStore(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                var payload = Payload(tail: new byte[] { 9, 9 });
                Import(store, Entry(true, payload));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    long loc = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location LIMIT 1;") ?? "0");
                    string tags = os.Db.ExecScalar("SELECT group_concat(tag, ',') FROM (SELECT tag FROM smfm WHERE location_id = " + loc + " ORDER BY seq);") ?? "";
                    assert(tags == "GBPM,STMO,STBF,STHF,STSA,STMM,STMM,", $"smfm store: the view lists every block in order ({tags})");
                    assert(os.Db.ExecScalar("SELECT bytes FROM smfm WHERE location_id = " + loc + " AND tag = 'STMM' ORDER BY seq LIMIT 1;") == "3000", "smfm store: the view gives each block's size");
                    assert(os.Db.ExecScalar("SELECT carrier || ' ' || bytes FROM smfm_copy WHERE location_id = " + loc + ";") == "flac " + payload.Length, "smfm store: the carrier and the payload's length per copy");
                    var held = SmfmStore.Held(os.Dal, loc, out var carrier);
                    assert(held != null && held.SequenceEqual(payload) && carrier == "flac", "smfm store: the rows give the payload back byte for byte");
                    bool same;
                    using (var tx = os.Db.BeginTransaction()) { same = SmfmStore.Write(os.Dal, loc, payload, "flac", "t"); tx.Complete(); }
                    assert(!same, "smfm store: the same payload again writes nothing");
                }
                var changed = Payload();
                Import(store, Entry(true, changed));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(SmfmStore.Held(os.Dal, long.Parse(os.Db.ExecScalar("SELECT id FROM track_location LIMIT 1;") ?? "0"), out _)?.SequenceEqual(changed) == true, "smfm store: a changed payload replaces the copy's blocks whole");
                Import(store, Entry(false, null));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Db.ExecScalar("SELECT count(*) FROM smfm;") == "7", "smfm store: a copy not read this run keeps its blocks");
                Import(store, Entry(true, null));
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    assert(os.Db.ExecScalar("SELECT count(*) FROM smfm;") == "0" && os.Db.ExecScalar("SELECT count(*) FROM smfm_copy;") == "0", "smfm store: a read that finds none removes them");
            }
            catch (Exception ex) { assert(false, "smfm store: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>A FLAC carrying the payload in an APPLICATION block, as Sony's tagger writes it.</summary>
        static byte[] Flac(byte[] payload)
        {
            var f = new List<byte>(Encoding.ASCII.GetBytes("fLaC"));
            f.AddRange(new byte[] { 0, 0, 0, 34 }); f.AddRange(new byte[34]);                 // STREAMINFO
            int n = payload.Length + 4;
            f.AddRange(new byte[] { 0x80 | 2, (byte)(n >> 16), (byte)(n >> 8), (byte)n });  // last block: APPLICATION
            f.AddRange(Encoding.ASCII.GetBytes("SMFM"));
            f.AddRange(payload);
            return f.ToArray();
        }

        static void TestCapture(Action<bool, string> assert)
        {
            var dir = NewDir();
            bool wasOff = Program._noSmfm;
            try
            {
                var payload = Payload();
                var path = Path.Combine(dir, "a.flac");
                File.WriteAllBytes(path, Flac(payload));
                var read = SmfmReader.ReadPayload(path, out var carrier);
                assert(read != null && read.SequenceEqual(payload) && carrier == "flac", "smfm capture: the payload is read from a FLAC exactly");
                assert(SmfmReader.TryRead(path)?.Bpm == 120.5f, "smfm capture: the catalog's tempo read is unchanged");

                Program._noSmfm = true;
                var off = new TrackEntry();
                Program.ReadSmfmInto(off, path);
                assert(!off.SmfmRead && off.SmfmPayload == null, "smfm capture: SMFM off reads nothing, so the store keeps what it holds");
                Program._noSmfm = false;
                var on = new TrackEntry();
                Program.ReadSmfmInto(on, path);
                assert(on.SmfmRead && on.SmfmPayload?.SequenceEqual(payload) == true && on.SmfmCarrier == "flac", "smfm capture: SMFM on reads the payload for the store");
                var none = new TrackEntry();
                Program.ReadSmfmInto(none, Path.Combine(dir, "none.flac"));
                assert(none.SmfmRead && none.SmfmPayload == null, "smfm capture: a file with no payload is read as having none");
            }
            catch (Exception ex) { assert(false, "smfm capture: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Program._noSmfm = wasOff; try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
