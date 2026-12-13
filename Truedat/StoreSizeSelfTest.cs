using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// Size by feature: the answer to "why is that file so big". Every table the schema declares is placed in exactly one
    /// feature, the features come back biggest first with the switch that stops each one, a feature with nothing stored is
    /// not printed, and the parts never claim more than the file holds.
    /// </summary>
    internal static class StoreSizeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store: size by feature");
            TestEveryTablePlaced(assert);
            TestExactBytes(assert);
            TestFeatures(assert);
        }

        static string NewDir() { var d = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "storesize-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        static TrackEntry Entry(string name, char hash) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "A", Title = name, Bpm = 120, Hpcp12 = new double[12], Loudness = -14.2 },
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(hash, 64),
        };

        /// <summary>A table the map does not name would be bytes nobody can see. Adding one must be a decision, so the
        /// drift is a failure here rather than a silent gap in the accounting.</summary>
        static void TestEveryTablePlaced(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                using (OpenStore.Open(store, create: true, VersionInfo.Display, DateTime.UtcNow.ToString("o"))) { }
                var tables = new List<string>();
                using (var db = SqliteDb.OpenReadOnly(store))
                using (var st = db.Prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;"))
                    while (st.Step()) { var n = st.GetString(0); if (n != null) tables.Add(n); }
                var placed = new HashSet<string>(StoreSize.Map.Select(m => m.Table), StringComparer.OrdinalIgnoreCase);
                var missing = tables.Where(t => !placed.Contains(t)).ToList();
                assert(tables.Count > 20, $"size by feature: the fixture store declares its tables ({tables.Count})");
                assert(missing.Count == 0, "size by feature: every table is placed in a feature; not placed: " + (missing.Count == 0 ? "none" : string.Join(", ", missing)));
                var unknown = StoreSize.Map.Select(m => m.Table).Where(t => !tables.Contains(t, StringComparer.OrdinalIgnoreCase)).Distinct().ToList();
                assert(unknown.Count == 0, "size by feature: the map names no table the schema does not have; unknown: " + (unknown.Count == 0 ? "none" : string.Join(", ", unknown)));
            }
            catch (Exception ex) { assert(false, "size by feature (tables placed): " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        /// <summary>The bytes are the ENCODED bytes and the record header is measured, not assumed: a three-character
        /// non-ASCII string is six bytes, and a value past 57 bytes takes a second byte of header for its serial type
        /// (review 2026-12-13, P2 — counting characters undercounts a library of non-ASCII titles, and calling the
        /// difference "indexes and page slack" would hide the error in the one line meant to account for it).</summary>
        static void TestExactBytes(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                using (var os = OpenStore.Open(store, create: true, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                {
                    os.Db.Exec("CREATE TABLE zz_probe (t TEXT, i INTEGER, r REAL, b BLOB);");
                    // 'e-acute', 'euro', 'A' = 3 characters, 6 bytes in UTF-8; 300 = 2 bytes; 1.5 = 8; the blob = 10.
                    os.Db.Exec("INSERT INTO zz_probe VALUES ('\u00e9\u20acA', 300, 1.5, x'00112233445566778899');");
                }
                using (var db = SqliteDb.OpenReadOnly(store))
                {
                    long one = StoreSize.PayloadBytes(db, "zz_probe", null, out long rows1);
                    // 6 + 2 + 8 + 10 of value, 4 serial types of one byte, 1 for the header's own length
                    assert(one == 31 && rows1 == 1, $"size by feature: a row is measured in encoded bytes with its header ({one}, expected 31)");
                }
                using (var os = OpenStore.Open(store, create: false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                    os.Db.Exec("INSERT INTO zz_probe VALUES ('" + new string('x', 100) + "', NULL, NULL, NULL);");
                using (var db = SqliteDb.OpenReadOnly(store))
                {
                    long two = StoreSize.PayloadBytes(db, "zz_probe", null, out long rows2);
                    // the second row: 100 bytes of text whose serial type needs two bytes, three NULLs at one each, + 1
                    assert(two == 137 && rows2 == 2, $"size by feature: a value past 57 bytes takes a second header byte ({two}, expected 137)");
                }
                using (var db = SqliteDb.OpenReadOnly(store))
                    assert(StoreSize.PayloadBytes(db, "no_such_table", null, out _) == 0,
                        "size by feature: a table this schema does not have counts nothing");
            }
            catch (Exception ex) { assert(false, "size by feature (exact bytes): " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestFeatures(Action<bool, string> assert)
        {
            var dir = NewDir();
            var store = Path.Combine(dir, "truedat.db");
            try
            {
                var entries = new Dictionary<string, TrackEntry>(PathComparer.Instance)
                {
                    [@"D:\music\a.flac"] = Entry("a", 'a'),
                    [@"D:\music\b.flac"] = Entry("b", 'b'),
                };
                ImportCommand.ExecuteEntries(store, entries, @"D:\music", "primary", true, "essentia", "x", "fixture", null, null);

                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                using (var tx = os.Db.BeginTransaction())
                {
                    // a fingerprint on one audio: 4,004 characters, kept as the 3,003 bytes they encode
                    ChromaprintStore.Write(os.Dal, new string('a', 64), "content_hash:audio-stream-sha256", null,
                        new Fpcalc.Result { Fingerprint = new string('Q', 4004), DurationSec = 271.4, ProducerVersion = "1.6.0;len120" });
                    // tags on one copy
                    long loc = long.Parse(os.Db.ExecScalar("SELECT id FROM track_location ORDER BY id LIMIT 1;") ?? "0");
                    TagFactStore.Write(os.Dal, loc, new List<TagFacts.Fact>
                    {
                        new TagFacts.Fact { Name = "artist", Value = "A", Source = "TPE1" },
                        new TagFacts.Fact { Name = "isrc", Value = "GBAYE0601498", Source = "TSRC" },
                    }, DateTime.UtcNow.ToString("o"));
                    tx.Complete();
                }

                List<StoreSize.Part> parts;
                using (var db = SqliteDb.OpenReadOnly(store)) parts = StoreSize.ByFeature(db);

                string Names() => string.Join(", ", parts.Select(p => $"{p.Feature} {p.Bytes}"));
                var byName = parts.ToDictionary(p => p.Feature, StringComparer.Ordinal);

                assert(byName.ContainsKey("Chromaprint fingerprints") && byName["Chromaprint fingerprints"].Bytes > 3000,
                    "size by feature: the fingerprint's own bytes are named (" + Names() + ")");
                assert(byName.ContainsKey("tag capture") && byName["tag capture"].Bytes > 0,
                    "size by feature: the tag capture is named");
                assert(byName.ContainsKey("mood data") && byName["mood data"].Bytes > 0,
                    "size by feature: the analysis itself is named");
                assert(byName.TryGetValue("Chromaprint fingerprints", out var fp) && fp.Remedy == "--purge chromaprint",
                    "size by feature: an optional capture names the verb that removes it");
                assert(byName.TryGetValue("mood data", out var mood) && mood.Remedy == null,
                    "size by feature: what is not optional offers no remedy");
                assert(!parts.Any(p => p.Bytes == 0 && p.Rows == 0),
                    "size by feature: a feature with nothing stored is left out");
                assert(parts.SequenceEqual(parts.OrderByDescending(p => p.Bytes)),
                    "size by feature: biggest first");
                assert(!byName.ContainsKey("SMFM blocks"), "size by feature: SMFM is not listed when no block is stored");

                assert(byName.TryGetValue("store bookkeeping", out var book) && book.Bytes > 0 && book.Bytes < 50000,
                    "size by feature: a feature holding a few thousand bytes is still counted");

                long file = new FileInfo(store).Length;
                long sum = parts.Sum(p => p.Bytes);
                assert(sum > 0 && sum <= file, $"size by feature: the parts never claim more than the file holds ({sum:N0} of {file:N0})");
            }
            catch (Exception ex) { assert(false, "size by feature: " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
