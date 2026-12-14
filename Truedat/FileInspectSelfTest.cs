using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Truedat
{
    /// <summary>--inspect: the header readers on synthetic bytes, and the whole report on files this test tags itself.</summary>
    internal static class FileInspectSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            ImageSizes(assert);
            FlacMd5(assert);
            Ffp(assert);
            string dir = Path.Combine(SelfTestTemp.Root, "inspect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Mp3EndToEnd(assert, dir);
                Id3SlashAndOldBlock(assert, dir);
                WavInfoList(assert, dir);
                FlacEndToEnd(assert, dir);
                Unreadable(assert, dir);
                JsonCli(assert, dir);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ---- image headers

        internal static byte[] Png(int w, int h, int pad = 64)
        {
            var b = new List<byte> { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
            b.AddRange(new[] { (byte)(w >> 24), (byte)(w >> 16), (byte)(w >> 8), (byte)w, (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h });
            b.AddRange(new byte[] { 8, 2, 0, 0, 0 });
            b.AddRange(new byte[pad]);
            return b.ToArray();
        }

        static byte[] Jpeg(int w, int h)
        {
            var b = new List<byte> { 0xFF, 0xD8 };
            b.AddRange(new byte[] { 0xFF, 0xE0, 0, 16 }); b.AddRange(new byte[14]);            // APP0, skipped by its length
            b.AddRange(new byte[] { 0xFF, 0xC0, 0, 17, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 3 });
            b.AddRange(new byte[9]);
            return b.ToArray();
        }

        static void ImageSizes(Action<bool, string> assert)
        {
            assert(FileInspect.ImageSize(Png(6000, 4000), out int w, out int h) && w == 6000 && h == 4000, $"inspect: a PNG header gives its size ({w}x{h})");
            assert(FileInspect.ImageSize(Jpeg(200, 300), out w, out h) && w == 200 && h == 300, $"inspect: a JPEG's frame header gives its size, past the segment before it ({w}x{h})");
            var gif = Encoding.ASCII.GetBytes("GIF89a").Concat(new byte[] { 0x40, 0x01, 0xF0, 0x00, 0, 0, 0 }).ToArray();
            assert(FileInspect.ImageSize(gif, out w, out h) && w == 320 && h == 240, $"inspect: a GIF header gives its size ({w}x{h})");
            string n1 = FileInspect.Mp4Number("trkn", new byte[] { 0, 0, 0, 3, 0, 12, 0, 0 }) + " | " + FileInspect.Mp4Number("trkn", new byte[] { 0, 0, 0, 3, 0, 0, 0, 0 })
                      + " | " + FileInspect.Mp4Number("disk", new byte[] { 0, 0, 0, 1, 0, 2 }) + " | " + FileInspect.Mp4Number("tmpo", new byte[] { 0, 120 })
                      + " | " + FileInspect.Mp4Number("cpil", new byte[] { 1 }) + " | " + FileInspect.Mp4Number("pgap", new byte[] { 0 })
                      + " | " + (FileInspect.Mp4Number("trkn", new byte[] { 0, 3 }) ?? "null") + " | " + (FileInspect.Mp4Number("xyzw", new byte[] { 0, 120 }) ?? "null")
                      + " | " + (FileInspect.Mp4Number("tmpo", new byte[0]) ?? "null");
            assert(n1 == "3/12 | 3 | 1/2 | 120 | 1 | 0 | null | null | null",
                $"inspect: an MP4 number atom reads as its number, with its total when it has one; an atom not known to hold a number, or one too short, gives none ({n1})");
            assert(!FileInspect.ImageSize(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, out w, out h) && w == 0 && h == 0, "inspect: bytes that are no known image give no size");
            assert(!FileInspect.ImageSize(Png(10, 10).Take(18).ToArray(), out _, out _), "inspect: a PNG cut off inside its header gives no size");
            assert(!FileInspect.ImageSize(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, 0, 0 }, out _, out _), "inspect: a JPEG with no frame header gives no size");
        }

        // ---- FLAC header

        static readonly byte[] KnownMd5 = Enumerable.Range(1, 16).Select(i => (byte)(i * 11)).ToArray();
        static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2")));

        /// <summary>A FLAC with a valid STREAMINFO (44.1 kHz, 2 channels, 16 bits, one second) and no real audio.</summary>
        internal static byte[] Flac(byte[] md5, bool id3Prefix = false)
        {
            using var ms = new MemoryStream();
            if (id3Prefix)
            {
                ms.Write(new byte[] { (byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 20 }, 0, 10);
                ms.Write(new byte[20], 0, 20);
            }
            ms.Write(new byte[] { (byte)'f', (byte)'L', (byte)'a', (byte)'C', 0x00, 0, 0, 34 }, 0, 8);
            ms.Write(new byte[] { 0x10, 0x00, 0x10, 0x00, 0, 0, 0, 0, 0, 0, 0x0A, 0xC4, 0x42, 0xF0, 0x00, 0x00, 0xAC, 0x44 }, 0, 18);
            ms.Write(md5, 0, 16);
            ms.Write(new byte[] { 0x81, 0, 0, 16 }, 0, 4);
            ms.Write(new byte[16], 0, 16);
            ms.Write(new byte[] { 0xFF, 0xF8, 0xC9, 0x18, 0, 0, 0, 0 }, 0, 8);
            return ms.ToArray();
        }

        static void FlacMd5(Action<bool, string> assert)
        {
            var got = FileInspect.ReadFlacMd5(new MemoryStream(Flac(KnownMd5)));
            assert(got == Hex(KnownMd5), $"inspect: the FLAC header's audio MD5 is read ({got})");
            got = FileInspect.ReadFlacMd5(new MemoryStream(Flac(KnownMd5, id3Prefix: true)));
            assert(got == Hex(KnownMd5), $"inspect: an ID3v2 block in front of the FLAC is stepped over ({got})");
            got = FileInspect.ReadFlacMd5(new MemoryStream(Flac(new byte[16])));
            assert(got == new string('0', 32), $"inspect: an MD5 the encoder left unset reads as zeros, not as missing ({got})");
            assert(FileInspect.ReadFlacMd5(new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 })) == null, "inspect: a file that is not a FLAC has no header MD5");
            assert(FileInspect.ReadFlacMd5(new MemoryStream(Flac(KnownMd5), 0, 30)) == null, "inspect: a FLAC cut off inside its first block has no header MD5");
        }

        // ---- fingerprint file

        static void Ffp(Action<bool, string> assert)
        {
            string a = Hex(KnownMd5), b = new string('a', 32);
            var parsed = FileInspect.ParseFfp(";flac fingerprints generated by a tool\r\n\r\n01 One.flac:" + a + "\r\nsub:dir 02.flac:" + b.ToUpperInvariant() + "\nnot a line\nshort.flac:1234\n");
            assert(parsed.Count == 2, $"inspect: a fingerprint file gives one entry per track line; the comment, the blank and the malformed lines give none ({parsed.Count})");
            assert(parsed.TryGetValue(a, out var n1) && n1 == "01 One.flac", $"inspect: a fingerprint line is name, colon, MD5 ({n1})");
            assert(parsed.TryGetValue(b, out var n2) && n2 == "sub:dir 02.flac", $"inspect: the MD5 follows the LAST colon and is matched whatever its case ({n2})");
        }

        // ---- whole files

        internal static byte[] StubMp3()
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().First(n => n.EndsWith("stub.mp3", StringComparison.OrdinalIgnoreCase));
            using var s = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        static FileInspect.Item? One(FileInspect.Report r, string block, string id, string? detail = null)
            => r.Items.FirstOrDefault(i => i.Block.StartsWith(block, StringComparison.Ordinal) && i.Id == id && (detail == null || i.Detail.Contains(detail)));

        /// <summary>ID3v2.3 separates several values with "/", so the tag library splits a slash inside one name: AC/DC came back
        /// as two artists and a genre written "Punk / Hardcore / Goth" as pieces that kept their spaces (restfulbee, 2026-12-14:
        /// 176 artists and 26,815 genres on one library). And ID3v1, which cuts text at 30 letters, became facts beside the new
        /// block's under the same names. A real file, written by the tag library itself.</summary>
        static void Id3SlashAndOldBlock(Action<bool, string> assert, string dir)
        {
            string path = Path.Combine(dir, "slash.mp3");
            File.WriteAllBytes(path, StubMp3());
            const string longTitle = "A Very Long Title That Exceeds Thirty Characters";
            using (var f = TagLib.File.Create(path))
            {
                f.RemoveTags(TagLib.TagTypes.AllTags);
                var t = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                t.Version = 3;
                TagLib.Id3v2.TextInformationFrame.Get(t, "TPE1", TagLib.StringType.Latin1, true).Text = new[] { "AC/DC" };
                TagLib.Id3v2.TextInformationFrame.Get(t, "TCON", TagLib.StringType.Latin1, true).Text = new[] { "Punk / Hardcore / Goth" };
                TagLib.Id3v2.TextInformationFrame.Get(t, "TIT2", TagLib.StringType.Latin1, true).Text = new[] { longTitle };
                var v1 = (TagLib.Id3v1.Tag)f.GetTag(TagLib.TagTypes.Id3v1, true);
                v1.Title = longTitle;          // the old block cuts it at 30 letters
                v1.Performers = new[] { "AC/DC" };
                v1.Album = "Only Here";        // a fact no other block carries
                f.Save();
            }
            var r = FileInspect.ReadTags(path);
            assert(r != null, "inspect: the slash fixture was read");
            if (r == null) return;

            var artist = One(r, "ID3v2.3", "TPE1");
            var genre = One(r, "ID3v2.3", "TCON");
            assert(artist != null && artist.Value == "AC/DC" && artist.Values == null,
                $"inspect: a 2.3 text frame is the one string the file holds, so a slash in a name survives ({artist?.Value}, values {(artist?.Values == null ? "none" : string.Join("|", artist.Values))})");
            assert(genre != null && genre.Value == "Punk / Hardcore / Goth" && genre.Values == null,
                $"inspect: and a genre written with slashes keeps its spaces, as one genre ({genre?.Value})");

            var facts = TagFacts.FromItems(r.Items);
            string Plain(string name) => string.Join("|", facts.Where(x => x.Name == name).Select(x => x.Value));
            assert(Plain("artist") == "AC/DC", $"tag-fact: one artist, the name as written ({Plain("artist")})");
            assert(Plain("genre") == "Punk / Hardcore / Goth", $"tag-fact: one genre ({Plain("genre")})");
            assert(Plain("title") == longTitle,
                $"tag-fact: the old block's cut-off title is not a fact beside the new block's ({Plain("title")})");
            assert(Plain("album") == "Only Here",
                $"tag-fact: a fact only the old block carries is still a fact ({Plain("album")})");
            assert(r.Items.Any(i => i.Block == "ID3v1" && i.Id == "title"),
                "tag-fact: the old block's value is still in the inventory, which lists every item");
        }

        /// <summary>A WAV's INFO list. The tag library offers RIFF INFO only through its common fields, and those returned no artist
        /// and no album for files that hold IART and IPRD (restfulbee, 2026-12-14: 21 of 59 in a real library; reproduced here on a
        /// file written byte by byte). The list is read by the ids the file holds instead.</summary>
        static void WavInfoList(Action<bool, string> assert, string dir)
        {
            string path = Path.Combine(dir, "info.wav");
            File.WriteAllBytes(path, Wav(new[] {
                ("IART", "The Artist"), ("IPRD", "The Album"), ("INAM", "The Title"),
                ("ICRD", "2026"), ("IGNR", "Rock"), ("ICMT", "a note"),
            }));
            var r = FileInspect.ReadTags(path);
            assert(r != null && r.Items.Count >= 6, $"inspect: the WAV's INFO list was read ({r?.Items.Count ?? -1} items)");
            if (r == null) return;
            var ids = string.Join(",", r.Items.Where(i => i.Block == "RiffInfo").Select(i => i.Id));
            assert(ids == "IART,IPRD,INAM,ICRD,IGNR,ICMT", $"inspect: every id the file holds, in the file's order ({ids})");
            assert(One(r, "RiffInfo", "IART")?.Value == "The Artist\0",
                "inspect: the value is what the file holds, terminator included");

            // A chunk of no payload before the list used to end the walk, so every INFO field after it was lost (2026-12-14). The
            // header has already moved the file on by eight bytes, so an empty chunk can never be the loop the guard was there for.
            string padded = Path.Combine(dir, "padded.wav");
            File.WriteAllBytes(padded, Wav(new[] { ("INAM", "Padded"), ("IART", "Someone") }, emptyChunkFirst: true));
            var pr = FileInspect.ReadTags(padded);
            string after = string.Join(",", (pr?.Items ?? new List<FileInspect.Item>()).Where(x => x.Block == "RiffInfo").Select(x => x.Id));
            assert(after == "INAM,IART", $"inspect: an empty chunk before the list does not hide what follows it ({after})");



            var facts = TagFacts.FromItems(r.Items);
            string Plain(string name) => string.Join("|", facts.Where(x => x.Name == name).Select(x => x.Value));
            assert(Plain("artist") == "The Artist" && Plain("album") == "The Album" && Plain("title") == "The Title",
                $"tag-fact: a WAV's artist, album and title are facts ({Plain("artist")} / {Plain("album")} / {Plain("title")})");
            assert(Plain("date") == "2026" && Plain("genre") == "Rock", $"tag-fact: and its date and genre ({Plain("date")} / {Plain("genre")})");
            assert(!facts.Any(f => f.Value.Contains("\0")), "tag-fact: no fact's value keeps a terminator");
            assert(!facts.Any(f => f.Name == "ICMT" || f.Value == "a note"), "tag-fact: a comment is free text, mined rather than a fact");
        }

        /// <summary>A smallest WAV: PCM header, an INFO list of the given ids, an empty data chunk. Each value is written with the
        /// terminating NUL a tagger writes.</summary>
        static byte[] Wav((string Id, string Value)[] info, bool emptyChunkFirst = false)
        {
            var list = new List<byte>();
            list.AddRange(Encoding.ASCII.GetBytes("INFO"));
            foreach (var (id, value) in info)
            {
                var v = Encoding.UTF8.GetBytes(value + "\0");
                list.AddRange(Encoding.ASCII.GetBytes(id));
                list.AddRange(BitConverter.GetBytes(v.Length));
                list.AddRange(v);
                if ((v.Length & 1) != 0) list.Add(0);
            }
            var fmt = new List<byte>();
            fmt.AddRange(Encoding.ASCII.GetBytes("fmt "));
            fmt.AddRange(BitConverter.GetBytes(16));
            fmt.AddRange(BitConverter.GetBytes((short)1));      // PCM
            fmt.AddRange(BitConverter.GetBytes((short)1));      // mono
            fmt.AddRange(BitConverter.GetBytes(44100));
            fmt.AddRange(BitConverter.GetBytes(44100));
            fmt.AddRange(BitConverter.GetBytes((short)1));
            fmt.AddRange(BitConverter.GetBytes((short)8));
            var body = new List<byte>();
            body.AddRange(Encoding.ASCII.GetBytes("WAVE"));
            body.AddRange(fmt);
            if (emptyChunkFirst) { body.AddRange(Encoding.ASCII.GetBytes("JUNK")); body.AddRange(BitConverter.GetBytes(0)); }
            body.AddRange(Encoding.ASCII.GetBytes("LIST"));
            body.AddRange(BitConverter.GetBytes(list.Count));
            body.AddRange(list);
            body.AddRange(Encoding.ASCII.GetBytes("data"));
            body.AddRange(BitConverter.GetBytes(0));
            var all = new List<byte>();
            all.AddRange(Encoding.ASCII.GetBytes("RIFF"));
            all.AddRange(BitConverter.GetBytes(body.Count));
            all.AddRange(body);
            return all.ToArray();
        }

        static void Mp3EndToEnd(Action<bool, string> assert, string dir)
        {
            string path = Path.Combine(dir, "tagged.mp3");
            File.WriteAllBytes(path, StubMp3());
            var png = Png(6000, 6000, pad: 200);
            string lyrics = string.Join("\n", Enumerable.Range(1, 40).Select(i => "line " + i + " of the words"));
            using (var f = TagLib.File.Create(path))
            {
                f.RemoveTags(TagLib.TagTypes.AllTags);
                var t = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                t.Version = 3;
                TagLib.Id3v2.TextInformationFrame.Get(t, "TIT2", TagLib.StringType.Latin1, true).Text = new[] { "Title" };
                TagLib.Id3v2.TextInformationFrame.Get(t, "TPE1", TagLib.StringType.UTF16, true).Text = new[] { "Ärtist Ω" };
                TagLib.Id3v2.TextInformationFrame.Get(t, "TPE2", TagLib.StringType.Latin1, true).Text = new[] { "Café" };
                TagLib.Id3v2.TextInformationFrame.Get(t, "TLAN", TagLib.StringType.Latin1, true).Text = new[] { "eng" };
                var comm = TagLib.Id3v2.CommentsFrame.Get(t, "note", "eng", true);
                comm.TextEncoding = TagLib.StringType.Latin1; comm.Text = "a comment";
                var uslt = TagLib.Id3v2.UnsynchronisedLyricsFrame.Get(t, "", "eng", true);
                uslt.TextEncoding = TagLib.StringType.UTF16; uslt.Text = lyrics;
                TagLib.Id3v2.UserTextInformationFrame.Get(t, "MOOD", true).Text = new[] { "calm" };
                var popm = TagLib.Id3v2.PopularimeterFrame.Get(t, "rater@example", true);
                popm.Rating = 196; popm.PlayCount = 7;
                TagLib.Id3v2.PrivateFrame.Get(t, "www.example.com", true).PrivateData = new TagLib.ByteVector(new byte[] { 1, 2, 3, 4, 5 });
                TagLib.Id3v2.UniqueFileIdentifierFrame.Get(t, "http://id.example", true).Identifier = TagLib.ByteVector.FromString("abc123", TagLib.StringType.Latin1);
                t.AddFrame(new TagLib.Id3v2.AttachmentFrame { Type = TagLib.PictureType.FrontCover, MimeType = "image/png", Description = "cover", TextEncoding = TagLib.StringType.Latin1, Data = new TagLib.ByteVector(png) });
                ((TagLib.Id3v1.Tag)f.GetTag(TagLib.TagTypes.Id3v1, true)).Title = "V1 Title";
                f.Save();
            }

            var r = FileInspect.Read(path);
            assert(r.ReadError == null, $"inspect mp3: a readable file reports no read error ({r.ReadError})");
            assert(r.Size == new FileInfo(path).Length, $"inspect mp3: the size is the file's ({r.Size})");
            assert(r.Blocks.SequenceEqual(new[] { "ID3v2.3", "ID3v1" }), $"inspect mp3: both tag blocks on disk are named, ID3v2 with its version ({string.Join(", ", r.Blocks)})");
            assert(r.Audio.Any(kv => kv.Key == "sample rate" && kv.Value.StartsWith("44100", StringComparison.Ordinal)), $"inspect mp3: the header's sample rate is reported ({string.Join("; ", r.Audio.Select(kv => kv.Key + "=" + kv.Value))})");
            assert(r.FlacMd5 == null && r.Ffp.Count == 0, "inspect mp3: a file that is not a FLAC has no header MD5 and no fingerprint-file facts");

            var tit2 = One(r, "ID3v2", "TIT2");
            assert(tit2 != null && tit2.Kind == "text" && tit2.Encoding == "Latin-1" && tit2.Value == "Title" && !tit2.NonAscii, $"inspect mp3: a Latin-1 text frame — encoding, value, plain ASCII ({tit2?.Encoding}, {tit2?.Value}, {tit2?.NonAscii})");
            var tpe1 = One(r, "ID3v2", "TPE1");
            assert(tpe1 != null && tpe1.Encoding == "UTF-16" && tpe1.Value == "Ärtist Ω" && !tpe1.NonAscii, $"inspect mp3: a UTF-16 frame keeps its text, and non-ASCII there is not marked ({tpe1?.Encoding}, {tpe1?.Value}, {tpe1?.NonAscii})");
            var tpe2 = One(r, "ID3v2", "TPE2");
            assert(tpe2 != null && tpe2.Encoding == "Latin-1" && tpe2.Value == "Café" && tpe2.NonAscii, $"inspect mp3: Latin-1 text holding a character above 0x7F is marked ({tpe2?.Encoding}, {tpe2?.Value}, {tpe2?.NonAscii})");
            var tlan = One(r, "ID3v2", "TLAN");
            assert(tlan != null && tlan.Value == "eng", $"inspect mp3: the language frame is a row like any other ({tlan?.Value})");
            var comm2 = One(r, "ID3v2", "COMM");
            assert(comm2 != null && comm2.Detail.Contains("note") && comm2.Detail.Contains("eng") && comm2.Value == "a comment" && comm2.Kind == "text", $"inspect mp3: a comment carries its description and language ({comm2?.Detail} | {comm2?.Value})");
            var uslt2 = One(r, "ID3v2", "USLT");
            assert(uslt2 != null && uslt2.Kind == "lyrics" && uslt2.Value == lyrics && uslt2.Detail.Contains("eng"), $"inspect mp3: lyrics are their own kind and are whole ({uslt2?.Kind}, {uslt2?.Value?.Length})");
            var txxx = One(r, "ID3v2", "TXXX", "MOOD");
            assert(txxx != null && txxx.Value == "calm", $"inspect mp3: a user text frame is named by its description ({txxx?.Detail} | {txxx?.Value})");
            var popm2 = One(r, "ID3v2", "POPM");
            assert(popm2 != null && popm2.Kind == "binary" && popm2.Detail.Contains("rater@example") && popm2.Value == "rating 196, play count 7", $"inspect mp3: a rating frame is decoded — who, rating, play count ({popm2?.Detail} | {popm2?.Value})");
            var priv = One(r, "ID3v2", "PRIV");
            assert(priv != null && priv.Kind == "binary" && priv.Detail == "www.example.com" && priv.Bytes == 5 && priv.Value == null, $"inspect mp3: a private frame is its owner and a byte count, with no value made up for it ({priv?.Detail}, {priv?.Bytes}, {priv?.Value})");
            var ufid = One(r, "ID3v2", "UFID");
            assert(ufid != null && ufid.Detail == "http://id.example" && ufid.Value == "abc123", $"inspect mp3: a unique-file id is its owner and identifier ({ufid?.Detail} | {ufid?.Value})");
            var pic = One(r, "ID3v2", "APIC");
            assert(pic != null && pic.Kind == "picture" && pic.Mime == "image/png" && pic.PictureType == "FrontCover" && pic.Bytes == png.Length && pic.Width == 6000 && pic.Height == 6000 && pic.DeclaredWidth == -1,
                $"inspect mp3: a picture — type, declared mime, bytes, size read from the data, no declared size in ID3 ({pic?.Mime}, {pic?.PictureType}, {pic?.Bytes}, {pic?.Width}x{pic?.Height}, {pic?.DeclaredWidth})");
            var v1 = One(r, "ID3v1", "title");
            assert(v1 != null && v1.Value == "V1 Title" && v1.Encoding == "none declared", $"inspect mp3: an ID3v1 field declares no encoding ({v1?.Value}, {v1?.Encoding})");
            assert(r.Items.Count(i => i.Block == "ID3v2.3") == 11, $"inspect mp3: every frame written is one row, none invented ({r.Items.Count(i => i.Block == "ID3v2.3")})");

            var cut = FileInspect.Render(r, full: false);
            var whole = FileInspect.Render(r, full: true);
            assert(cut.Count > 0 && !string.Join("\n", cut).Contains("line 40 of the words") && cut.Any(l => l.Contains(lyrics.Length + " characters")),
                "inspect mp3: a long value is cut and its full length stated");
            assert(string.Join("\n", whole).Contains("line 40 of the words"), "inspect mp3: the full form prints the long value whole");
            assert(cut.Any(l => l.Contains("TPE2") && l.Contains("non-ASCII")) && !cut.Any(l => l.Contains("TIT2") && l.Contains("non-ASCII")), "inspect mp3: the non-ASCII mark is printed on the Latin-1 row that has it and no other");
            assert(cut.Any(l => l.Contains("6000 x 6000")), "inspect mp3: the picture's size is printed");
            string all = string.Join("\n", whole).ToLowerInvariant();
            assert(!new[] { "oversized", "excessive", "suspicious", "invalid", "warning", "should" }.Any(all.Contains), "inspect mp3: the report passes no judgement on what it lists");
            Json(assert, r, lyrics, png.Length);
        }

        /// <summary>--inspect --json: one document holding every item the report holds, each value whole, the picture's read and
        /// declared size, the blocks in order — what a page drills down into.</summary>
        static void Json(Action<bool, string> assert, FileInspect.Report r, string lyrics, int pngBytes)
        {
            string json = FileInspect.ToJson(r);
            System.Text.Json.JsonDocument doc;
            try { doc = System.Text.Json.JsonDocument.Parse(json); }
            catch (Exception ex) { assert(false, "inspect json: the output parses as one JSON document (" + ex.Message + ")"); return; }
            using (doc)
            {
                var root = doc.RootElement;
                assert(root.GetProperty("kind").GetString() == "truedat-inspect" && root.GetProperty("formatVersion").GetInt32() == 1, "inspect json: kind and formatVersion name the shape");
                assert(root.GetProperty("path").GetString() == r.Path && root.GetProperty("size").GetInt64() == r.Size, "inspect json: path and size are the file's");
                var blocks = root.GetProperty("blocks").EnumerateArray().Select(b => b.GetString()).ToList();
                assert(blocks.SequenceEqual(r.Blocks), $"inspect json: the blocks, in order ({string.Join(", ", blocks)})");
                var items = root.GetProperty("items").EnumerateArray().ToList();
                assert(items.Count == r.Items.Count && r.Items.Count > 8, $"inspect json: every item the report holds ({items.Count} of {r.Items.Count})");
                System.Text.Json.JsonElement Item(string block, string id) => items.First(e => e.GetProperty("block").GetString()!.StartsWith(block, StringComparison.Ordinal) && e.GetProperty("id").GetString() == id);
                var uslt = Item("ID3v2", "USLT");
                assert(uslt.GetProperty("kind").GetString() == "lyrics" && uslt.GetProperty("value").GetString() == lyrics, "inspect json: a long value is whole, never cut");
                var tpe2 = Item("ID3v2", "TPE2");
                assert(tpe2.GetProperty("encoding").GetString() == "Latin-1" && tpe2.GetProperty("nonAscii").GetBoolean() && tpe2.GetProperty("value").GetString() == "Café", "inspect json: an item's declared encoding and the non-ASCII mark");
                var pic = Item("ID3v2", "APIC");
                assert(pic.GetProperty("kind").GetString() == "picture" && pic.GetProperty("bytes").GetInt64() == pngBytes && pic.GetProperty("width").GetInt32() == 6000
                       && pic.GetProperty("declaredWidth").ValueKind == System.Text.Json.JsonValueKind.Null && pic.GetProperty("mime").GetString() == "image/png"
                       && pic.GetProperty("sha256").GetString()!.Length == 64, "inspect json: a picture with its bytes, read size, hash, and a null declared size where the format has none");
                assert(Item("ID3v1", "title").GetProperty("value").GetString() == "V1 Title", "inspect json: the ID3v1 block's items are there beside ID3v2's");
                assert(!Item("ID3v2", "TIT2").TryGetProperty("mime", out _), "inspect json: picture fields only on a picture");
                assert(root.GetProperty("audio").GetArrayLength() == r.Audio.Count && root.GetProperty("identity").GetArrayLength() == r.Identity.Count, "inspect json: the header facts and the identity, one entry each");
            }
        }

        static void FlacEndToEnd(Action<bool, string> assert, string dir)
        {
            string folder = Path.Combine(dir, "album");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "01 One.flac");
            File.WriteAllBytes(path, Flac(KnownMd5));
            var png = Png(640, 480);
            using (var f = TagLib.File.Create(path))
            {
                var x = (TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph, true);
                x.SetField("TITLE", "Flac Title");
                x.SetField("LANGUAGE", "eng");
                x.SetField("LYRICS", "one\ntwo");
                x.SetField("ARTIST", new[] { "First", "Second" });
                f.Tag.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(png)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png", Description = "front" } };
                f.Save();
            }
            File.WriteAllText(Path.Combine(folder, "listed.ffp"), ";made by a test\r\n00 Original Name.flac:" + Hex(KnownMd5) + "\r\n");
            File.WriteAllText(Path.Combine(folder, "other.ffp"), "something else.flac:" + new string('b', 32) + "\r\n");

            var r = FileInspect.Read(path);
            assert(r.ReadError == null, $"inspect flac: a readable file reports no read error ({r.ReadError})");
            assert(r.FlacMd5 == Hex(KnownMd5), $"inspect flac: the header MD5 survives the tags being rewritten ({r.FlacMd5})");
            assert(r.Blocks.Contains("Vorbis comment"), $"inspect flac: the Vorbis comment block is named ({string.Join(", ", r.Blocks)})");
            var title = One(r, "Vorbis", "TITLE");
            assert(title != null && title.Value == "Flac Title" && title.Encoding == "UTF-8", $"inspect flac: a Vorbis field, with the encoding the format fixes ({title?.Value}, {title?.Encoding})");
            assert(One(r, "Vorbis", "LANGUAGE")?.Value == "eng", "inspect flac: the language field is a row like any other");
            assert(One(r, "Vorbis", "LYRICS")?.Kind == "lyrics", "inspect flac: a lyrics field is the lyrics kind");
            assert(r.Items.Count(i => i.Id == "ARTIST") == 2, $"inspect flac: a field given twice is two rows ({r.Items.Count(i => i.Id == "ARTIST")})");
            var pic = r.Items.FirstOrDefault(i => i.Kind == "picture");
            assert(pic != null && pic.Bytes == png.Length && pic.Width == 640 && pic.Height == 480 && pic.Mime == "image/png", $"inspect flac: the picture block — bytes, mime, size read from the data ({pic?.Bytes}, {pic?.Mime}, {pic?.Width}x{pic?.Height})");
            assert(pic != null && pic.DeclaredWidth >= 0 && pic.DeclaredHeight >= 0, $"inspect flac: a FLAC picture block also reports the size it declares ({pic?.DeclaredWidth}x{pic?.DeclaredHeight})");
            assert(r.Ffp.Count == 2, $"inspect flac: every fingerprint file in the folder is reported ({r.Ffp.Count})");
            var listed = r.Ffp.FirstOrDefault(x => x.File == "listed.ffp");
            var other = r.Ffp.FirstOrDefault(x => x.File == "other.ffp");
            assert(listed != null && listed.Listed && listed.ListedAs == "00 Original Name.flac", $"inspect flac: a fingerprint file that lists this audio says under what name ({listed?.Listed}, {listed?.ListedAs})");
            assert(other != null && !other.Listed && other.ListedAs == null, $"inspect flac: one that does not list it says so ({other?.Listed})");

            var lines = FileInspect.Render(r, full: false);
            assert(lines.Any(l => l.Contains(Hex(KnownMd5))), "inspect flac: the header MD5 is printed");
            assert(lines.Any(l => l.Contains("listed.ffp") && l.Contains("00 Original Name.flac")) && lines.Any(l => l.Contains("other.ffp") && l.Contains("does not list")), "inspect flac: both fingerprint-file facts are printed");

            Program.InspectIdentity(r);
            assert(r.Identity.Any(kv => kv.Key == "audioStreamSha256" && kv.Value.Length == 64), $"inspect flac: the identity section carries the scan's audio hash ({string.Join("; ", r.Identity.Select(kv => kv.Key.Trim() + "=" + kv.Value))})");
            assert(r.Identity.Any(kv => kv.Key.Trim() == "sampleRate" && kv.Value == "44100") && r.Identity.Any(kv => kv.Key.Trim() == "codec" && kv.Value.StartsWith("flac", StringComparison.Ordinal)),
                "inspect flac: and the fingerprint facts, from the scan's own function");
            assert(FileInspect.Render(r, false).Any(l => l.Contains("audioStreamSha256")), "inspect flac: the identity section is printed");

            // The catalog's entry for the file, found by path whatever its case, printed field by field.
            string catalog = Path.Combine(dir, "mbxmoods.json");
            string key = System.Text.Json.JsonSerializer.Serialize(path.ToUpperInvariant());
            File.WriteAllText(catalog, "{\"version\":1,\"tracks\":{" + key + ":{\"bpm\":120.5,\"key\":\"C\",\"mfcc\":[" + string.Join(",", Enumerable.Range(1, 80).Select(i => "0." + (1000 + i))) + "]}}}");
            Program.InspectCatalog(r, catalog);
            assert(r.CatalogPath == catalog && r.InCatalog, $"inspect catalog: the file is found in the catalog by its path, whatever the case ({r.InCatalog})");
            assert(r.Catalog.Any(kv => kv.Key.Trim() == "bpm" && kv.Value == "120.5"), $"inspect catalog: a field is printed as the catalog writer writes it ({string.Join("; ", r.Catalog.Take(6).Select(kv => kv.Key.Trim() + "=" + kv.Value))})");
            var catLines = FileInspect.Render(r, false);
            assert(catLines.Any(l => l.Contains(catalog)) && catLines.Any(l => l.Contains("bpm") && l.Contains("120.5")), "inspect catalog: the catalog section names the catalog and prints the field");
            var absent = FileInspect.Read(Path.Combine(folder, "listed.ffp"));
            Program.InspectCatalog(absent, catalog);
            assert(!absent.InCatalog && absent.Catalog.Count == 0 && FileInspect.Render(absent, false).Any(l => l.Contains("not in it")), "inspect catalog: a file the catalog does not hold says so and lists no field");
            var none = FileInspect.Read(path);
            Program.InspectCatalog(none, null);
            assert(none.CatalogPath == null && !FileInspect.Render(none, false).Any(l => l.Contains("catalog holds")), "inspect catalog: with no catalog found there is no catalog section");

            string unset = Path.Combine(folder, "02 Unset.flac");
            File.WriteAllBytes(unset, Flac(new byte[16]));
            var u = FileInspect.Read(unset);
            assert(u.FlacMd5 == new string('0', 32) && u.Ffp.All(x => !x.Listed), $"inspect flac: an unset MD5 is reported as unset and matches no fingerprint line ({u.FlacMd5})");
            assert(FileInspect.Render(u, false).Any(l => l.Contains("not set")), "inspect flac: an unset MD5 prints as not set");
        }

        static void Unreadable(Action<bool, string> assert, string dir)
        {
            string path = Path.Combine(dir, "garbage.mp3");
            var junk = new byte[4096];
            new Random(7).NextBytes(junk);
            File.WriteAllBytes(path, junk);
            FileInspect.Report? r = null;
            string? threw = null;
            try { r = FileInspect.Read(path); } catch (Exception ex) { threw = ex.GetType().Name; }
            assert(threw == null && r != null && r.Size == 4096, $"inspect: a file the tag reader cannot make sense of still gets a report ({threw})");
            assert(r != null && FileInspect.Render(r, false).Count > 0, "inspect: and that report prints");
        }

        /// <summary>N5: --inspect --json through the command line keeps stdout one JSON document when the catalog cannot be read:
        /// the loader's warning goes to stderr.</summary>
        static void JsonCli(Action<bool, string> assert, string dir)
        {
            var exe = typeof(Program).Assembly.Location;
            var clip = Path.Combine(dir, "clip.flac");
            var src = Path.Combine(Path.GetDirectoryName(exe) ?? ".", "..", "..", "..", "..", "tests", "edges", "fixtures", "clip-44k-stereo-short.flac");
            if (!File.Exists(src)) { Console.WriteLine("  NOT RUN  inspect json through the command line: the repo's test clip is not beside the build"); return; }
            File.Copy(src, clip, true);
            var catalog = Path.Combine(dir, "held", "mbxmoods.json");
            Directory.CreateDirectory(Path.GetDirectoryName(catalog)!);
            File.WriteAllText(catalog, "{\"tracks\":{}}");
            try
            {
                string stdout, stderr; int exit;
                using (new FileStream(catalog, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    SmfmCaptureSelfTest.Child(exe, dir, "--no-config --inspect \"" + clip + "\" --moods \"" + catalog + "\" --json", out exit, out stdout, out stderr);
                bool parses;
                try { using (System.Text.Json.JsonDocument.Parse(stdout)) parses = true; } catch { parses = false; }
                assert(exit == 0 && parses, $"inspect json cli: with the catalog held by another program, stdout is still one JSON document (exit {exit}, starts {(stdout.Length > 40 ? stdout.Substring(0, 40) : stdout).Replace("\r", " ").Replace("\n", " ")})");
                assert(stderr.Contains("WARNING"), "inspect json cli: and the catalog warning goes to stderr");
            }
            catch (Exception ex) { assert(false, "inspect json cli: threw " + ex.GetType().Name + ": " + ex.Message); }
        }
    }
}
