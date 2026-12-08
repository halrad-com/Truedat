using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// <c>tempo</c> and <c>tempoAgreement</c>: TempoCNN's tempo (extractor output-x64.9 and later, keys
    /// <c>rhythm.bpm_tempocnn</c> / <c>rhythm.bpm_tempocnn_agreement</c>) kept BESIDE <c>bpm</c>, which stays the beat
    /// tracker's value (operator, 2026-12-08: "make the new one a new field"). Absent means not measured: an older
    /// extractor, a track under one TempoCNN patch (about 12 s), or no patch with any signal — never 0. The two fields go
    /// everywhere a value goes: the parser, the catalog, a cache hit, the store and the sidecar (v4, the hub boots from it).
    /// </summary>
    internal static class TempoFieldsSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Tempo fields: TempoCNN's tempo beside bpm, in the catalog, the store and the sidecar");
            Parser(assert);
            Catalog(assert);
            StoreAndSidecar(assert);
            Marker(assert);
        }

        // The analysis marker (chromaFold) says which rules made a track's values. TempoCNN's fields exist only when the output came
        // from extractor .9 or later, so the marker is read from the output's own build id: 5 from .9 on, 4 from anything older -
        // and --refresh-chroma re-analyzes a track only when the extractor installed now can give it a higher one, so an older
        // extractor never loops over the same tracks.
        static void Marker(Action<bool, string> assert)
        {
            assert(Program.ChromaFoldCurrent == 5 && Program.ChromaFoldBeforeTempo == 4,
                $"tempo-marker: 5 is TempoCNN's marker, 4 the one before it ({Program.ChromaFoldCurrent}, {Program.ChromaFoldBeforeTempo})");
            int? Stamp(string json) => Program.ParseEssentiaOutput(json)?.ChromaFold;
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.9\"}}}") == 5, "tempo-marker: output from .9 carries 5");
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.10\"}}}") == 5, "tempo-marker: and from .10 (a number, not a string compare)");
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.8\"}}}") == 4, "tempo-marker: output from .8 carries 4, so a later refresh can fill tempo");
            assert(Stamp("{}") == 4, "tempo-marker: output naming no build carries 4");

            assert(Program.TempoCapableMd5("136655f07abb984327565059e778d656") && !Program.TempoCapableMd5("192f3cfa530f2f58f04dc2668f4d9643"),
                "tempo-marker: extractor .9 is known to compute TempoCNN, .8 is not");

            bool savedRefresh = Program._refreshChroma; int savedReach = Program._chromaFoldReachable;
            try
            {
                Program._refreshChroma = true;
                var four = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 4 };
                var five = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5 };
                Program._chromaFoldReachable = 5;
                assert(!Program.HasCurrentFeatures(four) && Program.HasCurrentFeatures(five),
                    "tempo-marker: with .9 installed, --refresh-chroma re-analyzes a track at 4 and leaves one at 5");
                Program._chromaFoldReachable = 4;
                assert(Program.HasCurrentFeatures(four), "tempo-marker: with an older extractor it leaves a track at 4 alone, so it cannot loop");
            }
            finally { Program._refreshChroma = savedRefresh; Program._chromaFoldReachable = savedReach; }
        }

        static TrackEntry Entry(double? tempo, double? agreement, char sha) => new TrackEntry
        {
            Features = new TrackFeatures
            {
                Artist = "Fixture", Title = "t", Bpm = 119.9, Tempo = tempo, TempoAgreement = agreement,
                Mfcc = new[] { 1.5, -2.25 }, DynamicRange = 8, LoudnessMomentary = -14,
            },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        static void Parser(Action<bool, string> assert)
        {
            var with = Program.ParseEssentiaOutput("{\"rhythm\":{\"bpm\":119.9,\"bpm_tempocnn\":240,\"bpm_tempocnn_agreement\":0.8125}}");
            assert(with != null && with.Tempo == 240 && with.TempoAgreement == 0.8125,
                $"tempo: the parser reads TempoCNN's tempo and agreement ({with?.Tempo?.ToString() ?? "none"}, {with?.TempoAgreement?.ToString() ?? "none"})");
            assert(with != null && with.Bpm == 119.9, $"tempo: bpm stays the beat tracker's value ({with?.Bpm})");
            var without = Program.ParseEssentiaOutput("{\"rhythm\":{\"bpm\":119.9}}");
            assert(without != null && without.Tempo == null && without.TempoAgreement == null,
                "tempo: an output without TempoCNN's keys leaves both fields absent, not 0");
            assert(FieldPrecision.Dp("tempo") == 1 && FieldPrecision.Dp("tempoAgreement") == 4,
                "tempo: tempo is kept at 1 place like bpm, its agreement at 4 like every 0..1 share");
        }

        static void Catalog(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tempo-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                string measured = Path.Combine(root, "measured.flac"), unmeasured = Path.Combine(root, "unmeasured.flac");
                var catalog = Path.Combine(root, Program.MoodsFileName);
                Program.SaveResultsForStore(catalog, new ConcurrentDictionary<string, TrackEntry>(new[]
                {
                    new KeyValuePair<string, TrackEntry>(measured, Entry(240, 0.8125, 'a')),
                    new KeyValuePair<string, TrackEntry>(unmeasured, Entry(null, null, 'b')),
                }, PathComparer.Instance));
                string text = File.ReadAllText(catalog);
                int tempos = text.Split(new[] { "\"tempo\":" }, StringSplitOptions.None).Length - 1;
                int agreements = text.Split(new[] { "\"tempoAgreement\":" }, StringSplitOptions.None).Length - 1;
                assert(tempos == 1 && agreements == 1, $"tempo: the catalog writes both fields for the measured track and neither for the other ({tempos}, {agreements})");

                var back = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, back);
                assert(back.TryGetValue(measured, out var m) && m.Features.Tempo == 240 && m.Features.TempoAgreement == 0.8125 && m.Features.Bpm == 119.9,
                    "tempo: the catalog reads both back, and bpm beside them");
                assert(back.TryGetValue(unmeasured, out var u) && u.Features.Tempo == null && u.Features.TempoAgreement == null,
                    "tempo: a track written without them reads back without them");

                var listed = new ITunesTrack { TrackId = 1, Artist = "A", Name = "N", Album = "", Genre = "", Location = measured };
                var hit = Program.RebuildCacheEntry(Entry(240, 0.8125, 'a'), listed, DateTime.UtcNow, null, null);
                assert(hit.Features.Tempo == 240 && hit.Features.TempoAgreement == 0.8125, "tempo: a cache hit keeps both");
            }
            catch (Exception ex) { assert(false, "tempo: catalog threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static void StoreAndSidecar(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tempo-store-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (global::Truedat.Store.StoreLog.Quiet())
                {
                    var cols = global::Truedat.Store.TrackEntryMapper.ContentColumnNames;
                    assert(cols.Contains("tempo") && cols.Contains("tempoAgreement"), "tempo: both are columns of the audio description in the store");

                    string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                    string measured = Path.Combine(music, "measured.flac"), unmeasured = Path.Combine(music, "unmeasured.flac");
                    var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
                    var catalog = Path.Combine(root, "lib", Program.MoodsFileName);
                    global::Truedat.Store.ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                    {
                        [measured] = Entry(240, 0.8125, 'a'), [unmeasured] = Entry(null, null, 'b'),
                    }, music, "primary", true, "essentia", "tempo-selftest", "fixture", null, null);
                    var publishError = global::Truedat.Store.StoreScan.Publish(store, catalog, out _);
                    assert(publishError == null, $"tempo: the catalog publishes from the store ({publishError?.Message})");
                    var back = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    if (File.Exists(catalog)) Program.LoadExistingMoodsForStore(catalog, back);
                    assert(back.TryGetValue(measured, out var m) && m.Features.Tempo == 240 && m.Features.TempoAgreement == 0.8125,
                        "tempo: what the store holds is what it publishes");
                    assert(back.TryGetValue(unmeasured, out var u) && u.Features.Tempo == null && u.Features.TempoAgreement == null,
                        "tempo: an absent tempo stays absent through the store");

                    // The sidecar (v4): the v3 record unchanged, then tempo and its agreement, NaN = absent. The hub boots from it,
                    // so a field the model reads must be here too, or a sidecar boot and a catalog boot serve the same track differently.
                    var sidecar = Path.Combine(root, "lib", "test.mbxs");
                    CatalogSidecar.Write(sidecar, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                    {
                        [measured] = Entry(240, 0.8125, 'a'), [unmeasured] = Entry(null, null, 'b'),
                    });
                    var d = CatalogSidecar.Read(sidecar);
                    int im = d.IndexOf(measured), iu = d.IndexOf(unmeasured);
                    assert(d.Version == 4, $"tempo: the sidecar is version 4 ({d.Version})");
                    assert(im >= 0 && d.Tempo.Length == d.TrackCount && d.Tempo[im] == 240f && d.TempoAgreement[im] == 0.8125f,
                        "tempo: the sidecar carries tempo and agreement");
                    assert(iu >= 0 && d.Tempo.Length == d.TrackCount && float.IsNaN(d.Tempo[iu]) && float.IsNaN(d.TempoAgreement[iu]),
                        "tempo: and NaN where they are absent");
                    // The record stride, from two writes that differ by one track: that track adds its record, its chroma and
                    // SMFM floats, and its path (a u16 length and the UTF-8 bytes).
                    var one = Path.Combine(root, "lib", "one.mbxs");
                    CatalogSidecar.Write(one, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [measured] = Entry(240, 0.8125, 'a') });
                    long stride = new FileInfo(sidecar).Length - new FileInfo(one).Length
                        - CatalogSidecar.ChromaFloats * 4 - CatalogSidecar.SmfmSlots * 4 - 2 - System.Text.Encoding.UTF8.GetByteCount(unmeasured);
                    assert(stride == 186, $"tempo: every record is 186 bytes, the v3 178 and two floats ({stride})");
                }
            }
            catch (Exception ex) { assert(false, "tempo: store/sidecar threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

    }
}
