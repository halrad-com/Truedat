using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Schema v7 (v8: held in tag_fact_c by string id, read back through the tag_fact view): what each copy's own tags declare (tag_fact), and the declared names (tag_fact_name). Per copy, because two copies of one recording can be
    /// tagged differently. A set of facts replaces the copy's earlier set whole; a null set (the tags were not read) changes nothing.</summary>
    internal static class TagFactStore
    {
        static List<(string Name, string Value, string Source, bool Mapped)> Held(StoreDal dal, long locationId)
        {
            var held = new List<(string, string, string, bool)>();
            var st = dal.Stmt("SELECT name, value, source, mapped FROM tag_fact WHERE location_id = ? ORDER BY name, seq;");   // cached: this runs once per file
            try
            {
                st.Bind(1, locationId);
                while (st.Step()) held.Add((st.GetString(0) ?? "", st.GetString(1) ?? "", st.GetString(2) ?? "", st.GetInt64(3) != 0));
            }
            finally { st.Reset(); }
            return held;
        }

        /// <summary>Makes tag_fact_name say what <see cref="TagFacts.Names"/> says. Written only when they differ.</summary>
        internal static void SyncNames(StoreDal dal)
        {
            var want = new List<string>();
            foreach (var n in TagFacts.Names) want.Add(n.Name + "|" + n.Type + "|" + (n.Multi ? "1" : "0") + "|" + n.Level);
            want.Sort(StringComparer.Ordinal);
            var held = new List<string>();
            using (var st = dal.Db.Prepare("SELECT name, type, multi, level FROM tag_fact_name;"))
                while (st.Step()) held.Add(st.GetString(0) + "|" + st.GetString(1) + "|" + st.GetInt64(2) + "|" + st.GetString(3));
            held.Sort(StringComparer.Ordinal);
            bool same = want.Count == held.Count;
            for (int i = 0; same && i < want.Count; i++) same = want[i] == held[i];
            if (same) return;
            dal.ExecBound("DELETE FROM tag_fact_name;");
            foreach (var n in TagFacts.Names)
                dal.ExecBound("INSERT INTO tag_fact_name(name, type, multi, level) VALUES (?, ?, ?, ?);", n.Name, n.Type, n.Multi ? 1L : 0L, n.Level);
        }

        /// <summary>The set in the order it is stored: by name, and within a name the order found.</summary>
        static List<(string Name, string Value, string Source, bool Mapped)> Ordered(IReadOnlyList<TagFacts.Fact> facts)
        {
            var o = new List<(string, string, string, bool)>();
            var names = new List<string>();
            foreach (var f in facts) if (!names.Contains(f.Name)) names.Add(f.Name);
            names.Sort(StringComparer.Ordinal);
            foreach (var n in names) foreach (var f in facts) if (f.Name == n) o.Add((f.Name, f.Value, f.Source, f.Mapped));
            return o;
        }

        /// <summary>Inside the caller's transaction. True when the copy's rows changed.</summary>
        internal static bool Write(StoreDal dal, long locationId, IReadOnlyList<TagFacts.Fact>? facts, string nowUtc)
        {
            if (facts == null) return false;
            if (!dal.TagNamesSynced) { SyncNames(dal); dal.TagNamesSynced = true; }
            var want = Ordered(facts);
            var held = Held(dal, locationId);
            bool same = want.Count == held.Count;
            for (int i = 0; same && i < want.Count; i++) same = want[i] == held[i];
            if (same) return false;
            StoreLog.Trace($"tag_fact: location {locationId} {held.Count} -> {want.Count} rows");
            Forget(dal, locationId);
            string name = ""; long seq = 0;
            foreach (var f in want)
            {
                if (f.Name != name) { name = f.Name; seq = 0; }
                dal.ExecBound("INSERT INTO tag_fact_c(location_id, name_id, seq, value, source_id, mapped) VALUES (?, ?, ?, ?, ?, ?);",
                    locationId, TagStrings.Id(dal, f.Name), seq++, f.Value, TagStrings.Id(dal, f.Source), f.Mapped ? 1L : 0L);
            }
            if (want.Count > 0) dal.ExecBound("INSERT OR REPLACE INTO tag_copy(location_id, facts_updated_utc) VALUES (?, ?);", locationId, nowUtc);   // v8: the time is held once per copy
            return true;
        }

        /// <summary>Removes every fact row of a location (one about to be deleted, or one whose set is being replaced).</summary>
        internal static void Forget(StoreDal dal, long locationId)
        {
            dal.ExecBound("DELETE FROM tag_fact_c WHERE location_id = ?;", locationId);
            TagStrings.RowsRemovedThisRun = true;
            dal.ExecBound("DELETE FROM tag_copy WHERE location_id = ?;", locationId);
        }

        /// <summary>Writes sets read outside a scan (the backfill), by path, in one transaction. A path the store does not hold is
        /// skipped. Returns how many copies' rows changed.</summary>
        internal static int WriteByPath(string storePath, IEnumerable<KeyValuePair<string, TagFacts.TagRead>> byPath)
        {
            string now = DateTime.UtcNow.ToString("o");
            int changed = 0;
            using (var os = OpenStore.Open(storePath, false, VersionInfo.Display, now))
            {
                var ids = new Dictionary<string, long>(PathComparer.Instance);
                using (var st = os.Db.Prepare("SELECT id, display_path FROM track_location WHERE state = 'present';"))
                    while (st.Step()) { var p = st.GetString(1); if (p != null) ids[p] = st.GetInt64(0); }
                using (var tx = os.Db.BeginTransaction())
                {
                    foreach (var kv in byPath)
                    {
                        if (kv.Key == null || kv.Value == null || !ids.TryGetValue(kv.Key, out long loc)) continue;
                        bool firstRead = CopyChange.TagsRead(os.Dal, loc, null, now);   // a backfill records no run
                        if (Write(os.Dal, loc, kv.Value.Facts, now) | TagItemStore.Write(os.Dal, loc, kv.Value.Items) | TagFoundStore.Write(os.Dal, loc, kv.Value.Found) | firstRead)
                        {
                            CopyChange.Changed(os.Dal, loc);
                            changed++;
                        }
                    }
                    tx.Complete();
                }
            }
            return changed;
        }
    }
}
