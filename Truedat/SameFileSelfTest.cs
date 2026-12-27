using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>One file listed under two names is not a duplicate of itself, and the stage folder's sweep takes only what truedat
    /// writes there.</summary>
    internal static class SameFileSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Same file: two names for one file are not duplicates, and the stage folder sweep leaves other files alone");
            var dir = Path.Combine(SelfTestTemp.Root, "samefile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { TwoNames(assert, dir); }
            catch (Exception ex) { assert(false, $"same file: threw {ex.GetType().Name}: {ex.Message}"); }
            finally
            {
                try { Directory.Delete(Path.Combine(dir, "link")); } catch { }   // the junction itself, before the folder it points at
                try { Directory.Delete(dir, true); } catch { }
            }
            try { StageSweep(assert); }
            catch (Exception ex) { assert(false, $"stage sweep: threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static void TwoNames(Action<bool, string> assert, string dir)
        {
            var real = Path.Combine(dir, "real"); var link = Path.Combine(dir, "link"); var copies = Path.Combine(dir, "copies");
            Directory.CreateDirectory(real); Directory.CreateDirectory(copies);
            foreach (var n in new[] { "one.wav", "two.wav" }) File.WriteAllText(Path.Combine(real, n), "RIFF" + n);
            File.Copy(Path.Combine(real, "two.wav"), Path.Combine(copies, "two.wav"));
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!) p.WaitForExit();
            assert(File.Exists(Path.Combine(link, "one.wav")), "same file: (fixture) the file answers to a second name");

            var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            void Add(string path, char sha)
            {
                var info = new FileInfo(path);
                d[path] = new TrackEntry
                {
                    LastModified = info.LastWriteTimeUtc, AudioStreamSha256 = new string(sha, 64),
                    FingerprintV1 = new Program.FingerprintV1 { Codec = "wav", FileSize = info.Length, DurationMs = 1000, SampleRate = 44100, Channels = 1, BitDepth = 16 },
                    Features = new TrackFeatures { FilePath = path, Artist = "A", Title = "T", Bpm = 100 },
                };
            }
            Add(Path.Combine(real, "one.wav"), '1'); Add(Path.Combine(link, "one.wav"), '1');
            Add(Path.Combine(real, "two.wav"), '2'); Add(Path.Combine(link, "two.wav"), '2'); Add(Path.Combine(copies, "two.wav"), '2');
            var catalog = Path.Combine(dir, "mbxmoods.json");
            Program.SaveResultsForStore(catalog, d);
            var losers = Path.Combine(dir, "losers.m3u8");
            ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir, $"--no-config --no-store --duplicates --moods \"{catalog}\" --losers-m3u \"{losers}\"", out int exit);
            var rows = File.ReadAllLines(Path.Combine(dir, "mbxmoods-duplicates.csv")).Skip(1).ToList();
            var gone = File.ReadAllLines(losers).Where(l => !l.StartsWith("#") && l.Length > 0).ToList();
            assert(exit == 0 && !rows.Any(r => r.Contains("one.wav")), $"same file: one file under two names is not a duplicate ({rows.Count(r => r.Contains("one.wav"))} rows)");
            assert(rows.Count(r => r.Contains("two.wav")) == 2 && rows.Any(r => r.Contains("copies")), $"same file: a real copy is still listed beside it ({rows.Count(r => r.Contains("two.wav"))} rows)");
            assert(gone.Count == 1 && rows.Count(r => r.Contains(",true,")) == 1, $"same file: one keeper and one copy to remove ({gone.Count} to remove)");
            assert(rows.All(r => r.StartsWith("1,")), "same file: the groups left are numbered from 1");
        }

        static void StageSweep(Action<bool, string> assert)
        {
            var stage = Path.Combine(SelfTestTemp.Root, "stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var id = Guid.NewGuid().ToString("N");
                var ours = new[] { id + ".flac", "truedat_stereo_" + id + ".wav", "truedat_44k_" + id + ".wav", "essentia-" + id + ".json", "essentia-" + id + ".frames.bin", "essentia-" + id + ".profile.yaml", ".truedat-write-probe-" + id };
                var theirs = new[] { "my-notes.txt", "photo.jpg", "essentia-results.json", "truedat_notes.txt", "0123456789.flac" };
                foreach (var n in ours.Concat(theirs)) { var p = Path.Combine(stage, n); File.WriteAllText(p, "x"); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-1)); }
                var recent = Path.Combine(stage, Guid.NewGuid().ToString("N") + ".mp3"); File.WriteAllText(recent, "x");
                Program.SweepStageFolder(stage, "file(s)");
                var left = Directory.GetFiles(stage).Select(Path.GetFileName).ToList();
                assert(theirs.All(left.Contains), $"stage sweep: files truedat did not write stay ({string.Join(", ", theirs.Where(t => !left.Contains(t)))} gone)");
                assert(!ours.Any(left.Contains), $"stage sweep: what an earlier run left is removed ({string.Join(", ", ours.Where(left.Contains))} left)");
                assert(File.Exists(recent), "stage sweep: a recent file stays");
            }
            finally { try { Directory.Delete(stage, true); } catch { } }
        }
    }
}
