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
    /// tracker's value. Absent means not measured: an older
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
            Relatives(assert);
        }

        // The tempo's octave relatives: what TempoCNN found at half and at double the reported tempo, each with the
        // evidence it holds against the tempo's own. The network is often right about the pulse and an octave out, and no rule
        // over its output picks the octave, so nothing is chosen: the facts are kept for a reader to compare across
        // the octave with. A pair is present together or not at all - absent when the extractor wrote none (an earlier build,
        // or the relative is off the 30-285 scale). They go where a value goes except the sidecar, which nothing reads them from.
        static TrackEntry WithRelatives(char sha)
        {
            var e = Entry(92, 0.75, sha);
            e.Features.TempoHalf = 46; e.Features.TempoHalfStrength = 0.0123;
            e.Features.TempoDouble = 184; e.Features.TempoDoubleStrength = 1.2046;
            return e;
        }

        static void Relatives(Action<bool, string> assert)
        {
            var both = Program.ParseEssentiaOutput("{\"rhythm\":{\"bpm\":91.7,\"bpm_tempocnn\":92,\"bpm_tempocnn_agreement\":0.75,"
                + "\"bpm_tempocnn_half\":46,\"bpm_tempocnn_half_strength\":0.012345,\"bpm_tempocnn_double\":184,\"bpm_tempocnn_double_strength\":1.20456}}");
            assert(both != null && both.TempoHalf == 46 && both.TempoHalfStrength == 0.0123 && both.TempoDouble == 184 && both.TempoDoubleStrength == 1.2046,
                $"tempo-relatives: the parser reads the half and the double with their strengths ({both?.TempoHalf}, {both?.TempoHalfStrength}, {both?.TempoDouble}, {both?.TempoDoubleStrength})");
            assert(both != null && both.Tempo == 92 && both.TempoAgreement == 0.75 && both.Bpm == 91.7, "tempo-relatives: tempo, its agreement and bpm are as they were");
            var offScale = Program.ParseEssentiaOutput("{\"rhythm\":{\"bpm\":150,\"bpm_tempocnn\":150,\"bpm_tempocnn_agreement\":1,"
                + "\"bpm_tempocnn_half\":75,\"bpm_tempocnn_half_strength\":0.5}}");
            assert(offScale != null && offScale.TempoHalf == 75 && offScale.TempoHalfStrength == 0.5 && offScale.TempoDouble == null && offScale.TempoDoubleStrength == null,
                "tempo-relatives: a double off the scale is absent, not 0, and the half beside it stays");
            var earlier = Program.ParseEssentiaOutput("{\"rhythm\":{\"bpm\":91.7,\"bpm_tempocnn\":92,\"bpm_tempocnn_agreement\":0.75}}");
            assert(earlier != null && earlier.Tempo == 92 && earlier.TempoHalf == null && earlier.TempoHalfStrength == null && earlier.TempoDouble == null && earlier.TempoDoubleStrength == null,
                "tempo-relatives: output from a build without them leaves all four absent");
            var torn = Program.ParseEssentiaOutput("{\"rhythm\":{\"bpm\":91.7,\"bpm_tempocnn\":92,\"bpm_tempocnn_agreement\":0.75,\"bpm_tempocnn_half\":46}}");
            assert(torn != null && torn.TempoHalf == null && torn.TempoHalfStrength == null, "tempo-relatives: a relative without its strength is not kept: the pair is whole or absent");
            assert(FieldPrecision.Dp("tempoHalf") == 1 && FieldPrecision.Dp("tempoDouble") == 1 && FieldPrecision.Dp("tempoHalfStrength") == 4 && FieldPrecision.Dp("tempoDoubleStrength") == 4,
                "tempo-relatives: the two tempos are kept like tempo, the two strengths at 4 places");

            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tempo-rel-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (global::Truedat.Store.StoreLog.Quiet())
                {
                    string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                    string with = Path.Combine(music, "with.flac"), without = Path.Combine(music, "without.flac");
                    var catalog = Path.Combine(root, Program.MoodsFileName);
                    Program.SaveResultsForStore(catalog, new ConcurrentDictionary<string, TrackEntry>(new[]
                    {
                        new KeyValuePair<string, TrackEntry>(with, WithRelatives('a')),
                        new KeyValuePair<string, TrackEntry>(without, Entry(92, 0.75, 'b')),
                    }, PathComparer.Instance));
                    string text = File.ReadAllText(catalog);
                    int Count(string key) => text.Split(new[] { "\"" + key + "\":" }, StringSplitOptions.None).Length - 1;
                    assert(Count("tempoHalf") == 1 && Count("tempoHalfStrength") == 1 && Count("tempoDouble") == 1 && Count("tempoDoubleStrength") == 1,
                        $"tempo-relatives: the catalog writes the four for the track that has them and none for the other ({Count("tempoHalf")}, {Count("tempoHalfStrength")}, {Count("tempoDouble")}, {Count("tempoDoubleStrength")})");
                    var back = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    Program.LoadExistingMoodsForStore(catalog, back);
                    bool Same(TrackFeatures f) => f.TempoHalf == 46 && f.TempoHalfStrength == 0.0123 && f.TempoDouble == 184 && f.TempoDoubleStrength == 1.2046;
                    bool None(TrackFeatures f) => f.TempoHalf == null && f.TempoHalfStrength == null && f.TempoDouble == null && f.TempoDoubleStrength == null;
                    assert(back.TryGetValue(with, out var w) && Same(w.Features) && w.Features.Tempo == 92, "tempo-relatives: the catalog reads the four back");
                    assert(back.TryGetValue(without, out var wo) && None(wo.Features) && wo.Features.Tempo == 92, "tempo-relatives: a track written without them reads back without them");

                    var listed = new ITunesTrack { TrackId = 1, Artist = "A", Name = "N", Album = "", Genre = "", Location = with };
                    var hit = Program.RebuildCacheEntry(WithRelatives('a'), listed, DateTime.UtcNow, null, null);
                    assert(Same(hit.Features), "tempo-relatives: a cache hit keeps the four");

                    var cols = global::Truedat.Store.TrackEntryMapper.ContentColumnNames;
                    assert(cols.Contains("tempoHalf") && cols.Contains("tempoHalfStrength") && cols.Contains("tempoDouble") && cols.Contains("tempoDoubleStrength"),
                        "tempo-relatives: the four are columns of the audio description in the store");
                    var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
                    var published = Path.Combine(root, "lib", Program.MoodsFileName);
                    global::Truedat.Store.ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance)
                    {
                        [with] = WithRelatives('a'), [without] = Entry(92, 0.75, 'b'),
                    }, music, "primary", true, "essentia", "tempo-selftest", "fixture", null, null);
                    var publishError = global::Truedat.Store.StoreScan.Publish(store, published, out _);
                    var fromStore = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    if (publishError == null && File.Exists(published)) Program.LoadExistingMoodsForStore(published, fromStore);
                    assert(publishError == null && fromStore.TryGetValue(with, out var sw) && Same(sw.Features), $"tempo-relatives: what the store holds is what it publishes ({publishError?.Message})");
                    assert(fromStore.TryGetValue(without, out var swo) && None(swo.Features), "tempo-relatives: absent stays absent through the store");

                    var sidecar = Path.Combine(root, "lib", "test.mbxs");
                    CatalogSidecar.Write(sidecar, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [with] = WithRelatives('a') });
                    assert(CatalogSidecar.Read(sidecar).Version == 4, "tempo-relatives: the sidecar is still version 4: the relatives are not in it");
                }
            }
            catch (Exception ex) { assert(false, "tempo-relatives: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // The analysis marker (chromaFold) says which rules made a track's values. TempoCNN's fields exist only when the output came
        // from extractor .9 or later, so the marker is read from the output's own build id: 5 from .9 on, 4 from anything older -
        // and --refresh-chroma re-analyzes a track only when the extractor installed now can give it a higher one, so an older
        // extractor never loops over the same tracks.
        static void Marker(Action<bool, string> assert)
        {
            assert(Program.ChromaFoldTempo == 5 && Program.ChromaFoldBeforeTempo == 4,
                $"tempo-marker: 5 is TempoCNN's marker, 4 the one before it ({Program.ChromaFoldTempo}, {Program.ChromaFoldBeforeTempo})");
            int? Stamp(string json) => Program.ParseEssentiaOutput(json)?.ChromaFold;
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.9\"}}}") == 5, "tempo-marker: output from .9 carries 5");
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.10\"}}}") == 6, "tempo-marker: output from .10 carries 6 (a number, not a string compare)");
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.11\"}}}") == 6, "tempo-marker: output from .11 carries 6, so a track .10 analyzed is current");
            assert(Stamp("{\"metadata\":{\"version\":{\"extractor_build\":\"output-x64.8\"}}}") == 4, "tempo-marker: output from .8 carries 4, so a later refresh can fill tempo");
            assert(Stamp("{}") == 4, "tempo-marker: output naming no build carries 4");

            assert(Program.TempoCapableMd5("632eac7021678bc8bab4096a42890e73") && Program.TempoCapableMd5("501b0788433623d3eb1043b7726de305"),
                "tempo-marker: every .9 binary is known to compute TempoCNN, the one with the octave relatives included");
            assert(Program.TempoCapableMd5("136655f07abb984327565059e778d656") && !Program.TempoCapableMd5("192f3cfa530f2f58f04dc2668f4d9643"),
                "tempo-marker: extractor .9 is known to compute TempoCNN, .8 is not");

            bool savedRefresh = Program._refreshChroma; int savedReach = Program._chromaFoldReachable; bool savedRel = Program._relativesReachable;
            try
            {
                Program._refreshChroma = true;
                // An earlier binary of the same extractor build wrote the tempo without its half and double, under the same marker,
                // so the marker alone would take such a track for current. A tempo always has at least one of the two
                // (the half is left out at 57 BPM and under, the double at 149 and over), so "a tempo and neither" is such a track.
                Program._chromaFoldReachable = 5; Program._relativesReachable = true;
                var noRelatives = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5, Tempo = 120, TempoAgreement = 1 };
                var withHalf = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5, Tempo = 160, TempoAgreement = 1, TempoHalf = 80, TempoHalfStrength = 0.2 };
                var withDouble = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5, Tempo = 50, TempoAgreement = 1, TempoDouble = 100, TempoDoubleStrength = 0.2 };
                var noTempo = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5 };
                assert(!Program.HasCurrentFeatures(noRelatives), "tempo-marker: a track at 5 with a tempo and neither relative is analyzed again by --refresh-chroma");
                assert(Program.HasCurrentFeatures(withHalf) && Program.HasCurrentFeatures(withDouble), "tempo-marker: one with either relative is current");
                assert(Program.HasCurrentFeatures(noTempo), "tempo-marker: one with no tempo at all (too short) is current, so it cannot loop");
                Program._relativesReachable = false;
                assert(Program.HasCurrentFeatures(noRelatives), "tempo-marker: with an extractor that does not write the relatives it is left alone, so it cannot loop");
                Program._relativesReachable = true;
                Program._refreshChroma = false;
                assert(Program.HasCurrentFeatures(noRelatives), "tempo-marker: and without --refresh-chroma nothing is analyzed again for it");
                Program._refreshChroma = true;
                var four = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 4 };
                var five = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5 };
                Program._chromaFoldReachable = 5;
                assert(!Program.HasCurrentFeatures(four) && Program.HasCurrentFeatures(five),
                    "tempo-marker: with .9 installed, --refresh-chroma re-analyzes a track at 4 and leaves one at 5");
                Program._chromaFoldReachable = 4;
                assert(Program.HasCurrentFeatures(four), "tempo-marker: with an older extractor it leaves a track at 4 alone, so it cannot loop");
                // .10 installed: --refresh-chroma takes a track at 5 to 6; the rescan a store's upgrade asked for stops at 5
                bool savedForced = Program._rescanForced; int savedCap = Program._refreshMarkerCap;
                Program._chromaFoldReachable = 6; Program._refreshMarkerCap = int.MaxValue;   // no store upgrade's rescan is on
                var done = new TrackFeatures { DynamicRange = 8, LoudnessMomentary = -14, ChromaFold = 5, Tempo = 120, TempoHalf = 60 };
                assert(!Program.HasCurrentFeatures(done), "sound-marker: with .10 installed, --refresh-chroma analyzes a track at 5 again");
                try
                {
                    Program._refreshChroma = false; Program._refreshMarkerCap = int.MaxValue;
                    Program.NoteRescanPending(true, new[] { new TrackEntry { Features = four }, new TrackEntry { Features = done } }, System.IO.TextWriter.Null, null, false);
                    assert(Program._rescanForced && Program._refreshChroma && !Program.HasCurrentFeatures(four) && Program.HasCurrentFeatures(done),
                        "sound-marker: a store upgrade's rescan takes the track at 4 and leaves the one at 5, so the new marker never starts that rescan over");
                }
                finally { Program._rescanForced = savedForced; Program._refreshMarkerCap = savedCap; }
            }
            finally { Program._refreshChroma = savedRefresh; Program._chromaFoldReachable = savedReach; Program._relativesReachable = savedRel; }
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
