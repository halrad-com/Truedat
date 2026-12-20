using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Truedat.Store
{
    /// <summary>What a library's own data holds, which is what a scan of it keeps up. A store that is there is used. Edges, tag
    /// readings and fingerprints the store already holds are added to for new and changed files. The install's config is only the
    /// default for a library that holds none yet; a flag turns one on; <c>--purge</c> is the only lasting off, and a <c>--no-</c>
    /// flag skips one run.</summary>
    internal static class LibraryFeatures
    {
        /// <summary>What the store at a path holds. All false when there is no store there, or it cannot be read.</summary>
        internal struct Held
        {
            public bool Store, Edges, Tags, Fingerprints;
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
                StoreLog.Debug($"library holds: edges {h.Edges}, tag readings {h.Tags}, fingerprints {h.Fingerprints} ({storePath})");
            }
            catch (Exception ex) { StoreLog.Debug("what the store holds was not read: " + ex.Message); }
            return h;
        }

        /// <summary>A table or column a store from an older schema does not have is a capture it does not hold.</summary>
        static bool Any(SqliteDb db, string sql)
        {
            try { return db.ExecScalar(sql) == "1"; }
            catch (Exception ex) { StoreLog.Debug("not held (" + ex.Message + "): " + sql); return false; }
        }

        /// <summary>A capture is kept up when this run or the install's config asks for it, or the library already holds it. Its
        /// <c>--no-</c> flag skips it for one run.</summary>
        internal static bool Keeps(bool asked, bool held, bool skippedThisRun) => !skippedThisRun && (asked || held);

        /// <summary>Edges in a store that is in use: kept up when the store holds edges, whatever the install's config says; for a
        /// store that holds none, on unless the config turns them off. <c>--no-edges</c> skips one run.</summary>
        internal static bool KeepsEdges(bool storeInUse, bool held, bool skippedThisRun, bool configOff)
            => storeInUse && !skippedThisRun && (held || !configOff);

        /// <summary>One feature of a library, for a program that shows them to a person.</summary>
        internal sealed class Feature
        {
            /// <summary><c>store</c>, <c>edges</c>, <c>tag-capture</c> or <c>chromaprint</c>.</summary>
            public string Key = "";
            /// <summary>The library's data has it. Null when there is no store to hold it.</summary>
            public bool? Held;
            /// <summary>The next scan of this library keeps it up.</summary>
            public bool Enabled;
            /// <summary>Why it is on or off: <c>library</c> (the data holds it), <c>asked</c> (a flag or the install's config),
            /// <c>default</c>, <c>off</c> (nothing asks), <c>skipped</c> (a --no- flag on this command line) or
            /// <c>needs-store</c>.</summary>
            public string Why = "";
            /// <summary>This computer can do it.</summary>
            public bool Possible;
            /// <summary>One sentence when it cannot.</summary>
            public string? WhyNot;
            /// <summary>The flag that turns it on for a library that does not hold it.</summary>
            public string TurnOn = "";
            /// <summary>The command that removes it, which is the only lasting off. Null when there is none.</summary>
            public string? TurnOff;
        }

        /// <summary>What a command line, the install's config and this computer bring to the answer.</summary>
        internal sealed class Inputs
        {
            public Held Held;
            public bool StoreAsked, NoStore;
            public bool EdgesConfigOff, NoEdges;
            public bool TagsAsked, NoTags;
            public bool FingerprintsAsked, NoFingerprints;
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
            var edges = new Feature
            {
                Key = "edges", Held = i.Held.Store ? i.Held.Edges : (bool?)null,
                Enabled = KeepsEdges(storeOn, i.Held.Edges, i.NoEdges, i.EdgesConfigOff),
                Why = !storeOn ? "needs-store" : i.NoEdges ? "skipped" : i.Held.Edges ? "library" : i.EdgesConfigOff ? "off" : "default",
                Possible = i.SqliteMissing == null && i.EdgesMissing == null, WhyNot = i.SqliteMissing ?? i.EdgesMissing,
                TurnOn = "--edges", TurnOff = "--purge edges",
            };
            return new List<Feature>
            {
                store, edges,
                Capture("tag-capture", storeOn, i.Held.Store, i.Held.Tags, i.TagsAsked, i.NoTags, i.SqliteMissing, "--tag-capture", "--purge tags"),
                Capture("chromaprint", storeOn, i.Held.Store, i.Held.Fingerprints, i.FingerprintsAsked, i.NoFingerprints,
                    i.SqliteMissing ?? i.FingerprintToolMissing, "--chromaprint", "--purge chromaprint"),
            };
        }

        static Feature Capture(string key, bool storeOn, bool storeThere, bool held, bool asked, bool skipped, string? missing, string on, string off)
            => new Feature
            {
                Key = key, Held = storeThere ? held : (bool?)null, Enabled = storeOn && Keeps(asked, held, skipped),
                Why = !storeOn ? "needs-store" : skipped ? "skipped" : held ? "library" : asked ? "asked" : "off",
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
