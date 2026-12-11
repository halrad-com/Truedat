using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Schema v7: what was found in each copy's comments and lyrics (tag_found). Per copy. A set replaces the copy's
    /// earlier set whole; a null set (the tags were not read) changes nothing.</summary>
    internal static class TagFoundStore
    {
        static string Key(string source, string name, string value, string origin) => string.Join("\u001f", source, name, value, origin);

        /// <summary>Inside the caller's transaction. True when the copy's rows changed.</summary>
        internal static bool Write(StoreDal dal, long locationId, IReadOnlyList<TagMining.Found>? rows)
        {
            if (rows == null) return false;
            var held = new List<string>();
            var st = dal.Stmt("SELECT source, name, value, origin FROM tag_found WHERE location_id = ? ORDER BY seq;");   // cached: this runs once per file
            try
            {
                st.Bind(1, locationId);
                while (st.Step()) held.Add(Key(st.GetString(0) ?? "", st.GetString(1) ?? "", st.GetString(2) ?? "", st.GetString(3) ?? ""));
            }
            finally { st.Reset(); }
            bool same = held.Count == rows.Count;
            for (int i = 0; same && i < rows.Count; i++) same = held[i] == Key(rows[i].Source, rows[i].Name, rows[i].Value, rows[i].Origin);
            if (same) return false;
            StoreLog.Trace($"tag_found: location {locationId} {held.Count} -> {rows.Count} rows");
            Forget(dal, locationId);
            long seq = 0;
            foreach (var r in rows)
                dal.ExecBound("INSERT INTO tag_found_c(location_id, seq, source_id, name_id, value, origin_id) VALUES (?, ?, ?, ?, ?, ?);",
                    locationId, seq++, TagStrings.Id(dal, r.Source), TagStrings.Id(dal, r.Name), r.Value, TagStrings.Id(dal, r.Origin));
            return true;
        }

        /// <summary>Removes every row of a location (one about to be deleted, or one whose set is being replaced).</summary>
        internal static void Forget(StoreDal dal, long locationId)
        {
            dal.ExecBound("DELETE FROM tag_found_c WHERE location_id = ?;", locationId);
            TagStrings.RowsRemovedThisRun = true;
        }
    }
}
