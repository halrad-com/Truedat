using System;
using System.Collections.Generic;

namespace Truedat
{
    /// <summary>What a file's own tags declare, under one name per fact whatever the container. The names are MusicBrainz
    /// Picard's tag names, and each container's spelling is Picard's too. A fact is what the file says; nothing here checks it.
    /// The spellings were written from the tag names taggers are known to use, not checked against Picard's published mapping.
    /// <c>acoustid_fingerprint</c>, the fingerprint a tagger wrote into the file, is one of them; it is kept apart from the
    /// fingerprint truedat computes (<see cref="Fpcalc"/>).</summary>
    internal static class TagFacts
    {
        internal const string AcoustidFingerprint = "acoustid_fingerprint";
        /// <summary>An item no spelling names is a fact only up to this many characters; a longer one is left to the inventory.</summary>
        internal const int UnmappedValueLimit = 1024;
        internal static IEnumerable<string> SpelledNames() { foreach (var s in Spellings) yield return s.Name; }

        internal sealed class Fact
        {
            public string Name = "", Value = "";
            /// <summary>The block and item it was read from, e.g. <c>ID3v2.3 TXXX:Acoustid Fingerprint</c>.</summary>
            public string Source = "";
            /// <summary>False for an item no spelling names: it is kept under its own on-disk name.</summary>
            public bool Mapped = true;
        }

        /// <summary>One read of a file's tags: what they declare, and the inventory of the items themselves.</summary>
        internal sealed class TagRead
        {
            public List<Fact> Facts = new List<Fact>();
            public List<TagItems.Row> Items = new List<TagItems.Row>();
        }

        /// <summary>What is declared about a fact's name: the kind of value, whether a file can hold several, and whether it
        /// describes the track or the album it is on. A statement for readers; a stored value is never changed to fit it.</summary>
        internal static readonly (string Name, string Type, bool Multi, string Level)[] Names =
        {
            ("title", "text", false, "track"), ("titlesort", "text", false, "track"), ("subtitle", "text", false, "track"),
            ("grouping", "text", false, "track"), ("tracknumber", "text", false, "track"), ("discnumber", "text", false, "track"),
            ("discsubtitle", "text", false, "track"), ("bpm", "text", false, "track"), ("key", "text", false, "track"),
            ("copyright", "text", false, "track"), ("encodedby", "text", false, "track"), ("encodersettings", "text", false, "track"),
            ("originalalbum", "text", false, "track"), ("artist", "text", true, "track"), ("artistsort", "text", true, "track"),
            ("genre", "text", true, "track"), ("composer", "text", true, "track"), ("composersort", "text", true, "track"),
            ("lyricist", "text", true, "track"), ("conductor", "text", true, "track"), ("remixer", "text", true, "track"),
            ("mood", "text", true, "track"), ("originalartist", "text", true, "track"), ("album", "text", false, "album"),
            ("albumsort", "text", false, "album"), ("media", "text", false, "album"), ("releasestatus", "text", false, "album"),
            ("albumartist", "text", true, "album"), ("albumartistsort", "text", true, "album"), ("label", "text", true, "album"),
            ("releasetype", "text", true, "album"), ("totaltracks", "int", false, "album"), ("totaldiscs", "int", false, "album"),
            ("compilation", "int", false, "album"), ("date", "date", false, "album"), ("originaldate", "date", false, "album"),
            ("originalyear", "date", false, "album"), ("isrc", "code", true, "track"), ("language", "code", true, "track"),
            ("barcode", "code", false, "album"), ("script", "code", false, "album"), ("releasecountry", "code", false, "album"),
            ("catalognumber", "code", true, "album"), ("acoustid_id", "id", false, "track"), ("acoustid_fingerprint", "id", false, "track"),
            ("musicbrainz_recordingid", "id", false, "track"), ("musicbrainz_trackid", "id", false, "track"),
            ("musicbrainz_trmid", "id", false, "track"), ("musicip_puid", "id", false, "track"), ("musicbrainz_artistid", "id", true, "track"),
            ("musicbrainz_workid", "id", true, "track"), ("musicbrainz_albumid", "id", false, "album"),
            ("musicbrainz_releasegroupid", "id", false, "album"), ("musicbrainz_discid", "id", false, "album"), ("asin", "id", false, "album"),
            ("musicbrainz_albumartistid", "id", true, "album"),
        };

