using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Truedat.Store;

namespace Truedat
{
    /// <summary>What is found in comments and lyrics (store v7, tag_found): the patterns, the lyrics counts, a lyrics file
    /// beside the audio, a real file, and the store rows.</summary>
    internal static class TagMiningSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tagmining-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                Comments(assert);
                LyricsInTags(assert);
                Beside(assert, root);
                using (StoreLog.Quiet()) Stored(assert, root);
            }
            catch (Exception ex) { assert(false, "tag-mining: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static FileInspect.Item Item(string block, string id, string detail, string? value, string kind = "text")
            => new FileInspect.Item { Block = block, Id = id, Detail = detail, Value = value, Kind = kind };

        static string Show(IEnumerable<TagMining.Found> f) => string.Join(" | ", f.Select(x => x.Source + ":" + x.Name + "=" + x.Value + " <" + x.Origin + ">"));
        static string Sha(byte[] d) { using (var sha = SHA256.Create()) return string.Concat(sha.ComputeHash(d).Select(b => b.ToString("x2"))); }

        static void Comments(Action<bool, string> assert)
        {
            string amazon = Show(TagMining.FromItems(new[] { Item("ID3v2.3", "COMM", "[eng]", "Amazon.com Song ID: 201234567") }));
            assert(amazon == "comment:amazon_song_id=201234567 <ID3v2.3 COMM> | comment:store_named=Amazon <ID3v2.3 COMM>", $"tag-mining: a comment's song id and the store it names are each a row ({amazon})");

            string tube = Show(TagMining.FromItems(new[] { Item("MP4", "©cmt", "", "https://www.youtube.com/watch?v=dQw4w9WgXcQ.") }));
            assert(tube == "comment:url=https://www.youtube.com/watch?v=dQw4w9WgXcQ <MP4 ©cmt> | comment:youtube_id=dQw4w9WgXcQ <MP4 ©cmt> | comment:store_named=YouTube <MP4 ©cmt>",
                $"tag-mining: a link is a row as written, less the punctuation after it, and a video's id is its own row ({tube})");

            string rip = Show(TagMining.FromItems(new[] { Item("Vorbis comment", "COMMENT", "", "*** Ripped by Some Handle ***\nEncoded by: A Tool 1.2\nASIN: B000002UAL") }));
            assert(rip == "comment:asin=B000002UAL <Vorbis comment COMMENT> | comment:ripped_by=Some Handle <Vorbis comment COMMENT> | comment:encoded_by=A Tool 1.2 <Vorbis comment COMMENT>",
                $"tag-mining: who ripped or encoded a file is the rest of that line, and an ASIN is its ten characters ({rip})");

            string twice = Show(TagMining.FromItems(new[] { Item("ASF", "Description", "content description", "from Bandcamp. http://x.example/a http://x.example/a"), Item("ID3v1", "comment", "", "from bandcamp") }));
            assert(twice == "comment:url=http://x.example/a <ASF Description> | comment:store_named=Bandcamp <ASF Description> | comment:store_named=Bandcamp <ID3v1 comment>",
                $"tag-mining: the same thing found twice in one item is one row; found in two items it is a row for each ({twice})");

            string none = Show(TagMining.FromItems(new[] { Item("ID3v2.3", "COMM", "[eng]", "a private note"), Item("ID3v2.3", "TIT2", "", "Ripped by Nobody http://t.example"), Item("ID3v2.3", "COMM", "", null) }));
            assert(none == "", $"tag-mining: a comment that holds none of it gives no row, and only comments are searched ({none})");
        }

        static void LyricsInTags(Action<bool, string> assert)
        {
            const string plain = "first line\r\n\r\nsecond line\n";
            string a = Show(TagMining.FromItems(new[] { Item("ID3v2.3", "USLT", "[eng]", plain, "lyrics") }));
            assert(a == "lyrics:language=eng <ID3v2.3 USLT> | lyrics:lines=2 <ID3v2.3 USLT> | lyrics:chars=" + plain.Length + " <ID3v2.3 USLT> | lyrics:timed_lines=0 <ID3v2.3 USLT> | lyrics:sha256=" + Sha(Encoding.UTF8.GetBytes(plain)) + " <ID3v2.3 USLT>",
                $"tag-mining: lyrics give the language their frame declares, their lines that hold something, their characters, and a hash of the text; never the text ({a})");

            const string timed = "[00:12.50]one\n[01:02.00]two\nno stamp";
            string b = Show(TagMining.FromItems(new[] { Item("Vorbis comment", "LYRICS", "", timed, "lyrics") }).Where(f => f.Name != "sha256"));
            assert(b == "lyrics:lines=3 <Vorbis comment LYRICS> | lyrics:chars=" + timed.Length + " <Vorbis comment LYRICS> | lyrics:timed_lines=2 <Vorbis comment LYRICS>",
                $"tag-mining: a line that begins with a time stamp is counted as timed; a block that declares no language gives none ({b})");

            string c = Show(TagMining.FromItems(new[] { Item("ID3v2.4", "SYLT", "[fra]", "un\ndeux", "lyrics") }).Where(f => f.Name == "timed_lines" || f.Name == "language"));
            assert(c == "lyrics:language=fra <ID3v2.4 SYLT> | lyrics:timed_lines=2 <ID3v2.4 SYLT>", $"tag-mining: every line of a synchronized lyrics frame is timed ({c})");
        }

        static void Beside(Action<bool, string> assert, string root)
        {
            string dir = Path.Combine(root, "beside"); Directory.CreateDirectory(dir);
            string audio = Path.Combine(dir, "song.flac"), staged = Path.Combine(root, "staged.flac");
            File.WriteAllBytes(audio, FileInspectSelfTest.Flac(new byte[16])); File.Copy(audio, staged);
            byte[] lrc = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("[00:01.00]un\n[00:02.00]deux\n")).ToArray();
            File.WriteAllBytes(Path.Combine(dir, "song.lrc"), lrc);
            File.WriteAllText(Path.Combine(dir, "song.txt"), "a rip log, or anything else");
            string big = Path.Combine(dir, "big.flac");
            File.WriteAllBytes(big, FileInspectSelfTest.Flac(new byte[16]));
            File.WriteAllBytes(Path.Combine(dir, "big.lrc"), new byte[TagMining.FileLimit + 1]);
            File.WriteAllText(Path.Combine(dir, "other.lrc"), "not this song's");

            string direct = Show(TagFacts.ReadAll(audio)?.Found ?? new List<TagMining.Found>());
            string want = "lyrics-file:bytes=" + lrc.Length + " <song.lrc> | lyrics-file:lines=2 <song.lrc> | lyrics-file:chars=28 <song.lrc> | lyrics-file:timed_lines=2 <song.lrc> | lyrics-file:sha256=" + Sha(lrc) + " <song.lrc>";
            assert(direct == want, $"tag-mining: a .lrc with the audio file's name gives its size, counts and the hash of its bytes; a .txt of the same name is not read; another song's file is not read ({direct})");
            string bigFound = Show(TagFacts.ReadAll(big)?.Found ?? new List<TagMining.Found>());
            assert(bigFound == "lyrics-file:bytes=" + (TagMining.FileLimit + 1) + " <big.lrc>", $"tag-mining: a .lrc over the limit gives its size alone ({bigFound})");
            string viaStaged = Show(TagFacts.ReadAll(staged, audio)?.Found ?? new List<TagMining.Found>());
            assert(viaStaged == want, $"tag-mining: when a staged copy is read, the lyrics file is looked for beside the file itself ({viaStaged})");
            assert((TagFacts.ReadAll(staged)?.Found.Count ?? -1) == 0, "tag-mining: a file with no comment, no lyrics and no lyrics file beside it gives an empty set");

            // --lyrics-files / config lyrics-files: which files beside the audio are read, without a new build.
            var saved = TagMining.LyricsFileExtensions;
            try
            {
                assert(TagMining.TrySetLyricsFiles("lrc, .TXT", out var e1) && string.Join(",", TagMining.LyricsFileExtensions) == ".lrc,.txt" && e1 == null,
                    $"tag-mining: --lyrics-files takes a list, with or without dots, any case ({string.Join(",", TagMining.LyricsFileExtensions)})");
                string withTxt = Show(TagFacts.ReadAll(audio)?.Found ?? new List<TagMining.Found>());
                assert(withTxt.Contains("<song.txt>") && withTxt.Contains("<song.lrc>"), $"tag-mining: a .txt is read once --lyrics-files names it ({withTxt})");
                TagMining.LyricsFileExtensions = saved;
                assert(!TagMining.TrySetLyricsFiles("lrc,a/b", out var e2) && e2 != null && TagMining.LyricsFileExtensions == saved,
                    "tag-mining: an extension holding a path character is refused and changes nothing");
                assert(!TagMining.TrySetLyricsFiles(" , ", out var e3) && e3 != null, "tag-mining: an empty list is refused");
                assert(string.Join(",", saved) == ".lrc", "tag-mining: the default is .lrc alone");
            }
            finally { TagMining.LyricsFileExtensions = saved; }

            string mp3 = Path.Combine(dir, "real.mp3");
            TagItemSelfTest.TaggedMp3(mp3, FileInspectSelfTest.Png(4, 4));
            using (var f = TagLib.File.Create(mp3))
            {
                var tag = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                TagLib.Id3v2.CommentsFrame.Get(tag, "", "eng", true).Text = "Ripped by A Handle";
                f.Save();
            }
            string real = Show((TagFacts.ReadAll(mp3)?.Found ?? new List<TagMining.Found>()).Where(f => f.Name != "sha256"));
            assert(real == "lyrics:language=eng <ID3v2.3 USLT> | lyrics:lines=1 <ID3v2.3 USLT> | lyrics:chars=5 <ID3v2.3 USLT> | lyrics:timed_lines=0 <ID3v2.3 USLT> | comment:ripped_by=A Handle <ID3v2.3 COMM>",
                $"tag-mining: a real file's comment and lyrics frames are read the same way ({real})");
        }

        static TagMining.Found F(string source, string name, string value, string origin) => new TagMining.Found { Source = source, Name = name, Value = value, Origin = origin };

        static TrackEntry Entry(char sha, List<TagMining.Found>? found) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagFound = found,
        };

        static void Scan(string store, string music, string path, TrackEntry e)
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, "essentia", "tagmining-selftest", "fixture", null, null);

        static string Rows(string store)
        {
            var parts = new List<string>();
            using (var db = SqliteDb.Open(store, create: false))
            using (var st = db.Prepare("SELECT l.rel_path, f.seq, f.source, f.name, f.value, f.origin FROM tag_found f JOIN track_location l ON l.id = f.location_id ORDER BY l.rel_path, f.seq;"))
                while (st.Step()) parts.Add(st.GetString(0) + "#" + st.GetInt64(1) + ":" + st.GetString(2) + "/" + st.GetString(3) + "=" + st.GetString(4) + "@" + st.GetString(5));
            return string.Join(" ", parts);
        }

        static void Stored(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var catalog = Path.Combine(root, "lib", Program.MoodsFileName);

            var set = new List<TagMining.Found> { F("comment", "url", "http://x.example/a", "Vorbis comment COMMENT"), F("lyrics", "lines", "12", "Vorbis comment LYRICS") };
            Scan(store, music, a, Entry('a', set));
            Scan(store, music, b, Entry('b', new List<TagMining.Found>()));
            string rows = Rows(store);
            assert(rows == "a.flac#0:comment/url=http://x.example/a@Vorbis comment COMMENT a.flac#1:lyrics/lines=12@Vorbis comment LYRICS",
                $"tag-mining: what was found is a row each in the store, in order; a file with nothing found has no row ({rows})");

            Scan(store, music, a, Entry('a', null));
            assert(Rows(store) == rows, "tag-mining: an arrival whose tags were not read changes no row");
            var read = new TagFacts.TagRead { Found = new List<TagMining.Found> { F("lyrics-file", "bytes", "40", "a.lrc") } };
            int changed = TagFactStore.WriteByPath(store, new[] { new KeyValuePair<string, TagFacts.TagRead>(a, read) });
            int again = TagFactStore.WriteByPath(store, new[] { new KeyValuePair<string, TagFacts.TagRead>(a, read) });
            string after = Rows(store);
            assert(changed == 1 && again == 0 && after == "a.flac#0:lyrics-file/bytes=40@a.lrc", $"tag-mining: a later read replaces the file's set whole, and the same read again changes nothing ({changed}, {again}: {after})");

            // A store an earlier build left at schema 7 without the table gets it on open.
            using (var db = SqliteDb.Open(store, create: false)) db.Exec("DROP TABLE tag_found;");
            Scan(store, music, a, Entry('a', set));
            assert(Rows(store) == rows, $"tag-mining: a schema 7 store made before the table existed gains it when it is next opened for writing ({Rows(store)})");

            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Length > 0 && !text.Contains("x.example") && !text.Contains("tagFound"), "tag-mining: none of it is in the catalog");
        }
    }
}
