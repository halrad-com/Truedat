using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Schema v7: the inventory of each copy's tags (tag_item). Per copy. A set replaces the copy's earlier set whole;
    /// a null set (the tags were not read) changes nothing.</summary>
    internal static class TagItemStore
    {
        static string Key(TagItems.Row r) => string.Join("\u001f", r.Block, r.Id, r.Detail, r.Kind, r.Encoding ?? "\u0001", r.Bytes.ToString(), r.NonAscii ? "1" : "0",
            r.Mime ?? "\u0001", r.PictureType ?? "\u0001", r.Kind == "picture" ? r.Width + "x" + r.Height : "", r.Sha256 ?? "\u0001");

        static List<string> Held(StoreDal dal, long locationId)
        {
            var held = new List<string>();
            var st = dal.Stmt("SELECT block, id, detail, kind, encoding, bytes, non_ascii, mime, picture_type, width, height, content_sha256 FROM tag_item WHERE location_id = ? ORDER BY seq;");   // cached: this runs once per file
            try
            {
                st.Bind(1, locationId);
                while (st.Step())
                    held.Add(Key(new TagItems.Row
                    {
                        Block = st.GetString(0) ?? "", Id = st.GetString(1) ?? "", Detail = st.GetString(2) ?? "", Kind = st.GetString(3) ?? "", Encoding = st.IsNull(4) ? null : st.GetString(4),
                        Bytes = st.GetInt64(5), NonAscii = st.GetInt64(6) != 0, Mime = st.IsNull(7) ? null : st.GetString(7), PictureType = st.IsNull(8) ? null : st.GetString(8),
                        Width = st.IsNull(9) ? 0 : (int)st.GetInt64(9), Height = st.IsNull(10) ? 0 : (int)st.GetInt64(10), Sha256 = st.IsNull(11) ? null : st.GetString(11),
                    }));
            }
            finally { st.Reset(); }
            return held;
        }

        /// <summary>Inside the caller's transaction. True when the copy's rows changed.</summary>
        internal static bool Write(StoreDal dal, long locationId, IReadOnlyList<TagItems.Row>? rows)
        {
            if (rows == null) return false;
            var held = Held(dal, locationId);
            bool same = held.Count == rows.Count;
            for (int i = 0; same && i < rows.Count; i++) same = held[i] == Key(rows[i]);
            if (same) return false;
            StoreLog.Trace($"tag_item: location {locationId} {held.Count} -> {rows.Count} rows");
            Forget(dal, locationId);
            long seq = 0;
            foreach (var r in rows)
            {
                bool pic = r.Kind == "picture";
                dal.ExecBound("INSERT INTO tag_item(location_id, seq, block, id, detail, kind, encoding, bytes, non_ascii, mime, picture_type, width, height, content_sha256) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);",
                    locationId, seq++, r.Block, r.Id, r.Detail, r.Kind, r.Encoding, r.Bytes, r.NonAscii ? 1L : 0L, r.Mime, r.PictureType, pic ? (object)(long)r.Width : null, pic ? (object)(long)r.Height : null, r.Sha256);
            }
            return true;
        }

        /// <summary>Removes every inventory row of a location (one about to be deleted, or one whose set is being replaced).</summary>
        internal static void Forget(StoreDal dal, long locationId) => dal.ExecBound("DELETE FROM tag_item WHERE location_id = ?;", locationId);
    }
}