        internal static TagRead? ReadAll(string path)
        {
            var r = FileInspect.ReadTags(path);
            return r == null ? null : new TagRead { Facts = FromItems(r.Items), Items = TagItems.FromItems(r.Items) };
        }

        /// <summary>One container's spelling of a fact: the item's id, and for an item whose id is shared (ID3's user text frame,
        /// its owner-marked identifier) the description or owner that tells it apart. A null detail matches any. Matched without
        /// regard to case. In order: ID3v2 frames, then the fields Vorbis comments, APE and ID3v1 name themselves, then MP4, then ASF.
        /// Adding a fact is adding rows here and its name to <see cref="Names"/>.</summary>
        static readonly (string Id, string? Detail, string Name)[] Spellings =
        {
            ("TIT2", null, "title"), ("TPE1", null, "artist"), ("TALB", null, "album"), ("TPE2", null, "albumartist"), ("TRCK", null, "tracknumber"),
            ("TPOS", null, "discnumber"), ("TDRC", null, "date"), ("TYER", null, "date"), ("TDOR", null, "originaldate"),
            ("TORY", null, "originaldate"), ("TCON", null, "genre"), ("TCOM", null, "composer"), ("TBPM", null, "bpm"), ("TKEY", null, "key"),
            ("TCMP", null, "compilation"), ("TSOP", null, "artistsort"), ("TSOA", null, "albumsort"), ("TSO2", null, "albumartistsort"),
            ("TSOT", null, "titlesort"), ("TSOC", null, "composersort"), ("TIT1", null, "grouping"), ("TIT3", null, "subtitle"),
            ("TCOP", null, "copyright"), ("TEXT", null, "lyricist"), ("TPE3", null, "conductor"), ("TPE4", null, "remixer"),
            ("TSST", null, "discsubtitle"), ("TMOO", null, "mood"), ("TPUB", null, "label"), ("TLAN", null, "language"), ("TMED", null, "media"),
            ("TSRC", null, "isrc"), ("TENC", null, "encodedby"), ("TSSE", null, "encodersettings"), ("TOAL", null, "originalalbum"),
            ("TOPE", null, "originalartist"), ("TXXX", "Acoustid Id", "acoustid_id"), ("TXXX", "Acoustid Fingerprint", "acoustid_fingerprint"),
            ("TXXX", "MusicBrainz Album Id", "musicbrainz_albumid"), ("TXXX", "MusicBrainz Artist Id", "musicbrainz_artistid"),
            ("TXXX", "MusicBrainz Album Artist Id", "musicbrainz_albumartistid"),
            ("TXXX", "MusicBrainz Release Group Id", "musicbrainz_releasegroupid"), ("TXXX", "MusicBrainz Release Track Id", "musicbrainz_trackid"),
            ("TXXX", "MusicBrainz Work Id", "musicbrainz_workid"), ("TXXX", "MusicBrainz Disc Id", "musicbrainz_discid"),
            ("TXXX", "MusicBrainz TRM Id", "musicbrainz_trmid"), ("TXXX", "MusicIP PUID", "musicip_puid"), ("TXXX", "BARCODE", "barcode"),
            ("TXXX", "CATALOGNUMBER", "catalognumber"), ("TXXX", "ASIN", "asin"), ("TXXX", "SCRIPT", "script"),
            ("TXXX", "MusicBrainz Album Status", "releasestatus"), ("TXXX", "MusicBrainz Album Type", "releasetype"),
            ("TXXX", "MusicBrainz Album Release Country", "releasecountry"), ("TXXX", "originalyear", "originalyear"),
            ("UFID", "http://musicbrainz.org", "musicbrainz_recordingid"), ("TITLE", null, "title"), ("ARTIST", null, "artist"),
            ("ALBUM", null, "album"), ("ALBUMARTIST", null, "albumartist"), ("Album Artist", null, "albumartist"),
            ("TRACKNUMBER", null, "tracknumber"), ("Track", null, "tracknumber"), ("DISCNUMBER", null, "discnumber"), ("Disc", null, "discnumber"),
            ("DATE", null, "date"), ("Year", null, "date"), ("ORIGINALDATE", null, "originaldate"), ("ORIGINALYEAR", null, "originalyear"),
            ("GENRE", null, "genre"), ("COMPOSER", null, "composer"), ("BPM", null, "bpm"), ("KEY", null, "key"),
            ("COMPILATION", null, "compilation"), ("ARTISTSORT", null, "artistsort"), ("ALBUMSORT", null, "albumsort"),
            ("ALBUMARTISTSORT", null, "albumartistsort"), ("TITLESORT", null, "titlesort"), ("COMPOSERSORT", null, "composersort"),
            ("GROUPING", null, "grouping"), ("SUBTITLE", null, "subtitle"), ("COPYRIGHT", null, "copyright"), ("LYRICIST", null, "lyricist"),
            ("CONDUCTOR", null, "conductor"), ("REMIXER", null, "remixer"), ("DISCSUBTITLE", null, "discsubtitle"), ("MOOD", null, "mood"),
            ("LABEL", null, "label"), ("LANGUAGE", null, "language"), ("MEDIA", null, "media"), ("ISRC", null, "isrc"),
            ("ENCODEDBY", null, "encodedby"), ("ENCODERSETTINGS", null, "encodersettings"), ("TRACKTOTAL", null, "totaltracks"),
            ("TOTALTRACKS", null, "totaltracks"), ("DISCTOTAL", null, "totaldiscs"), ("TOTALDISCS", null, "totaldiscs"),
            ("ACOUSTID_ID", null, "acoustid_id"), ("ACOUSTID_FINGERPRINT", null, "acoustid_fingerprint"),
            ("MUSICBRAINZ_TRACKID", null, "musicbrainz_recordingid"), ("MUSICBRAINZ_RELEASETRACKID", null, "musicbrainz_trackid"),
            ("MUSICBRAINZ_ALBUMID", null, "musicbrainz_albumid"), ("MUSICBRAINZ_ARTISTID", null, "musicbrainz_artistid"),
            ("MUSICBRAINZ_ALBUMARTISTID", null, "musicbrainz_albumartistid"), ("MUSICBRAINZ_RELEASEGROUPID", null, "musicbrainz_releasegroupid"),
            ("MUSICBRAINZ_WORKID", null, "musicbrainz_workid"), ("MUSICBRAINZ_DISCID", null, "musicbrainz_discid"),
            ("MUSICBRAINZ_TRMID", null, "musicbrainz_trmid"), ("MUSICIP_PUID", null, "musicip_puid"), ("BARCODE", null, "barcode"),
            ("CATALOGNUMBER", null, "catalognumber"), ("ASIN", null, "asin"), ("SCRIPT", null, "script"), ("RELEASESTATUS", null, "releasestatus"),
            ("MUSICBRAINZ_ALBUMSTATUS", null, "releasestatus"), ("RELEASETYPE", null, "releasetype"), ("MUSICBRAINZ_ALBUMTYPE", null, "releasetype"),
            ("RELEASECOUNTRY", null, "releasecountry"), ("©nam", null, "title"), ("©ART", null, "artist"), ("©alb", null, "album"),
            ("aART", null, "albumartist"), ("©day", null, "date"), ("©gen", null, "genre"), ("©wrt", null, "composer"), ("©grp", null, "grouping"),
            ("©too", null, "encodedby"), ("cprt", null, "copyright"), ("soar", null, "artistsort"), ("soal", null, "albumsort"),
            ("soaa", null, "albumartistsort"), ("sonm", null, "titlesort"), ("soco", null, "composersort"),
            ("----:com.apple.iTunes:Acoustid Id", null, "acoustid_id"), ("----:com.apple.iTunes:Acoustid Fingerprint", null, "acoustid_fingerprint"),
            ("----:com.apple.iTunes:MusicBrainz Album Id", null, "musicbrainz_albumid"),
            ("----:com.apple.iTunes:MusicBrainz Artist Id", null, "musicbrainz_artistid"),
            ("----:com.apple.iTunes:MusicBrainz Album Artist Id", null, "musicbrainz_albumartistid"),
            ("----:com.apple.iTunes:MusicBrainz Release Group Id", null, "musicbrainz_releasegroupid"),
            ("----:com.apple.iTunes:MusicBrainz Release Track Id", null, "musicbrainz_trackid"),
            ("----:com.apple.iTunes:MusicBrainz Work Id", null, "musicbrainz_workid"),
            ("----:com.apple.iTunes:MusicBrainz Disc Id", null, "musicbrainz_discid"), ("----:com.apple.iTunes:MusicIP PUID", null, "musicip_puid"),
            ("----:com.apple.iTunes:BARCODE", null, "barcode"), ("----:com.apple.iTunes:CATALOGNUMBER", null, "catalognumber"),
            ("----:com.apple.iTunes:ASIN", null, "asin"), ("----:com.apple.iTunes:SCRIPT", null, "script"),
            ("----:com.apple.iTunes:MusicBrainz Album Status", null, "releasestatus"),
            ("----:com.apple.iTunes:MusicBrainz Album Type", null, "releasetype"),
            ("----:com.apple.iTunes:MusicBrainz Album Release Country", null, "releasecountry"),
            ("----:com.apple.iTunes:MusicBrainz Track Id", null, "musicbrainz_recordingid"), ("----:com.apple.iTunes:ISRC", null, "isrc"),
            ("----:com.apple.iTunes:LABEL", null, "label"), ("----:com.apple.iTunes:LANGUAGE", null, "language"),
            ("----:com.apple.iTunes:MEDIA", null, "media"), ("----:com.apple.iTunes:MOOD", null, "mood"),
            ("----:com.apple.iTunes:LYRICIST", null, "lyricist"), ("----:com.apple.iTunes:CONDUCTOR", null, "conductor"),
            ("----:com.apple.iTunes:REMIXER", null, "remixer"), ("----:com.apple.iTunes:SUBTITLE", null, "subtitle"),
            ("----:com.apple.iTunes:DISCSUBTITLE", null, "discsubtitle"), ("Author", null, "artist"), ("WM/AlbumTitle", null, "album"),
            ("WM/AlbumArtist", null, "albumartist"), ("WM/TrackNumber", null, "tracknumber"), ("WM/PartOfSet", null, "discnumber"),
            ("WM/Year", null, "date"), ("WM/OriginalReleaseYear", null, "originalyear"), ("WM/Genre", null, "genre"),
            ("WM/Composer", null, "composer"), ("WM/BeatsPerMinute", null, "bpm"), ("WM/InitialKey", null, "key"),
            ("WM/IsCompilation", null, "compilation"), ("WM/ArtistSortOrder", null, "artistsort"), ("WM/AlbumSortOrder", null, "albumsort"),
            ("WM/AlbumArtistSortOrder", null, "albumartistsort"), ("WM/TitleSortOrder", null, "titlesort"),
            ("WM/ContentGroupDescription", null, "grouping"), ("WM/SubTitle", null, "subtitle"), ("WM/Writer", null, "lyricist"),
            ("WM/Conductor", null, "conductor"), ("WM/ModifiedBy", null, "remixer"), ("WM/SetSubTitle", null, "discsubtitle"),
            ("WM/Mood", null, "mood"), ("WM/Publisher", null, "label"), ("WM/Language", null, "language"), ("WM/Media", null, "media"),
            ("WM/ISRC", null, "isrc"), ("WM/EncodedBy", null, "encodedby"), ("WM/EncodingSettings", null, "encodersettings"),
            ("WM/Barcode", null, "barcode"), ("WM/CatalogNo", null, "catalognumber"), ("WM/Script", null, "script"),
            ("Acoustid/Id", null, "acoustid_id"), ("Acoustid/Fingerprint", null, "acoustid_fingerprint"),
            ("MusicBrainz/Track Id", null, "musicbrainz_recordingid"), ("MusicBrainz/Release Track Id", null, "musicbrainz_trackid"),
            ("MusicBrainz/Album Id", null, "musicbrainz_albumid"), ("MusicBrainz/Artist Id", null, "musicbrainz_artistid"),
            ("MusicBrainz/Album Artist Id", null, "musicbrainz_albumartistid"), ("MusicBrainz/Release Group Id", null, "musicbrainz_releasegroupid"),
            ("MusicBrainz/Work Id", null, "musicbrainz_workid"), ("MusicBrainz/Disc Id", null, "musicbrainz_discid"),
            ("MusicBrainz/TRM Id", null, "musicbrainz_trmid"), ("MusicIP/PUID", null, "musicip_puid"),
            ("MusicBrainz/Album Status", null, "releasestatus"), ("MusicBrainz/Album Type", null, "releasetype"),
            ("MusicBrainz/Album Release Country", null, "releasecountry"),
        };

