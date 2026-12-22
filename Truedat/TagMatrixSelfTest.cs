using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Truedat.Store;

namespace Truedat
{
    /// <summary>--tag-matrix: one row per present copy, one column per tag name in the library, most common first. A cell is how
    /// many values the file has under that name; 0 when its tags were read and it has none; blank when its tags were not read by
    /// a build that keeps them (not known).</summary>
    internal static class TagMatrixSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "tagmatrix-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet()) Matrix(assert, root);
            }
            catch (Exception ex) { assert(false, "tag-matrix: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static TagFacts.Fact F(string name, string value, bool mapped = true) => new TagFacts.Fact { Name = name, Value = value, Source = "fixture", Mapped = mapped };

        static TrackEntry Entry(char sha, List<TagFacts.Fact>? facts) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "t", Bpm = 120, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagFacts = facts, TagItems = facts == null ? null : new List<TagItems.Row>(), TagFound = facts == null ? null : new List<TagMining.Found>(),
        };

        static void Matrix(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac"), c = Path.Combine(music, "c.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));
            var entries = new Dictionary<string, TrackEntry>(PathComparer.Instance)
            {
                [a] = Entry('a', new List<TagFacts.Fact> { F("title", "A"), F("artist", "X"), F("artist", "Y"), F("DISCOGS_RELEASE_ID", "9", mapped: false) }),
                [b] = Entry('b', new List<TagFacts.Fact>()),
                [c] = Entry('c', null),
            };
            ImportCommand.ExecuteEntries(store, entries, music, "primary", true, "essentia", "tagmatrix-selftest", "fixture", null, null);

            string view;
            using (var db = SqliteDb.Open(store, create: false))
                view = db.ExecScalar("SELECT group_concat(x, ',') FROM (SELECT substr(l.display_path, -6) || ':' || p.name || '=' || p.value_count || '/' || p.mapped AS x " +
                    "FROM tag_presence p JOIN track_location l ON l.id = p.location_id ORDER BY l.display_path, p.name);") ?? "";
            assert(view == "a.flac:DISCOGS_RELEASE_ID=1/0,a.flac:artist=2/1,a.flac:title=1/1",
                $"tag-matrix: the view tag_presence has a row per file and tag it has, with the count of values; no row for a tag not there ({view})");

            string csv = Path.Combine(root, "matrix.csv");
            var log = new StringWriter();
            int rc = TagMatrixCommand.Run(store, csv, log);
            assert(rc == 0, $"tag-matrix: exits 0 ({rc}: {log})");
            var bytes = File.ReadAllBytes(csv);
            assert(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "tag-matrix: UTF-8 with a byte order mark, so a spreadsheet reads it as UTF-8");
            var lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split(new[] { "\r\n" }, StringSplitOptions.None);
            assert(lines[0] == "path,audio_sha256,tags_read_utc,DISCOGS_RELEASE_ID,artist,title", $"tag-matrix: the header names every tag in the library, most files first, then by name ({lines[0]})");
            assert(lines[1] == "(files with the tag),,,1,1,1", $"tag-matrix: the second row counts the files that have each tag ({lines[1]})");
            string rowA = lines[2], rowB = lines[3], rowC = lines[4];
            assert(rowA.StartsWith(a + "," + new string('a', 64) + ",") && rowA.EndsWith(",1,2,1"), $"tag-matrix: a cell is how many values the file has for the tag ({rowA})");
            assert(rowB.StartsWith(b + ",") && rowB.EndsWith(",0,0,0") && !rowB.Contains(",,"), $"tag-matrix: a file read with no tags has 0 in every cell ({rowB})");
            assert(rowC == c + "," + new string('c', 64) + ",,,,", $"tag-matrix: a file whose tags were not read has blank cells, not known ({rowC})");
            assert(lines.Length == 6 && lines[5] == "", $"tag-matrix: one row per present file ({lines.Length - 3} rows)");
            assert(log.ToString().Contains("3 files") && log.ToString().Contains("3 tag names") && log.ToString().Contains("1 file"), $"tag-matrix: the line printed says the size and how many files were not read ({log.ToString().Trim()})");

            int missing = TagMatrixCommand.Run(Path.Combine(root, "nope.db"), csv, new StringWriter());
            assert(missing == Failure.RefusedExit, "tag-matrix: no store is refused (exit 2)");
        }
    }
}
