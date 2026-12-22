using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>What a file's tags say survives a read that failed, and an MP3's LAME tag is found behind a large ID3 tag.</summary>
    internal static class TagReadSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Tag reads: a file that cannot be read keeps its stored tags, and a LAME tag is found behind large cover art");
            var dir = Path.Combine(SelfTestTemp.Root, "tagread-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                HeldFile(assert, dir);
                LameTag(assert, dir);
                LameCarried(assert);
            }
            catch (Exception ex) { assert(false, $"tag read: threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void HeldFile(Action<bool, string> assert, string dir)
        {
            var stored = new TrackEntry { Features = new TrackFeatures { Artist = "Artist", Title = "Title", Album = "Album", Genre = "Rock" } };
            var path = Path.Combine(dir, "held.wav");
            File.WriteAllBytes(path, Wav());
            Program.FileTags held;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) held = Program.TagsForHit(path, stored);
            assert(held.Artist == "Artist" && held.Title == "Title" && held.Album == "Album" && held.Genre == "Rock",
                $"tag read: a file held by another program keeps its stored tags ({held.Artist}|{held.Title}|{held.Album}|{held.Genre})");
            var read = Program.TagsForHit(path, stored);
            assert(read.Artist == "" && read.Title == "" && read.Genre == "", $"tag read: a file read without tags has none, whatever was stored ({read.Artist}|{read.Title}|{read.Genre})");
        }

        static byte[] Wav()
        {
            var data = new byte[8820];
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + data.Length); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(44100); w.Write(88200); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(data.Length); w.Write(data);
            w.Flush();
            return ms.ToArray();
        }

        /// <summary>An MP3 whose first frame holds an Info header and a LAME tag, behind an ID3 tag of the given size.</summary>
        static byte[] Mp3(int id3Size, bool crc)
        {
            using var ms = new MemoryStream();
            if (id3Size > 0)
            {
                ms.Write(new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, (byte)(id3Size >> 21 & 0x7F), (byte)(id3Size >> 14 & 0x7F), (byte)(id3Size >> 7 & 0x7F), (byte)(id3Size & 0x7F) }, 0, 10);
                ms.Write(new byte[id3Size], 0, id3Size);
            }
            var frame = new byte[417];
            frame[0] = 0xFF; frame[1] = (byte)(crc ? 0xFA : 0xFB); frame[2] = 0x90; frame[3] = 0x00;   // MPEG-1 Layer III, 128 kbps, 44.1 kHz, stereo
            const int info = 4 + 32;   // LAME writes the header at this place with or without a CRC
            Encoding.ASCII.GetBytes("Info").CopyTo(frame, info);
            Encoding.ASCII.GetBytes("LAME3.100").CopyTo(frame, info + 8);
            frame[info + 8 + 9] = 0x04; frame[info + 8 + 10] = 195;
            ms.Write(frame, 0, frame.Length);
            ms.Write(new byte[4096], 0, 4096);
            return ms.ToArray();
        }

        static void LameTag(Action<bool, string> assert, string dir)
        {
            foreach (var (id3, crc, what) in new[] { (0, false, "no ID3 tag"), (2000, false, "a small ID3 tag"), (72000, false, "an ID3 tag with cover art"), (0, true, "a frame with a CRC") })
            {
                var path = Path.Combine(dir, $"lame-{id3}-{crc}.mp3");
                File.WriteAllBytes(path, Mp3(id3, crc));
                var tag = Program.Mp3LameTagParser.TryParse(path);
                assert(tag != null && tag.LameVersion == "LAME3.100" && tag.LowpassHz == 19500, $"tag read: the LAME tag is read behind {what} ({tag?.LameVersion ?? "none"}, {tag?.LowpassHz})");
            }
        }

        static void LameCarried(Action<bool, string> assert)
        {
            var stored = new TrackEntry
            {
                Features = new TrackFeatures(), AudioStreamSha256 = new string('a', 64),
                FingerprintV1 = new Program.FingerprintV1 { Codec = "mp3", Mp3LameVersion = "LAME3.100", Mp3LowpassHz = 19500 },
            };
            var fresh = new Program.FingerprintV1 { Codec = "mp3", FileSize = 5 };
            var kept = Program.RebuildCacheEntryForTest(stored, fresh).FingerprintV1!;
            assert(kept.Mp3LameVersion == "LAME3.100" && kept.Mp3LowpassHz == 19500 && kept.FileSize == 5, $"tag read: unchanged audio keeps its LAME tag when a new read finds none ({kept.Mp3LameVersion ?? "none"})");
            var other = Program.RebuildCacheEntryForTest(stored, new Program.FingerprintV1 { Codec = "mp3", Mp3LameVersion = "LAME3.99r", Mp3LowpassHz = 16000 }).FingerprintV1!;
            assert(other.Mp3LameVersion == "LAME3.99r" && other.Mp3LowpassHz == 16000, $"tag read: a LAME tag that was read replaces the stored one ({other.Mp3LameVersion})");
        }
    }
}
