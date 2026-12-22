using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Truedat
{
    /// <summary>An Ogg Vorbis or Opus file's audio hash covers its packets, less the comment packet: not the page headers, which
    /// are renumbered when the comment grows onto another page. A hash an earlier build saved still counts as the same audio.</summary>
    internal static class OggHashSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("An Ogg file's audio hash is of its packets, not of its pages");
            Packets(assert);
            var dir = Path.Combine(SelfTestTemp.Root, "ogg-hash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { Files(assert, dir); }
            catch (Exception ex) { assert(false, $"ogg hash: threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ---- Pages made by hand ----

        static byte[] Bytes(int seed, int length) { var b = new byte[length]; new Random(seed).NextBytes(b); return b; }

        static byte[] Packet(string magic, int seed, int length) => Encoding.ASCII.GetBytes(magic).Concat(Bytes(seed, length)).ToArray();

        /// <summary>The packets of one stream as pages. A page holds at most <paramref name="segments"/> segments, and ends
        /// after each packet named in <paramref name="endPageAfter"/>.</summary>
        static List<byte[]> Pages(uint serial, int segments, int[] endPageAfter, params byte[][] packets)
        {
            var pages = new List<byte[]>();
            var lacing = new List<byte>(); var payload = new List<byte>(); int seq = 0;
            void Flush()
            {
                if (lacing.Count == 0) return;
                var head = new byte[27];
                head[0] = (byte)'O'; head[1] = (byte)'g'; head[2] = (byte)'g'; head[3] = (byte)'S';
                BitConverter.GetBytes((long)seq * 960).CopyTo(head, 6);
                BitConverter.GetBytes(serial).CopyTo(head, 14);
                BitConverter.GetBytes(seq++).CopyTo(head, 18);
                BitConverter.GetBytes(0x5eed0000 + seq).CopyTo(head, 22);   // stands for the checksum: it differs from page to page
                head[26] = (byte)lacing.Count;
                pages.Add(head.Concat(lacing).Concat(payload).ToArray());
                lacing.Clear(); payload.Clear();
            }
            for (int p = 0; p < packets.Length; p++)
            {
                var data = packets[p];
                for (int at = 0; ; at += 255)
                {
                    int n = Math.Min(255, data.Length - at);
                    lacing.Add((byte)n); payload.AddRange(data.Skip(at).Take(n));
                    if (lacing.Count == segments) Flush();
                    if (n < 255) break;
                }
                if (endPageAfter.Contains(p)) Flush();
            }
            Flush();
            return pages;
        }

        static byte[] Whole(IEnumerable<byte[]> pages) => pages.SelectMany(p => p).ToArray();

        static string Sha(IEnumerable<byte[]> parts)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(parts.SelectMany(p => p).ToArray()).Select(b => b.ToString("x2")));
        }

        static void Packets(Action<bool, string> assert)
        {
            byte[] id = Packet("\u0001vorbis", 1, 23), setup = Packet("\u0005vorbis", 3, 3000);
            var audio = Enumerable.Range(0, 40).Select(i => Bytes(100 + i, i == 7 ? 0 : i == 9 ? 255 : i == 11 ? 510 : 40 + i * 37)).ToArray();
            byte[] Comment(int length) => Packet("\u0003vorbis", 2, length);
            byte[][] All(byte[] comment) => new[] { id, comment, setup }.Concat(audio).ToArray();
            string want = Sha(new[] { id, setup }.Concat(audio));
            int[] headers = { 0, 2 };

            var small = Whole(Pages(7, 255, headers, All(Comment(60))));
            string? got = OggPacketHasher.Of(new MemoryStream(small), 81920);
            assert(got == want, $"ogg hash: the hash is of every packet but the comment ({got?.Substring(0, 8)}, wanted {want.Substring(0, 8)})");

            var large = Whole(Pages(7, 255, headers, All(Comment(200000))));
            assert(OggPacketHasher.Of(new MemoryStream(large), 81920) == want, "ogg hash: a comment that fills many more pages, with every later page renumbered, leaves the hash as it was");
            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(7, 255, headers, All(Comment(0))))), 81920) == want, "ogg hash: an empty comment leaves the hash as it was");
            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(7, 17, headers, All(Comment(900))))), 81920) == want, "ogg hash: the same packets cut into pages another way have the same hash");
            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(7, 255, new int[0], All(Comment(900))))), 81920) == want, "ogg hash: a comment that shares its pages with the packets around it is still left out");
            assert(new[] { 1, 7, 26, 27, 28, 4096 }.All(piece => OggPacketHasher.Of(new MemoryStream(large), piece) == want), "ogg hash: the hash does not depend on how much of the file is read at a time");

            byte[] opusId = Packet("OpusHead", 4, 11), opusTags = Packet("OpusTags", 5, 5000);
            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(9, 255, new[] { 0, 1 }, new[] { opusId, opusTags }.Concat(audio).ToArray()))), 81920) == Sha(new[] { opusId }.Concat(audio)),
                "ogg hash: an Opus file is hashed the same way");

            var otherAudio = audio.ToArray(); otherAudio[20] = Bytes(999, otherAudio[20].Length);
            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(7, 255, headers, new[] { id, Comment(60), setup }.Concat(otherAudio).ToArray()))), 81920) != want, "ogg hash: other audio has another hash");
            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(7, 255, headers, new[] { Packet("\u0001vorbis", 8, 23), Comment(60), setup }.Concat(audio).ToArray()))), 81920) != want,
                "ogg hash: another first packet, which says what the audio is, gives another hash");

            // A second stream between the pages of the first: all of it is hashed, in the order the pages come.
            var a = Pages(7, 255, new[] { 0, 1, 2 }, id, Comment(300), setup, audio[0], audio[1]);
            var b = Pages(8, 255, new[] { 0 }, Bytes(50, 80), Bytes(51, 700));
            var mixed = new[] { a[0], b[0], a[1], a[2], b[1] }.Concat(a.Skip(3));
            assert(OggPacketHasher.Of(new MemoryStream(Whole(mixed)), 81920) == Sha(new[] { id, Bytes(50, 80), setup, Bytes(51, 700), audio[0], audio[1] }),
                "ogg hash: the pages of a second stream are part of the hash, and its second packet is not left out");

            var tail = Encoding.ASCII.GetBytes("TAG").Concat(new byte[125]).ToArray();
            assert(OggPacketHasher.Of(new MemoryStream(small.Concat(tail).ToArray()), 81920) == Sha(new[] { id, setup }.Concat(audio).Concat(new[] { tail })),
                "ogg hash: bytes after the last page that are not a page are hashed as they are");

            assert(OggPacketHasher.Of(new MemoryStream(Whole(Pages(7, 255, new[] { 0, 1 }, Packet("Speex   ", 1, 72), Bytes(2, 40), audio[0]))), 81920) == null, "ogg hash: a stream that is neither Vorbis nor Opus gets no hash here");
            assert(OggPacketHasher.Of(new MemoryStream(large.Take(100000).ToArray()), 81920) == null, "ogg hash: a file that ends inside its comment gets no hash here");
            assert(OggPacketHasher.Of(new MemoryStream(Bytes(77, 5000)), 81920) == null && OggPacketHasher.Of(new MemoryStream(new byte[0]), 81920) == null, "ogg hash: a file that is not Ogg gets no hash here");
        }

        // ---- Real files ----

        static void Files(Action<bool, string> assert, string dir)
        {
            var tools = AppDomain.CurrentDomain.BaseDirectory;
            string ffmpeg = Path.Combine(tools, "ffmpeg.exe"), exe = typeof(Program).Assembly.Location;
            if (!System.IO.File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  ogg hash: needs ffmpeg.exe beside the test binary to make the files"); return; }
            var music = Path.Combine(dir, "music"); Directory.CreateDirectory(music);
            var aside = Path.Combine(dir, "aside"); Directory.CreateDirectory(aside);

            (string? Sha, string Source, string? Earlier) Hash(string path)
            {
                var (_, sha, source) = Program.ComputeFileMd5AndAudioSha(path, new FileInfo(path).Length, false, out _, out _, out var earlier);
                return (sha, source, earlier);
            }
            // What a build before this one gave the file: the hash of the region the tag library names.
            string? Before(string path)
            {
                long size = new FileInfo(path).Length, s, e;
                using (var f = TagLib.File.Create(path)) { s = f.InvariantStartPosition; e = f.InvariantEndPosition; }
                if (e <= s || s < 0 || e > size) { s = 0; e = size; }
                return Program.ComputeMd5AndShas(path, size, false, out _, out _, (s, e)).shas[0];
            }
            void Tag(string path, string title, int comment, int art = 0)
            {
                using var f = TagLib.File.Create(path);
                f.Tag.Title = title; f.Tag.Comment = new string('c', comment);
                if (art > 0) f.Tag.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(Bytes(5, art))) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" } };
                f.Save();
            }

            foreach (var (name, encode) in new[] { ("tone.ogg", "-c:a libvorbis"), ("tone.opus", "-c:a libopus -ar 48000") })
            {
                string kind = Path.GetExtension(name).TrimStart('.');
                var track = Path.Combine(aside, name); var otherTrack = Path.Combine(aside, "other-" + name);
                ListRecordSelfTest.RunChild(ffmpeg, aside, $"-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 {encode} -y {name}", out _);
                ListRecordSelfTest.RunChild(ffmpeg, aside, $"-v error -f lavfi -i sine=frequency=880:duration=25 -ac 2 {encode} -y other-{name}", out _);
                var plain = Hash(track); string? plainBefore = Before(track);
                assert(plain.Sha != null && plain.Source == "invariant" && plain.Earlier != null && plain.Earlier == plainBefore && plain.Earlier != plain.Sha,
                    $"ogg hash: {kind}: the file has a hash of its packets, and the hash an earlier build gave it is known beside it ({plain.Source})");
                Tag(track, "One", 50);
                var tagged = Hash(track);
                assert(tagged.Sha == plain.Sha && tagged.Earlier == Before(track), $"ogg hash: {kind}: a small tag edit leaves the hash as it was ({plain.Sha?.Substring(0, 8)}, {tagged.Sha?.Substring(0, 8)})");
                Tag(track, "A much longer title than the first one had", 60000, art: 90000);
                var grown = Hash(track);
                assert(grown.Sha == plain.Sha, $"ogg hash: {kind}: a comment and cover art that fill many more pages leave the hash as it was ({grown.Sha?.Substring(0, 8)})");
                assert(grown.Earlier != tagged.Earlier, $"ogg hash: {kind}: the hash an earlier build gave the file did change with that edit");
                using (var f = TagLib.File.Create(track)) { f.RemoveTags(TagLib.TagTypes.AllTags); f.Save(); }
                assert(Hash(track).Sha == plain.Sha, $"ogg hash: {kind}: removing the tags leaves the hash as it was");
                var other = Hash(otherTrack);
                assert(other.Sha != null && other.Sha != plain.Sha, $"ogg hash: {kind}: a file with other sound has another hash");
            }

            if (!System.IO.File.Exists(Path.Combine(tools, "essentia_streaming_extractor_music.exe"))) { Console.WriteLine("  NOT RUN  ogg hash: the scan cases need the extractor beside the test binary"); return; }
            var song = Path.Combine(music, "tone.ogg");
            System.IO.File.Copy(Path.Combine(aside, "tone.ogg"), song);
            string packets = Hash(song).Sha!;
            var catalog = Path.Combine(dir, "mbxmoods.json");
            const double Marked = 77.7;
            string Child(string args, out int exit) => ListRecordSelfTest.RunChild(exe, dir, "--no-config --no-store " + args + " --moods \"" + catalog + "\"", out exit);
            ConcurrentDictionary<string, TrackEntry> Load()
            {
                var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, d);
                return d;
            }
            TrackEntry? Entry(string name) => Load().Where(kv => Path.GetFileName(kv.Key) == name).Select(kv => kv.Value).FirstOrDefault();
            // The catalog as an earlier build left it: its hash, and no head hash to go by. The tempo is one no analysis of a
            // tone gives, so an entry that still has it was not analyzed again.
            void AsBefore(string name, string hash)
            {
                var d = Load();
                var e = d.First(kv => Path.GetFileName(kv.Key) == name).Value;
                e.AudioStreamSha256 = hash; e.Features.Bpm = Marked; e.FingerprintV1!.AudioHead64kMd5 = new string('0', 32);
                Program.SaveResultsForStore(catalog, d);
                var sidecar = Path.ChangeExtension(catalog, ".mbxs"); if (System.IO.File.Exists(sidecar)) System.IO.File.Delete(sidecar);
            }
            string scan = "--folder \"" + music + "\"";
            Child(scan, out int first);
            assert(first == 0 && Entry("tone.ogg")?.AudioStreamSha256 == packets && Entry("tone.ogg")?.AudioStreamSha256Source == null, $"ogg hash: a scan saves the hash of the packets (exit {first})");

            // The edit that used to cost an analysis: tags that fill more pages.
            Tag(song, "Tagged after the scan", 60000, art: 90000);
            var output = Child(scan, out int afterTag);
            assert(afterTag == 0 && output.Contains("1 cached, 0 analyzed") && Entry("tone.ogg")?.AudioStreamSha256 == packets, $"ogg hash: a file whose tags grew onto more pages after its scan is not analyzed again (exit {afterTag})");

            // An entry an earlier build made keeps its hash: the file is known by it, here and at another path.
            string old = Hash(song).Earlier!;
            AsBefore("tone.ogg", old);
            Child("--verify", out int verify);
            assert(verify == 0, $"ogg hash: a verify finds nothing wrong with the earlier hash (exit {verify})");
            System.IO.File.SetLastWriteTimeUtc(song, DateTime.UtcNow.AddMinutes(-5));
            output = Child(scan, out int again);
            var kept = Entry("tone.ogg");
            assert(again == 0 && output.Contains("1 cached, 0 analyzed") && kept?.AudioStreamSha256 == old && kept?.Features.Bpm == Marked,
                $"ogg hash: a changed file with the earlier hash is known by it, keeps it and is not analyzed again (exit {again}, {kept?.AudioStreamSha256?.Substring(0, 8)}, tempo {kept?.Features.Bpm})");
            System.IO.File.Move(song, Path.Combine(music, "moved.ogg"));
            output = Child(scan, out int moved);
            var there = Entry("moved.ogg");
            assert(moved == 0 && output.Contains("1 cached, 0 analyzed") && there?.AudioStreamSha256 == old && there?.Features.Bpm == Marked,
                $"ogg hash: so is one that moved (exit {moved}, {there?.AudioStreamSha256?.Substring(0, 8)}, tempo {there?.Features.Bpm})");

            // The list of hashes made without a scan names the same hash.
            var list = Path.Combine(dir, "list.txt"); var manifest = Path.Combine(dir, "hashes.ndjson");
            System.IO.File.WriteAllText(list, Path.Combine(music, "moved.ogg") + "\n");
            ListRecordSelfTest.RunChild(exe, dir, "--no-config --hash-only --level stream --file-list \"" + list + "\" --output \"" + manifest + "\"", out int hashOnly);
            string lines = System.IO.File.Exists(manifest) ? System.IO.File.ReadAllText(manifest) : "";
            assert(hashOnly == 0 && lines.Contains(packets), $"ogg hash: --hash-only gives the hash of the packets too (exit {hashOnly})");
        }
    }
}
