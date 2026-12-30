using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// Files the extractor cannot take as they are, through the command line. A stereo MP3 with a stretch of mono frames in it
    /// makes the extractor end with an access violation: the scan analyzes ffmpeg's decode instead and says that the extractor
    /// crashed. MPEG audio named .mpa is found by a folder scan and saved like any other track.
    /// </summary>
    internal static class DecodeRetrySelfTest
    {
        const string Crash = "exit -1073741819";
        const string Note = "The extractor crashed (0xC0000005)";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Decode retry: an extractor crash, and MPEG audio named .mpa");
            var exe = ExecutableHost.CurrentExecutablePath;
            var here = Path.GetDirectoryName(exe) ?? ".";
            var ffmpeg = Path.Combine(here, "ffmpeg.exe");
            if (!File.Exists(ffmpeg) || !File.Exists(Path.Combine(here, Program.ExtractorExeName)))
            {
                Console.WriteLine("  NOT RUN  decode retry: needs the extractor and ffmpeg.exe beside the test binary");
                return;
            }
            var root = Path.Combine(SelfTestTemp.Root, "decode-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "decode retry: " + what); }
            try
            {
                var music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
                byte[] Tone(string name, int seconds, int channels, string codec, string format)
                {
                    var file = Path.Combine(root, name);
                    var said = ListRecordSelfTest.RunChild(ffmpeg, root, $"-v error -y -f lavfi -i sine=frequency=440:duration={seconds}:sample_rate=44100 "
                        + $"-ac {channels} -c:a {codec} -b:a 128k {(format == "mp3" ? "-write_xing 0 -id3v2_version 0 " : "")}-f {format} \"{file}\"", out int made);
                    if (made != 0) throw new InvalidOperationException("ffmpeg made no " + name + ": " + said);
                    return File.ReadAllBytes(file);
                }
                byte[] stereo = Tone("stereo.part", 12, 2, "libmp3lame", "mp3"), mono = Tone("mono.part", 1, 1, "libmp3lame", "mp3"),
                       layer2 = Tone("layer2.part", 24, 2, "mp2", "mp2");
                string plain = Path.Combine(music, "plain.mp3"), spliced = Path.Combine(music, "spliced.mp3"),
                       second = Path.Combine(music, "second.mpa"), third = Path.Combine(music, "third.mpa");
                File.WriteAllBytes(plain, stereo.Concat(stereo).ToArray());
                File.WriteAllBytes(spliced, stereo.Concat(mono).Concat(stereo).ToArray());
                File.WriteAllBytes(second, layer2);
                File.WriteAllBytes(third, stereo.Concat(stereo).ToArray());

                var catalog = Path.Combine(root, Program.MoodsFileName);
                string args = $"--no-config --no-store --folder \"{music}\" --moods \"{catalog}\" -p 4";
                var log = ListRecordSelfTest.RunChild(exe, root, args, out int exit);
                File.WriteAllText(Path.Combine(root, "scan.log"), log);
                var held = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                if (File.Exists(catalog)) Program.LoadExistingMoodsForStore(catalog, held);
                TrackEntry? Of(string path) => held.TryGetValue(path, out var e) ? e : null;
                bool Whole(TrackEntry? e, int ms) => e?.Features != null && !string.IsNullOrEmpty(e.AudioStreamSha256)
                    && e.FingerprintV1 != null && Math.Abs(e.FingerprintV1.DurationMs - ms) < 500;

                Check(exit == 0 && held.Count == 4, $"every file is analyzed (exit {exit}, {held.Count} of 4 saved)");
                Check(Whole(Of(plain), 24000), "the plain MP3 is saved with its hash and length");
                if (!log.Contains(Crash)) Console.WriteLine("  NOT RUN  decode retry: this extractor does not crash on mono frames in a stereo MP3");
                else
                {
                    Check(Whole(Of(spliced), 25000), $"an MP3 the extractor crashes on is saved with its hash and length ({Of(spliced)?.FingerprintV1?.DurationMs} ms)");
                    Check(log.Split('\n').Count(l => l.Contains(Note)) == 1 && log.Split('\n').Any(l => l.Contains(Note) && l.Contains("[spliced.mp3]")),
                        "the crash is said once, with the file's name");
                    double? a = Of(plain)?.Features?.Loudness, b = Of(spliced)?.Features?.Loudness;
                    Check(a != null && b != null && Math.Abs(a.Value - b.Value) < 1.0, $"its loudness is that of the same tone without the splice ({b} beside {a})");
                }
                Check(Whole(Of(third), 24000) && Of(third)?.FingerprintV1?.Codec == "mp3" && Of(third)?.AudioStreamSha256 == Of(plain)?.AudioStreamSha256,
                    $"layer 3 audio named .mpa has the hash and codec of the same audio named .mp3 ({Of(third)?.FingerprintV1?.Codec})");
                Check(Whole(Of(second), 24000), $"layer 2 audio named .mpa is saved with its hash and length ({Of(second)?.FingerprintV1?.Codec}, {Of(second)?.FingerprintV1?.DurationMs} ms)");

                log = ListRecordSelfTest.RunChild(exe, root, args, out exit);
                File.WriteAllText(Path.Combine(root, "again.log"), log);
                Check(exit == 0 && log.Split('\n').Count(l => l.Contains("[CACHED")) == 4 && !log.Contains(Crash), $"the next scan analyzes none of them again (exit {exit})");
            }
            catch (Exception ex) { keep = true; assert(false, "decode retry: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } } }
        }
    }
}
