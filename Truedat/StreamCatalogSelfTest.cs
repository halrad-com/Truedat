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
                var numbers = new Dictionary<string, long>();
                bool saw;
                using (var fs = File.OpenRead(cat)) saw = Program.StreamCatalog(fs, (n, t) => Program.MergeOneTrackForTest(n, t, streamed), numbers, 16);
                assert(saw && whole.Count == 40 && streamed.Count == 40 && Saved(dir, "a", whole) == Saved(dir, "b", streamed)
                       && numbers.TryGetValue("trackCount", out var tc) && tc == 40,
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
                var l = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance); var ln = new Dictionary<string, long>();
                using (var fs = File.OpenRead(loose)) Program.StreamCatalog(fs, (n, t) => Program.MergeOneTrackForTest(n, t, l), ln, 16);
                assert(l.Count == 1 && l.ContainsKey(@"D:\x.flac") && ln.TryGetValue("trackCount", out var lc) && lc == 1,
                    $"stream-catalog: a BOM, a comment, a skipped object and trailing commas read as before ({l.Count} entry)");

                // Damage is an error, as it was: cut short, or followed by more content.
                var bytes = File.ReadAllBytes(cat);
                string Throws(byte[] b) { try { using var ms = new MemoryStream(b); Program.StreamCatalog(ms, (n, t) => { }, new Dictionary<string, long>(), 64); return "read"; } catch (JsonException) { return "refused"; } }
                string cut = Throws(bytes.Take(bytes.Length / 2).ToArray()), trailing = Throws(bytes.Concat(Encoding.UTF8.GetBytes(" {}")).ToArray());
                assert(cut == "refused" && trailing == "refused", $"stream-catalog: a file cut short ({cut}) and content after the catalog ({trailing}) are refused");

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
                try { Program.LoadExistingMoodsForStore(partCat, loaded); } finally { Console.SetOut(quiet); }
                assert(loaded.Count == 20 && p1.Keys.All(loaded.ContainsKey),
                    $"stream-catalog: a damaged part adds none of its entries and the whole part beside it loads ({loaded.Count}, want 20)");
            }
            catch (Exception ex) { assert(false, "stream-catalog: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The entries as the catalog writer writes them, without the run's time.</summary>
        static string Saved(string dir, string name, ConcurrentDictionary<string, TrackEntry> t)
        {
            var f = Path.Combine(dir, name + ".json");
            Program.SaveResultsForStore(f, t);
            return Regex.Replace(File.ReadAllText(f), "\"generatedAt\"\\s*:\\s*\"[^\"]*\"", "");
        }
    }
}
