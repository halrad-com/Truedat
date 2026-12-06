using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Truedat.Store;

namespace Truedat
{
    /// <summary>The inventory of a file's tags (store v7, tag_item): the rows a real file gives, and the store rows.</summary>
    internal static class TagItemSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tagitem-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                RealFile(assert, root);
                using (StoreLog.Quiet()) Stored(assert, root);
            }
            catch (Exception ex) { assert(false, "tag-item: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static string Show(TagItems.Row r) => r.Block + " " + r.Id + (r.Detail.Length > 0 ? ":" + r.Detail : "") + " " + r.Kind + " " + (r.Encoding ?? "-") + " " + r.Bytes
            + (r.NonAscii ? " high" : "") + (r.Kind == "picture" ? " " + r.Mime + " " + r.PictureType + " " + r.Width + "x" + r.Height + " " + (r.Sha256 ?? "nohash") : "");

        internal static string TaggedMp3(string path, byte[] png)
        {
            File.WriteAllBytes(path, FileInspectSelfTest.StubMp3());
            using (var f = TagLib.File.Create(path))
            {
                var tag = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                tag.Version = 3;
                var title = TagLib.Id3v2.TextInformationFrame.Get(tag, "TIT2", true);
                title.TextEncoding = TagLib.StringType.Latin1; title.Text = new[] { "Café" };
                var lyr = TagLib.Id3v2.UnsynchronisedLyricsFrame.Get(tag, "", "eng", true);
                lyr.TextEncoding = TagLib.StringType.UTF16; lyr.Text = "la la";
                var comm = TagLib.Id3v2.CommentsFrame.Get(tag, "", "eng", true);
                comm.TextEncoding = TagLib.StringType.UTF16; comm.Text = "a note";
                tag.AddFrame(new TagLib.Id3v2.AttachmentFrame(new TagLib.Picture(new TagLib.ByteVector(png)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png", Description = "" }));
                f.Save();
            }
            using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(png).Select(b => b.ToString("x2")));
        }

        static void RealFile(Action<bool, string> assert, string root)
        {
            string mp3 = Path.Combine(root, "tagged.mp3"), plain = Path.Combine(root, "plain.flac");
            var png = FileInspectSelfTest.Png(300, 200);
            string pngSha = TaggedMp3(mp3, png);
            File.WriteAllBytes(plain, FileInspectSelfTest.Flac(new byte[16]));

            var read = TagFacts.ReadAll(mp3);
            var rows = read?.Items ?? new List<TagItems.Row>();
            string kinds = string.Join(",", rows.Select(r => r.Id + "=" + r.Kind));
            assert(rows.Count == 5 && rows.All(r => r.Block == "ID3v2.3") && kinds.Contains("TSSE=text") && kinds.Contains("TIT2=text") && kinds.Contains("USLT=lyrics") && kinds.Contains("COMM=text") && kinds.Contains("APIC=picture"),
                $"tag-item: every item in the file's tags is a row with its block and kind ({rows.Count}: {kinds})");
            var title = rows.FirstOrDefault(r => r.Id == "TIT2");
            var lyrics = rows.FirstOrDefault(r => r.Id == "USLT");
            assert(title != null && title.Encoding == "Latin-1" && title.NonAscii && title.Bytes > 0 && lyrics != null && lyrics.Encoding == "UTF-16" && !lyrics.NonAscii && lyrics.Detail == "[eng]",
                $"tag-item: a row carries the encoding the item declares, its size, and whether single-byte text holds a character above 0x7F ({(title == null ? "no title" : Show(title))}; {(lyrics == null ? "no lyrics" : Show(lyrics))})");
            var pic = rows.FirstOrDefault(r => r.Kind == "picture");
            assert(pic != null && pic.Mime == "image/png" && pic.PictureType == "FrontCover" && pic.Width == 300 && pic.Height == 200 && pic.Bytes == png.Length && pic.Sha256 == pngSha,
                $"tag-item: a picture's row carries its declared type, its size read from the image, its bytes and the hash of its data ({(pic == null ? "none" : Show(pic))})");
            assert(TagFacts.ReadAll(plain)?.Items.Count == 0, "tag-item: a file with no tags gives an empty inventory");
            assert(TagFacts.ReadAll(Path.Combine(root, "missing.mp3")) == null, "tag-item: a file that cannot be read gives no inventory at all");
        }

        static TagItems.Row Row(string id, string kind, long bytes, string? encoding = "UTF-8") => new TagItems.Row { Block = "Vorbis comment", Id = id, Kind = kind, Bytes = bytes, Encoding = encoding };

        static TrackEntry Entry(char sha, List<TagItems.Row>? items) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagItems = items,
        };

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "tagitem-selftest" : "1", "fixture", null, null);

        static string Rows(string store)
        {
            var parts = new List<string>();
            using (var db = SqliteDb.Open(store, create: false))
            using (var st = db.Prepare("SELECT l.rel_path, i.seq, i.block, i.id, i.kind, i.bytes, i.encoding, i.non_ascii, i.mime, i.width, i.content_sha256 FROM tag_item i JOIN track_location l ON l.id = i.location_id ORDER BY l.rel_path, i.seq;"))
                while (st.Step())
                    parts.Add(st.GetString(0) + "#" + st.GetInt64(1) + ":" + st.GetString(3) + "/" + st.GetString(4) + "/" + st.GetInt64(5) + "/" + (st.IsNull(6) ? "-" : st.GetString(6)) + "/" + st.GetInt64(7)
                        + (st.IsNull(8) ? "" : "/" + st.GetString(8) + "/" + st.GetInt64(9) + "/" + st.GetString(10)));
            return string.Join(" ", parts);
        }

        static void Stored(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var catalog = Path.Combine(root, "lib", Program.MoodsFileName);

            var pic = Row("METADATA_BLOCK_PICTURE", "picture", 900, null); pic.Mime = "image/jpeg"; pic.PictureType = "FrontCover"; pic.Width = 500; pic.Height = 500; pic.Sha256 = new string('c', 64);
            var high = Row("TITLE", "text", 5); high.NonAscii = true;
            Scan(store, music, a, Entry('a', new List<TagItems.Row> { high, Row("LYRICS", "lyrics", 1200), pic }));
            Scan(store, music, b, Entry('b', new List<TagItems.Row>()));
            string rows = Rows(store);
            assert(rows == "a.flac#0:TITLE/text/5/UTF-8/1 a.flac#1:LYRICS/lyrics/1200/UTF-8/0 a.flac#2:METADATA_BLOCK_PICTURE/picture/900/-/0/image/jpeg/500/" + new string('c', 64),
                $"tag-item: a copy's inventory is a row per item in the order found; a file with no tags has no row ({rows})");
            string cols;
            using (var db = SqliteDb.Open(store, create: false)) cols = db.ExecScalar("SELECT group_concat(name, ',') FROM pragma_table_info('tag_item');") ?? "";
            assert(cols.Length > 0 && !cols.Split(',').Contains("value"), $"tag-item: the inventory holds no values ({cols})");

            Scan(store, music, a, Entry('a', null), "import");
            assert(Rows(store) == rows, $"tag-item: an arrival whose tags were not read changes nothing ({Rows(store)})");

            Scan(store, music, a, Entry('a', new List<TagItems.Row> { Row("TITLE", "text", 7) }));
            assert(Rows(store) == "a.flac#0:TITLE/text/7/UTF-8/0", $"tag-item: a copy read again holds what is in its tags now, the earlier rows gone ({Rows(store)})");

            var read = new TagFacts.TagRead(); read.Items.Add(Row("ARTIST", "text", 3));
            int wrote = TagFactStore.WriteByPath(store, new Dictionary<string, TagFacts.TagRead>(PathComparer.Instance)
            {
                [b] = read, [Path.Combine(music, "not-stored.flac")] = read,
            });
            string after = Rows(store);
            assert(wrote == 1 && after == "a.flac#0:TITLE/text/7/UTF-8/0 b.flac#0:ARTIST/text/3/UTF-8/0", $"tag-item: a backfill writes the inventory of copies the store holds ({wrote} changed; {after})");
            assert(TagFactStore.WriteByPath(store, new Dictionary<string, TagFacts.TagRead>(PathComparer.Instance) { [b] = read }) == 0, "tag-item: the same inventory again writes nothing");

            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Contains("b.flac") && !text.Contains("tag_item") && !text.Contains("METADATA_BLOCK"), "tag-item: the inventory is not in the catalog");
        }
    }
}
