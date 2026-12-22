using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Truedat
{
    /// <summary>The catalog read one entry at a time (<see cref="Program.StreamCatalog"/>, 2026-12-06) reads exactly what the
    /// whole-document read did, at any buffer size, and stays all-or-nothing per file: a damaged file or part adds no entry.</summary>
    internal static class StreamCatalogSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "streamcat-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                var tracks = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                for (int i = 0; i < 40; i++)
                    tracks[$@"D:\Music\Ärtist {i}\{i:00} Tráck ✓.flac"] = new TrackEntry
                    {
                        LastModified = new DateTime(2026, 5, 1, 0, 0, i, DateTimeKind.Utc),
                        Features = new TrackFeatures { Artist = "Ärtist " + i, Title = "t\"" + i, Bpm = 100 + i, Danceability = 0.5, Mfcc = new[] { 1.5, -2.25, i } },
                        AudioStreamSha256 = i.ToString("x64"), AudioStreamSha256Source = "flac-frames",
                    };
                var cat = Path.Combine(dir, "mbxmoods.json");
                Program.SaveResultsForStore(cat, tracks);

                // The reference: the whole document, as every loader read it before.
                var whole = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                using (var doc = JsonDocument.Parse(File.ReadAllBytes(cat)))
                    Program.MergeTracksElement(doc.RootElement.GetProperty("tracks"), whole, true);
                // A 16-byte buffer: every entry is cut by a refill and the buffer grows to fit each one.
                var streamed = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                var numbers = new Dictionary<string, string?>();
                bool saw;
                using (var fs = File.OpenRead(cat)) saw = Program.StreamCatalog(fs, (n, t) => Program.MergeOneTrackForTest(n, t, streamed), numbers, 16);
                assert(saw && whole.Count == 40 && streamed.Count == 40 && Saved(dir, "a", whole) == Saved(dir, "b", streamed)
                       && Program.RootCount(numbers, "trackCount") == 40,
                    $"stream-catalog: read one entry at a time through a 16-byte buffer, the catalog gives the same {streamed.Count} entries, byte for byte, as the whole document ({whole.Count}), and its trackCount");

                // The observed masks (which fields the catalog carried) give what a lookup down each path gives: on every written
                // entry, and on an entry with a name given twice (the last counts), nulls, and a nested block that is not an object.
                string? disagree = null;
                using (var doc = JsonDocument.Parse(File.ReadAllBytes(cat)))
                    foreach (var p in doc.RootElement.GetProperty("tracks").EnumerateObject())
                        disagree ??= Truedat.Store.TrackEntryMapper.MasksDisagreeForTest(p.Value, true);
                foreach (var odd in new[] {
                    "{\"bpm\": 120, \"bpm\": null, \"key\": null, \"key\": \"C\", \"fingerprint.v1\": {\"codec\": \"flac\", \"codec\": null}}",
                    "{\"fingerprint.v1\": 7, \"danceability\": 0, \"title\": \"\"}",
                    "{\"fingerprint.v1\": null}", "{}" })
                    using (var doc = JsonDocument.Parse(odd))
                    {
                        disagree ??= Truedat.Store.TrackEntryMapper.MasksDisagreeForTest(doc.RootElement, true);
                        disagree ??= Truedat.Store.TrackEntryMapper.MasksDisagreeForTest(doc.RootElement, false);
                    }
                assert(disagree == null, $"stream-catalog: the observed-field masks read from a name index agree with a lookup down each path, duplicates and nulls included (first difference: {disagree ?? "none"})");

                // What the document read accepted: a BOM, comments, trailing commas.
                var loose = Path.Combine(dir, "loose.json");
                File.WriteAllBytes(loose, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(
                    "{ /* note */ \"version\": 2, \"origin\": {\"a\": [1, 2]}, \"tracks\": { \"D:\\\\x.flac\": {\"lastModified\": \"2026-01-01T00:00:00Z\", \"bpm\": 120,}, }, \"trackCount\": 1, }")).ToArray());
                var l = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance); var ln = new Dictionary<string, string?>();
                using (var fs = File.OpenRead(loose)) Program.StreamCatalog(fs, (n, t) => Program.MergeOneTrackForTest(n, t, l), ln, 16);
                assert(l.Count == 1 && l.ContainsKey(@"D:\x.flac") && Program.RootCount(ln, "trackCount") == 1,
                    $"stream-catalog: a BOM, a comment, a skipped object and trailing commas read as before ({l.Count} entry)");

                // Damage is an error, as it was: cut short, or followed by more content.
                var bytes = File.ReadAllBytes(cat);
                string Throws(byte[] b) { try { using var ms = new MemoryStream(b); Program.StreamCatalog(ms, (n, t) => { }, new Dictionary<string, string?>(), 64); return "read"; } catch (JsonException) { return "refused"; } }
                string cut = Throws(bytes.Take(bytes.Length / 2).ToArray()), trailing = Throws(bytes.Concat(Encoding.UTF8.GetBytes(" {}")).ToArray());
                assert(cut == "refused" && trailing == "refused", $"stream-catalog: a file cut short ({cut}) and content after the catalog ({trailing}) are refused");

                // GO review F1: a root name given twice counts as the last one, as the document read took it. Each case is read both ways:
                // the whole document (TryGetProperty takes the last "tracks") and the stream, and the outcomes must be the same.
                const string Ok = "{\"lastModified\": \"2026-01-01T00:00:00Z\", \"bpm\": 120}", Bad = "{\"lastModified\": \"2026-01-01T00:00:00Z\", \"mfcc\": [\"x\"]}";
                string ByDocument(string json)
                {
                    var w = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        bool any = doc.RootElement.TryGetProperty("tracks", out var t) && t.ValueKind == JsonValueKind.Object;
                        if (any) Program.MergeTracksElement(t, w, true);
                        return (any ? "tracks " : "no tracks ") + string.Join(",", w.Keys.OrderBy(k => k)) + Bpms(w);
                    }
                    catch (Exception ex) { return "threw " + ex.GetType().Name; }
                }
                string ByStream(string json)
                {
                    var w = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    try
                    {
                        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
                        bool any = Program.StreamCatalog(ms, (n, t) => Program.MergeOneTrackForTest(n, t, w), new Dictionary<string, string?>(), 16, onTracksStart: w.Clear);
                        return (any ? "tracks " : "no tracks ") + string.Join(",", w.Keys.OrderBy(k => k)) + Bpms(w);
                    }
                    catch (Exception ex) { return "threw " + ex.GetType().Name; }
                }
                var f1 = new (string Case, string Json)[]
                {
                    ("an empty final tracks", "{\"tracks\": {\"a\": " + Ok + "}, \"tracks\": {}}"),
                    ("a null final tracks", "{\"tracks\": {\"a\": " + Ok + "}, \"tracks\": null}"),
                    ("a string final tracks", "{\"tracks\": {\"a\": " + Ok + "}, \"tracks\": \"x\"}"),
                    ("two tracks objects", "{\"tracks\": {\"a\": " + Ok + "}, \"version\": 1, \"tracks\": {\"b\": " + Ok + "}}"),
                    ("a path given twice", "{\"tracks\": {\"a\": " + Ok + ", \"a\": {\"lastModified\": \"2026-01-01T00:00:00Z\", \"bpm\": 99}}}"),
                    ("an unusable entry in the superseded tracks", "{\"tracks\": {\"a\": " + Bad + ", \"c\": " + Ok + "}, \"tracks\": {\"b\": " + Ok + "}}"),
                    ("an unusable entry in the standing tracks", "{\"tracks\": {\"b\": " + Ok + "}, \"tracks\": {\"a\": " + Bad + "}}"),
                };
                foreach (var (name, json) in f1)
                {
                    string d = ByDocument(json), st = ByStream(json);
                    assert(d == st, $"stream-catalog F1: {name} reads as the document read it (document: {d}; stream: {st})");
                }
                assert(ByDocument(f1[6].Json).StartsWith("threw"), $"stream-catalog F1: (fixture) the unusable entry is one the document read refuses ({ByDocument(f1[6].Json)})");

                // GO review F2: a root count as the document read converted its last occurrence — none for a null or a string, a failure
                // for a number that is not a whole 64-bit value.
                string CountByDocument(string json)
                {
                    using var doc = JsonDocument.Parse(json);
                    try { return doc.RootElement.TryGetProperty("trackCount", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64().ToString() : "none"; }
                    catch (Exception ex) { return "threw " + ex.GetType().Name; }
                }
                string CountByStream(string json)
                {
                    var values = new Dictionary<string, string?>();
                    using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json))) Program.StreamCatalog(ms, (n, t) => { }, values, 16);
                    try { return Program.RootCount(values, "trackCount")?.ToString() ?? "none"; }
                    catch (Exception ex) { return "threw " + ex.GetType().Name; }
                }
                foreach (var count in new[] { "2, \"trackCount\": null", "2, \"trackCount\": \"2\"", "null, \"trackCount\": 4", "2.5", "1e2", "99999999999999999999", "-3", "7" })
                {
                    var json = "{\"trackCount\": " + count + ", \"tracks\": {}}";
                    string d = CountByDocument(json), st = CountByStream(json);
                    assert(d == st, $"stream-catalog F2: trackCount {count} reads as the document read it (document: {d}; stream: {st})");
                }
                {
                    var fp = Path.Combine(dir, "fracparts"); Directory.CreateDirectory(fp);
                    var fpCat = Path.Combine(fp, "mbxmoods.json");
                    File.WriteAllText(fpCat + ".1", "{\"trackCount\": 1, \"totalTrackCount\": 2, \"tracks\": {\"D:\\\\one.flac\": " + Ok + "}}");
                    File.WriteAllText(fpCat + ".2", "{\"trackCount\": 1.5, \"tracks\": {\"D:\\\\two.flac\": " + Ok + "}}");
                    var fl = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                    var quiet2 = Console.Out; Console.SetOut(TextWriter.Null);
                    bool fpRefused = false;
                    try { Program.LoadExistingMoodsForStore(fpCat, fl); } catch (CatalogUnreadableException) { fpRefused = true; } finally { Console.SetOut(quiet2); }
                    assert(fpRefused && fl.Count == 1 && fl.ContainsKey(@"D:\one.flac"), $"stream-catalog F2: a part whose count is not a whole number loads none of its entries and the set is refused ({(fpRefused ? "refused" : "ACCEPTED")}, {string.Join(",", fl.Keys)})");
                }

                // All or nothing per part: part 2 cut short adds none of its entries; part 1 loads whole.
                var parts = Path.Combine(dir, "parts"); Directory.CreateDirectory(parts);
                var p1 = new ConcurrentDictionary<string, TrackEntry>(tracks.Take(20), PathComparer.Instance);
                var p2 = new ConcurrentDictionary<string, TrackEntry>(tracks.Skip(20), PathComparer.Instance);
                Program.SaveResultsForStore(Path.Combine(parts, "one.json"), p1);
                Program.SaveResultsForStore(Path.Combine(parts, "two.json"), p2);
                var partCat = Path.Combine(parts, "mbxmoods.json");
                File.Move(Path.Combine(parts, "one.json"), partCat + ".1");
                var two = File.ReadAllBytes(Path.Combine(parts, "two.json"));
                File.WriteAllBytes(partCat + ".2", two.Take(two.Length * 3 / 4).ToArray());
                var loaded = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                var quiet = Console.Out; Console.SetOut(TextWriter.Null);
                bool refused = false;
                try { Program.LoadExistingMoodsForStore(partCat, loaded); } catch (CatalogUnreadableException) { refused = true; } finally { Console.SetOut(quiet); }
                assert(refused && loaded.Count == 20 && p1.Keys.All(loaded.ContainsKey),
                    $"stream-catalog: a damaged part adds none of its entries and the set is refused ({(refused ? "refused" : "ACCEPTED")}, {loaded.Count} loaded, want 20)");
            }
            catch (Exception ex) { assert(false, "stream-catalog: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static string Bpms(ConcurrentDictionary<string, TrackEntry> w) => " bpm " + string.Join(",", w.OrderBy(k => k.Key).Select(k => k.Value.Features?.Bpm.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        /// <summary>The entries as the catalog writer writes them, without the run's time.</summary>
        static string Saved(string dir, string name, ConcurrentDictionary<string, TrackEntry> t)
        {
            var f = Path.Combine(dir, name + ".json");
            Program.SaveResultsForStore(f, t);
            return Regex.Replace(File.ReadAllText(f), "\"generatedAt\"\\s*:\\s*\"[^\"]*\"", "");
        }
    }
}