        static readonly string[] FreeText = { "COMM", "COMMENT", "DESCRIPTION", "©cmt", "desc", "ldes" };

        /// <summary>The facts among a file's tag items, in the order found. Every item with a reading is one, under the name a
        /// spelling gives it or, when none does, its own on-disk name. Not facts: comments and lyrics (free text), pictures, and
        /// bytes with no reading; the inventory lists those. A value is kept as written, an empty one included.</summary>
        internal static List<Fact> FromItems(IEnumerable<FileInspect.Item> items)
        {
            var facts = new List<Fact>();
            foreach (var it in items)
            {
                if (it.Value == null || it.Kind == "lyrics" || it.Kind == "picture") continue;
                bool free = false;
                foreach (var f in FreeText) if (string.Equals(it.Id, f, StringComparison.OrdinalIgnoreCase)) { free = true; break; }
                if (free) continue;

                // In an ID3v2 block the detail is part of what the item is (a user frame's description, an identifier's owner).
                string own = it.Block.StartsWith("ID3v2", StringComparison.Ordinal) && !string.IsNullOrEmpty(it.Detail) ? it.Id + ":" + it.Detail : it.Id;
                string? name = null;
                foreach (var s in Spellings)
                {
                    if (!string.Equals(it.Id, s.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (s.Detail != null && !string.Equals(it.Detail, s.Detail, StringComparison.OrdinalIgnoreCase)) continue;
                    if (s.Detail == null && own != it.Id) continue;   // a frame told apart by its detail is never a plain frame's fact
                    name = s.Name;
                    break;
                }
                var values = it.Values != null && it.Values.Length > 0 ? it.Values : new[] { it.Value };
                foreach (var v in values)
                {
                    string value = v ?? "";
                    if (name == null && value.Length > UnmappedValueLimit) continue;
                    facts.Add(new Fact { Name = name ?? own, Value = value, Source = it.Block + " " + own, Mapped = name != null });
                }
            }
            return facts;
        }

        /// <summary>Reads a file's tags. Null when the file could not be read (nothing is known); an empty list when it was read
        /// and declares none.</summary>
        internal static List<Fact>? Read(string path)
        {
            var r = FileInspect.ReadTags(path);
            return r == null ? null : FromItems(r.Items);
        }
    }
}
