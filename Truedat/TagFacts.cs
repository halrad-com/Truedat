using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat
{
    /// <summary>What a file's own tags declare, under one name per fact whatever the container. The names are MusicBrainz
    /// Picard's tag names, and each container's spelling is Picard's too. A fact is what the file says; nothing here checks it.
    /// The spellings follow Picard's published tag mapping (its documentation's "Appendix A: Tag Mapping", read 2026-12-05).
    /// Left to the item's own name: ID3v2's people-list frames (TIPL, TMCL, IPLS).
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
            public List<TagMining.Found> Found = new List<TagMining.Found>();
        }

        /// <summary>What is declared about a fact's name: the kind of value, whether a file can hold several, and whether it
        /// describes the track or the album it is on. A statement for readers; a stored value is never changed to fit it.</summary>
        internal static readonly (string Name, string Type, bool Multi, string Level)[] Names =
        {
            ("acoustid_fingerprint", "id", false, "track"), ("acoustid_id", "id", false, "track"), ("actor", "text", true, "track"),
            ("album", "text", false, "album"), ("albumartist", "text", true, "album"), ("albumartists", "text", true, "album"),
            ("albumartistsort", "text", true, "album"), ("albumsort", "text", false, "album"), ("arranger", "text", true, "track"),
            ("artist", "text", true, "track"), ("artists", "text", true, "track"), ("artistsort", "text", true, "track"),
            ("asin", "id", false, "album"), ("barcode", "code", false, "album"), ("bpm", "text", false, "track"),
            ("catalognumber", "code", true, "album"), ("compilation", "int", false, "album"), ("composer", "text", true, "track"),
            ("composersort", "text", true, "track"), ("conductor", "text", true, "track"), ("contact", "text", true, "track"),
            ("copyright", "text", false, "track"), ("date", "date", false, "album"), ("director", "text", true, "track"),
            ("discnumber", "text", false, "track"), ("discsubtitle", "text", false, "album"),
            ("displayartist", "text", false, "track"), ("displaycomposer", "text", false, "track"),
            ("djmixer", "text", true, "track"), ("encodedby", "text", false, "track"), ("encodersettings", "text", false, "track"),
            ("encodingtime", "date", false, "track"), ("engineer", "text", true, "track"), ("fileowner", "text", false, "track"),
            ("filetype", "text", false, "track"), ("gapless", "int", false, "track"), ("genre", "text", true, "track"),
            ("grouping", "text", false, "track"), ("involvedpeople", "text", true, "track"), ("isrc", "code", true, "track"),
            ("itunes_cddb_1", "id", false, "album"), ("itunesmediatype", "text", false, "track"), ("key", "text", false, "track"),
            ("label", "text", true, "album"), ("language", "code", true, "track"), ("length", "int", false, "track"),
            ("license", "text", false, "track"), ("location", "text", false, "track"), ("lyricist", "text", true, "track"),
            ("media", "text", false, "album"), ("mixer", "text", true, "track"), ("mood", "text", true, "track"),
            ("movement", "text", false, "track"), ("movementnumber", "text", false, "track"),
            ("movementtotal", "int", false, "track"), ("musicbrainz_albumartistid", "id", true, "album"),
            ("musicbrainz_albumid", "id", false, "album"), ("musicbrainz_artistid", "id", true, "track"),
            ("musicbrainz_composerid", "id", true, "track"), ("musicbrainz_discid", "id", false, "album"),
            ("musicbrainz_originalalbumid", "id", false, "album"), ("musicbrainz_originalartistid", "id", true, "track"),
            ("musicbrainz_recordingid", "id", false, "track"), ("musicbrainz_releasegroupid", "id", false, "album"),
            ("musicbrainz_trackid", "id", false, "track"), ("musicbrainz_trmid", "id", false, "track"),
            ("musicbrainz_workid", "id", true, "track"), ("musiciancredits", "text", true, "track"),
            ("musicip_fingerprint", "id", false, "track"), ("musicip_puid", "id", false, "track"),
            ("narrator", "text", true, "track"), ("netradioowner", "text", false, "track"),
            ("netradiostation", "text", false, "track"), ("originalalbum", "text", false, "album"),
            ("originalartist", "text", true, "track"), ("originaldate", "date", false, "album"),
            ("originalfilename", "text", false, "track"), ("originalyear", "date", false, "album"),
            ("origlyricist", "text", true, "track"), ("performer", "text", true, "track"), ("podcast", "int", false, "track"),
            ("podcastcategory", "text", true, "track"), ("podcastid", "id", false, "track"),
            ("podcastkeywords", "text", true, "track"), ("podcasturl", "text", false, "track"), ("producer", "text", true, "track"),
            ("rating", "text", false, "track"), ("releasecountry", "code", false, "album"), ("releasestatus", "text", false, "album"),
            ("releasetime", "date", false, "album"), ("releasetype", "text", true, "album"), ("remixer", "text", true, "track"),
            ("replaygain_album_gain", "text", false, "album"), ("replaygain_album_peak", "text", false, "album"),
            ("replaygain_album_range", "text", false, "album"), ("replaygain_reference_loudness", "text", false, "track"),
            ("replaygain_track_gain", "text", false, "track"), ("replaygain_track_peak", "text", false, "track"),
            ("replaygain_track_range", "text", false, "track"), ("script", "code", false, "album"), ("show", "text", false, "track"),
            ("showmovement", "int", false, "track"), ("showsort", "text", false, "track"), ("subtitle", "text", false, "track"),
            ("taggingtime", "date", false, "track"), ("title", "text", false, "track"), ("titlesort", "text", false, "track"),
            ("totaldiscs", "int", false, "album"), ("totaltracks", "int", false, "album"), ("tracknumber", "text", false, "track"),
            ("version", "text", false, "track"), ("website", "text", true, "track"), ("work", "text", true, "track"),
            ("writer", "text", true, "track"), ("www", "text", false, "track"), ("wwwaudiofile", "text", false, "track"),
            ("wwwcommercialinfo", "text", false, "track"), ("wwwcopyright", "text", false, "track"),
            ("wwwpayment", "text", false, "track"), ("wwwpublisher", "text", false, "track"),
            ("wwwradiopage", "text", false, "track")
        };

        /// <param name="beside">Where the file really sits, when <paramref name="path"/> is a staged copy of it: a lyrics file is
        /// looked for beside that one.</param>
        internal static TagRead? ReadAll(string path, string? beside = null)
        {
            var r = FileInspect.ReadTags(path);
            return r == null ? null : new TagRead { Facts = FromItems(r.Items), Items = TagItems.FromItems(r.Items), Found = TagMining.Read(r.Items, beside ?? path) };
        }

        /// <summary>A comment or description: free text, so not a fact. What is found in it is <see cref="TagMining"/>'s.</summary>
        internal static bool IsFreeText(FileInspect.Item it)
        {
            foreach (var f in FreeText) if (string.Equals(it.Id, f, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>One container's spelling of a fact: the item's id, and for an item whose id is shared (ID3's user text frame,
        /// its owner-marked identifier) the description or owner that tells it apart. A null detail matches any. Matched without
        /// regard to case. Where one item carries two facts (a track number with its total), it is the first fact's.
        /// Adding a fact is adding rows here and its name to <see cref="Names"/>.</summary>
        internal static readonly (string Id, string? Detail, string Name)[] Spellings =
        {
            // ID3v2 frames
            ("TRCK", null, "tracknumber"), ("TPOS", null, "discnumber"), ("MVIN", null, "movementnumber"), ("TIT1", null, "grouping"),
            ("GRP1", null, "grouping"), ("TIT2", null, "title"), ("TPE1", null, "artist"), ("TALB", null, "album"),
            ("TXXX", "Acoustid Id", "acoustid_id"), ("TXXX", "Acoustid Fingerprint", "acoustid_fingerprint"), ("TPE2", null, "albumartist"),
            ("TSO2", null, "albumartistsort"), ("TXXX", "ALBUMARTISTSORT", "albumartistsort"), ("TXXX", "ALBUMARTISTS", "albumartists"),
            ("TSOA", null, "albumsort"), ("TSOP", null, "artistsort"), ("TXXX", "Artists", "artists"), ("TXXX", "ASIN", "asin"),
            ("TXXX", "BARCODE", "barcode"), ("TBPM", null, "bpm"), ("TXXX", "CATALOGNUMBER", "catalognumber"), ("TCMP", null, "compilation"),
            ("TCOM", null, "composer"), ("TSOC", null, "composersort"), ("TXXX", "COMPOSERSORT", "composersort"), ("TPE3", null, "conductor"),
            ("TCOP", null, "copyright"), ("TXXX", "DIRECTOR", "director"), ("TSST", null, "discsubtitle"), ("TENC", null, "encodedby"),
            ("TSSE", null, "encodersettings"), ("TCON", null, "genre"), ("TKEY", null, "key"), ("TSRC", null, "isrc"), ("TLAN", null, "language"),
            ("WCOP", null, "license"), ("TXXX", "LICENSE", "license"), ("TEXT", null, "lyricist"), ("TMED", null, "media"), ("TMOO", null, "mood"),
            ("MVNM", null, "movement"), ("TXXX", "MusicBrainz Artist Id", "musicbrainz_artistid"),
            ("TXXX", "MusicBrainz Composer Id", "musicbrainz_composerid"), ("TXXX", "MusicBrainz Disc Id", "musicbrainz_discid"),
            ("TXXX", "MusicBrainz Original Artist Id", "musicbrainz_originalartistid"),
            ("TXXX", "MusicBrainz Original Album Id", "musicbrainz_originalalbumid"), ("UFID", "http://musicbrainz.org", "musicbrainz_recordingid"),
            ("TXXX", "MusicBrainz Album Artist Id", "musicbrainz_albumartistid"),
            ("TXXX", "MusicBrainz Release Group Id", "musicbrainz_releasegroupid"), ("TXXX", "MusicBrainz Album Id", "musicbrainz_albumid"),
            ("TXXX", "MusicBrainz Release Track Id", "musicbrainz_trackid"), ("TXXX", "MusicBrainz TRM Id", "musicbrainz_trmid"),
            ("TXXX", "MusicBrainz Work Id", "musicbrainz_workid"), ("TXXX", "MusicMagic Fingerprint", "musicip_fingerprint"),
            ("TXXX", "MusicIP PUID", "musicip_puid"), ("TOAL", null, "originalalbum"), ("TOPE", null, "originalartist"),
            ("TOFN", null, "originalfilename"), ("TDOR", null, "originaldate"), ("TORY", null, "originaldate"), ("TCAT", null, "podcastcategory"),
            ("TGID", null, "podcastid"), ("TKWD", null, "podcastkeywords"), ("WFED", null, "podcasturl"), ("TPUB", null, "label"),
            ("TXXX", "MusicBrainz Album Release Country", "releasecountry"), ("TDRC", null, "date"), ("TYER", null, "date"),
            ("TXXX", "MusicBrainz Album Status", "releasestatus"), ("TXXX", "MusicBrainz Album Type", "releasetype"), ("TPE4", null, "remixer"),
            ("TXXX", "REPLAYGAIN_ALBUM_GAIN", "replaygain_album_gain"), ("TXXX", "REPLAYGAIN_ALBUM_PEAK", "replaygain_album_peak"),
            ("TXXX", "REPLAYGAIN_ALBUM_RANGE", "replaygain_album_range"), ("TXXX", "REPLAYGAIN_REFERENCE_LOUDNESS", "replaygain_reference_loudness"),
            ("TXXX", "REPLAYGAIN_TRACK_GAIN", "replaygain_track_gain"), ("TXXX", "REPLAYGAIN_TRACK_PEAK", "replaygain_track_peak"),
            ("TXXX", "REPLAYGAIN_TRACK_RANGE", "replaygain_track_range"), ("TXXX", "SCRIPT", "script"), ("TXXX", "SHOWMOVEMENT", "showmovement"),
            ("TIT3", null, "subtitle"), ("TSOT", null, "titlesort"), ("WOAR", null, "website"), ("TXXX", "WORK", "work"),
            ("TXXX", "Writer", "writer"),
            // Vorbis comment fields
            ("TRACKNUMBER", null, "tracknumber"), ("DISCNUMBER", null, "discnumber"), ("ORIGINALYEAR", null, "originalyear"),
            ("MOVEMENT", null, "movementnumber"), ("GROUPING", null, "grouping"), ("TITLE", null, "title"), ("ARTIST", null, "artist"),
            ("ALBUM", null, "album"), ("ACOUSTID_ID", null, "acoustid_id"), ("ACOUSTID_FINGERPRINT", null, "acoustid_fingerprint"),
            ("ALBUMARTIST", null, "albumartist"), ("ALBUMARTISTSORT", null, "albumartistsort"), ("ALBUMARTISTS", null, "albumartists"),
            ("ALBUMSORT", null, "albumsort"), ("ARRANGER", null, "arranger"), ("ARTISTSORT", null, "artistsort"), ("ARTISTS", null, "artists"),
            ("ASIN", null, "asin"), ("BARCODE", null, "barcode"), ("BPM", null, "bpm"), ("CATALOGNUMBER", null, "catalognumber"),
            ("COMPILATION", null, "compilation"), ("COMPOSER", null, "composer"), ("COMPOSERSORT", null, "composersort"),
            ("CONDUCTOR", null, "conductor"), ("COPYRIGHT", null, "copyright"), ("DIRECTOR", null, "director"),
            ("DISCSUBTITLE", null, "discsubtitle"), ("ENCODEDBY", null, "encodedby"), ("ENCODERSETTINGS", null, "encodersettings"),
            ("ENGINEER", null, "engineer"), ("GENRE", null, "genre"), ("KEY", null, "key"), ("ISRC", null, "isrc"), ("LANGUAGE", null, "language"),
            ("LICENSE", null, "license"), ("LYRICIST", null, "lyricist"), ("MEDIA", null, "media"), ("DJMIXER", null, "djmixer"),
            ("MIXER", null, "mixer"), ("MOOD", null, "mood"), ("MOVEMENTNAME", null, "movement"), ("MOVEMENTTOTAL", null, "movementtotal"),
            ("MUSICBRAINZ_ARTISTID", null, "musicbrainz_artistid"), ("MUSICBRAINZ_COMPOSERID", null, "musicbrainz_composerid"),
            ("MUSICBRAINZ_DISCID", null, "musicbrainz_discid"), ("MUSICBRAINZ_ORIGINALARTISTID", null, "musicbrainz_originalartistid"),
            ("MUSICBRAINZ_ORIGINALALBUMID", null, "musicbrainz_originalalbumid"), ("MUSICBRAINZ_TRACKID", null, "musicbrainz_recordingid"),
            ("MUSICBRAINZ_ALBUMARTISTID", null, "musicbrainz_albumartistid"), ("MUSICBRAINZ_RELEASEGROUPID", null, "musicbrainz_releasegroupid"),
            ("MUSICBRAINZ_ALBUMID", null, "musicbrainz_albumid"), ("MUSICBRAINZ_RELEASETRACKID", null, "musicbrainz_trackid"),
            ("MUSICBRAINZ_TRMID", null, "musicbrainz_trmid"), ("MUSICBRAINZ_WORKID", null, "musicbrainz_workid"),
            ("MUSICIP_PUID", null, "musicip_puid"), ("ORIGINALFILENAME", null, "originalfilename"), ("ORIGINALDATE", null, "originaldate"),
            ("PRODUCER", null, "producer"), ("LABEL", null, "label"), ("RELEASECOUNTRY", null, "releasecountry"), ("DATE", null, "date"),
            ("RELEASESTATUS", null, "releasestatus"), ("RELEASETYPE", null, "releasetype"), ("REMIXER", null, "remixer"),
            ("REPLAYGAIN_ALBUM_GAIN", null, "replaygain_album_gain"), ("REPLAYGAIN_ALBUM_PEAK", null, "replaygain_album_peak"),
            ("REPLAYGAIN_ALBUM_RANGE", null, "replaygain_album_range"), ("REPLAYGAIN_REFERENCE_LOUDNESS", null, "replaygain_reference_loudness"),
            ("REPLAYGAIN_TRACK_GAIN", null, "replaygain_track_gain"), ("REPLAYGAIN_TRACK_PEAK", null, "replaygain_track_peak"),
            ("REPLAYGAIN_TRACK_RANGE", null, "replaygain_track_range"), ("SCRIPT", null, "script"), ("SHOWMOVEMENT", null, "showmovement"),
            ("SUBTITLE", null, "subtitle"), ("DISCTOTAL", null, "totaldiscs"), ("TOTALDISCS", null, "totaldiscs"),
            ("TRACKTOTAL", null, "totaltracks"), ("TOTALTRACKS", null, "totaltracks"), ("TITLESORT", null, "titlesort"), ("WEBSITE", null, "website"),
            ("WORK", null, "work"), ("WRITER", null, "writer"),
            // APE items spelled differently from the Vorbis fields
            ("Track", null, "tracknumber"), ("Disc", null, "discnumber"), ("Album Artist", null, "albumartist"),
            ("Original Artist", null, "originalartist"), ("Year", null, "date"), ("MUSICBRAINZ_ALBUMSTATUS", null, "releasestatus"),
            ("MUSICBRAINZ_ALBUMTYPE", null, "releasetype"), ("MixArtist", null, "remixer"), ("Weblink", null, "website"),
            // MP4 atoms
            ("trkn", null, "tracknumber"), ("disk", null, "discnumber"), ("tmpo", null, "bpm"), ("cpil", null, "compilation"), ("pgap", null, "gapless"),
            ("shwm", null, "showmovement"), ("©mvi", null, "movementnumber"), ("©mvc", null, "movementtotal"),
            ("©grp", null, "grouping"), ("©nam", null, "title"), ("©ART", null, "artist"), ("©alb", null, "album"),
            ("----:com.apple.iTunes:Acoustid Id", null, "acoustid_id"), ("----:com.apple.iTunes:Acoustid Fingerprint", null, "acoustid_fingerprint"),
            ("aART", null, "albumartist"), ("soaa", null, "albumartistsort"), ("----:com.apple.iTunes:ALBUMARTISTS", null, "albumartists"),
            ("soal", null, "albumsort"), ("soar", null, "artistsort"), ("----:com.apple.iTunes:ARTISTS", null, "artists"),
            ("----:com.apple.iTunes:ASIN", null, "asin"), ("----:com.apple.iTunes:BARCODE", null, "barcode"),
            ("----:com.apple.iTunes:CATALOGNUMBER", null, "catalognumber"), ("©wrt", null, "composer"), ("soco", null, "composersort"),
            ("----:com.apple.iTunes:CONDUCTOR", null, "conductor"), ("cprt", null, "copyright"), ("©dir", null, "director"),
            ("----:com.apple.iTunes:DISCSUBTITLE", null, "discsubtitle"), ("©too", null, "encodedby"),
            ("----:com.apple.iTunes:ENGINEER", null, "engineer"), ("©gen", null, "genre"), ("----:com.apple.iTunes:initialkey", null, "key"),
            ("----:com.apple.iTunes:ISRC", null, "isrc"), ("----:com.apple.iTunes:iTunes_CDDB_1", null, "itunes_cddb_1"),
            ("----:com.apple.iTunes:LANGUAGE", null, "language"), ("----:com.apple.iTunes:LICENSE", null, "license"),
            ("----:com.apple.iTunes:LYRICIST", null, "lyricist"), ("----:com.apple.iTunes:MEDIA", null, "media"),
            ("----:com.apple.iTunes:DJMIXER", null, "djmixer"), ("----:com.apple.iTunes:MIXER", null, "mixer"),
            ("----:com.apple.iTunes:MOOD", null, "mood"), ("©mvn", null, "movement"),
            ("----:com.apple.iTunes:MusicBrainz Artist Id", null, "musicbrainz_artistid"),
            ("----:com.apple.iTunes:MusicBrainz Composer Id", null, "musicbrainz_composerid"),
            ("----:com.apple.iTunes:MusicBrainz Disc Id", null, "musicbrainz_discid"),
            ("----:com.apple.iTunes:MusicBrainz Original Artist Id", null, "musicbrainz_originalartistid"),
            ("----:com.apple.iTunes:MusicBrainz Original Album Id", null, "musicbrainz_originalalbumid"),
            ("----:com.apple.iTunes:MusicBrainz Track Id", null, "musicbrainz_recordingid"),
            ("----:com.apple.iTunes:MusicBrainz Album Artist Id", null, "musicbrainz_albumartistid"),
            ("----:com.apple.iTunes:MusicBrainz Release Group Id", null, "musicbrainz_releasegroupid"),
            ("----:com.apple.iTunes:MusicBrainz Album Id", null, "musicbrainz_albumid"),
            ("----:com.apple.iTunes:MusicBrainz Release Track Id", null, "musicbrainz_trackid"),
            ("----:com.apple.iTunes:MusicBrainz TRM Id", null, "musicbrainz_trmid"),
            ("----:com.apple.iTunes:MusicBrainz Work Id", null, "musicbrainz_workid"),
            ("----:com.apple.iTunes:fingerprint", null, "musicip_fingerprint"), ("----:com.apple.iTunes:MusicIP PUID", null, "musicip_puid"),
            ("catg", null, "podcastcategory"), ("egid", null, "podcastid"), ("keyw", null, "podcastkeywords"), ("purl", null, "podcasturl"),
            ("----:com.apple.iTunes:PRODUCER", null, "producer"), ("----:com.apple.iTunes:LABEL", null, "label"),
            ("----:com.apple.iTunes:MusicBrainz Album Release Country", null, "releasecountry"), ("©day", null, "date"),
            ("----:com.apple.iTunes:MusicBrainz Album Status", null, "releasestatus"),
            ("----:com.apple.iTunes:MusicBrainz Album Type", null, "releasetype"), ("----:com.apple.iTunes:REMIXER", null, "remixer"),
            ("----:com.apple.iTunes:REPLAYGAIN_ALBUM_GAIN", null, "replaygain_album_gain"),
            ("----:com.apple.iTunes:REPLAYGAIN_ALBUM_PEAK", null, "replaygain_album_peak"),
            ("----:com.apple.iTunes:REPLAYGAIN_ALBUM_RANGE", null, "replaygain_album_range"),
            ("----:com.apple.iTunes:REPLAYGAIN_REFERENCE_LOUDNESS", null, "replaygain_reference_loudness"),
            ("----:com.apple.iTunes:REPLAYGAIN_TRACK_GAIN", null, "replaygain_track_gain"),
            ("----:com.apple.iTunes:REPLAYGAIN_TRACK_PEAK", null, "replaygain_track_peak"),
            ("----:com.apple.iTunes:REPLAYGAIN_TRACK_RANGE", null, "replaygain_track_range"), ("----:com.apple.iTunes:SCRIPT", null, "script"),
            ("tvsh", null, "show"), ("sosn", null, "showsort"), ("----:com.apple.iTunes:SUBTITLE", null, "subtitle"), ("sonm", null, "titlesort"),
            ("©wrk", null, "work"),
            // ASF attributes
            ("WM/TrackNumber", null, "tracknumber"), ("WM/PartOfSet", null, "discnumber"), ("WM/OriginalReleaseYear", null, "originalyear"),
            ("WM/ContentGroupDescription", null, "grouping"), ("Author", null, "artist"), ("WM/AlbumTitle", null, "album"),
            ("Acoustid/Id", null, "acoustid_id"), ("Acoustid/Fingerprint", null, "acoustid_fingerprint"), ("WM/AlbumArtist", null, "albumartist"),
            ("WM/AlbumArtistSortOrder", null, "albumartistsort"), ("WM/ALBUMARTISTS", null, "albumartists"), ("WM/AlbumSortOrder", null, "albumsort"),
            ("WM/ArtistSortOrder", null, "artistsort"), ("WM/ARTISTS", null, "artists"), ("WM/Barcode", null, "barcode"),
            ("WM/BeatsPerMinute", null, "bpm"), ("WM/CatalogNo", null, "catalognumber"), ("WM/IsCompilation", null, "compilation"),
            ("WM/Composer", null, "composer"), ("WM/ComposerSortOrder", null, "composersort"), ("WM/Conductor", null, "conductor"),
            ("WM/Director", null, "director"), ("WM/SetSubTitle", null, "discsubtitle"), ("WM/EncodedBy", null, "encodedby"),
            ("WM/EncodingSettings", null, "encodersettings"), ("WM/Engineer", null, "engineer"), ("WM/Genre", null, "genre"),
            ("WM/InitialKey", null, "key"), ("WM/ISRC", null, "isrc"), ("WM/Language", null, "language"), ("WM/Writer", null, "lyricist"),
            ("WM/Media", null, "media"), ("WM/DJMixer", null, "djmixer"), ("WM/Mixer", null, "mixer"), ("WM/Mood", null, "mood"),
            ("MusicBrainz/Artist Id", null, "musicbrainz_artistid"), ("MusicBrainz/Composer Id", null, "musicbrainz_composerid"),
            ("MusicBrainz/Disc Id", null, "musicbrainz_discid"), ("MusicBrainz/Original Artist Id", null, "musicbrainz_originalartistid"),
            ("MusicBrainz/Original Album Id", null, "musicbrainz_originalalbumid"), ("MusicBrainz/Track Id", null, "musicbrainz_recordingid"),
            ("MusicBrainz/Album Artist Id", null, "musicbrainz_albumartistid"), ("MusicBrainz/Release Group Id", null, "musicbrainz_releasegroupid"),
            ("MusicBrainz/Album Id", null, "musicbrainz_albumid"), ("MusicBrainz/Release Track Id", null, "musicbrainz_trackid"),
            ("MusicBrainz/TRM Id", null, "musicbrainz_trmid"), ("MusicBrainz/Work Id", null, "musicbrainz_workid"),
            ("MusicIP/PUID", null, "musicip_puid"), ("WM/OriginalAlbumTitle", null, "originalalbum"), ("WM/OriginalArtist", null, "originalartist"),
            ("WM/OriginalFilename", null, "originalfilename"), ("WM/OriginalReleaseTime", null, "originaldate"), ("WM/Producer", null, "producer"),
            ("WM/Publisher", null, "label"), ("MusicBrainz/Album Release Country", null, "releasecountry"), ("WM/Year", null, "date"),
            ("MusicBrainz/Album Status", null, "releasestatus"), ("MusicBrainz/Album Type", null, "releasetype"), ("WM/ModifiedBy", null, "remixer"),
            ("WM/Script", null, "script"), ("WM/SubTitle", null, "subtitle"), ("WM/TitleSortOrder", null, "titlesort"),
            ("WM/AuthorURL", null, "website"), ("WM/Work", null, "work"),
            // what ID3v1 and the common-field blocks call their fields

            // A WAV's INFO list, by the ids the file holds. Sources: the RIFF specification's INFO list ids, and Mp3tag's published
            // mapping (docs.mp3tag.de/mapping, read 2026-12-14), which gives these ids for the same fields. ICMT is a comment, so it
            // is free text and mined rather than a fact.
            ("INAM", null, "title"), ("IART", null, "artist"), ("IPRD", null, "album"), ("ICRD", null, "date"),
            ("IGNR", null, "genre"), ("ITRK", null, "tracknumber"), ("ICOP", null, "copyright"), ("ILNG", null, "language"),
            // ISFT is the RIFF specification's "software": the program that made the file, which is what an encoder is. Mp3tag's
            // page leaves the INFO column of its own ENCODEDBY row empty, so this one rests on the specification alone.
            ("ISFT", null, "encodedby"),
            // The rest of ExifTool's published RIFF INFO table (exiftool.org/TagNames/RIFF.html, read 2026-12-14), where a name it
            // gives lands on a fact truedat already keeps. Left out on purpose: IWRI is "WrittenBy", which is the composer in one
            // file and the lyricist in the next, and IKEY, ISBJ and IRTD have no fact to go to. The film-making ids are not audio.
            // The fields the references name that truedat had nowhere to put: from Mp3tag's mapping, ExifTool's RIFF, QuickTime and
            // Vorbis tables, Xiph's own field list and MusicBee's forum mapping, all read 2026-12-14. A POPM frame carries
            // "email|rating|counter" rather than a number, and an ASF rating is a number, so the rating fact keeps the text each
            // writes. A description stays free text, mined and not kept, so TDES joins that list rather than becoming a fact.
            ("TDEN", null, "encodingtime"), ("WM/EncodingTime", null, "encodingtime"), ("TOWN", null, "fileowner"),
            ("TFLT", null, "filetype"), ("IPLS", null, "involvedpeople"), ("TIPL", null, "involvedpeople"),
            ("INVOLVEDPEOPLE", null, "involvedpeople"), ("stik", null, "itunesmediatype"), ("TLEN", null, "length"),
            ("TMCL", null, "musiciancredits"), ("MUSICIANCREDITS", null, "musiciancredits"), ("©nrt", null, "narrator"),
            ("TRSO", null, "netradioowner"), ("TRSN", null, "netradiostation"),
            // The ASF attributes for those two, from the Hydrogenaudio knowledgebase's mapping table, which pairs them with the
            // ID3 frames above (wiki.hydrogenaud.io, Tag Mapping, read 2026-12-14).
            ("WM/RadioStationName", null, "netradiostation"), ("WM/RadioStationOwner", null, "netradioowner"), ("TOLY", null, "origlyricist"),
            ("WM/OriginalLyricist", null, "origlyricist"), ("PERFORMER", null, "performer"), ("PCST", null, "podcast"),
            ("pcst", null, "podcast"), ("TCAT", null, "podcastcategory"), ("catg", null, "podcastcategory"),
            ("TGID", null, "podcastid"), ("egid", null, "podcastid"), ("TKWD", null, "podcastkeywords"),
            ("keyw", null, "podcastkeywords"), ("WFED", null, "podcasturl"), ("purl", null, "podcasturl"), ("POPM", null, "rating"),
            ("WM/SharedUserRating", null, "rating"), ("TDRL", null, "releasetime"), ("TDTG", null, "taggingtime"),
            ("VERSION", null, "version"), ("LOCATION", null, "location"), ("CONTACT", null, "contact"), ("ACTOR", null, "actor"),
            ("WXXX", null, "www"), ("WOAF", null, "wwwaudiofile"), ("WM/AudioFileURL", null, "wwwaudiofile"),
            ("WCOM", null, "wwwcommercialinfo"), ("WM/PromotionURL", null, "wwwcommercialinfo"),
            // Not WCOP: Picard's mapping has long read that frame as the license and truedat reads it that way, so the ASF
            // attribute is the only spelling of a copyright URL here. Mp3tag calls the same frame WWWCOPYRIGHT; where two
            // published tables disagree on a name, the one already in the contract stays.
            ("CopyrightURL", null, "wwwcopyright"), ("WPAY", null, "wwwpayment"), ("WPUB", null, "wwwpublisher"),
            ("WORS", null, "wwwradiopage"),
            ("IENC", null, "encodedby"), ("IENG", null, "engineer"), ("IMUS", null, "composer"), ("IPRO", null, "producer"),
            ("IMED", null, "media"),
            // Deliberately not mapped: a 2.3 TDAT frame is a day and month in DDMM, not a date, so putting it in the date fact would
            // mix two different quantities. It stays in the inventory under its own name until there is a fact that fits it.
            ("gnre", null, "genre"), ("©con", null, "conductor"), ("©enc", null, "encodedby"),

            // The label, where a container spells it differently. ORGANIZATION: the Vorbis comment specification
            // (xiph.org/vorbis/doc/v-comment.html, read 2026-12-14) - "Name of the organization producing the track (i.e. the record
            // label)". ©pub: Mp3tag's published mapping, which gives its PUBLISHER field as TPUB in ID3, this atom in MP4
            // and WM/Publisher in ASF; the first and last are already above.
            // PUBLISHER: the same Mp3tag page, which says a Vorbis comment or APEv2 field is not mapped internally but shown under
            // its actual name - so its PUBLISHER field is PUBLISHER in both. No container spells another fact that way.
            ("ORGANIZATION", null, "label"), ("©pub", null, "label"), ("PUBLISHER", null, "label"),

            // MusicBee's own fields, from its wiki's tagging tables (musicbee.fandom.com/wiki/Tagging, supplied 2026-12-14 - the site
            // refuses an automated read). The display fields are a presentation of several names, not a list: "The Artist and
            // Composer fields allow you to enter a special Display tag, which is shown in the Tag Editor and the corresponding fields
            // in your library, while preserving split tag values in the file" - so they are facts of their own and never artist or
            // composer. The tables give the ID3 and Vorbis spellings and leave the WMA column blank; the two WM/ attributes below are
            // not on any published page and are read on the operator's exception of 2026-12-14, on the evidence of the files
            // themselves, where MusicBee shows the full list from WM/DISPLAY COMPOSER while the composer field holds fewer names.
            // The exception is for these two fields alone.
            ("TXXX", "DISPLAY ARTIST", "displayartist"), ("DISPLAY ARTIST", null, "displayartist"),
            ("WM/DISPLAY ARTIST", null, "displayartist"),
            ("TXXX", "DISPLAY COMPOSER", "displaycomposer"), ("DISPLAY COMPOSER", null, "displaycomposer"),
            ("WM/DISPLAY COMPOSER", null, "displaycomposer"),
            // The same tables: grouping in a Vorbis comment, and the website a track came from.
            ("CONTENTGROUP", null, "grouping"), ("WOAS", null, "website"), ("WWWAUDIOSOURCE", null, "website"),
            ("WM/AudioSourceURL", null, "website"),
            // What MusicBee expects to read in a Vorbis comment or an APEv2 tag, from the tag-mapping script published on its forum
            // (hiccup, 2024, last edited 2026-07), whose stated purpose is to map fields "that would otherwise not show up in
            // MusicBee correctly". It agrees with the wiki wherever the two overlap, and names the label as PUBLISHER in an APEv2
            // tag, which is the container Mp3tag's page covers in the same sentence.
            // ExifTool's published list of Vorbis comment names (exiftool.org/TagNames/Vorbis.html, read 2026-12-14), which names
            // ENCODED_BY as EncodedBy and ENCODER_OPTIONS as EncoderOptions. Its plain ENCODER is "Encoder" and the page does not say
            // whether that is the program or its settings, so that one stays unmapped and keeps its own name.
            ("ENCODED_BY", null, "encodedby"), ("ENCODER_OPTIONS", null, "encodersettings"),
            ("MIXARTIST", null, "remixer"), ("SETSUBTITLE", null, "discsubtitle"), ("SOURCE MEDIUM", null, "media"),
            ("MEDIATYPE", null, "media"), ("ORIGYEAR", null, "originaldate"), ("INITIALKEY", null, "key"),
        };

        static readonly string[] FreeText = { "COMM", "COMMENT", "DESCRIPTION", "©cmt", "desc", "ldes", "ICMT", "WM/Comments", "TDES" };

        /// <summary>The facts among a file's tag items, in the order found. Every item with a reading is one, under the name a
        /// spelling gives it or, when none does, its own on-disk name. Not facts: comments and lyrics (free text), pictures, and
        /// bytes with no reading; the inventory lists those. A value is kept as written, an empty one included.</summary>
        /// <summary>Whether an item can be a fact at all: free text, lyrics, pictures and bytes with no reading are the inventory's.</summary>
        static bool CanBeFact(FileInspect.Item it)
            => it.Value != null && it.Kind != "lyrics" && it.Kind != "picture" && !IsFreeText(it);

        /// <summary>The name an item is a fact under, and whether a spelling gave it. In an ID3v2 block the detail is part of what
        /// the item is (a user frame's description, an identifier's owner).</summary>
        static (string Own, string? Name) NameOf(FileInspect.Item it)
        {
            string own = it.Block.StartsWith("ID3v2", StringComparison.Ordinal) && !string.IsNullOrEmpty(it.Detail) ? it.Id + ":" + it.Detail : it.Id;
            foreach (var s in Spellings)
            {
                if (!string.Equals(it.Id, s.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.Detail != null && !string.Equals(it.Detail, s.Detail, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.Detail == null && own != it.Id && DetailNamesTheField(it.Id)) continue;
                return (own, s.Name);
            }
            return (own, null);
        }

        /// <summary>Whether a frame's detail says WHICH field this is, so a plain spelling of the frame must not claim it. It does
        /// for a user-defined frame (TXXX, WXXX) and for an owner-keyed identifier (UFID), where the description is the field's name
        /// and two of them in one file are two different fields. It does not for POPM, whose detail is the person who rated the
        /// track, not the thing being recorded: measured on a real library, where hundreds of files carry a POPM with a user that
        /// read as nothing (restfulbee, 2026-12-14). The source still carries the full spelling either way, POPM:MusicBee
        /// included.</summary>
        internal static bool DetailNamesTheField(string id)
            => string.Equals(id, "TXXX", StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, "WXXX", StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, "UFID", StringComparison.OrdinalIgnoreCase);

        /// <summary>The old block: ID3v1 cuts text at 30 letters and has its own fixed list of genres.</summary>
        internal static bool IsOldBlock(FileInspect.Item it) => string.Equals(it.Block, "ID3v1", StringComparison.Ordinal);

        internal static List<Fact> FromItems(IEnumerable<FileInspect.Item> items)
        {
            var all = items as IList<FileInspect.Item> ?? items.ToList();
            // ID3v1 holds the same facts cut to 30 letters and its genre from a fixed list, so where any other block says the same
            // thing the old value is the inventory's, not a fact (measured on a real library, restfulbee 2026-12-14: 49,160 files
            // carry both and the old value differs on thousands - and a cut-off name reached a consumer as if it were a name).
            // Where ID3v1 is all a file has, it stays a fact.
            var saidElsewhere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in all)
                if (CanBeFact(it) && !IsOldBlock(it)) { var n = NameOf(it); saidElsewhere.Add(n.Name ?? n.Own); }

            var facts = new List<Fact>();
            foreach (var it in all)
            {
                if (!CanBeFact(it)) continue;
                var named = NameOf(it);
                string own = named.Own;                       // the on-disk spelling: what the fact's source names
                string? name = named.Name;
                if (IsOldBlock(it) && saidElsewhere.Contains(name ?? own)) continue;
                var values = it.FactValue != null ? new[] { it.FactValue }
                           : it.Values != null && it.Values.Length > 0 ? it.Values : new[] { it.Value };
                foreach (var v in values)
                {
                    // A tagger that writes a NUL-terminated string leaves the NUL in the value: measured on thousands of M4A files
                    // (restfulbee, 2026-12-14), where an Apple data box's text carries it and the catalog's own fields, which come
                    // from TagLib's typed getters, do not. It is a terminator, never part of the value a reader joins on. The raw
                    // text is still what --inspect shows: there the byte is information about the file.
                    string value = (v ?? "").Trim('\0');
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
