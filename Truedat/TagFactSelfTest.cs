using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>What a file's tags declare (store v7, tag_fact): the per-container spellings, a real file read, and the store rows.</summary>
    internal static class TagFactSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Names(assert);
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tagfact-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                RealFiles(assert, root);
                using (StoreLog.Quiet()) Stored(assert, root);
            }
            catch (Exception ex) { assert(false, "tag-fact: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static FileInspect.Item Item(string block, string id, string detail, string value) => new FileInspect.Item { Block = block, Id = id, Detail = detail, Value = value, Kind = "text" };
        static string Show(IEnumerable<TagFacts.Fact>? f) => f == null ? "null" : string.Join(" | ", f.Select(x => x.Name + "=" + x.Value + " <" + x.Source + ">"));

        static void Names(Action<bool, string> assert)
        {
            var each = new[]
            {
                Item("ID3v2.3", "TXXX", "Acoustid Fingerprint", "AQid3"),
                Item("Vorbis comment", "ACOUSTID_FINGERPRINT", "", "AQvorbis"),
                Item("MP4", "----:com.apple.iTunes:Acoustid Fingerprint", "", "AQmp4"),
                Item("ASF", "Acoustid/Fingerprint", "", "AQasf"),
                Item("APE", "ACOUSTID_FINGERPRINT", "", "AQape"),
            };
            string all = Show(TagFacts.FromItems(each));
            assert(all == "acoustid_fingerprint=AQid3 <ID3v2.3 TXXX:Acoustid Fingerprint> | acoustid_fingerprint=AQvorbis <Vorbis comment ACOUSTID_FINGERPRINT> | " +
                          "acoustid_fingerprint=AQmp4 <MP4 ----:com.apple.iTunes:Acoustid Fingerprint> | acoustid_fingerprint=AQasf <ASF Acoustid/Fingerprint> | acoustid_fingerprint=AQape <APE ACOUSTID_FINGERPRINT>",
                $"tag-fact: the tagged fingerprint is read from each container's own spelling, with where it was read ({all})");
            string cased = Show(TagFacts.FromItems(new[] { Item("ID3v2.4", "TXXX", "ACOUSTID FINGERPRINT", "AQ1"), Item("Vorbis comment", "acoustid_fingerprint", "", "AQ2") }));
            assert(cased.StartsWith("acoustid_fingerprint=AQ1 ") && cased.Contains("acoustid_fingerprint=AQ2 "), $"tag-fact: the spelling is matched without regard to case ({cased})");
            string none = Show(TagFacts.FromItems(new[]
            {
                Item("ID3v2.3", "TXXX", "Acoustid Id", "not-a-fingerprint"), Item("ID3v2.3", "TIT2", "", "Acoustid Fingerprint"), Item("Vorbis comment", "TITLE", "", "x"),
            }).Where(f => f.Name == TagFacts.AcoustidFingerprint));
            assert(none == "", $"tag-fact: other items are not the tagged fingerprint ({none})");
            Mapping(assert);
        }

        static string Plain(IEnumerable<TagFacts.Fact> f) => string.Join(" | ", f.Select(x => (x.Mapped ? "" : "~") + x.Name + "=" + x.Value));

        static void Mapping(Action<bool, string> assert)
        {
            string titles = Plain(TagFacts.FromItems(new[]
            {
                Item("ID3v2.4", "TIT2", "", "a"), Item("ID3v1", "title", "", "b"), Item("Vorbis comment", "TITLE", "", "c"), Item("MP4", "©nam", "", "d"),
                Item("ASF", "Title", "content description", "e"), Item("APE", "Title", "", "f"),
            }));
            // The ID3v1 title ("b") is not among them: the old block cuts text at 30 letters, so where another block says the same
            // thing its value is the inventory's, not a fact (2026-12-14).
            assert(titles == "title=a | title=c | title=d | title=e | title=f", $"tag-fact: one name for a fact whatever the container spells it ({titles})");
            // MusicBee's display fields are a way of showing several names as one line, while the artist and composer fields keep the
            // split values. So each is its own fact and never joins the artist's or the composer's: a reader that wants what a person
            // sees asks for it by name, and one that wants the names gets the names (MusicBee's wiki, 2026-12-14).
            string display = Plain(TagFacts.FromItems(new[]
            {
                Item("ID3v2.3", "TPE1", "", "Justin Timberlake"), Item("ID3v2.3", "TXXX", "DISPLAY ARTIST", "Justin Timberlake ft. Ciara"),
                Item("Vorbis comment", "DISPLAY COMPOSER", "", "Bacharach & David"), Item("ASF", "DISPLAY ARTIST", "", "Shown"),
            }));
            assert(display == "artist=Justin Timberlake | displayartist=Justin Timberlake ft. Ciara | displaycomposer=Bacharach & David | displayartist=Shown",
                $"tag-fact: a display field is its own fact, in a user frame, a Vorbis comment or an ASF attribute ({display})");

            // A POPM frame's detail is the person who rated the track, so a plain POPM spelling still claims it; a user-defined
            // frame's description is the field's own name, so a plain spelling must not. The rating fact takes the number alone,
            // as the frame wrote it, while --inspect keeps the sentence.
            var popm = new FileInspect.Item { Block = "ID3v2.3", Id = "POPM", Detail = "MusicBee", Kind = "binary",
                                              Value = "rating 196, play count 3", FactValue = "196" };
            var described = new FileInspect.Item { Block = "ID3v2.3", Id = "WXXX", Detail = "DISCOGS_URL", Kind = "text", Value = "http://d/1" };
            var plainUrl = new FileInspect.Item { Block = "ID3v2.3", Id = "WXXX", Detail = "", Kind = "text", Value = "http://d/2" };
            string rated = Plain(TagFacts.FromItems(new[] { popm, described, plainUrl }));
            assert(rated == "rating=196 | ~WXXX:DISCOGS_URL=http://d/1 | www=http://d/2",
                $"tag-fact: a rated track is read under rating whoever rated it, and a named URL keeps its name ({rated})");
            var rater = TagFacts.FromItems(new[] { popm })[0];
            assert(rater.Source == "ID3v2.3 POPM:MusicBee", $"tag-fact: and the source still says who rated it ({rater.Source})");

            // One selector must not name two fields: the first spelling would win and the second would be unreachable, which is how
            // WCOP came to be bound twice (2026-12-14). The shipped list repeats the table, so its equality test cannot see this.
            var bySelector = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var twice = new List<string>();
            foreach (var sp in TagFacts.Spellings)
            {
                string sel = sp.Id + (sp.Detail == null ? "" : ":" + sp.Detail);
                if (bySelector.TryGetValue(sel, out var first)) { if (first != sp.Name) twice.Add($"{sel} -> {first} and {sp.Name}"); }
                else bySelector[sel] = sp.Name;
            }
            assert(twice.Count == 0, $"tag-map: no spelling names two fields ({(twice.Count == 0 ? "none" : string.Join(", ", twice))})");

            string alone = Plain(TagFacts.FromItems(new[] { Item("ID3v1", "title", "", "b"), Item("ID3v1", "artist", "", "x") }));
            assert(alone == "title=b | artist=x", $"tag-fact: where the old block is all a file has, its values are the facts ({alone})");

            string ids = Plain(TagFacts.FromItems(new[]
            {
                new FileInspect.Item { Block = "ID3v2.3", Id = "UFID", Detail = "http://musicbrainz.org", Kind = "binary", Value = "rec-1" },
                Item("Vorbis comment", "MUSICBRAINZ_TRACKID", "", "rec-2"), Item("ID3v2.3", "TXXX", "MusicBrainz Album Id", "alb-1"), Item("ASF", "MusicBrainz/Album Id", "", "alb-2"),
                Item("ID3v2.3", "TSRC", "", "USABC0100001"), Item("MP4", "----:com.apple.iTunes:ISRC", "", "USABC0100002"),
                Item("ID3v2.3", "TLAN", "", "eng"), Item("Vorbis comment", "LANGUAGE", "", "deu"), Item("ASF", "WM/Language", "", "fra"),
                Item("ID3v2.3", "TXXX", "BARCODE", "0123456789012"), Item("Vorbis comment", "CATALOGNUMBER", "", "CAT 1"), Item("ID3v2.3", "TSSE", "", "LAME 3.100"),
            }));
            assert(ids == "musicbrainz_recordingid=rec-1 | musicbrainz_recordingid=rec-2 | musicbrainz_albumid=alb-1 | musicbrainz_albumid=alb-2 | isrc=USABC0100001 | isrc=USABC0100002 | " +
                          "language=eng | language=deu | language=fra | barcode=0123456789012 | catalognumber=CAT 1 | encodersettings=LAME 3.100",
                $"tag-fact: identifiers, the language tag and the encoder's own words are read under their names ({ids})");

            string published = Plain(TagFacts.FromItems(new[]
            {
                Item("ID3v2.4", "GRP1", "", "g"), Item("APE", "MixArtist", "", "r"), Item("ASF", "WM/OriginalReleaseTime", "", "1969-09-26"), Item("ID3v2.4", "TXXX", "WORK", "w"),
                Item("Vorbis comment", "REPLAYGAIN_TRACK_GAIN", "", "-6.5 dB"), Item("ID3v2.3", "TRCK", "", "3/12"), Item("ID3v2.3", "TPOS", "", "1/2"), Item("Vorbis comment", "TOTALTRACKS", "", "12"),
                Item("MP4", "trkn", "", "3/12"), Item("MP4", "tmpo", "", "120"), Item("MP4", "cpil", "", "1"), Item("MP4", "pgap", "", "1"), Item("ID3v2.3", "TIPL", "", "producer / Someone"),
            }));
            assert(published == "grouping=g | remixer=r | originaldate=1969-09-26 | work=w | replaygain_track_gain=-6.5 dB | tracknumber=3/12 | discnumber=1/2 | totaltracks=12 | tracknumber=3/12 | bpm=120 | compilation=1 | gapless=1 | involvedpeople=producer / Someone",
                // A people list has had its own fact since 2026-12-14, under the name Mp3tag's mapping gives it. The roles stay in the
                // value as the file wrote them, since a reader of that field expects "Role:Person; Role:Person".
                $"tag-fact: the spellings are the published ones; a number with its total is the number's fact, an MP4 number atom has its name, and a people list is read under its own name ({published})");

            var raw = TagFacts.FromItems(new[]
            {
                Item("ID3v2.3", "TXXX", "LOVE RATING", "L"), Item("ASF", "ZuneMediaID", "", "{guid}"), Item("Vorbis comment", "MY_FIELD", "", "v"),
                new FileInspect.Item { Block = "ID3v2.3", Id = "UFID", Detail = "http://www.cddb.com/id3/taginfo1.html", Kind = "binary", Value = "3CD3N" },
            });
            assert(Plain(raw) == "~TXXX:LOVE RATING=L | ~ZuneMediaID={guid} | ~MY_FIELD=v | ~UFID:http://www.cddb.com/id3/taginfo1.html=3CD3N",
                $"tag-fact: an item no spelling names is kept under its own on-disk name and marked as such ({Plain(raw)})");

            string empty = Plain(TagFacts.FromItems(new[] { Item("ID3v2.3", "TIT2", "", ""), Item("Vorbis comment", "MY_FIELD", "", "") }));
            assert(empty == "title= | ~MY_FIELD=", $"tag-fact: an item that is present and empty is a fact with an empty value ({empty})");

            // A NUL-terminated value: measured on thousands of M4A files (restfulbee, 2026-12-14), where MusicBee writes the string
            // with its terminator and the Apple data box's text carries it through. A terminator is not part of the value.
            var nul = new[] {
                Item("MP4", "\u00a9nam", "", "Title\0"),
                Item("MP4", "\u00a9ART", "", "\0Artist\0"),
                Item("MP4", "----:com.apple.iTunes:MY_FIELD", "", "v\0"),
                Item("MP4", "\u00a9alb", "", "\0"),
            };
            string trimmed = Plain(TagFacts.FromItems(nul));
            assert(trimmed == "title=Title | artist=Artist | ~----:com.apple.iTunes:MY_FIELD=v | album=",
                $"tag-fact: a NUL terminator is not part of a fact's value, mapped or not ({trimmed.Replace("\0", "<NUL>")})");
            assert(nul[0].Value == "Title\0" && nul[3].Value == "\0",
                "tag-fact: the item itself is untouched, so --inspect still shows what the file holds");

            var several = new FileInspect.Item { Block = "ID3v2.4", Id = "TPE1", Kind = "text", Value = "A / B", Values = new[] { "A", "B" } };
            string many = Plain(TagFacts.FromItems(new[] { several, Item("Vorbis comment", "ARTIST", "", "C, D") }));
            assert(many == "artist=A | artist=B | artist=C, D", $"tag-fact: a frame holding several strings gives a fact for each, and a joined value is kept as written ({many})");

            string free = Plain(TagFacts.FromItems(new[]
            {
                Item("ID3v2.3", "COMM", "[eng]", "a note"), Item("Vorbis comment", "COMMENT", "", "a note"), Item("Vorbis comment", "DESCRIPTION", "", "a note"), Item("MP4", "©cmt", "", "a note"),
                new FileInspect.Item { Block = "ID3v2.3", Id = "USLT", Kind = "lyrics", Value = "la la" }, new FileInspect.Item { Block = "Vorbis comment", Id = "LYRICS", Kind = "lyrics", Value = "la" },
                new FileInspect.Item { Block = "ID3v2.3", Id = "APIC", Kind = "picture" }, new FileInspect.Item { Block = "ID3v2.3", Id = "PRIV", Detail = "owner", Kind = "binary" },
            }));
            assert(free == "", $"tag-fact: comments, lyrics, pictures and bytes with no reading are not facts ({free})");

            string big = new string('x', TagFacts.UnmappedValueLimit + 1), atLimit = new string('y', TagFacts.UnmappedValueLimit);
            var sized = TagFacts.FromItems(new[] { Item("Vorbis comment", "COVERART", "", big), Item("Vorbis comment", "MY_FIELD", "", atLimit), Item("Vorbis comment", "ACOUSTID_FINGERPRINT", "", big) });
            assert(sized.Count == 2 && sized[0].Name == "MY_FIELD" && sized[0].Value.Length == TagFacts.UnmappedValueLimit && sized[1].Name == TagFacts.AcoustidFingerprint && sized[1].Value.Length == big.Length,
                $"tag-fact: an unnamed item longer than {TagFacts.UnmappedValueLimit} characters is left to the inventory; a named fact is kept whatever its length ({string.Join(",", sized.Select(f => f.Name + ":" + f.Value.Length))})");

            var names = TagFacts.Names.Select(n => n.Name).ToList();
            var spelled = TagFacts.SpelledNames().ToList();
            string missing = string.Join(",", spelled.Where(n => !names.Contains(n))), unused = string.Join(",", names.Where(n => !spelled.Contains(n)));
            string badType = string.Join(",", TagFacts.Names.Where(n => !new[] { "text", "id", "code", "date", "int" }.Contains(n.Type) || !new[] { "track", "album" }.Contains(n.Level)).Select(n => n.Name));
            assert(names.Count > 20 && names.Distinct().Count() == names.Count && missing == "" && unused == "" && badType == "",
                $"tag-fact: every name a spelling gives is declared once, with its type and level ({names.Count} names; undeclared: {missing}; unspelled: {unused}; bad: {badType})");
            // ONE-TIME: the reference file equals the compiled lists, field for field and spelling for spelling, in order.
            var refMap = TagMap.Reference;
            bool fieldsEqual = refMap.Fields.Count == TagFacts.Names.Length && TagFacts.Names.Select((n, i) => refMap.Fields[i].Key == n.Name && refMap.Fields[i].Preferred == n.Name
                && refMap.Fields[i].Type == n.Type && refMap.Fields[i].Multi == n.Multi && refMap.Fields[i].Level == n.Level && refMap.Fields[i].Enabled).All(x => x);
            bool spellingsEqual = refMap.Spellings.Count == TagFacts.Spellings.Length && TagFacts.Spellings.Select((s, i) => refMap.Spellings[i].Item == s.Id
                && refMap.Spellings[i].Detail == s.Detail && refMap.Spellings[i].Key == s.Name).All(x => x);
            assert(fieldsEqual && spellingsEqual, $"tag-map: the reference file equals the compiled lists ({refMap.Fields.Count}/{TagFacts.Names.Length} fields, {refMap.Spellings.Count}/{TagFacts.Spellings.Length} spellings)");
            var album = TagFacts.Names.Where(n => n.Level == "album").Select(n => n.Name).ToList();
            assert(album.Contains("barcode") && album.Contains("catalognumber") && album.Contains("musicbrainz_albumid") && album.Contains("albumartist") && !album.Contains("title") && !album.Contains("isrc"),
                $"tag-fact: the facts that describe the album are declared as such ({string.Join(",", album)})");
        }

        static void RealFiles(Action<bool, string> assert, string root)
        {
            string mp3 = Path.Combine(root, "tagged.mp3"), plain = Path.Combine(root, "plain.flac"), flac = Path.Combine(root, "tagged.flac");
            File.WriteAllBytes(mp3, FileInspectSelfTest.StubMp3()); File.WriteAllBytes(plain, FileInspectSelfTest.Flac(new byte[16]));
            using (var f = TagLib.File.Create(mp3))
            {
                var tag = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                var tx = TagLib.Id3v2.UserTextInformationFrame.Get(tag, "Acoustid Fingerprint", true);
                tx.Text = new[] { "AQADtagged" };
                f.Save();
            }
            File.WriteAllBytes(flac, FileInspectSelfTest.Flac(new byte[16]));
            using (var f = TagLib.File.Create(flac))
            {
                var x = (TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph, true);
                x.SetField("ACOUSTID_FINGERPRINT", "AQADflac");
                f.Save();
            }
            string a = Show(TagFacts.Read(mp3)), b = Show(TagFacts.Read(flac)), c = Show(TagFacts.Read(plain));
            assert(a.StartsWith("encodersettings=") && a.Contains(" | acoustid_fingerprint=AQADtagged <ID3v2.") && a.EndsWith(" TXXX:Acoustid Fingerprint>"), $"tag-fact: an MP3's facts are read from the file, the tagged fingerprint and the encoder's own words among them ({a})");
            assert(b == "acoustid_fingerprint=AQADflac <Vorbis comment ACOUSTID_FINGERPRINT>", $"tag-fact: a FLAC's tagged fingerprint is read from the file ({b})");
            assert(c == "", $"tag-fact: a file that was read and declares none gives an empty set ({c})");
            assert(TagFacts.Read(Path.Combine(root, "missing.mp3")) == null, "tag-fact: a file that cannot be read gives no set at all");
        }

        static TrackEntry Entry(char sha, List<TagFacts.Fact>? facts, Fpcalc.Result? computed = null) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagFacts = facts, Chromaprint = computed,
        };

        static List<TagFacts.Fact> Facts(params string[] values)
            => values.Select(v => new TagFacts.Fact { Name = TagFacts.AcoustidFingerprint, Value = v, Source = "Vorbis comment ACOUSTID_FINGERPRINT" }).ToList();

        static TagFacts.TagRead Read(params string[] values) => new TagFacts.TagRead { Facts = Facts(values) };

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "tagfact-selftest" : "1", "fixture", null, null);

        static string Rows(string store)
        {
            var parts = new List<string>();
            using (var db = SqliteDb.Open(store, create: false))
            using (var st = db.Prepare("SELECT l.rel_path, f.name, f.seq, f.value, f.source FROM tag_fact f JOIN track_location l ON l.id = f.location_id ORDER BY l.rel_path, f.name, f.seq;"))
                while (st.Step()) parts.Add(st.GetString(0) + ":" + st.GetString(1) + "#" + st.GetInt64(2) + "=" + st.GetString(3) + (string.IsNullOrEmpty(st.GetString(4)) ? " <no source>" : ""));
            return string.Join(" ", parts);
        }

        static void Stored(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var catalog = Path.Combine(root, "lib", Program.MoodsFileName);

            Scan(store, music, a, Entry('a', Facts("AQtagA", "AQtagA2"), new Fpcalc.Result { Fingerprint = "AQcomputedA", DurationSec = 10, ProducerVersion = Fpcalc.ProducerVersionOf("1.6.0") }));
            Scan(store, music, b, Entry('b', Facts()));
            string rows = Rows(store);
            assert(rows == "a.flac:acoustid_fingerprint#0=AQtagA a.flac:acoustid_fingerprint#1=AQtagA2",
                $"tag-fact: what a copy's tags declare is a row per value, in the order found, with its source; a file that declares none has no row ({rows})");
            string computed;
            using (var db = SqliteDb.Open(store, create: false))
                computed = db.ExecScalar("SELECT count(*) FROM value WHERE field = 'chromaprint.fingerprint';") + "|" + db.ExecScalar("SELECT count(*) FROM value WHERE txt LIKE 'AQtag%';");
            assert(computed == "1|0", $"tag-fact: the tagged fingerprint and the computed one are held in different places ({computed})");

            // A library scan asks the store which copies have had their tags read; with the tag capture off it does not ask.
            bool capture = Program._tagCaptureOn;
            try
            {
                Program._tagCaptureOn = false;
                assert(Program.TagsReadIndexForScan(store) == null, "capture: with the tag capture off a scan does not load which copies have had their tags read");
                Program._tagCaptureOn = true;
                assert(Program.TagsReadIndexForScan(store) != null, "capture: with the tag capture on a scan loads it");
                assert(Program.TagsReadIndexForScan(null) == null, "capture: no store, nothing to load");
            }
            finally { Program._tagCaptureOn = capture; }

            Scan(store, music, a, Entry('a', null), "import");
            assert(Rows(store) == rows, $"tag-fact: an arrival whose tags were not read changes nothing ({Rows(store)})");

            Scan(store, music, a, Entry('a', Facts("AQretagged")));
            string re = Rows(store);
            assert(re == "a.flac:acoustid_fingerprint#0=AQretagged", $"tag-fact: a copy read again holds what its tags say now, the earlier set gone ({re})");

            Scan(store, music, a, Entry('a', Facts()));
            assert(Rows(store) == "", $"tag-fact: a copy read again that declares none loses its rows ({Rows(store)})");

            int wrote = TagFactStore.WriteByPath(store, new Dictionary<string, TagFacts.TagRead>(PathComparer.Instance)
            {
                [a] = Read(), [b] = Read("AQbackfilled"), [Path.Combine(music, "not-stored.flac")] = Read("AQnowhere"),
            });
            string after = Rows(store);
            assert(wrote == 1 && after == "b.flac:acoustid_fingerprint#0=AQbackfilled", $"tag-fact: a backfill writes only the copies whose set differs, and only copies the store holds ({wrote} changed; {after})");
            assert(TagFactStore.WriteByPath(store, new Dictionary<string, TagFacts.TagRead>(PathComparer.Instance) { [b] = Read("AQbackfilled") }) == 0, "tag-fact: the same set again writes nothing");

            var unnamed = Facts("AQbackfilled"); unnamed.Add(new TagFacts.Fact { Name = "TXXX:LOVE RATING", Value = "L", Source = "ID3v2.3 TXXX:LOVE RATING", Mapped = false });
            Scan(store, music, b, Entry('b', unnamed));
            string flags, registry;
            using (var db = SqliteDb.Open(store, create: false))
            {
                flags = db.ExecScalar("SELECT group_concat(name || '=' || mapped, ' ') FROM (SELECT name, mapped FROM tag_fact ORDER BY name);") ?? "";
                registry = db.ExecScalar("SELECT count(*) FROM tag_fact_name;") + "|" + db.ExecScalar("SELECT type || '/' || multi || '/' || level FROM tag_fact_name WHERE name = 'barcode';")
                         + "|" + db.ExecScalar("SELECT count(*) FROM tag_fact_name WHERE name = 'TXXX:LOVE RATING';");
            }
            assert(flags == "TXXX:LOVE RATING=0 acoustid_fingerprint=1", $"tag-fact: a row says whether its name is one of the declared names or the item's own ({flags})");
            assert(registry == TagFacts.Names.Length + "|code/0/album|0", $"tag-fact: the store lists the declared names with their type, whether several are allowed, and level ({registry})");

            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Contains("b.flac") && !text.Contains("AQbackfilled") && !text.Contains("acoustid"), "tag-fact: what the tags declare is not in the catalog");
        }
    }
}
