using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// Small numbers are kept, not rounded away.
    ///
    /// The extractor hands every value over at full precision. truedat rounds each one to a count of decimal places
    /// before saving it, and a count picked for the wrong size of number throws the value away: beat energy sits near
    /// 0.03 and was kept at two places, so one digit survived. These tests hold each such field to the digits the
    /// extractor gave, hold the stores written before the change to the values they had, and hold the per-track marker
    /// to its job: saying which tracks were analyzed before a change like this one.
    /// </summary>
    internal static class ValuePrecisionSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Value precision: small numbers keep their digits; older stores keep their values; the marker finds older tracks");
            TestParser(assert);
            TestLoudnessIsALevel(assert);
            TestHiresTest(assert);
            TestMarker(assert);
            TestStore(assert);
        }

        static string R(double? d) => d.HasValue ? d.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "none";
        /// <summary>Equal as decimals: the double a rounding produces can sit one step of the last binary digit from the literal.</summary>
        static bool Eq(double? a, double b) => a.HasValue && Math.Abs(a.Value - b) <= Math.Abs(b) * 1e-12;

        // The values are the extractor's own output for the test clips in this repository.
        const string Doc =
            "{\"rhythm\":{\"beats_loudness\":{\"mean\":0.027074832}},"
            + "\"tonal\":{\"chords_number_rate\":0.002317497},"
            + "\"lowlevel\":{\"zerocrossingrate\":{\"stdev\":0.0090817846},"
            + "\"spectral_energy\":{\"mean\":0.035791818,\"stdev\":0.023267221},"
            + "\"spectral_energyband_low\":{\"mean\":4.4034452e-05},\"spectral_energyband_middle_low\":{\"mean\":0.00029295738},"
            + "\"spectral_energyband_middle_high\":{\"mean\":0.0018758193},\"spectral_energyband_high\":{\"mean\":1.436384e-06}}}";

        static void TestParser(Action<bool, string> assert)
        {
            var f = Program.ParseEssentiaOutput(Doc);
            assert(f != null && Eq(f.BeatsLoudness, 0.027075), $"precision: beat energy 0.027074832 is kept as 0.027075, not cut to two places ({R(f?.BeatsLoudness)})");
            assert(f != null && Eq(f.ChordsNumberRate, 0.002317), $"precision: the chord-number rate 0.002317497 is kept as 0.002317 ({R(f?.ChordsNumberRate)})");
            assert(f != null && Eq(f.ZeroCrossingRateStdev, 0.009082), $"precision: the zero-crossing spread 0.0090817846 is kept as 0.009082, the same places as its average ({R(f?.ZeroCrossingRateStdev)})");
            assert(f != null && Eq(f.SpectralEnergyLow, 0.000044034), $"precision: a low-band energy of 0.000044034452 keeps five digits ({R(f?.SpectralEnergyLow)})");
            assert(f != null && Eq(f.SpectralEnergyHigh, 0.000001436), $"precision: a high-band energy of 0.000001436384 keeps four digits ({R(f?.SpectralEnergyHigh)})");
            assert(f != null && Eq(f.SpectralEnergyMidLow, 0.000292957) && Eq(f.SpectralEnergyMidHigh, 0.001875819) && Eq(f.SpectralEnergy, 0.035791818) && Eq(f.SpectralEnergyStdev, 0.023267221),
                $"precision: every energy field keeps the same nine places (mid-low {R(f?.SpectralEnergyMidLow)}, mid-high {R(f?.SpectralEnergyMidHigh)}, whole {R(f?.SpectralEnergy)}, spread {R(f?.SpectralEnergyStdev)})");
        }

        /// <summary><c>loudness</c> is a level in LUFS. The extractor's <c>average_loudness</c> is a different measurement, squeezed
        /// into 0 to 1; it has its own field and is never written where the level belongs.</summary>
        static void TestLoudnessIsALevel(Action<bool, string> assert)
        {
            var measured = Program.ParseEssentiaOutput("{\"lowlevel\":{\"average_loudness\":0.9,\"loudness_ebu128\":{\"integrated\":-14.123456}}}");
            assert(measured != null && measured.Loudness == -14.12 && Eq(measured.AverageLoudness, 0.9),
                $"loudness: the measured level is saved as the level, and the 0-to-1 measurement in its own field (loudness {R(measured?.Loudness)}, averageLoudness {R(measured?.AverageLoudness)})");
            var missing = Program.ParseEssentiaOutput("{\"lowlevel\":{\"average_loudness\":0.9}}");
            assert(missing != null && missing.Loudness == Program.LoudnessWhenNotMeasured && Eq(missing.AverageLoudness, 0.9),
                $"loudness: with no measured level the 0-to-1 measurement is NOT written as the level ({R(missing?.Loudness)}); it stays in its own field ({R(missing?.AverageLoudness)})");
            assert(Program.LoudnessWhenNotMeasured == -20, $"loudness: the stand-in for an unmeasured level is -20 LUFS, the same as when the extractor gave nothing at all ({Program.LoudnessWhenNotMeasured})");
        }

        static TrackEntry Hires(double ratio) => new TrackEntry
        {
            Features = new TrackFeatures { HfEnergyRatio = ratio },
            FingerprintV1 = new Program.FingerprintV1 { Codec = "flac", BitDepth = 24, SampleRate = 96000 },
        };

        static void TestHiresTest(Action<bool, string> assert)
        {
            // The measurement keeps its digits...
            var kept = Program.HfNoValidWindowsOutcome(7e-7, 1.0, "m");
            assert(Eq(kept.Ratio, 0.0000007), $"precision: a high-frequency share of 0.0000007 is kept, not rounded up to 0.000001 ({R(kept.Ratio)})");
            // ...and the test for a fake hi-res file calls only a share under half a millionth upsampled. A value saved at six
            // places passes it when it rounded to zero, which is the same cut.
            assert(Program.IsFakeHires(Hires(4e-7)), "hi-res test: a share under half a millionth is still called upsampled");
            assert(!Program.IsFakeHires(Hires(7e-7)), "hi-res test: a share between half a millionth and a millionth is still not, as before");
            assert(Program.IsFakeHires(Hires(0)) && !Program.IsFakeHires(Hires(0.000001)), "hi-res test: values saved by earlier builds (0 and 0.000001) are judged as they were");
        }

        static TrackEntry Entry(int? marker, double? beat, bool chroma) => new TrackEntry
        {
            Features = new TrackFeatures
            {
                Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 }, DynamicRange = 8, LoudnessMomentary = -14,
                Hpcp12 = chroma ? new[] { 1.0, 0, 0, 0, 0.5, 0, 0, 0.25, 0, 0, 0, 0 } : null,
                BeatsLoudness = beat, ChromaFold = marker,
            },
            AudioStreamSha256 = new string('c', 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        static void TestMarker(Action<bool, string> assert)
        {
            assert(Program.ChromaFoldCurrent == 6, $"marker: this build's value rules are number 6 (6 = averages over the sound only, from extractor .10) ({Program.ChromaFoldCurrent})");
            bool saved = Program._refreshChroma;
            try
            {
                Program._refreshChroma = true;
                assert(!Program.HasCurrentFeatures(Entry(3, 0.03, true).Features), "marker: a track analyzed under the previous rules (3) is found by --refresh-chroma");
                assert(Program.HasCurrentFeatures(Entry(Program.ChromaFoldCurrent, 0.027075, true).Features), "marker: one analyzed by this build is left alone");
                Program._refreshChroma = false;
                assert(Program.HasCurrentFeatures(Entry(2, 0.03, true).Features), "marker: without the switch nothing is re-analyzed for it");
            }
            finally { Program._refreshChroma = saved; }
        }

        static void TestStore(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "precision-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (global::Truedat.Store.StoreLog.Quiet())
                {
                    int schemaNow = global::Truedat.Store.StoreSchema.CurrentVersion;
                    assert(schemaNow >= 6, $"precision-store: the store's schema is version 6 or later, the one that changed the places ({schemaNow})");
                    var changed = FieldPrecision.StoreDpBeforeV6;
                    assert(changed.Count == 10 && changed.TryGetValue("beatsLoudness", out int was) && was == 2 && FieldPrecision.StoreDp("beatsLoudness") == 6,
                        $"precision-store: ten fields hold more places than a version 5 store did, beat energy 2 -> 6 among them ({changed.Count} listed)");
                    assert(FieldPrecision.ScaleAt("beatsLoudness", 5) == 100 && FieldPrecision.ScaleAt("beatsLoudness", 6) == 1000000 && FieldPrecision.ScaleAt("bpm", 5) == FieldPrecision.ScaleAt("bpm", 6),
                        $"precision-store: a version 5 store is read with the scale it was written with ({FieldPrecision.ScaleAt("beatsLoudness", 5)} then, {FieldPrecision.ScaleAt("beatsLoudness", 6)} now)");

                    // The schema script documents the same ten fields and places for anyone who reads the store without this code.
                    string script;
                    using (var rs = typeof(FieldPrecision).Assembly.GetManifestResourceStream("Truedat.Store.Schema.v6.sql"))
                    using (var rd = new StreamReader(rs!)) script = rd.ReadToEnd();
                    int documented = 0, agree = 0;
                    foreach (var line in script.Split('\n'))
                    {
                        var p = line.Trim().TrimStart('-').Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length != 3 || !int.TryParse(p[1], out int before) || !int.TryParse(p[2], out int from6)) continue;
                        documented++;
                        if (changed.TryGetValue(p[0], out int listed) && listed == before && FieldPrecision.StoreDp(p[0]) == from6) agree++;
                    }
                    assert(documented == changed.Count && agree == changed.Count, $"precision-store: v6.sql lists the same fields and places as the code ({documented} listed, {agree} agree, {changed.Count} in code)");

                    // through a store and out again, at the new precision
                    string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                    string track = Path.Combine(music, "a.flac");
                    var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
                    var catalog = Path.Combine(root, "lib", Program.MoodsFileName);
                    global::Truedat.Store.ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [track] = Entry(Program.ChromaFoldCurrent, 0.027075, true) },
                        music, "primary", true, "essentia", "precision-selftest", "fixture", null, null);
                    global::Truedat.Store.StoreScan.Publish(store, catalog, out _);
                    var back = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    if (File.Exists(catalog)) Program.LoadExistingMoodsForStore(catalog, back);
                    assert(back.TryGetValue(track, out var b) && Eq(b.Features.BeatsLoudness, 0.027075), $"precision-store: beat energy goes through the store and comes back whole ({R(b?.Features?.BeatsLoudness)})");

                    // A store as a version 5 build left it: every changed field holds 7 at the old scale.
                    string raw;
                    using (var db = global::Truedat.Store.SqliteDb.Open(store, false))
                    {
                        foreach (var name in changed.Keys) db.Exec($"UPDATE track_content SET \"{name}\" = 7;");
                        global::Truedat.Store.SchemaMigrator.DowngradeToV6ForTest(db);
                        db.Exec("DELETE FROM schema_version WHERE version >= 6;");
                        raw = db.ExecScalar("SELECT beatsLoudness FROM track_content;") ?? "";
                    }
                    assert(raw == "7", $"precision-store: (fixture) the store holds beat energy as a version 5 build wrote 0.07 ({raw})");
                    int wrong = 0; string firstWrong = ""; string version, entity;
                    using (var os = global::Truedat.Store.OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    {
                        version = os.Db.ExecScalar("SELECT max(version) FROM schema_version;") ?? "";
                        entity = os.Db.ExecScalar("SELECT entity_id FROM track_content;") ?? "";
                        var content = os.Dal.ReadContent(entity);
                        foreach (var kv in changed)
                        {
                            long factor = 1; for (int i = kv.Value; i < FieldPrecision.StoreDp(kv.Key); i++) factor *= 10;
                            string stored = os.Db.ExecScalar($"SELECT \"{kv.Key}\" FROM track_content;") ?? "";
                            double was5 = 7.0 / Math.Pow(10, kv.Value);
                            var now = content?.Values[global::Truedat.Store.TrackEntryMapper.ContentIndexOf(kv.Key)] as double?;
                            if (stored != (7 * factor).ToString() || now == null || Math.Abs(now.Value - was5) > was5 * 1e-12)
                            { wrong++; if (firstWrong == "") firstWrong = $"{kv.Key}: stored {stored}, reads {R(now)}, was {R(was5)}"; }
                        }
                    }
                    assert(version == schemaNow.ToString(), $"precision-store: a version 5 store is brought to the current version when opened ({version})");
                    assert(wrong == 0, $"precision-store: and every value in it reads exactly as it did before ({wrong} of {changed.Count} differ; first: {firstWrong})");
                    assert(Directory.GetFiles(Path.Combine(root, "lib"), "truedat.db.bak.v5.*").Length == 1, "precision-store: with a backup of the version 5 store beside it first");

                    // Opening it a second time changes nothing.
                    string again;
                    using (var os = global::Truedat.Store.OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                        again = os.Db.ExecScalar("SELECT beatsLoudness FROM track_content;") ?? "";
                    assert(again == "70000", $"precision-store: a second open does not rescale again ({again})");

                    // A track analyzed again under newer rules: its values differ because the rules did, which is not two measurements
                    // disagreeing. The store takes the new values and writes NO history rows for it — one per changed value per track
                    // was about half a kilobyte a track on a full refresh, and one of them was the marker itself.
                    string HistoryAfter(string name, TrackEntry first, TrackEntry second, string firstBuild = "precision-selftest", string secondBuild = "precision-selftest")
                    {
                        var st = Path.Combine(root, name, "truedat.db"); Directory.CreateDirectory(Path.Combine(root, name));
                        global::Truedat.Store.ImportCommand.ExecuteEntries(st, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [track] = first },
                            music, "primary", true, "essentia", firstBuild, "fixture", null, null);
                        global::Truedat.Store.ImportCommand.ExecuteEntries(st, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [track] = second },
                            music, "primary", true, "essentia", secondBuild, "fixture", null, null);
                        using (var os = global::Truedat.Store.OpenStore.Open(st, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                            return os.Dal.Count("conflict") + " rows, beat energy " + (os.Db.ExecScalar("SELECT beatsLoudness FROM track_content;") ?? "") + ", marker " + (os.Db.ExecScalar("SELECT chromaFold FROM track_content;") ?? "none");
                    }
                    string acrossRules = HistoryAfter("rules", Entry(2, 0.03, true), Entry(Program.ChromaFoldCurrent, 0.027075, true));
                    assert(acrossRules == "0 rows, beat energy 27075, marker " + Program.ChromaFoldCurrent,
                        $"precision-store: a track analyzed again under newer rules takes the new values and writes no history rows ({acrossRules})");
                    string fromUnmarked = HistoryAfter("unmarked", Entry(null, 0.03, true), Entry(Program.ChromaFoldCurrent, 0.027075, true));
                    assert(fromUnmarked == "0 rows, beat energy 27075, marker " + Program.ChromaFoldCurrent,
                        $"precision-store: the same for a track from before the marker existed ({fromUnmarked})");
                    string sameRules = HistoryAfter("same", Entry(Program.ChromaFoldCurrent, 0.027075, true), Entry(Program.ChromaFoldCurrent, 0.031, true));
                    assert(sameRules == "1 rows, beat energy 31000, marker " + Program.ChromaFoldCurrent,
                        $"precision-store: two measurements under the SAME rules that disagree are still kept as history ({sameRules})");
                    // The same when the extractor build changed between the two analyses as well: a refresh of a library first
                    // analyzed with the earlier extractor wrote one row per track.
                    string acrossRulesAndBuilds = HistoryAfter("rules-builds", Entry(2, 0.03, true), Entry(Program.ChromaFoldCurrent, 0.027075, true), "output-x64.7", "output-x64.8");
                    assert(acrossRulesAndBuilds == "0 rows, beat energy 27075, marker " + Program.ChromaFoldCurrent,
                        $"precision-store: newer rules and a newer extractor build together still write no history rows ({acrossRulesAndBuilds})");
                    string acrossBuildsOnly = HistoryAfter("builds", Entry(Program.ChromaFoldCurrent, 0.027075, true), Entry(Program.ChromaFoldCurrent, 0.031, true), "output-x64.7", "output-x64.8");
                    assert(acrossBuildsOnly == "1 rows, beat energy 31000, marker " + Program.ChromaFoldCurrent,
                        $"precision-store: a newer extractor build under the SAME rules that disagrees is still kept as history ({acrossBuildsOnly})");
                    // None of that is printed. What happened to each track is counted in the summary and written to the --audit log;
                    // a line per track on the console, some of them labeled as warnings, told the reader nothing to act on.
                    var said = new List<string>(); var sinkWas = global::Truedat.Store.StoreLog.Sink; var thresholdWas = global::Truedat.Store.StoreLog.Threshold;
                    try
                    {
                        global::Truedat.Store.StoreLog.Sink = said.Add; global::Truedat.Store.StoreLog.SetVerbose(false);
                        HistoryAfter("console-rules", Entry(2, 0.03, true), Entry(Program.ChromaFoldCurrent, 0.027075, true), "output-x64.7", "output-x64.8");
                        HistoryAfter("console-same", Entry(Program.ChromaFoldCurrent, 0.027075, true), Entry(Program.ChromaFoldCurrent, 0.031, true));
                        HistoryAfter("console-builds", Entry(Program.ChromaFoldCurrent, 0.027075, true), Entry(Program.ChromaFoldCurrent, 0.031, true), "output-x64.7", "output-x64.8");
                    }
                    finally { global::Truedat.Store.StoreLog.Sink = sinkWas; global::Truedat.Store.StoreLog.Threshold = thresholdWas; }
                    assert(said.Count == 0, $"precision-store: storing tracks and analyzing them again prints nothing to the console by default ({said.Count} line(s); first: {(said.Count > 0 ? said[0] : "none")})");

                    // A migration that fails part way leaves the store as it was: version 5, old values, nothing half-rescaled.
                    using (var db = global::Truedat.Store.SqliteDb.Open(store, false))
                    {
                        db.Exec("UPDATE track_content SET beatsLoudness = 7;");
                        global::Truedat.Store.SchemaMigrator.DowngradeToV6ForTest(db);
                        db.Exec("DELETE FROM schema_version WHERE version >= 6;");
                    }
                    string failure = "";
                    global::Truedat.Store.SchemaV6Migration.FailAfterRescaleForTest = true;
                    try { using (global::Truedat.Store.OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { } }
                    catch (Exception ex) { failure = ex.GetType().Name; }
                    finally { global::Truedat.Store.SchemaV6Migration.FailAfterRescaleForTest = false; }
                    string heldAfterFailure, versionAfterFailure;
                    using (var db = global::Truedat.Store.SqliteDb.Open(store, false))
                    {
                        heldAfterFailure = db.ExecScalar("SELECT beatsLoudness FROM track_content;") ?? "";
                        versionAfterFailure = db.ExecScalar("SELECT max(version) FROM schema_version;") ?? "";
                    }
                    assert(failure != "" && heldAfterFailure == "7" && versionAfterFailure == "5",
                        $"precision-store: a migration that fails after rescaling changes nothing — still version 5 with the old value (threw {(failure == "" ? "nothing" : failure)}, holds {heldAfterFailure}, version {versionAfterFailure})");

                    // The marker travels with the values it describes: an older value of beat energy, arriving without a marker
                    // and without chroma, replaces the stored one and must not keep the stored marker.
                    var store2 = Path.Combine(root, "lib2", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib2"));
                    var catalog2 = Path.Combine(root, "lib2", Program.MoodsFileName);
                    global::Truedat.Store.ImportCommand.ExecuteEntries(store2, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [track] = Entry(Program.ChromaFoldCurrent, 0.027075, false) },
                        music, "primary", true, "essentia", "precision-selftest", "fixture", null, null);
                    global::Truedat.Store.ImportCommand.ExecuteEntries(store2, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [track] = Entry(null, 0.09, false) },
                        music, "primary", true, "import", "1", "fixture", null, null);
                    global::Truedat.Store.StoreScan.Publish(store2, catalog2, out _);
                    var after = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    if (File.Exists(catalog2)) Program.LoadExistingMoodsForStore(catalog2, after);
                    after.TryGetValue(track, out var replaced);
                    bool tookOlder = Eq(replaced?.Features?.BeatsLoudness, 0.09);
                    assert(tookOlder, $"precision-store: (fixture) the imported beat energy replaced the stored one ({R(replaced?.Features?.BeatsLoudness)})");
                    assert(tookOlder && replaced!.Features.ChromaFold == null,
                        $"precision-store: a value replaced by one that carries no marker is left unmarked ({replaced?.Features?.ChromaFold?.ToString() ?? "none"})");
                }
            }
            catch (Exception ex) { assert(false, "precision-store: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
