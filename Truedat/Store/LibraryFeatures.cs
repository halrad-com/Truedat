using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Truedat.Store
{
    /// <summary>What a library's own data holds, which is what a scan of it keeps up. A store that is there is used. Edges, tag
    /// readings, fingerprints and SMFM the library already holds are added to for new and changed files. The install's config is
    /// the default for a library that holds none yet, and <c>false</c> in it for edges, tag readings or fingerprints keeps that
    /// one off whatever a store holds, removing nothing. A flag turns one on; <c>--purge</c> removes one; a <c>--no-</c> flag
    /// skips one run. SMFM is also held by a catalog with no store, and <c>--no-smfm</c> is its override.</summary>
    internal static class LibraryFeatures
    {
        /// <summary>What the store at a path holds. All false when there is no store there, or it cannot be read.</summary>
        internal struct Held
        {
            public bool Store, Edges, Tags, Fingerprints, Smfm;
        }

        internal static Held Read(string? storePath)
        {
            var h = new Held();
            if (string.IsNullOrEmpty(storePath) || !File.Exists(storePath)) return h;
            h.Store = true;
            try
            {
                using var db = SqliteDb.OpenReadOnly(storePath!);
                h.Edges = Any(db, "SELECT EXISTS (SELECT 1 FROM edge);");
                h.Tags = Any(db, "SELECT EXISTS (SELECT 1 FROM track_copy WHERE tags_read_utc IS NOT NULL);");
                // The producer row first: the value table has no index by producer, and a store that never kept a fingerprint
                // has no such row, so it is not read through to find none.
                h.Fingerprints = Any(db, $"SELECT EXISTS (SELECT 1 FROM producer WHERE key = '{ChromaprintStore.ProducerKey}');")
                              && Any(db, $"SELECT EXISTS (SELECT 1 FROM value WHERE producer_key = '{ChromaprintStore.ProducerKey}');");
                // The blocks first: an empty table answers at once, and a store that holds them usually holds the values too.
                h.Smfm = Any(db, "SELECT EXISTS (SELECT 1 FROM smfm_copy);")
                      || Any(db, "SELECT EXISTS (SELECT 1 FROM track_copy WHERE smfmScores IS NOT NULL);");
                StoreLog.Debug($"library holds: edges {h.Edges}, tag readings {h.Tags}, fingerprints {h.Fingerprints}, smfm {h.Smfm} ({storePath})");
            }
            catch (Exception ex) { StoreLog.Debug("what the store holds was not read: " + ex.Message); }
            return h;
        }

        /// <summary>How much of a catalog file is read at a time when it is searched.</summary>
        internal const int CatalogReadBlock = 64 * 1024;

        /// <summary>Whether a catalog holds SMFM values for any track. For a library with no store: with one in use, the store
        /// answers (<see cref="Read"/>).</summary>
        internal static bool CatalogHoldsSmfm(string? catalogPath)
        {
            if (string.IsNullOrEmpty(catalogPath)) return false;
            try
            {
                foreach (var file in CatalogArchive.CatalogFiles(catalogPath!))
                    if (FileContains(file, SmfmKey)) { StoreLog.Debug("catalog holds smfm: " + file); return true; }
            }
            catch (Exception ex) { StoreLog.Debug("whether the catalog holds smfm was not read: " + ex.Message); }
            return false;
        }

        /// <summary>The catalog's property name for a track's SMFM values, as it stands in the file. It is written only for a track
        /// that has them.</summary>
        static readonly byte[] SmfmKey = Encoding.ASCII.GetBytes("\"smfmScores\"");

        /// <summary>Whether a file holds a run of bytes. Read a block at a time, keeping the end of each block so a match across two
        /// blocks is found.</summary>
        static bool FileContains(string path, byte[] what)
        {
            var buf = new byte[CatalogReadBlock + what.Length];
            int kept = 0;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CatalogReadBlock, FileOptions.SequentialScan);
            while (true)
            {
                int read = fs.Read(buf, kept, CatalogReadBlock);
                if (read <= 0) return false;
                int have = kept + read;
                for (int i = 0; i + what.Length <= have; i++)
                {
                    if (buf[i] != what[0]) continue;
                    int j = 1;
                    while (j < what.Length && buf[i + j] == what[j]) j++;
                    if (j == what.Length) return true;
                }
                kept = Math.Min(what.Length - 1, have);
                Buffer.BlockCopy(buf, have - kept, buf, 0, kept);
            }
        }

        /// <summary>A table or column a store from an older schema does not have is a capture it does not hold.</summary>
        static bool Any(SqliteDb db, string sql)
        {
            try { return db.ExecScalar(sql) == "1"; }
            catch (Exception ex) { StoreLog.Debug("not held (" + ex.Message + "): " + sql); return false; }
        }

        /// <summary>A capture is kept up when this run or the install's config asks for it, or the library already holds it and
        /// the install's config does not say <c>false</c> for it. Its <c>--no-</c> flag skips it for one run.</summary>
        internal static bool Keeps(bool asked, bool held, bool skippedThisRun, bool configOff)
            => !skippedThisRun && (asked || (held && !configOff));

        /// <summary>Edges in a store that is in use: on unless the install's config says <c>false</c> and no <c>--edges</c> was
        /// typed. <c>--no-edges</c> skips one run.</summary>
        internal static bool KeepsEdges(bool storeInUse, bool skippedThisRun, bool configOff)
            => storeInUse && !skippedThisRun && !configOff;

        /// <summary>One feature of a library, for a program that shows them to a person.</summary>
        internal sealed class Feature
        {
            /// <summary><c>store</c>, <c>edges</c>, <c>tag-capture</c>, <c>chromaprint</c> or <c>smfm</c>.</summary>
            public string Key = "";
            /// <summary>The library's data has it. Null when there is no store to hold it.</summary>
            public bool? Held;
            /// <summary>The next scan of this library keeps it up.</summary>
            public bool Enabled;
            /// <summary>Why it is on or off: <c>library</c> (the data holds it), <c>asked</c> (a flag or the install's config),
            /// <c>default</c>, <c>off</c> (nothing asks), <c>skipped</c> (its --no- flag, or for SMFM the config key
            /// <c>no-smfm</c>) or <c>needs-store</c>.</summary>
            public string Why = "";
            /// <summary>This computer can do it.</summary>
            public bool Possible;
            /// <summary>One sentence when it cannot.</summary>
            public string? WhyNot;
            /// <summary>The flag that turns it on for a library that does not hold it.</summary>
            public string TurnOn = "";
            /// <summary>The command that removes it; for SMFM, its override. Null when there is none.</summary>
            public string? TurnOff;
        }

        /// <summary>What a command line, the install's config and this computer bring to the answer.</summary>
        internal sealed class Inputs
        {
            public Held Held;
            public bool StoreAsked, NoStore;
            /// <summary><c>EdgesAsked</c> is a typed <c>--edges</c> or the install's config asking for edges.</summary>
            public bool EdgesAsked, EdgesConfigOff, NoEdges;
            /// <summary><c>TagsConfigOff</c> and <c>FingerprintsConfigOff</c> are the install's config saying <c>false</c> for the
            /// capture.</summary>
            public bool TagsAsked, TagsConfigOff, NoTags;
            public bool FingerprintsAsked, FingerprintsConfigOff, NoFingerprints;
            /// <summary><c>NoSmfm</c> is <c>--no-smfm</c> or the config key <c>no-smfm</c>. <c>CatalogSmfm</c> is whether the catalog
            /// holds SMFM values, which counts only when there is no store.</summary>
            public bool SmfmAsked, NoSmfm, CatalogSmfm;
            /// <summary>Null when SQLite is available; otherwise why not.</summary>
            public string? SqliteMissing;
            /// <summary>Null when the extractor can give edges; otherwise why not.</summary>
            public string? EdgesMissing;
            /// <summary>Null when the fingerprint tool was found; otherwise why not.</summary>
            public string? FingerprintToolMissing;
        }

        internal static List<Feature> List(Inputs i)
        {
            bool storeOn = !i.NoStore && (i.Held.Store || i.StoreAsked);
            var store = new Feature
            {
                Key = "store", Held = i.Held.Store, Enabled = storeOn,
                Why = i.NoStore ? "skipped" : i.Held.Store ? "library" : i.StoreAsked ? "asked" : "off",
                Possible = i.SqliteMissing == null, WhyNot = i.SqliteMissing, TurnOn = "--store",
            };
            bool edgesOff = i.EdgesConfigOff && !i.EdgesAsked;   // a typed --edges wins over the config
            var edges = new Feature
            {
                Key = "edges", Held = i.Held.Store ? i.Held.Edges : (bool?)null,
                Enabled = KeepsEdges(storeOn, i.NoEdges, edgesOff),
                Why = !storeOn ? "needs-store" : i.NoEdges ? "skipped" : edgesOff ? "off" : i.Held.Edges ? "library"
                    : i.EdgesAsked ? "asked" : "default",
                Possible = i.SqliteMissing == null && i.EdgesMissing == null, WhyNot = i.SqliteMissing ?? i.EdgesMissing,
                TurnOn = "--edges", TurnOff = "--purge edges",
            };
            return new List<Feature>
            {
                store, edges,
                Capture("tag-capture", storeOn, i.Held.Store, i.Held.Tags, i.TagsAsked, i.TagsConfigOff, i.NoTags, i.SqliteMissing, "--tag-capture", "--purge tags"),
                Capture("chromaprint", storeOn, i.Held.Store, i.Held.Fingerprints, i.FingerprintsAsked, i.FingerprintsConfigOff, i.NoFingerprints,
                    i.SqliteMissing ?? i.FingerprintToolMissing, "--chromaprint", "--purge chromaprint"),
                Smfm(i),
            };
        }

        /// <summary>SMFM needs no store: the catalog holds its values too. With a store there the store answers; with none, the
        /// catalog. <c>--no-smfm</c> (also a config key) is its override, and wins over held and asked.</summary>
        static Feature Smfm(Inputs i)
        {
            bool held = i.Held.Store ? i.Held.Smfm : i.CatalogSmfm;
            return new Feature
            {
                Key = "smfm", Held = held, Enabled = Keeps(i.SmfmAsked, held, i.NoSmfm, configOff: false),
                Why = i.NoSmfm ? "skipped" : held ? "library" : i.SmfmAsked ? "asked" : "off",
                Possible = true, TurnOn = "--smfm", TurnOff = "--no-smfm",
            };
        }

        /// <summary>A capture a store keeps. <paramref name="configOff"/> is the install's config saying <c>false</c> for it: a
        /// held capture is then off, unless its flag was typed.</summary>
        static Feature Capture(string key, bool storeOn, bool storeThere, bool held, bool asked, bool configOff, bool skipped, string? missing, string on, string off)
            => new Feature
            {
                Key = key, Held = storeThere ? held : (bool?)null, Enabled = storeOn && Keeps(asked, held, skipped, configOff),
                Why = !storeOn ? "needs-store" : skipped ? "skipped" : held && (asked || !configOff) ? "library" : asked ? "asked" : "off",
                Possible = missing == null, WhyNot = missing, TurnOn = on, TurnOff = off,
            };

        /// <summary>The features as a JSON array.</summary>
        internal static string Json(IEnumerable<Feature> features)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var f in features)
                {
                    w.WriteStartObject();
                    w.WriteString("key", f.Key);
                    if (f.Held == null) w.WriteNull("held"); else w.WriteBoolean("held", f.Held.Value);
                    w.WriteBoolean("enabled", f.Enabled);
                    w.WriteString("why", f.Why);
                    w.WriteBoolean("possible", f.Possible);
                    if (f.WhyNot == null) w.WriteNull("whyNot"); else w.WriteString("whyNot", f.WhyNot);
                    w.WriteString("turnOn", f.TurnOn);
                    if (f.TurnOff == null) w.WriteNull("turnOff"); else w.WriteString("turnOff", f.TurnOff);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
