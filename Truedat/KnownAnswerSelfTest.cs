using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// Loudness and spectral values against answers known before anything is measured: generated audio goes through the real
    /// command line and the installed extractor, and the saved values are compared with the published EBU answers (Tech 3341,
    /// Tech 3342) and with what each value's definition gives for a tone, for white noise, and for a tone with silence around it.
    /// </summary>
    internal static class KnownAnswerSelfTest
    {
        const int Rate = 44100, N = 2048;
        const double Bin = 22050.0 / 1024;

        static double Amp(double db) => Math.Pow(10, db / 20);
        static float[] Tone(double hz, params (double Db, double Seconds)[] parts)
        {
            var o = new List<float>();
            foreach (var (db, s) in parts) { int n = (int)(s * Rate); for (int i = 0; i < n; i++) o.Add(db <= -200 ? 0f : (float)(Amp(db) * Math.Sin(2 * Math.PI * hz * i / Rate + 0.3))); }
            return o.ToArray();
        }
        /// <summary>A major triad of plain tones, with silence (digital zero) before, inside and after it.</summary>
        internal static float[] Chord(double before, double gap, double after)
        {
            var o = new List<float>();
            void Zero(double s) { for (int i = 0; i < (int)(s * Rate); i++) o.Add(0f); }
            void Play(double s)
            {
                for (int i = 0; i < (int)(s * Rate); i++)
                { double t = i / (double)Rate, v = 0; foreach (var hz in new[] { 261.63, 329.63, 392.00 }) v += 0.1 * Math.Sin(2 * Math.PI * hz * t); o.Add((float)v); }
            }
            Zero(before); Play(15); Zero(gap); Play(15); Zero(after);
            return o.ToArray();
        }
        static float[] White(double db, double seconds)
        {
            var r = new Random(7); var o = new float[(int)(seconds * Rate)];
            for (int i = 0; i < o.Length; i++) o[i] = (float)(Amp(db) * Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble()));
            return o;
        }
        /// <summary>The same samples in both channels, 32-bit float.</summary>
        internal static void WriteWav(string path, float[] x)
        {
            using var w = new BinaryWriter(File.Create(path));
            int bytes = x.Length * 8;
            w.Write(0x46464952); w.Write(36 + bytes); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
            w.Write((short)3); w.Write((short)2); w.Write(Rate); w.Write(Rate * 8); w.Write((short)8); w.Write((short)32);
            w.Write(0x61746164); w.Write(bytes);
            foreach (var v in x) { w.Write(v); w.Write(v); }
        }

        /// <summary>The rule itself, on frames written out here: what counts as silent, and what is left alone.</summary>
        static void OverSound(Action<bool, string> assert)
        {
            TrackFeatures Saved() => new TrackFeatures { HpcpEntropy = 1.1, HpcpEntropyStdev = 1.2, HpcpCrest = 7.7 };
            var f = Saved();
            assert(ChromaOverSound.Apply(f, new[] { 0f, 2f, 4f, 0f }, new[] { 0f, 10f, 14f, 0f }) && f.HpcpEntropy == 3 && f.HpcpEntropyStdev == 1 && f.HpcpCrest == 12,
                $"chroma over the sound: silent frames leave the averages (entropy {f.HpcpEntropy}, spread {f.HpcpEntropyStdev}, crest {f.HpcpCrest})");
            f = Saved();
            assert(ChromaOverSound.Apply(f, new[] { 2f, 4f }, new[] { 10f, 14f }) && f.HpcpEntropy == 1.1 && f.HpcpEntropyStdev == 1.2 && f.HpcpCrest == 7.7,
                "chroma over the sound: a track with no silent frame keeps the extractor's own values");
            f = Saved();
            assert(ChromaOverSound.Apply(f, new[] { 0f, 4f }, new[] { 36f, 14f }) && f.HpcpEntropy == 1.1,
                "chroma over the sound: a frame of one single note (entropy 0, crest not 0) is sound");
            f = Saved();
            assert(ChromaOverSound.Apply(f, new[] { 0f, 0f }, new[] { 0f, 0f }) && f.HpcpEntropy == 1.1,
                "chroma over the sound: a track with no sound at all keeps the extractor's own values");
            assert(!ChromaOverSound.Apply(Saved(), new[] { 0f, 4f }, new[] { 14f }) && !ChromaOverSound.Apply(Saved(), new float[0], new float[0]),
                "chroma over the sound: frames that do not match, or none, are a failure, never a guess");
            f = Saved();
            assert(ChromaOverSound.Correct(f, null) != null && ChromaOverSound.Correct(f, typeof(Program).Assembly.Location) != null && f.HpcpEntropy == 1.1,
                "chroma over the sound: a frames file that is missing, or not one, gives a reason");
        }

        internal static void Run(Action<bool, string> assert)
        {
            OverSound(assert);
            Console.WriteLine("Known answers: loudness and spectral values against the EBU test signals and their own definitions");
            var exe = typeof(Program).Assembly.Location;
            var extractor = Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe");
            if (!File.Exists(extractor)) { Console.WriteLine("  NOT RUN  known answers: needs essentia_streaming_extractor_music.exe beside the test binary"); return; }
            if (!Program.AveragesSoundOnly(extractor)) { Console.WriteLine("  NOT RUN  known answers: the extractor beside the test binary is older than output-x64.10"); return; }
            var root = Path.Combine(SelfTestTemp.Root, "known-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            void Near(string what, double? got, double want, double within)
            {
                bool ok = got.HasValue && Math.Abs(got.Value - want) <= within; if (!ok) keep = true;
                assert(ok, $"known answer: {what} is {want:0.######} (got {(got.HasValue ? got.Value.ToString("0.#########") : "nothing")}, allowed {within:0.######})");
            }
            try
            {
                var music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                var signals = new Dictionary<string, float[]>
                {
                    ["ebu1"] = Tone(1000, (-23, 20)), ["ebu2"] = Tone(1000, (-33, 20)), ["ebu3"] = Tone(1000, (-36, 10), (-23, 60), (-36, 10)),
                    ["ebu5"] = Tone(1000, (-26, 20), (-20, 20.1), (-26, 20)),
                    ["lra1"] = Tone(1000, (-20, 20), (-30, 20)), ["lra2"] = Tone(1000, (-20, 20), (-15, 20)), ["lra3"] = Tone(1000, (-40, 20), (-20, 20)),
                    ["lra4"] = Tone(1000, (-50, 20), (-35, 20), (-20, 20), (-35, 20), (-50, 20)),
                    ["low30"] = Tone(30, (-12, 20)), ["low100"] = Tone(100, (-12, 20)), ["high5000"] = Tone(5000, (-20, 20)),
                    ["quiet"] = Tone(1000, (-300, 10), (-23, 20), (-300, 10)), ["white"] = White(-20, 30),
                    ["chord"] = Chord(0, 0, 0), ["chordquiet"] = Chord(6, 4, 20),
                };
                foreach (var s in signals) WriteWav(Path.Combine(music, s.Key + ".wav"), s.Value);
                var catalog = Path.Combine(root, "mbxmoods.json");
                var log = SmfmCaptureSelfTest.Child(exe, root, "--no-config --no-store --folder \"" + music + "\" --moods \"" + catalog + "\" -p 4", out int exit, out _);
                File.WriteAllText(Path.Combine(root, "run.log"), log);
                var held = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                if (File.Exists(catalog)) Program.LoadExistingMoodsForStore(catalog, held);
                if (exit != 0 || held.Count != signals.Count) { keep = true; assert(false, $"known answer: every signal is analyzed (exit {exit}, {held.Count} of {signals.Count})"); return; }
                TrackFeatures F(string name) => held.First(kv => Path.GetFileNameWithoutExtension(kv.Key) == name).Value.Features;

                // EBU Tech 3341 cases 1, 2, 3 and 5; Tech 3342 cases 1 to 4
                Near("loudness of EBU 3341 case 1", F("ebu1").Loudness, -23, 0.1);
                Near("loudness of EBU 3341 case 2", F("ebu2").Loudness, -33, 0.1);
                Near("loudness of EBU 3341 case 3", F("ebu3").Loudness, -23, 0.1);
                Near("loudness of EBU 3341 case 5", F("ebu5").Loudness, -23, 0.1);
                Near("loudness range of EBU 3342 case 1", F("lra1").DynamicRange, 10, 0.1);
                Near("loudness range of EBU 3342 case 2", F("lra2").DynamicRange, 5, 0.1);
                Near("loudness range of EBU 3342 case 3", F("lra3").DynamicRange, 20, 0.1);
                Near("loudness range of EBU 3342 case 4", F("lra4").DynamicRange, 15, 0.1);
                // BS.1770's own weighting at low frequencies: what the filter's formula gives for a -12 dBFS tone
                Near("loudness of a 30 Hz tone", F("low30").Loudness, -21.00, 0.05);
                Near("loudness of a 100 Hz tone", F("low100").Loudness, -13.82, 0.05);
                Near("momentary loudness of a steady tone", F("ebu1").LoudnessMomentary, -23, 0.1);
                Near("short-term loudness of a steady tone", F("ebu1").LoudnessShortTerm, -23, 0.1);
                // The windows at each end hold only part of the tone, and the last holds only the filter's tail, at -68, just over the
                // gate. Both answers are from a separate BS.1770 calculation in double precision (2026-12-11).
                Near("momentary loudness of a tone between silences", F("quiet").LoudnessMomentary, -23.31, 0.05);
                Near("short-term loudness of a tone between silences", F("quiet").LoudnessShortTerm, -24.03, 0.05);
                Near("replay gain of a tone 10 dB quieter, less the louder one's", F("ebu2").ReplayGain - F("ebu1").ReplayGain, 10, 0.02);
                Near("dynamic complexity of two levels 10 dB apart", F("lra1").DynamicComplexity, 5, 0.05);
                Near("dynamic complexity of two levels 20 dB apart", F("lra3").DynamicComplexity, 10, 0.05);
                Near("dynamic complexity of a steady tone", F("ebu1").DynamicComplexity, 0, 0.01);

                // A tone: where it is, how much there is of it, and in which band. The window's power is worked out here.
                double power = 0, sum = 0; var w = new double[N];
                for (int i = 0; i < N; i++) { w[i] = .44959 - .49364 * Math.Cos(2 * Math.PI * i / (N - 1)) + .05677 * Math.Cos(4 * Math.PI * i / (N - 1)); sum += Math.Abs(w[i]); }
                for (int i = 0; i < N; i++) power += Math.Pow(w[i] * 2 / sum, 2);
                void ToneIs(string name, double hz, double db)
                {
                    var f = F(name); double a = Amp(db + (f.ReplayGain ?? 0) + 6), energy = N * a * a / 4 * power;
                    Near($"{name}: spectral centroid", f.SpectralCentroid, hz, 1);
                    Near($"{name}: spectral rolloff", f.SpectralRolloff, hz, 1.5 * Bin);
                    Near($"{name}: zero-crossing rate", f.ZeroCrossingRate, 2 * hz / Rate, 0.001);
                    Near($"{name}: spectral energy over its definition", f.SpectralEnergy / energy, 1, 0.02);
                    Near($"{name}: spectral RMS over its definition", f.SpectralRms / Math.Sqrt(energy / 1025), 1, 0.02);
                    Near($"{name}: high-frequency content per unit of energy", f.Hfc / f.SpectralEnergy, hz, hz * 0.01);
                    Near($"{name}: share of the energy in its own band", (hz < 4000 ? f.SpectralEnergyMidHigh : f.SpectralEnergyHigh) / f.SpectralEnergy, 1, 0.002);
                    Near($"{name}: number of spectral peaks", f.SpectralComplexity, 1, 0.02);
                }
                ToneIs("ebu1", 1000, -23);
                ToneIs("high5000", 5000, -20);
                // The same tone with as much silence around it measures the same: an average is over the sound
                ToneIs("quiet", 1000, -23);
                Near("quiet: spread of the centroid over time", F("quiet").SpectralCentroidStdev, 0, 5);

                // A chord is as plain and as peaked with 30 s of silence around it as without: a silent frame has no notes, so it counts in neither
                var c = F("chord"); var q = F("chordquiet");
                Near("chroma entropy of a chord with silence around it, over the chord's own", q.HpcpEntropy / c.HpcpEntropy, 1, 0.02);
                Near("chroma crest of a chord with silence around it, over the chord's own", q.HpcpCrest / c.HpcpCrest, 1, 0.02);
                Near("spread of the chroma entropy of a chord with silence around it, less the chord's own", q.HpcpEntropyStdev - c.HpcpEntropyStdev, 0, 0.2);

                // White noise: equal power in every bin, so each answer is a count of bins
                var n = F("white");
                Near("white: zero-crossing rate", n.ZeroCrossingRate, 0.5, 0.003);
                Near("white: spectral rolloff", n.SpectralRolloff, 0.85 * 22050, 60);
                Near("white: share of the energy in 4-20 kHz", n.SpectralEnergyHigh / n.SpectralEnergy, 744.0 / 1024, 0.01);
                Near("white: share of the energy in 800-4000 Hz", n.SpectralEnergyMidHigh / n.SpectralEnergy, 150.0 / 1024, 0.005);
                Near("white: high-frequency content per unit of energy", n.Hfc / n.SpectralEnergy, 11025, 80);
            }
            catch (Exception ex) { keep = true; assert(false, "known answers: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } } }
        }
    }
}
