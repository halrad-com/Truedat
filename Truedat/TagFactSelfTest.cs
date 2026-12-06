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
                Item("ID3v2.3", "TXXX", "Acoustid Id", "not-a-fingerprint"), Item("ID3v2.3", "TIT2", "", "Acoustid Fingerprint"),
                Item("ID3v2.3", "TXXX", "Acoustid Fingerprint", ""), Item("Vorbis comment", "TITLE", "", "x"),
            }));
            assert(none == "", $"tag-fact: other items, and an empty value, are not the fact ({none})");
        }

        static void RealFiles(Action<bool, string> assert, string root)
        {
            string mp3 = Path.Combine(root, "tagged.mp3"), plain = Path.Combine(root, "plain.mp3"), flac = Path.Combine(root, "tagged.flac");
            File.WriteAllBytes(mp3, FileInspectSelfTest.StubMp3()); File.WriteAllBytes(plain, FileInspectSelfTest.StubMp3());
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
            assert(a.StartsWith("acoustid_fingerprint=AQADtagged <ID3v2.") && a.EndsWith(" TXXX:Acoustid Fingerprint>"), $"tag-fact: an MP3's tagged fingerprint is read from the file ({a})");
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
                computed = db.ExecScalar("SELECT group_concat(txt, ',') FROM value WHERE field = 'chromaprint.fingerprint';") + "|" + db.ExecScalar("SELECT count(*) FROM value WHERE txt LIKE 'AQtag%';");
            assert(computed == "AQcomputedA|0", $"tag-fact: the tagged fingerprint and the computed one are held in different places ({computed})");

            Scan(store, music, a, Entry('a', null), "import");
            assert(Rows(store) == rows, $"tag-fact: an arrival whose tags were not read changes nothing ({Rows(store)})");

            Scan(store, music, a, Entry('a', Facts("AQretagged")));
            string re = Rows(store);
            assert(re == "a.flac:acoustid_fingerprint#0=AQretagged", $"tag-fact: a copy read again holds what its tags say now, the earlier set gone ({re})");

            Scan(store, music, a, Entry('a', Facts()));
            assert(Rows(store) == "", $"tag-fact: a copy read again that declares none loses its rows ({Rows(store)})");

            int wrote = TagFactStore.WriteByPath(store, new Dictionary<string, List<TagFacts.Fact>>(PathComparer.Instance)
            {
                [a] = Facts(), [b] = Facts("AQbackfilled"), [Path.Combine(music, "not-stored.flac")] = Facts("AQnowhere"),
            });
            string after = Rows(store);
            assert(wrote == 1 && after == "b.flac:acoustid_fingerprint#0=AQbackfilled", $"tag-fact: a backfill writes only the copies whose set differs, and only copies the store holds ({wrote} changed; {after})");
            assert(TagFactStore.WriteByPath(store, new Dictionary<string, List<TagFacts.Fact>>(PathComparer.Instance) { [b] = Facts("AQbackfilled") }) == 0, "tag-fact: the same set again writes nothing");

            var publishError = StoreScan.Publish(store, catalog, out _);
            string text = File.Exists(catalog) ? File.ReadAllText(catalog) : "";
            assert(publishError == null && text.Contains("b.flac") && !text.Contains("AQbackfilled") && !text.Contains("acoustid"), "tag-fact: what the tags declare is not in the catalog");
        }
    }
}
