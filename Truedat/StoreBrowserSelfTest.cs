using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Truedat.Store;

namespace Truedat
{
    /// <summary>--browse: the store browser's commands, driven through a reader and a writer against a store built here.</summary>
    internal static class StoreBrowserSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "browse-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet()) Browse(assert, root);
                using (StoreLog.Quiet()) Snapshot(assert, root);
            }
            catch (Exception ex) { assert(false, "browse: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static TagFacts.Fact Fact(string name, string value, string source, bool mapped = true) => new TagFacts.Fact { Name = name, Value = value, Source = source, Mapped = mapped };
        static TagItems.Row Item(string id, string kind, long bytes, string? enc = "UTF-8") => new TagItems.Row { Block = "Vorbis comment", Id = id, Kind = kind, Bytes = bytes, Encoding = enc };

        static TrackEntry Entry(int n, bool rich)
        {
            var e = new TrackEntry
            {
                Features = new TrackFeatures { Artist = "Fixture", Title = "t" + n, Bpm = 120, Mfcc = new[] { 1.5, -2.25 }, AnalyzedLengthSec = 40.0 },
                AudioStreamSha256 = n.ToString("x").PadLeft(64, 'a'), AudioStreamSha256Source = "flac-frames",
                LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                TagFacts = new List<TagFacts.Fact> { Fact("title", "Song " + n, "Vorbis comment TITLE"), Fact("language", n % 2 == 0 ? "eng" : "deu", "Vorbis comment LANGUAGE") },
                TagItems = new List<TagItems.Row> { Item("TITLE", "text", 6), Item("LANGUAGE", "text", 3) },
            };
            if (rich)
            {
                e.TagFacts.Add(Fact("TXXX:LOVE RATING", "L", "ID3v2.3 TXXX:LOVE RATING", mapped: false));
                e.TagFacts.Add(Fact(TagFacts.AcoustidFingerprint, "AQADtagged" + new string('x', 200), "Vorbis comment ACOUSTID_FINGERPRINT"));
                e.TagItems.Add(Item("LYRICS", "lyrics", 1200));
                var title = new TagItems.Row { Block = "ID3v2.3", Id = "TIT2", Kind = "text", Bytes = 11, Encoding = "Latin-1", NonAscii = true };
                var pic = new TagItems.Row { Block = "FLAC picture block", Id = "PICTURE", Kind = "picture", Bytes = 900, Mime = "image/jpeg", PictureType = "FrontCover", Width = 500, Height = 400, Sha256 = new string('c', 64) };
                e.TagItems.Add(title); e.TagItems.Add(pic);
                e.Chromaprint = new Fpcalc.Result { Fingerprint = "AQcomputed", DurationSec = 40, ProducerVersion = Fpcalc.ProducerVersionOf("1.6.2") };
            }
            return e;
        }

        static string Session(string store, params string[] commands)
        {
            var w = new StringWriter();
            int exit = StoreBrowser.Run(store, new StringReader(string.Join("\n", commands) + "\n"), w, prompt: false);
            return "exit " + exit + "\n" + w.ToString().Replace("\r\n", "\n");
        }

        static string Sha(string path) { using (var s = SHA256.Create()) return string.Concat(s.ComputeHash(File.ReadAllBytes(path)).Select(b => b.ToString("x2"))); }

        /// <summary>A command answers from one state of the store (review 2026-12-10 F1): between the lookup of a name's string id and
        /// the read that uses it, another writer removes that tag, reclaims its string and stores a different one under the same id.
        /// The answer must still be about the name asked for.</summary>
        static void Snapshot(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "snap"); Directory.CreateDirectory(music);
            var store = Path.Combine(root, "snaplib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "snaplib"));
            var b = Entry(1, false); b.TagFacts = new List<TagFacts.Fact> { Fact("title", "B", "Vorbis comment TITLE") };
            ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [Path.Combine(music, "b.flac")] = b }, music, "primary", true, "essentia", "snap", "fixture", null, null);
            var a = Entry(2, false); a.TagFacts = new List<TagFacts.Fact> { Fact("zz only a", "A", "zz only a") };   // name and source one string: the highest id
            ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [Path.Combine(music, "a.flac")] = a }, music, "primary", true, "essentia", "snap", "fixture", null, null);
            string? reusedBy = null;
            StoreBrowser.AfterNameResolvedForTest = () =>
            {
                StoreBrowser.AfterNameResolvedForTest = null;
                using var w = SqliteDb.Open(store, false);
                long id = long.Parse(w.ExecScalar("SELECT id FROM tag_str WHERE s = 'zz only a';") ?? "0");
                long locA = long.Parse(w.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%a.flac';") ?? "0");
                long locB = long.Parse(w.ExecScalar("SELECT id FROM track_location WHERE display_path LIKE '%b.flac';") ?? "0");
                w.Exec($"DELETE FROM tag_fact_c WHERE location_id = {locA}; DELETE FROM tag_str WHERE id = {id};");
                w.Exec("INSERT INTO tag_str(s) VALUES ('another tag');");
                long reused = long.Parse(w.ExecScalar("SELECT id FROM tag_str WHERE s = 'another tag';") ?? "0");
                w.Exec($"INSERT INTO tag_fact_c(location_id, name_id, seq, value, source_id, mapped) VALUES ({locB}, {reused}, 0, 'A', {reused}, 0);");
                reusedBy = reused == id ? "reused" : "not reused (" + id + " vs " + reused + ")";
            };
            try
            {
                string s = Session(store, "where zz only a = A");
                assert(reusedBy == "reused", $"browse snapshot: the fixture reused the string id ({reusedBy})");
                assert(s.Contains("a.flac") && !s.Contains("b.flac"), $"browse snapshot: a command answers from one state, so a reused id does not turn the answer into another tag's ({s.Replace("\n", " | ").Trim()})");
            }
            finally { StoreBrowser.AfterNameResolvedForTest = null; }
        }

        static void Browse(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var entries = new Dictionary<string, TrackEntry>(PathComparer.Instance);
            int total = StoreBrowser.Page + 5;
            for (int n = 0; n < total; n++) entries[Path.Combine(music, "plain-" + n.ToString("00") + ".flac")] = Entry(n, false);
            string rich = Path.Combine(music, "rich one.flac");
            entries[rich] = Entry(99, true);
            ImportCommand.ExecuteEntries(store, entries, music, "primary", true, "essentia", "browse-selftest", "fixture", null, null);
            DurationStore.WriteLibrary(store, new[] { new KeyValuePair<string, int>(rich, 39000) });
            string before = Sha(store);

            string s = Session(store, "summary");
            assert(s.StartsWith("exit 0") && s.Contains((total + 1).ToString()) && s.Contains("lyrics") && s.Contains("1 picture") && s.Contains("900") && s.Contains("decoded " + (total + 1)) && s.Contains("library 1"),
                $"browse: summary counts the files, their lengths by source, and what the tag inventory shows ({s})");

            s = Session(store, "find rich", "open 1", "show");
            assert(s.Contains("1  ") && s.Contains("rich one.flac") && s.Contains(rich) && s.Contains("0:39.000") && s.Contains("0:40.000") && s.Contains("FLAC picture block"),
                $"browse: find lists the files that match, open takes one by its number, and show gives its lengths and tag blocks ({s})");

            s = Session(store, "open rich one", "tags", "items", "pictures", "lengths", "fingerprint");
            assert(s.Contains("title") && s.Contains("Song 99") && s.Contains("TXXX:LOVE RATING *") && s.Contains("Vorbis comment LANGUAGE"), $"browse: tags lists what the file declares, with where each was read and a mark on an item's own name ({s})");
            assert(s.Contains("LYRICS") && s.Contains("lyrics") && s.Contains("Latin-1") && s.Contains("1,200"), $"browse: items lists the inventory with kind, encoding and size ({s})");
            assert(s.Contains("FrontCover") && s.Contains("500x400") && s.Contains("image/jpeg") && s.Contains("cccccccccccc"), $"browse: pictures lists each picture's type, size and hash ({s})");
            assert(s.Contains("library") && s.Contains("39000") && s.Contains("decoded") && s.Contains("40000"), $"browse: lengths lists each source with its milliseconds ({s})");
            assert(s.Contains("AQcomputed") && s.Contains("1.6.2;len120") && s.Contains("AQADtagged") && s.Contains("210 characters"), $"browse: fingerprint shows the computed one and the one in the file's tags, each apart ({s})");

            s = Session(store, "names", "values language", "where language = deu", "open 1", "show");
            int deu = Enumerable.Range(0, total).Count(n => n % 2 == 1) + 1;
            assert(s.Contains("language") && s.Contains("TXXX:LOVE RATING *") && s.Contains("deu") && s.Contains("eng") && s.Contains(deu + " file(s)") && s.Contains("plain-01.flac"),
                $"browse: names lists the fact names with how many files carry each, values lists a name's values, and where lists the files ({s})");

            s = Session(store, "find plain", "more", "more");
            assert(s.Contains("plain-00.flac") && s.Contains((total - StoreBrowser.Page) + " more") && s.Contains("plain-" + (total - 1).ToString("00") + ".flac") && s.Contains("Nothing more"),
                $"browse: a long list is shown a page at a time, and more shows the next ({s})");

            s = Session(store, "tags", "frobnicate", "open no-such-file", "open plain");
            assert(s.Contains("No file is open") && s.Contains("frobnicate") && s.Contains("help") && s.Contains("No file matches") && s.Contains("file(s) match"),
                $"browse: a file command with no file open, a word that is not a command, and an open that matches none or several each say so ({s})");

            s = Session(store, "help", "exit", "summary");
            assert(s.Contains("find") && s.Contains("open") && s.Contains("names") && s.Contains("exit") && !s.Contains("decoded"), $"browse: help lists the commands, and exit ends the session ({s})");

            assert(Sha(store) == before, "browse: browsing changes nothing in the store");

            // GO review F3: a raw name that differs from a declared one only by case is still found. One copy carries the declared
            // musicbrainz_recordingid, another only an unmapped MUSICBRAINZ_RECORDINGID (Picard's map has no such Vorbis field).
            {
                var caseStore = Path.Combine(root, "case", "truedat.db"); Directory.CreateDirectory(Path.GetDirectoryName(caseStore)!);
                string declared = Path.Combine(music, "declared.flac"), raw = Path.Combine(music, "raw.flac");
                var ce = new Dictionary<string, TrackEntry>(PathComparer.Instance) { [declared] = Entry(201, false), [raw] = Entry(202, false) };
                ce[declared].TagFacts!.Add(Fact("musicbrainz_recordingid", "rec-declared", "ID3v2.4 UFID:http://musicbrainz.org"));
                ce[raw].TagFacts!.Add(Fact("MUSICBRAINZ_RECORDINGID", "rec-raw", "Vorbis comment MUSICBRAINZ_RECORDINGID", mapped: false));
                ImportCommand.ExecuteEntries(caseStore, ce, music, "primary", true, "essentia", "browse-selftest", "fixture", null, null);
                string names = Session(caseStore, "names recording");
                assert(names.Contains("musicbrainz_recordingid") && names.Contains("MUSICBRAINZ_RECORDINGID *"), $"browse F3: names lists both spellings, the raw one marked ({names})");
                foreach (var typed in new[] { "MUSICBRAINZ_RECORDINGID", "musicbrainz_recordingid" })
                {
                    string vals = Session(caseStore, "values " + typed), where = Session(caseStore, "where " + typed);
                    string whereRaw = Session(caseStore, "where " + typed + " = rec-raw"), whereDecl = Session(caseStore, "where " + typed + " = rec-declared");
                    assert(vals.Contains("rec-raw") && vals.Contains("rec-declared"), $"browse F3: values {typed} shows the raw and the declared facts ({vals})");
                    assert(where.Contains("raw.flac") && where.Contains("declared.flac"), $"browse F3: where {typed} lists both files ({where})");
                    assert(whereRaw.Contains("raw.flac") && !whereRaw.Contains("declared.flac") && whereDecl.Contains("declared.flac") && !whereDecl.Contains("raw.flac"),
                        $"browse F3: where {typed} = <value> finds the one file with that value ({whereRaw} / {whereDecl})");
                }
                string none = Session(caseStore, "values nosuchname", "where nosuchname");
                assert(none.Contains("No file carries \"nosuchname\""), $"browse F3: a name nothing carries says so ({none})");
            }

            using (var db = SqliteDb.Open(store, create: false)) db.Exec($"DELETE FROM schema_version WHERE version = {StoreSchema.CurrentVersion};");
            s = Session(store, "summary");
            string version;
            using (var db = SqliteDb.OpenReadOnly(store)) version = db.ExecScalar("SELECT max(version) FROM schema_version;") ?? "";
            assert(s.StartsWith("exit 1") && s.Contains($"schema {StoreSchema.CurrentVersion - 1}") && version == (StoreSchema.CurrentVersion - 1).ToString(), $"browse: an older store is not browsed and is not updated ({s}; schema {version})");
            assert(Session(Path.Combine(root, "none.db"), "summary").StartsWith("exit 1"), "browse: a store that does not exist is an error, and none is created");
            assert(!File.Exists(Path.Combine(root, "none.db")), "browse: no store is created by browsing");
        }
    }
}
