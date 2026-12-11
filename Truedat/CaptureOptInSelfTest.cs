using System;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>What a store keeps beyond the analysis is asked for: the Chromaprint fingerprint and what the files' tags
    /// declare are both off unless a flag or a config key turns them on, and the --no- flag wins for one run.</summary>
    internal static class CaptureOptInSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Rule(assert);
            Surface(assert);
            Header(assert);
            bool chroma = Program._chromaprintOn, tags = Program._tagCaptureOn;
            try { Wiring(assert); }
            catch (Exception ex) { assert(false, "capture: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { Program._chromaprintOn = chroma; Program._tagCaptureOn = tags; }
        }

        static void Rule(Action<bool, string> assert)
        {
            assert(!Program.ResolveOptIn(asked: false, refused: false), "capture: nothing asked, nothing kept");
            assert(Program.ResolveOptIn(asked: true, refused: false), "capture: the flag or the config key turns it on");
            assert(!Program.ResolveOptIn(asked: true, refused: true), "capture: the --no- flag wins for one run");

            assert(!Program.ChromaprintWantedForBackfill(on: false, refused: false, askedByName: false), "capture: a backfill of every tier computes no fingerprints while they are off");
            assert(Program.ChromaprintWantedForBackfill(on: true, refused: false, askedByName: false), "capture: a backfill of every tier computes them when they are on");
            assert(Program.ChromaprintWantedForBackfill(on: false, refused: false, askedByName: true), "capture: asking for the fingerprint tier by name is asking for fingerprints");
            assert(!Program.ChromaprintWantedForBackfill(on: true, refused: true, askedByName: true), "capture: --no-chromaprint wins over the fingerprint tier too");
        }

        static void Surface(Action<bool, string> assert)
        {
            foreach (var flag in new[] { "chromaprint", "no-chromaprint", "tag-capture", "no-tag-capture" })
                assert(Program.KnownFlags.Contains(flag), $"capture: --{flag} is a flag");
            foreach (var key in new[] { "chromaprint", "tag-capture" })
            {
                var s = TruedatConfig.Settings.FirstOrDefault(x => x.Key == key);
                assert(s != null && s.Default == "false", $"capture: config key \"{key}\" exists and is off by default ({(s == null ? "absent" : s.Default)})");
            }
            assert(!TruedatConfig.Settings.Any(x => x.Key == "no-chromaprint" || x.Key == "no-tag-capture"), "capture: the --no- flags are one-run overrides, never config keys");
        }

        static void Header(Action<bool, string> assert)
        {
            assert(Program.FpcalcHeaderLine("x/fpcalc.exe", on: false, store: true) == null, "capture: with fingerprints off the scan header says nothing about fpcalc");
            assert(Program.FpcalcHeaderLine(null, on: false, store: true) == null, "capture: with fingerprints off a missing fpcalc is not worth a line");
            assert(Program.FpcalcHeaderLine("x/fpcalc.exe", on: true, store: true) == "x/fpcalc.exe", "capture: with fingerprints on the header names the tool");
            string noStore = Program.FpcalcHeaderLine("x/fpcalc.exe", on: true, store: false) ?? "";
            assert(noStore.StartsWith("x/fpcalc.exe") && noStore.Contains("not used"), $"capture: fingerprints asked for with no store says they are not used ({noStore})");
            string missing = Program.FpcalcHeaderLine(null, on: true, store: true) ?? "";
            assert(missing.Contains("not found"), $"capture: fingerprints asked for with no fpcalc says so ({missing})");

            assert(Program.TagCaptureHeaderLine(on: false, store: true) == null && Program.TagCaptureHeaderLine(on: false, store: false) == null, "capture: with the tag capture off the header says nothing about it");
            assert(Program.TagCaptureHeaderLine(on: true, store: true) == null, "capture: the tag capture on with a store needs no line");
            string tagsNoStore = Program.TagCaptureHeaderLine(on: true, store: false) ?? "";
            assert(tagsNoStore.Contains("store"), $"capture: the tag capture asked for with no store says it needs one ({tagsNoStore})");
        }

        static string? Upward(string relative)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, relative);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        static void Wiring(Action<bool, string> assert)
        {
            string? clip = Upward(Path.Combine("tests", "edges", "fixtures", "clip-44k-stereo-short.flac"));
            if (clip == null) { Console.WriteLine("  NOT RUN  capture wiring: needs tests/edges/fixtures/clip-44k-stereo-short.flac, found upward from the test binary"); return; }

            // The scan's hook for an analyzed file, with a store in force.
            Program._chromaprintOn = false; Program._tagCaptureOn = false;
            var off = new TrackEntry();
            Program.AttachStoreFacts(off, clip, clip, storeInForce: true);
            assert(off.TagFacts == null && off.TagItems == null && off.TagFound == null, "capture: with the tag capture off an analyzed file's tags are not read for the store");

            Program._tagCaptureOn = true;
            var tagsOn = new TrackEntry();
            Program.AttachStoreFacts(tagsOn, clip, clip, storeInForce: true);
            assert(tagsOn.TagItems != null, "capture: with the tag capture on an analyzed file's tags are read for the store");
            assert(tagsOn.Chromaprint == null, "capture: the tag capture does not turn fingerprints on");

            // The cache-hit path reads tags through the same function.
            Program._tagCaptureOn = false;
            var hit = new TrackEntry();
            Program.ReadTagsInto(hit, clip);
            assert(hit.TagItems == null, "capture: with the tag capture off a cache hit's tags are not read either");

            // The fingerprint needs more audio than the committed clip holds, so a tone is made for it.
            string ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (Fpcalc.Path == null || !File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  capture wiring (fingerprint): needs fpcalc and ffmpeg beside the test binary"); return; }
            string dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "capture-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                ListRecordSelfTest.RunChild(ffmpeg, dir, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y tone.flac", out _);
                string tone = Path.Combine(dir, "tone.flac");
                Program._chromaprintOn = false; Program._tagCaptureOn = true;
                var fpOff = new TrackEntry();
                Program.AttachStoreFacts(fpOff, tone, tone, storeInForce: true);
                assert(fpOff.Chromaprint == null && fpOff.TagItems != null, "capture: with fingerprints off an analyzed file gets none, whatever the tag capture says");
                Program._chromaprintOn = true; Program._tagCaptureOn = false;
                var fpOn = new TrackEntry();
                Program.AttachStoreFacts(fpOn, tone, tone, storeInForce: true);
                assert(fpOn.Chromaprint != null, "capture: with fingerprints on an analyzed file gets one");
                assert(fpOn.TagItems == null, "capture: fingerprints do not turn the tag capture on");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
