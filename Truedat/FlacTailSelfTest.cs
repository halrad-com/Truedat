using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>A FLAC file's audio hash covers its audio frames only: not a tag some programs put after them. A hash an earlier
    /// build saved with that tag in it still counts as the same audio.</summary>
    internal static class FlacTailSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("A tag at the end of a FLAC file is not part of its audio");
            Ends(assert);
            var dir = Path.Combine(SelfTestTemp.Root, "flac-tail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { Files(assert, dir); }
            catch (Exception ex) { assert(false, $"flac tail: threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static byte[] Id3v1(string title) => Encoding.ASCII.GetBytes("TAG" + title.PadRight(125, '\0'));

        static byte[] Ape(bool header, int items = 40)
        {
            byte[] Block(uint flags) => Encoding.ASCII.GetBytes("APETAGEX").Concat(BitConverter.GetBytes(2000u)).Concat(BitConverter.GetBytes((uint)(items + 32)))
                .Concat(BitConverter.GetBytes(1u)).Concat(BitConverter.GetBytes(flags)).Concat(new byte[8]).ToArray();
            uint has = header ? 0x80000000u : 0;
            return (header ? Block(has | 0x20000000u) : new byte[0]).Concat(new byte[items]).Concat(Block(has)).ToArray();
        }

        static void Ends(Action<bool, string> assert)
        {
            var audio = Enumerable.Range(0, 1000).Select(i => (byte)(i % 200)).ToArray();
            void Case(string name, long want, params byte[][] tail)
            {
                long got = Program.GetFlacAudioEndCore(new MemoryStream(audio.Concat(tail.SelectMany(t => t)).ToArray()), 56);
                assert(got == want, $"flac tail: {name}: the audio ends at {want} ({got})");
            }
            Case("no tag", 1000);
            Case("an ID3v1 tag", 1000, Id3v1("Title"));
            Case("an APE tag with no header", 1000, Ape(false));
            Case("an APE tag with a header", 1000, Ape(true));
            Case("an APE tag and an ID3v1 tag after it", 1000, Ape(true), Id3v1("Title"));
            var tooLong = Ape(false); BitConverter.GetBytes(50000u).CopyTo(tooLong, tooLong.Length - 20);
            Case("an APE tag that says it is longer than the file is left in", 1000 + tooLong.Length, tooLong);
        }

        static void Files(Action<bool, string> assert, string dir)
        {
            var tools = AppDomain.CurrentDomain.BaseDirectory;
            string ffmpeg = Path.Combine(tools, "ffmpeg.exe"), exe = typeof(Program).Assembly.Location;
            if (!File.Exists(ffmpeg) || !File.Exists(Path.Combine(tools, "essentia_streaming_extractor_music.exe"))) return;
            var music = Path.Combine(dir, "music"); Directory.CreateDirectory(music);
            var track = Path.Combine(music, "tone.flac"); var catalog = Path.Combine(dir, "mbxmoods.json");
            ListRecordSelfTest.RunChild(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -y tone.flac", out _);
            string? Hash(out string? previous)
            {
                var (_, sha, _) = Program.ComputeFileMd5AndAudioSha(track, new FileInfo(track).Length, false, out _, out _, out previous);
                return sha;
            }
            var plain = Hash(out var none);
            var bytes = File.ReadAllBytes(track);
            File.WriteAllBytes(track, bytes.Concat(Id3v1("One")).ToArray());
            var tagged = Hash(out var old);
            assert(plain != null && none == null && tagged == plain, $"flac tail: adding a tag at the end leaves the hash as it was ({plain?.Substring(0, 8)}, {tagged?.Substring(0, 8)})");
            assert(old != null && old != plain, "flac tail: the hash an earlier build gave the file is known beside it");
            if (old == null) return;

            string Child(string args, out int exit) => ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store " + args + " --moods \"" + catalog + "\"", out exit);
            TrackEntry? Entry()
            {
                var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, d);
                return d.Values.SingleOrDefault();
            }
            string scan = "--folder \"" + music + "\"";
            Child(scan, out int first);
            assert(first == 0 && Entry()?.AudioStreamSha256 == plain, $"flac tail: a scan saves the hash of the audio alone (exit {first})");

            // The catalog as an earlier build left it. The head hash goes too, so the scan must compare the whole audio.
            void Before()
            {
                var e = Entry()!;
                File.WriteAllText(catalog, File.ReadAllText(catalog).Replace(e.AudioStreamSha256!, old).Replace(e.FingerprintV1!.AudioHead64kMd5!, new string('0', 32)));
                var sidecar = Path.ChangeExtension(catalog, ".mbxs"); if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            Before();
            File.SetLastWriteTimeUtc(track, DateTime.UtcNow.AddMinutes(-5));
            var output = Child(scan, out int again);
            assert(again == 0 && output.Contains("1 cached, 0 analyzed") && Entry()?.AudioStreamSha256 == old, $"flac tail: a changed file with the earlier hash is known by it, keeps it and is not analyzed again (exit {again}, {Entry()?.AudioStreamSha256?.Substring(0, 8)})");

            var moved = Path.Combine(music, "moved.flac"); File.Move(track, moved);
            output = Child(scan, out again);
            assert(again == 0 && output.Contains("1 cached, 0 analyzed"), $"flac tail: so is one that moved (exit {again})");

            Child("--verify", out int verify);
            assert(verify == 0, $"flac tail: a verify finds nothing wrong with the earlier hash (exit {verify})");
            Child("--verify --backfill --backfill-level identity", out int backfill);
            assert(backfill == 0 && Entry()?.AudioStreamSha256 == old, $"flac tail: a backfill leaves it, so what a store keeps under it stays with the track (exit {backfill}, {Entry()?.AudioStreamSha256?.Substring(0, 8)})");
        }
    }
}
