using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>Schema 8: each copy's SMFM payload, block by block (smfm_copy, smfm_block; view smfm). Kept when SMFM is read and a
    /// store is in force. A copy's blocks are replaced whole when its payload changes; a read that finds none removes them; a copy
    /// not read this run is left as it is.</summary>
    internal static class SmfmStore
    {
        /// <summary>Inside the caller's transaction. True when the copy's rows changed.</summary>
        internal static bool Write(StoreDal dal, long locationId, byte[]? payload, string? carrier, string now)
        {
            byte[]? held = Held(dal, locationId, out string? heldCarrier);
            if (payload == null)
            {
                if (held == null) return false;
                Forget(dal, locationId);
                StoreLog.Trace($"smfm: location {locationId} payload removed");
                return true;
            }
            if (held != null && heldCarrier == carrier && held.SequenceEqual(payload)) return false;
            Forget(dal, locationId);
            dal.ExecBound("INSERT INTO smfm_copy(location_id, carrier, bytes, read_utc) VALUES (?, ?, ?, ?);", locationId, carrier ?? "", (long)payload.Length, now);
            long seq = 0;
            foreach (var b in SmfmReader.SplitBlocks(payload))
                dal.ExecBound("INSERT INTO smfm_block(location_id, seq, tag, head, data) VALUES (?, ?, ?, ?, ?);", locationId, seq++, b.Tag, b.Head, b.Data);
            StoreLog.Trace($"smfm: location {locationId} {payload.Length} bytes in {seq} blocks");
            return true;
        }

        /// <summary>The payload a copy's rows hold, joined back; null when it has none.</summary>
        internal static byte[]? Held(StoreDal dal, long locationId, out string? carrier)
        {
            carrier = null;
            var st = dal.Stmt("SELECT carrier FROM smfm_copy WHERE location_id = ?;");
            try { st.Bind(1, locationId); if (!st.Step()) return null; carrier = st.GetString(0); }
            finally { st.Reset(); }
            var blocks = new List<SmfmReader.Block>();
            var sb = dal.Stmt("SELECT tag, head, data FROM smfm_block WHERE location_id = ? ORDER BY seq;");
            try
            {
                sb.Bind(1, locationId);
                while (sb.Step()) blocks.Add(new SmfmReader.Block { Tag = sb.GetString(0) ?? "", Head = sb.GetBlob(1) ?? new byte[0], Data = sb.GetBlob(2) ?? new byte[0] });
            }
            finally { sb.Reset(); }
            return SmfmReader.JoinBlocks(blocks);
        }

        /// <summary>Removes a copy's rows (one about to be deleted, or one whose payload is being replaced).</summary>
        internal static void Forget(StoreDal dal, long locationId)
        {
            dal.ExecBound("DELETE FROM smfm_block WHERE location_id = ?;", locationId);
            dal.ExecBound("DELETE FROM smfm_copy WHERE location_id = ?;", locationId);
        }

        /// <summary>Writes payloads read outside a scan (the backfill), by path, in one transaction. A path the store does not
        /// hold is skipped. Returns how many copies' rows changed.</summary>
        internal static int WriteByPath(string storePath, IEnumerable<KeyValuePair<string, (byte[]? Payload, string? Carrier)>> byPath)
        {
            string now = DateTime.UtcNow.ToString("o");
            int changed = 0;
            using var os = OpenStore.Open(storePath, false, VersionInfo.Display, now);
            var ids = new Dictionary<string, long>(PathComparer.Instance);
            using (var st = os.Db.Prepare("SELECT id, display_path FROM track_location WHERE state = 'present';"))
                while (st.Step()) { var p = st.GetString(1); if (p != null) ids[p] = st.GetInt64(0); }
            using (var tx = os.Db.BeginTransaction())
            {
                foreach (var kv in byPath)
                {
                    if (kv.Key == null || !ids.TryGetValue(kv.Key, out long loc)) continue;
                    if (Write(os.Dal, loc, kv.Value.Payload, kv.Value.Carrier, now)) { CopyChange.Changed(os.Dal, loc); changed++; }
                }
                tx.Complete();
            }
            return changed;
        }
    }
}
