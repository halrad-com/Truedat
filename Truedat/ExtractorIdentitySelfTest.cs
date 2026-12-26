using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// Which extractor build a file is (<see cref="Program.ExtractorBuildId"/>): signing a known build does not change the answer,
    /// and any other change to the file does. Then what a scan saves: a signed copy gives the same values as the unsigned one, and
    /// a build truedat does not know never leaves the current marker on chroma values that were not corrected
    /// (<see cref="ChromaOverSound"/>), so <c>--refresh-chroma</c> finds those tracks later.
    /// </summary>
    internal static class ExtractorIdentitySelfTest
    {
        const string Name = "essentia_streaming_extractor_music.exe";

        /// <summary>Offset of the PE32+ optional header, of the checksum in it, and of the certificate table's directory entry.</summary>
        static int Optional(byte[] b) => BitConverter.ToInt32(b, 0x3c) + 24;
        static int Checksum(byte[] b) => Optional(b) + 64;
        static int Certificate(byte[] b) => Optional(b) + 112 + 4 * 8;
        static bool IsSigned(byte[] b) => BitConverter.ToInt32(b, Certificate(b)) != 0;

        static void Put(byte[] b, int at, int value) => Buffer.BlockCopy(BitConverter.GetBytes(value), 0, b, at, 4);

        /// <summary>What signing does to the bytes: zeros up to a multiple of 8, a certificate block at the end, its place in the
        /// header, another checksum. The certificate's content is not a real signature; the build lookup does not check one.</summary>
        static byte[] SignedLike(byte[] original, int certificateBytes)
        {
            int at = (original.Length + 7) & ~7;
            var b = new byte[at + certificateBytes];
            Buffer.BlockCopy(original, 0, b, 0, original.Length);
            Put(b, at, certificateBytes); Put(b, at + 4, 0x00020200);
            for (int i = at + 8; i < b.Length; i++) b[i] = (byte)(i * 31);
            Put(b, Certificate(b), at); Put(b, Certificate(b) + 4, certificateBytes);
            Put(b, Checksum(b), 0x12345678);
            return b;
        }

        static byte[] Changed(byte[] b, int at) { var c = (byte[])b.Clone(); c[at] ^= 1; return c; }

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Extractor identity: signed copies, changed copies, and what a scan with each one saves");
            var exe = typeof(Program).Assembly.Location;
            var here = Path.GetDirectoryName(exe) ?? ".";
            var extractor = Path.Combine(here, Name);
            if (!File.Exists(extractor) || !Program.AveragesSoundOnly(extractor))
            {
                Console.WriteLine("  NOT RUN  extractor identity: needs extractor output-x64.10 beside the test binary");
                return;
            }
            var root = Path.Combine(SelfTestTemp.Root, "extractor-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "extractor identity: " + what); }
            try
            {
                Directory.CreateDirectory(root);
                var installed = File.ReadAllBytes(extractor);
                var build = Program.ExtractorBuildId(extractor);
                var signed = IsSigned(installed) ? installed : SignedLike(installed, 4096);
                int certificateAt = BitConverter.ToInt32(signed, Certificate(signed));

                int n = 0;
                string Save(byte[] b) { var p = Path.Combine(root, "copy" + n++ + ".exe"); File.WriteAllBytes(p, b); return p; }
                void Known(string what, byte[] b)
                {
                    var p = Save(b); var id = Program.ExtractorBuildId(p);
                    Check(id == build && Program.AveragesSoundOnly(p) && Program.ScanProfileCapable(p) && Program.SpoolCapable(p)
                          && global::Truedat.Edges.EdgeProducer.SupportsFrames(id), $"{what} is {build}, with everything that build can do (got {id})");
                    File.Delete(p);
                }
                void Unknown(string what, byte[] b)
                {
                    var p = Save(b); var id = Program.ExtractorBuildId(p);
                    Check(id.StartsWith("md5:", StringComparison.Ordinal) && !Program.AveragesSoundOnly(p) && !Program.ScanProfileCapable(p) && !Program.SpoolCapable(p)
                          && !global::Truedat.Edges.EdgeProducer.SupportsFrames(id), $"{what} is not a known build (got {id})");
                    File.Delete(p);
                }

                Known("a signed copy", signed);
                if (!IsSigned(installed)) Known("a copy signed again, with a certificate of another size", SignedLike(installed, 10960));
                Unknown("a signed copy with one byte of code changed", Changed(signed, certificateAt / 2));
                Unknown("a signed copy with data after its certificate", signed.Concat(new byte[8]).ToArray());
                Unknown("a signed copy cut short", signed.Take(signed.Length - 8).ToArray());
                Unknown("a signed copy whose padding is not zero", PaddingChanged(signed, certificateAt));
                Unknown("a file that is only a header", signed.Take(512).ToArray());
                Unknown("a file that is no program", new byte[] { 1, 2, 3 });

                // Through the command line: the same track, a chord with silence around it, with each extractor beside a copy of truedat.
                var music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                KnownAnswerSelfTest.WriteWav(Path.Combine(music, "chord.wav"), KnownAnswerSelfTest.Chord(6, 4, 20));
                string Install(string name, byte[] tool)
                {
                    var dir = Path.Combine(root, name); Directory.CreateDirectory(dir);
                    foreach (var f in Directory.GetFiles(here, "*.dll").Concat(new[] { exe, exe + ".config", Path.Combine(here, "mbxmoods-schema.json") }))
                        if (File.Exists(f)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
                    File.WriteAllBytes(Path.Combine(dir, Name), tool);
                    return Path.Combine(dir, Path.GetFileName(exe));
                }
                int run = 0; string log = "";
                TrackFeatures? Scan(string program, string library, string more, out int exit)
                {
                    var dir = Path.Combine(root, library); Directory.CreateDirectory(dir);
                    var catalog = Path.Combine(dir, Program.MoodsFileName);
                    log = SmfmCaptureSelfTest.Child(program, dir, "--no-config --folder \"" + music + "\" --moods \"" + catalog + "\" " + more, out exit, out _);
                    File.WriteAllText(Path.Combine(root, "run" + run++ + ".log"), log);
                    var held = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    if (File.Exists(catalog)) Program.LoadExistingMoodsForStore(catalog, held);
                    return held.Values.FirstOrDefault()?.Features;
                }
                string Chroma(TrackFeatures? f) => f == null ? "no entry" : $"{f.HpcpEntropy}/{f.HpcpEntropyStdev}/{f.HpcpCrest}, marker {f.ChromaFold}";

                var own = Scan(exe, "installed", "--no-store", out int e0);
                Check(e0 == 0 && own?.ChromaFold == Program.ChromaFoldCurrent, $"the installed extractor's track carries the current marker (exit {e0}, {Chroma(own)})");
                var withSigned = Install("signed", signed);
                var bySigned = Scan(withSigned, "bysigned", "--store --edges", out int e1);
                Check(e1 == 0 && Chroma(bySigned) == Chroma(own), $"a signed extractor makes edges and saves the same chroma values (exit {e1}, {Chroma(bySigned)}; installed {Chroma(own)})");

                // One byte of the text in the DOS stub: another file, the same analysis, the same build id in its output.
                var withUnknown = Install("unknown", Changed(signed, 0x4e));
                var byUnknown = Scan(withUnknown, "byunknown", "--no-store", out int e2);
                Check(e2 == 0 && byUnknown != null && byUnknown.HpcpEntropy != own?.HpcpEntropy, $"an unknown build's chroma values are not corrected (exit {e2}, {Chroma(byUnknown)})");
                Check(byUnknown?.ChromaFold == Program.ChromaFoldTempo, $"so its track does not carry the current marker ({Chroma(byUnknown)})");
                var still = Scan(withUnknown, "byunknown", "--no-store --refresh-chroma", out int e3);
                Check(e3 == 0 && still?.ChromaFold == Program.ChromaFoldTempo && log.Contains("[CACHED"),
                    $"--refresh-chroma with that same build does not analyze it again (exit {e3}, {Chroma(still)})");
                var refreshed = Scan(exe, "byunknown", "--no-store --refresh-chroma", out int e4);
                Check(e4 == 0 && Chroma(refreshed) == Chroma(own), $"--refresh-chroma with a known build corrects it (exit {e4}, {Chroma(refreshed)}; wanted {Chroma(own)})");
            }
            catch (Exception ex) { keep = true; assert(false, "extractor identity: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } } }
        }

        /// <summary>The bytes between the program's end and its certificate, or, where the program already ended on a multiple of 8,
        /// the last byte before the certificate.</summary>
        static byte[] PaddingChanged(byte[] signed, int certificateAt) => Changed(signed, certificateAt - 1);
    }
}
