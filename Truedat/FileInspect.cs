using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>
    /// --inspect: everything one file says about itself. A read verb: no library, no catalog, no store, nothing written.
    /// It reports what is read and passes no judgement on it — a row is an id, the encoding it declares, a size and a
    /// value, never "wrong" or "too large".
    ///
    /// Two limits of the tag library's own iterators, stated here rather than hidden: an ASF file's metadata-library
    /// records other than pictures are not enumerated, and the rarer blocks (RIFF INFO, DivX, MovieID) show their common
    /// fields only.
    /// </summary>
    internal static class FileInspect
    {
        /// <summary>One thing found in a tag block: a text field, a lyric, a picture, or a frame of bytes.</summary>
        internal sealed class Item
        {
            public string Block = "";          // "ID3v2.3", "ID3v1", "Vorbis comment", "MP4", "ASF", "APE"
            public string Id = "";             // TIT2, COMM, TITLE, ©nam, WM/Year …
            public string Detail = "";         // description, language, owner — whatever the frame carries beside its value
            public string Kind = "text";       // text | lyrics | binary | picture
            public string? Encoding;           // declared by the frame (ID3v2) or fixed by the format
            public long Bytes;
            public string? Value;              // null when the item is bytes with no defined reading
            public string? FactValue;          // a composite frame (POPM) reads as a sentence; this is the one value a fact takes
            public string[]? Values;           // a text frame holding several strings: each one; Value joins them for display
            public string? Sha256;             // picture: the hash of its data
            public bool NonAscii;              // a Latin-1 or ID3v1 text field holding characters above 0x7F
            public string? Mime;               // picture: as declared
            public string? PictureType;        // picture: as declared
            public int Width, Height;          // picture: read from the image data; 0 when the data does not say
            public int DeclaredWidth = -1, DeclaredHeight = -1;   // picture: what the block declares; -1 when the format has no such field
        }

        internal sealed class FfpFact
        {
            public string File = "";
            public bool Listed;
            public string? ListedAs;
        }

        internal sealed class Report
        {
            public string Path = "";
            public long Size;
            public DateTime ModifiedUtc;
            public string? ReadError;                                   // the tag reader's own words when it could not read the file
            public List<KeyValuePair<string, string>> Audio = new List<KeyValuePair<string, string>>();
            public List<string> Blocks = new List<string>();
            public List<Item> Items = new List<Item>();
            public string? FlacMd5;                                     // null: not a FLAC; 32 zeros: the encoder left it unset
            public List<FfpFact> Ffp = new List<FfpFact>();
            public List<KeyValuePair<string, string>> Identity = new List<KeyValuePair<string, string>>();
            public string? CatalogPath;                                 // the catalog looked in; null when the run found none
            public bool InCatalog;
            public List<KeyValuePair<string, string>> Catalog = new List<KeyValuePair<string, string>>();   // the entry's fields, as the catalog writer writes them
            public SmfmReader.Contents? Smfm;                                // the Sony 12-TONE payload; null when the file holds none
        }

        /// <summary>Characters of a value printed before it is cut; --inspect-full prints every value whole.</summary>
        internal const int ValueCut = 160;
        const string UnsetMd5 = "00000000000000000000000000000000";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ---------------------------------------------------------------- reading

        internal static Report Read(string path)
        {
            var r = new Report { Path = path };
            try { r.Path = System.IO.Path.GetFullPath(path); } catch { }
            try
            {
                var fi = new FileInfo(path);
                r.Size = fi.Length;
                r.ModifiedUtc = fi.LastWriteTimeUtc;
            }
            catch (Exception ex) { r.ReadError = Words(ex); return r; }

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                r.FlacMd5 = ReadFlacMd5(fs);
            }
            catch { /* the tag read below reports a file that cannot be opened */ }
            if (r.FlacMd5 != null) ReadFingerprintFiles(r, path);
            r.Smfm = SmfmReader.Describe(path);

            try
            {
                using var f = TagLib.File.Create(path);
                ReadAudio(r, f);
                ReadBlocks(r, f);
            }
            catch (Exception ex) { r.ReadError = Words(ex); }
            return r;
        }

        static string Words(Exception ex) => ex.GetType().Name + ": " + ex.Message;

        /// <summary>The tag blocks and their items only: no file facts, no FLAC header, no fingerprint files. Null when the file
        /// could not be opened as a tagged file.</summary>
        internal static Report? ReadTags(string path)
        {
            var r = new Report { Path = path };
            try
            {
                using var f = TagLib.File.Create(path);
                ReadBlocks(r, f);
            }
            catch { return null; }
            return r;
        }

        static void ReadAudio(Report r, TagLib.File f)
        {
            void Add(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) r.Audio.Add(new KeyValuePair<string, string>(k, v!)); }
            var p = f.Properties;
            if (p == null) return;
            Add("format", p.Description);
            if (p.Duration > TimeSpan.Zero)
                Add("length", ((int)p.Duration.TotalMinutes).ToString(Inv) + ":" + p.Duration.Seconds.ToString("00", Inv) + "." + p.Duration.Milliseconds.ToString("000", Inv));
            if (p.AudioSampleRate > 0) Add("sample rate", p.AudioSampleRate.ToString(Inv) + " Hz");
            if (p.AudioChannels > 0) Add("channels", p.AudioChannels.ToString(Inv));
            if (p.BitsPerSample > 0) Add("bits per sample", p.BitsPerSample.ToString(Inv));
            if (p.AudioBitrate > 0) Add("bitrate", p.AudioBitrate.ToString(Inv) + " kbps");
        }

        static void ReadBlocks(Report r, TagLib.File f)
        {
            var onDisk = f.TagTypesOnDisk;
            // A fixed order, so two reports of one file read the same.
            foreach (var type in new[] { TagLib.TagTypes.Id3v2, TagLib.TagTypes.Id3v1, TagLib.TagTypes.Ape, TagLib.TagTypes.Xiph, TagLib.TagTypes.FlacMetadata,
                                         TagLib.TagTypes.Apple, TagLib.TagTypes.Asf, TagLib.TagTypes.RiffInfo, TagLib.TagTypes.MovieId, TagLib.TagTypes.DivX })
            {
                if ((onDisk & type) == 0) continue;
                TagLib.Tag? tag;
                try { tag = f.GetTag(type, false); } catch { tag = null; }
                if (tag == null) continue;
                try
                {
                    switch (tag)
                    {
                        case TagLib.Id3v2.Tag v2: ReadId3v2(r, v2); break;
                        case TagLib.Id3v1.Tag v1: ReadId3v1(r, v1); break;
                        case TagLib.Ape.Tag ape: ReadApe(r, ape); break;
                        case TagLib.Ogg.XiphComment xiph: ReadXiph(r, xiph); break;
                        case TagLib.Flac.Metadata flac: ReadFlacPictures(r, flac); break;
                        case TagLib.Mpeg4.AppleTag apple: ReadApple(r, apple); break;
                        case TagLib.Asf.Tag asf: ReadAsf(r, asf); break;
                        case TagLib.Riff.InfoTag _: ReadRiffInfo(r, f.Name); break;
                        default: ReadCommon(r, tag, type.ToString()); break;
                    }
                }
                catch (Exception ex) { r.ReadError = (r.ReadError == null ? "" : r.ReadError + "; ") + type + " — " + Words(ex); }
            }
        }

        static string EncodingName(TagLib.StringType t)
        {
            switch (t)
            {
                case TagLib.StringType.Latin1: return "Latin-1";
                case TagLib.StringType.UTF16: return "UTF-16";
                case TagLib.StringType.UTF16BE: return "UTF-16BE";
                case TagLib.StringType.UTF16LE: return "UTF-16LE";
                case TagLib.StringType.UTF8: return "UTF-8";
                default: return t.ToString();
            }
        }

        static bool HasNonAscii(string? s) => s != null && s.Any(c => c > 0x7F);

        static Item Text(Report r, string block, string id, string detail, string? encoding, long bytes, string? value, string kind = "text")
        {
            var it = new Item { Block = block, Id = id, Detail = detail ?? "", Encoding = encoding, Bytes = bytes, Value = value, Kind = kind };
            // Only where the text is declared single-byte (or declares nothing) can a character above 0x7F be a local code page.
            it.NonAscii = (encoding == "Latin-1" || encoding == "none declared") && HasNonAscii(value);
            r.Items.Add(it);
            return it;
        }

        static Item Picture(Report r, string block, string id, TagLib.IPicture p, int declaredW = -1, int declaredH = -1)
        {
            var data = p.Data?.Data ?? new byte[0];
            ImageSize(data, out int w, out int h);
            var it = new Item
            {
                Block = block, Id = id, Kind = "picture", Detail = p.Description ?? "", Bytes = data.Length, Mime = p.MimeType, PictureType = p.Type.ToString(),
                Width = w, Height = h, DeclaredWidth = declaredW, DeclaredHeight = declaredH, Sha256 = DataHash(data),
            };
            r.Items.Add(it);
            return it;
        }

        /// <summary>The strings of a frame that holds more than one; null for the usual single string.</summary>
        static string[]? Several(string[]? text) => text != null && text.Length > 1 ? text : null;

        static string? DataHash(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            using (var sha = System.Security.Cryptography.SHA256.Create()) return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2", Inv)));
        }

        static string DescLang(string? description, string? language)
        {
            string d = description ?? "";
            return string.IsNullOrEmpty(language) ? d : (d.Length == 0 ? "[" + language + "]" : d + " [" + language + "]");
        }

        /// <summary>ID3v2.3 separates several values with "/", so the tag library splits every text frame on it and a slash inside
        /// ONE name comes back as two: AC/DC as "AC" and "DC", and a genre written "Punk / Hardcore / Goth" as pieces that keep
        /// their spaces (measured on a real library, restfulbee 2026-12-14: 176 artists and 26,815 genres). Nothing can tell a
        /// slash in a name from the separator, and a name is the common case, so a 2.3 text frame is read as the one string the
        /// file holds: the pieces joined by "/" again, which is exactly the bytes that were parsed. 2.4 separates values with NUL
        /// and is left alone - there several values are real.</summary>
        static (string Value, string[]? Values) Id3Text(TagLib.Id3v2.Tag tag, string[]? text)
        {
            var parts = text ?? new string[0];
            if (tag.Version <= 3) return (string.Join("/", parts), null);
            return (string.Join(" / ", parts), Several(parts));
        }

        static void ReadId3v2(Report r, TagLib.Id3v2.Tag tag)
        {
            string block = "ID3v2." + tag.Version.ToString(Inv);
            r.Blocks.Add(block);
            foreach (TagLib.Id3v2.Frame frame in tag)
            {
                string id = frame.FrameId.ToString(TagLib.StringType.Latin1);
                long size = frame.Size;
                switch (frame)
                {
                    case TagLib.Id3v2.UserTextInformationFrame utx:
                    {
                        var t = Id3Text(tag, utx.Text);
                        Text(r, block, id, utx.Description ?? "", EncodingName(utx.TextEncoding), size, t.Value).Values = t.Values;
                        break;
                    }
                    case TagLib.Id3v2.TextInformationFrame tx:
                    {
                        var t = Id3Text(tag, tx.Text);
                        Text(r, block, id, "", EncodingName(tx.TextEncoding), size, t.Value).Values = t.Values;
                        break;
                    }
                    case TagLib.Id3v2.UserUrlLinkFrame uurl:
                        Text(r, block, id, uurl.Description ?? "", EncodingName(uurl.TextEncoding), size, string.Join(" / ", uurl.Text ?? new string[0]));
                        break;
                    case TagLib.Id3v2.UrlLinkFrame url:
                        Text(r, block, id, "", "Latin-1", size, string.Join(" / ", url.Text ?? new string[0]));
                        break;
                    case TagLib.Id3v2.CommentsFrame comm:
                        Text(r, block, id, DescLang(comm.Description, comm.Language), EncodingName(comm.TextEncoding), size, comm.Text);
                        break;
                    case TagLib.Id3v2.UnsynchronisedLyricsFrame uslt:
                        Text(r, block, id, DescLang(uslt.Description, uslt.Language), EncodingName(uslt.TextEncoding), size, uslt.Text, "lyrics");
                        break;
                    case TagLib.Id3v2.SynchronisedLyricsFrame sylt:
                        Text(r, block, id, DescLang(sylt.Description, sylt.Language), EncodingName(sylt.TextEncoding), size,
                             string.Join("\n", (sylt.Text ?? new TagLib.Id3v2.SynchedText[0]).Select(t => t.Text)), "lyrics");
                        break;
                    case TagLib.Id3v2.TermsOfUseFrame terms:
                        Text(r, block, id, DescLang("", terms.Language), EncodingName(terms.TextEncoding), size, terms.Text);
                        break;
                    case TagLib.Id3v2.AttachmentFrame att when att.Type != TagLib.PictureType.NotAPicture:
                        Picture(r, block, id, att);
                        break;
                    case TagLib.Id3v2.AttachmentFrame obj:   // GEOB: any file, carried in the tag
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = obj.Data?.Count ?? 0,
                                               Detail = string.Join(" ", new[] { obj.Description, obj.Filename, obj.MimeType }.Where(s => !string.IsNullOrEmpty(s))) });
                        break;
                    case TagLib.Id3v2.PopularimeterFrame popm:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = size, Detail = popm.User ?? "",
                                               Value = "rating " + popm.Rating.ToString(Inv) + ", play count " + popm.PlayCount.ToString(Inv),
                                               FactValue = popm.Rating.ToString(Inv) });   // the number as written: the frame's own 0-255, never rescaled
                        break;
                    case TagLib.Id3v2.PlayCountFrame pcnt:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = size, Value = "play count " + pcnt.PlayCount.ToString(Inv) });
                        break;
                    case TagLib.Id3v2.PrivateFrame priv:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = priv.PrivateData?.Count ?? 0, Detail = priv.Owner ?? "" });
                        break;
                    case TagLib.Id3v2.UniqueFileIdentifierFrame ufid:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = ufid.Identifier?.Count ?? 0, Detail = ufid.Owner ?? "",
                                               Value = Printable(ufid.Identifier?.Data) });
                        break;
                    case TagLib.Id3v2.MusicCdIdentifierFrame mcdi:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = mcdi.Data?.Count ?? 0 });
                        break;
                    case TagLib.Id3v2.UnknownFrame unk:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = unk.Data?.Count ?? 0 });
                        break;
                    default:
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = size });
                        break;
                }
            }
        }

        /// <summary>The bytes as text when every one is printable ASCII, otherwise null — an identifier is shown, a blob is not guessed at.</summary>
        static string? Printable(byte[]? data)
        {
            if (data == null || data.Length == 0 || data.Length > 256) return null;
            foreach (byte b in data) if (b < 0x20 || b > 0x7E) return null;
            return Encoding.ASCII.GetString(data);
        }

        static void ReadId3v1(Report r, TagLib.Id3v1.Tag tag)
        {
            const string block = "ID3v1";
            r.Blocks.Add(block);
            void Add(string id, string? v)
            {
                if (string.IsNullOrEmpty(v)) return;
                Text(r, block, id, "", "none declared", Encoding.GetEncoding(28591).GetByteCount(v), v);
            }
            Add("title", tag.Title);
            Add("artist", tag.FirstPerformer);
            Add("album", tag.Album);
            if (tag.Year != 0) Add("year", tag.Year.ToString(Inv));
            Add("comment", tag.Comment);
            if (tag.Track != 0) Add("track", tag.Track.ToString(Inv));
            Add("genre", tag.FirstGenre);
        }

        static bool IsLyricsName(string name)
        {
            string n = name.ToLowerInvariant();
            return n == "lyrics" || n == "unsyncedlyrics" || n == "unsynced lyrics" || n == "wm/lyrics" || n == "©lyr";
        }

        static void ReadXiph(Report r, TagLib.Ogg.XiphComment tag)
        {
            const string block = "Vorbis comment";
            r.Blocks.Add(block);
            if (!string.IsNullOrEmpty(tag.VendorId))
                Text(r, block, "(vendor)", "", "UTF-8", Encoding.UTF8.GetByteCount(tag.VendorId), tag.VendorId);
            foreach (string field in tag)
            {
                foreach (string v in tag.GetField(field) ?? new string[0])
                {
                    if (string.Equals(field, "METADATA_BLOCK_PICTURE", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var pic = new TagLib.Flac.Picture(new TagLib.ByteVector(Convert.FromBase64String(v)));
                            Picture(r, block, field, pic, pic.Width, pic.Height);
                            continue;
                        }
                        catch { /* not a picture block after all: listed as the text it is */ }
                    }
                    Text(r, block, field, "", "UTF-8", Encoding.UTF8.GetByteCount(v), v, IsLyricsName(field) ? "lyrics" : "text");
                }
            }
        }

        static void ReadFlacPictures(Report r, TagLib.Flac.Metadata tag)
        {
            var pics = tag.Pictures ?? new TagLib.IPicture[0];
            if (pics.Length == 0) return;
            const string block = "FLAC picture block";
            r.Blocks.Add(block);
            foreach (var p in pics)
            {
                if (p is TagLib.Flac.Picture fp) Picture(r, block, "PICTURE", p, fp.Width, fp.Height);
                else Picture(r, block, "PICTURE", p);
            }
        }

        static void ReadApe(Report r, TagLib.Ape.Tag tag)
        {
            const string block = "APE";
            r.Blocks.Add(block);
            foreach (string key in tag)
            {
                var item = tag.GetItem(key);
                if (item == null) continue;
                if (item.Type == TagLib.Ape.ItemType.Binary)
                {
                    var raw = item.Value?.Data ?? new byte[0];
                    if (key.StartsWith("Cover Art", StringComparison.OrdinalIgnoreCase))
                    {
                        // An APE cover is a file name, a zero byte, then the image.
                        int zero = Array.IndexOf(raw, (byte)0);
                        var image = zero >= 0 ? raw.Skip(zero + 1).ToArray() : raw;
                        ImageSize(image, out int w, out int h);
                        r.Items.Add(new Item { Block = block, Id = key, Kind = "picture", Bytes = image.Length, Width = w, Height = h, Sha256 = DataHash(image),
                                               Detail = zero > 0 ? Encoding.UTF8.GetString(raw, 0, zero) : "" });
                    }
                    else r.Items.Add(new Item { Block = block, Id = key, Kind = "binary", Bytes = raw.Length });
                    continue;
                }
                foreach (string v in item.ToStringArray() ?? new string[0])
                    Text(r, block, key, item.Type == TagLib.Ape.ItemType.Locator ? "locator" : "", "UTF-8", Encoding.UTF8.GetByteCount(v), v, IsLyricsName(key) ? "lyrics" : "text");
            }
        }

        static void ReadApple(Report r, TagLib.Mpeg4.AppleTag tag)
        {
            const string block = "MP4";
            r.Blocks.Add(block);
            foreach (TagLib.Mpeg4.Box box in tag)
            {
                string type = box.BoxType.ToString(TagLib.StringType.Latin1);
                string id = type;
                var children = (box.Children ?? Enumerable.Empty<TagLib.Mpeg4.Box>()).ToList();
                if (type == "----")
                {
                    string mean = "", name = "";
                    foreach (var c in children.OfType<TagLib.Mpeg4.AppleAdditionalInfoBox>())
                    {
                        string ct = c.BoxType.ToString(TagLib.StringType.Latin1);
                        if (ct == "mean") mean = c.Text ?? ""; else if (ct == "name") name = c.Text ?? "";
                    }
                    id = "----:" + mean + ":" + name;
                }
                foreach (var data in children.OfType<TagLib.Mpeg4.AppleDataBox>())
                {
                    int flags = (int)(data.Flags & 0xFF);
                    var bytes = data.Data?.Data ?? new byte[0];
                    if (type == "covr")
                    {
                        ImageSize(bytes, out int w, out int h);
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "picture", Bytes = bytes.Length, Width = w, Height = h, Sha256 = DataHash(bytes),
                                               Mime = flags == 13 ? "image/jpeg" : flags == 14 ? "image/png" : flags == 27 ? "image/bmp" : null });
                    }
                    else if (flags == 1)   // the data box says its payload is UTF-8 text
                        Text(r, block, id, "", "UTF-8", bytes.Length, data.Text, IsLyricsName(type) ? "lyrics" : "text");
                    else
                        r.Items.Add(new Item { Block = block, Id = id, Kind = "binary", Bytes = bytes.Length,
                                               Value = Mp4Number(type, bytes) ?? (bytes.Length > 0 && bytes.Length <= 16 ? "0x" + string.Concat(bytes.Select(b => b.ToString("x2", Inv))) : null) });
                }
            }
        }

        static readonly HashSet<string> Mp4Integers = new HashSet<string>(StringComparer.Ordinal)
            { "tmpo", "cpil", "pgap", "pcst", "shwm", "©mvi", "©mvc", "stik", "rtng", "tvsn", "tves" };

        /// The number an MP4 atom holds, as text: "3/12" for a track or disc number with its total, "3" without one, and the
        /// plain integer for the atoms that hold one. Null for any other atom and for a payload of the wrong length; the caller
        /// then shows the bytes.
        internal static string? Mp4Number(string type, byte[] d)
        {
            if (type == "trkn" || type == "disk")
            {
                if (d.Length < 6) return null;
                int n = (d[2] << 8) | d[3], of = (d[4] << 8) | d[5];
                return of > 0 ? n.ToString(Inv) + "/" + of.ToString(Inv) : n.ToString(Inv);
            }
            if (!Mp4Integers.Contains(type) || d.Length < 1 || d.Length > 8) return null;
            long v = 0;
            foreach (byte b in d) v = (v << 8) | b;
            return v.ToString(Inv);
        }

        static void ReadAsf(Report r, TagLib.Asf.Tag tag)
        {
            const string block = "ASF";
            r.Blocks.Add(block);
            void Basic(string id, string? v) { if (!string.IsNullOrEmpty(v)) Text(r, block, id, "content description", "UTF-16", Encoding.Unicode.GetByteCount(v), v); }
            Basic("Title", tag.Title);
            Basic("Author", string.Join("; ", tag.Performers ?? new string[0]));
            Basic("Copyright", tag.Copyright);
            Basic("Description", tag.Description);   // the content description's own field; the tag library's Comment is a different attribute (WM/Text), listed below
            foreach (TagLib.Asf.ContentDescriptor d in tag)
            {
                if (string.Equals(d.Name, "WM/Picture", StringComparison.OrdinalIgnoreCase)) continue;   // decoded below, from every place ASF keeps one
                string kind = d.Type.ToString();
                if (kind == "Unicode")
                {
                    string v = d.ToString();
                    Text(r, block, d.Name, "", "UTF-16", Encoding.Unicode.GetByteCount(v ?? ""), v, IsLyricsName(d.Name) ? "lyrics" : "text");
                }
                else if (kind == "Bytes")
                    r.Items.Add(new Item { Block = block, Id = d.Name, Kind = "binary", Bytes = d.ToByteVector()?.Count ?? 0 });
                else
                {
                    string v = kind == "Bool" ? d.ToBool().ToString() : kind == "DWord" ? d.ToDWord().ToString(Inv) : kind == "QWord" ? d.ToQWord().ToString(Inv)
                             : kind == "Word" ? d.ToWord().ToString(Inv) : d.ToString();
                    r.Items.Add(new Item { Block = block, Id = d.Name, Kind = "binary", Detail = kind, Value = v,
                                           Bytes = kind == "Bool" || kind == "DWord" ? 4 : kind == "QWord" ? 8 : kind == "Word" ? 2 : kind == "Guid" ? 16 : 0 });
                }
            }
            foreach (var p in tag.Pictures ?? new TagLib.IPicture[0]) Picture(r, block, "WM/Picture", p);
        }

        /// <summary>A WAV's INFO list, read by the ids the file holds. The tag library offers a RIFF INFO tag only through its common
        /// fields, and those returned no artist and no album for files that plainly hold IART and IPRD (measured 2026-12-14 on a
        /// file written here, and on a real library's WAV files, restfulbee). So this walks the RIFF chunks and reports every id in
        /// the LIST/INFO chunk, as every other container is read: each id as written, mapped afterwards by its spelling.
        /// Fails closed - no items - on anything it does not understand, since a tag reader must never throw on a shaped file.</summary>
        static void ReadRiffInfo(Report r, string path)
        {
            const string block = "RiffInfo";
            r.Blocks.Add(block);
            const int MaxList = 1 << 20;       // a tag list, not a payload: a megabyte is already generous
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[12];
            if (fs.Read(head, 0, 12) != 12) return;
            if (Encoding.ASCII.GetString(head, 0, 4) != "RIFF" || Encoding.ASCII.GetString(head, 8, 4) != "WAVE") return;
            var ch = new byte[8];
            for (int guard = 0; guard < 256 && fs.Position + 8 <= fs.Length; guard++)
            {
                long began = fs.Position;                            // before the header: a chunk of no payload still moves us on by 8
                if (fs.Read(ch, 0, 8) != 8) return;
                string id = Encoding.ASCII.GetString(ch, 0, 4);
                long size = (uint)(ch[4] | (ch[5] << 8) | (ch[6] << 16) | (ch[7] << 24));
                long next = fs.Position + size + (size & 1);          // chunks are padded to an even length
                if (id == "LIST" && size >= 4 && size <= MaxList)
                {
                    var list = new byte[size];
                    if (fs.Read(list, 0, (int)size) != size) return;
                    if (Encoding.ASCII.GetString(list, 0, 4) == "INFO") ReadInfoList(r, block, list);
                }
                if (next <= began && id != "LIST") return;            // nonsense that would not move us on: stop rather than loop
                if (next > fs.Length) return;
                fs.Position = next;
            }
        }

        /// <summary>The sub-chunks of a LIST/INFO: a four-letter id, a length, the text. Text in a WAV is nominally Latin-1 and is
        /// often UTF-8, so UTF-8 is tried first and Latin-1 is the fallback; a terminating NUL is part of what the file holds and
        /// stays in the item (the fact's value is where it is trimmed).</summary>
        static void ReadInfoList(Report r, string block, byte[] list)
        {
            for (int at = 4; at + 8 <= list.Length; )
            {
                string id = Encoding.ASCII.GetString(list, at, 4);
                long size = (uint)(list[at + 4] | (list[at + 5] << 8) | (list[at + 6] << 16) | (list[at + 7] << 24));
                at += 8;
                if (size < 0 || at + size > list.Length) return;
                var bytes = new byte[size];
                Array.Copy(list, at, bytes, 0, (int)size);
                string? value; string enc;
                try { value = new UTF8Encoding(false, true).GetString(bytes); enc = "UTF-8"; }
                catch (DecoderFallbackException) { value = Encoding.GetEncoding(28591).GetString(bytes); enc = "Latin-1"; }
                Text(r, block, id, "", enc, size, value);
                at += (int)(size + (size & 1));
            }
        }

        static void ReadCommon(Report r, TagLib.Tag tag, string block)
        {
            r.Blocks.Add(block);
            void Add(string id, string? v) { if (!string.IsNullOrEmpty(v)) Text(r, block, id, "common fields only", null, Encoding.UTF8.GetByteCount(v), v); }
            Add("title", tag.Title);
            Add("artist", tag.FirstPerformer);
            Add("album", tag.Album);
            if (tag.Year != 0) Add("year", tag.Year.ToString(Inv));
            if (tag.Track != 0) Add("track", tag.Track.ToString(Inv));
            Add("genre", tag.FirstGenre);
            Add("comment", tag.Comment);
        }

        // ---------------------------------------------------------------- headers read directly

        /// <summary>Width and height from a PNG, JPEG, GIF or BMP header. False, and zeros, when the bytes do not say.</summary>
        internal static bool ImageSize(byte[] d, out int width, out int height)
        {
            width = 0; height = 0;
            if (d == null) return false;
            if (d.Length >= 24 && d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G' && d[12] == 'I' && d[13] == 'H' && d[14] == 'D' && d[15] == 'R')
            {
                width = (d[16] << 24) | (d[17] << 16) | (d[18] << 8) | d[19];
                height = (d[20] << 24) | (d[21] << 16) | (d[22] << 8) | d[23];
                return width > 0 && height > 0;
            }
            if (d.Length >= 10 && d[0] == 'G' && d[1] == 'I' && d[2] == 'F' && d[3] == '8')
            {
                width = d[6] | (d[7] << 8);
                height = d[8] | (d[9] << 8);
                return true;
            }
            if (d.Length >= 26 && d[0] == 'B' && d[1] == 'M')
            {
                width = BitConverter.ToInt32(d, 18);
                height = Math.Abs(BitConverter.ToInt32(d, 22));
                return true;
            }
            if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8)
            {
                int i = 2;
                while (i + 3 < d.Length)
                {
                    if (d[i] != 0xFF) return false;                       // not at a marker: the segment chain is broken
                    int m = d[i + 1];
                    if (m == 0xFF) { i++; continue; }                     // fill byte
                    if (m == 0xD8 || m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { i += 2; continue; }   // markers with no length
                    bool frame = m >= 0xC0 && m <= 0xCF && m != 0xC4 && m != 0xC8 && m != 0xCC;
                    if (frame)
                    {
                        if (i + 8 >= d.Length) return false;
                        height = (d[i + 5] << 8) | d[i + 6];
                        width = (d[i + 7] << 8) | d[i + 8];
                        return true;
                    }
                    i += 2 + ((d[i + 2] << 8) | d[i + 3]);
                }
            }
            return false;
        }

        /// <summary>The MD5 of the decoded audio that a FLAC carries in its first metadata block, as 32 hex characters.
        /// Null when the stream is not a FLAC or ends inside that block. Zeros mean the encoder did not set it.</summary>
        internal static string? ReadFlacMd5(Stream s)
        {
            try
            {
                var head = new byte[10];
                s.Seek(0, SeekOrigin.Begin);
                if (!Fill(s, head, 10)) return null;
                long start = 0;
                if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                {
                    // An ID3v2 block may sit in front of the FLAC marker: ten bytes, its size, and ten more when it has a footer.
                    start = 10 + (((long)(head[6] & 0x7F) << 21) | ((long)(head[7] & 0x7F) << 14) | ((long)(head[8] & 0x7F) << 7) | (long)(head[9] & 0x7F))
                          + ((head[5] & 0x10) != 0 ? 10 : 0);
                }
                s.Seek(start, SeekOrigin.Begin);
                var block = new byte[8 + 34];
                if (!Fill(s, block, block.Length)) return null;
                if (block[0] != 'f' || block[1] != 'L' || block[2] != 'a' || block[3] != 'C') return null;
                if ((block[4] & 0x7F) != 0) return null;                                  // the first block is always the stream description
                if (((block[5] << 16) | (block[6] << 8) | block[7]) < 34) return null;
                var sb = new StringBuilder(32);
                for (int i = 8 + 18; i < 8 + 34; i++) sb.Append(block[i].ToString("x2", Inv));
                return sb.ToString();
            }
            catch { return null; }
        }

        static bool Fill(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) return false;
                total += n;
            }
            return true;
        }

        /// <summary>A fingerprint file's lines as MD5 → name. A line is a name, a colon and 32 hex characters; the MD5 follows
        /// the LAST colon, since a name may hold one. Comment lines (; or #), blank lines and anything else give nothing.</summary>
        internal static Dictionary<string, string> ParseFfp(string text)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in (text ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                int colon = line.LastIndexOf(':');
                if (colon <= 0) continue;
                string md5 = line.Substring(colon + 1).Trim();
                if (md5.Length != 32 || !md5.All(Uri.IsHexDigit)) continue;
                string name = line.Substring(0, colon).Trim();
                if (name.Length > 0 && !map.ContainsKey(md5)) map[md5] = name;
            }
            return map;
        }

        static void ReadFingerprintFiles(Report r, string path)
        {
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (dir == null) return;
                foreach (string ffp in Directory.GetFiles(dir, "*.ffp").Where(p => string.Equals(Path.GetExtension(p), ".ffp", StringComparison.OrdinalIgnoreCase))
                                                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    var fact = new FfpFact { File = Path.GetFileName(ffp) };
                    try
                    {
                        if (new FileInfo(ffp).Length <= 4 * 1024 * 1024 && r.FlacMd5 != UnsetMd5
                            && ParseFfp(File.ReadAllText(ffp)).TryGetValue(r.FlacMd5!, out var name))
                        {
                            fact.Listed = true;
                            fact.ListedAs = name;
                        }
                    }
                    catch { /* an unreadable fingerprint file lists nothing */ }
                    r.Ffp.Add(fact);
                }
            }
            catch { }
        }

        // ---------------------------------------------------------------- JSON

        /// <summary>--inspect --json: the whole report as one JSON document, for a page to render (Glass Onion's drill-down, operator
        /// 2026-12-11: "we need to show all of the tags in the file, even if musicbee does not have them"). Every value whole, never cut;
        /// a frame holding several strings has each in <c>values</c>; a picture has the size read from its data and the size its block
        /// declares (null when the format has no such field). Lists keep the order found, so a name given twice appears twice.
        /// The shape is declared by <c>kind</c> and <c>formatVersion</c>; a reader parses it defensively (not yet a contract).</summary>
        internal static string ToJson(Report r)
        {
            using var ms = new MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Indented = true }))
            {
                void Pairs(string name, List<KeyValuePair<string, string>> list)
                {
                    w.WriteStartArray(name);
                    foreach (var kv in list) { w.WriteStartObject(); w.WriteString("name", kv.Key); w.WriteString("value", kv.Value); w.WriteEndObject(); }
                    w.WriteEndArray();
                }
                void Str(string name, string? v) { if (v == null) w.WriteNull(name); else w.WriteString(name, v); }
                w.WriteStartObject();
                w.WriteString("kind", "truedat-inspect");
                w.WriteNumber("formatVersion", 1);
                w.WriteString("truedat", VersionInfo.Display);
                w.WriteString("path", r.Path);
                w.WriteNumber("size", r.Size);
                w.WriteString("modifiedUtc", r.ModifiedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                Str("readError", r.ReadError);
                Pairs("audio", r.Audio);
                w.WriteStartArray("blocks");
                foreach (var b in r.Blocks) w.WriteStringValue(b);
                w.WriteEndArray();
                w.WriteStartArray("items");
                foreach (var it in r.Items)
                {
                    w.WriteStartObject();
                    w.WriteString("block", it.Block);
                    w.WriteString("id", it.Id);
                    w.WriteString("detail", it.Detail);
                    w.WriteString("kind", it.Kind);
                    Str("encoding", it.Encoding);
                    w.WriteNumber("bytes", it.Bytes);
                    w.WriteBoolean("nonAscii", it.NonAscii);
                    Str("value", it.Value);
                    if (it.Values == null) w.WriteNull("values");
                    else { w.WriteStartArray("values"); foreach (var v in it.Values) w.WriteStringValue(v); w.WriteEndArray(); }
                    if (it.Kind == "picture")
                    {
                        Str("mime", it.Mime);
                        Str("pictureType", it.PictureType);
                        w.WriteNumber("width", it.Width);
                        w.WriteNumber("height", it.Height);
                        if (it.DeclaredWidth < 0) w.WriteNull("declaredWidth"); else w.WriteNumber("declaredWidth", it.DeclaredWidth);
                        if (it.DeclaredHeight < 0) w.WriteNull("declaredHeight"); else w.WriteNumber("declaredHeight", it.DeclaredHeight);
                        Str("sha256", it.Sha256);
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                Str("flacMd5", r.FlacMd5);
                w.WriteStartArray("fingerprintFiles");
                foreach (var f in r.Ffp) { w.WriteStartObject(); w.WriteString("file", f.File); w.WriteBoolean("listed", f.Listed); Str("listedAs", f.ListedAs); w.WriteEndObject(); }
                w.WriteEndArray();
                if (r.Smfm == null) w.WriteNull("smfm");
                else
                {
                    var m = r.Smfm;
                    w.WriteStartObject("smfm");
                    w.WriteBoolean("readFailed", m.ReadFailed);
                    Str("carrier", m.ReadFailed ? null : m.Carrier);
                    w.WriteNumber("bytes", m.Bytes);
                    w.WriteStartArray("blocks");
                    foreach (var b in m.Blocks) { w.WriteStartObject(); w.WriteString("tag", b.Key); w.WriteNumber("bytes", b.Value); w.WriteEndObject(); }
                    w.WriteEndArray();
                    if (m.Bpm == null) w.WriteNull("gbpm"); else w.WriteNumber("gbpm", Math.Round((double)m.Bpm.Value, 1));
                    if (m.Scores == null) w.WriteNull("stmo");
                    else { w.WriteStartArray("stmo"); foreach (var v in m.Scores) w.WriteNumberValue(v); w.WriteEndArray(); }
                    w.WriteEndObject();
                }
                Pairs("identity", r.Identity);
                w.WriteStartObject("catalog");
                Str("path", r.CatalogPath);
                w.WriteBoolean("inCatalog", r.InCatalog);
                Pairs("fields", r.Catalog);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        // ---------------------------------------------------------------- printing

        internal static List<string> Render(Report r, bool full)
        {
            var o = new List<string>();
            o.Add("=== truedat file report ===");
            o.Add("File        " + r.Path);
            o.Add("            " + r.Size.ToString("N0", Inv) + " bytes, modified " + r.ModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss", Inv) + " UTC");
            bool first = true;
            foreach (var kv in r.Audio)
            {
                o.Add((first ? "Audio       " : "            ") + kv.Key.PadRight(16) + kv.Value);
                first = false;
            }
            o.Add("Tag blocks  " + (r.Blocks.Count == 0 ? "none on disk" : string.Join(", ", r.Blocks)));
            if (r.ReadError != null) o.Add("Read error  " + r.ReadError);

            foreach (string block in r.Blocks)
            {
                var items = r.Items.Where(i => i.Block == block).ToList();
                o.Add("");
                o.Add("--- " + block + " (" + items.Count.ToString(Inv) + (items.Count == 1 ? " item" : " items") + ") ---");
                foreach (var it in items) o.Add(Row(it, full));
            }

            if (r.FlacMd5 != null)
            {
                o.Add("");
                o.Add("--- FLAC header ---");
                o.Add("  audio MD5           " + (r.FlacMd5 == UnsetMd5 ? "not set (the header holds zeros)" : r.FlacMd5));
                if (r.Ffp.Count == 0) o.Add("  fingerprint file    none in this folder");
                foreach (var f in r.Ffp)
                    o.Add("  " + f.File + "  " + (f.Listed ? "lists this audio as \"" + f.ListedAs + "\"" : "does not list this audio"));
            }

            if (r.Smfm != null)
            {
                var m = r.Smfm;
                o.Add("");
                o.Add("--- SMFM (Sony 12-TONE) ---");
                if (m.ReadFailed) o.Add("  the file could not be read for it");
                else
                {
                    o.Add("  carrier             " + m.Carrier);
                    o.Add("  payload             " + m.Bytes.ToString("N0", Inv) + " bytes");
                    o.Add("  blocks              " + string.Join(", ", m.Blocks.Select(b => (b.Key.Length == 0 ? "(not a block)" : b.Key) + " " + b.Value.ToString("N0", Inv) + " B")));
                    o.Add("  GBPM                " + (m.Bpm == null ? "not decoded" : Math.Round((double)m.Bpm.Value, 1).ToString("0.0", Inv) + " bpm"));
                    o.Add("  STMO                " + (m.Scores == null ? "not decoded" : "decoded, slot scores " + string.Join(" ", m.Scores.Select(v => v.ToString(Inv)))));
                }
            }

            if (r.Identity.Count > 0)
            {
                o.Add("");
                o.Add("--- What a scan records as this file's identity ---");
                foreach (var kv in r.Identity) o.Add(("  " + kv.Key.PadRight(22) + kv.Value).TrimEnd());
            }

            if (r.CatalogPath != null)
            {
                o.Add("");
                o.Add("--- What the catalog holds for this file ---");
                o.Add("  catalog               " + r.CatalogPath);
                if (!r.InCatalog) o.Add("  this file is not in it");
                foreach (var kv in r.Catalog)
                    o.Add(("  " + kv.Key.PadRight(22) + " " + (full || kv.Value.Length <= ValueCut ? kv.Value
                           : kv.Value.Substring(0, ValueCut) + " \u2026 (" + kv.Value.Length.ToString(Inv) + " characters)")).TrimEnd());
            }
            return o;
        }

        static string Row(Item it, bool full)
        {
            string name = it.Detail.Length == 0 ? it.Id : it.Id + "  " + it.Detail;
            string enc = it.Encoding == null ? "-" : it.NonAscii ? it.Encoding + ", non-ASCII" : it.Encoding;
            string value;
            if (it.Kind == "picture")
            {
                value = "picture: " + string.Join(", ", new[] { it.PictureType, it.Mime }.Where(s => !string.IsNullOrEmpty(s)));
                value += it.Width > 0 ? ", " + it.Width.ToString(Inv) + " x " + it.Height.ToString(Inv) : ", size not in the image data";
                if (it.DeclaredWidth >= 0) value += " (the block declares " + it.DeclaredWidth.ToString(Inv) + " x " + it.DeclaredHeight.ToString(Inv) + ")";
            }
            else if (it.Value == null) value = "(bytes)";
            else
            {
                string v = it.Value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", " ⏎ ");
                value = (it.Kind == "lyrics" ? "lyrics: " : "")
                      + (full || it.Value.Length <= ValueCut ? v : v.Substring(0, Math.Min(v.Length, ValueCut)) + " … (" + it.Value.Length.ToString(Inv) + " characters)");
            }
            return "  " + name.PadRight(30) + " " + enc.PadRight(20) + " " + (it.Bytes.ToString("N0", Inv) + " B").PadLeft(12) + "  " + value;
        }
    }
}
