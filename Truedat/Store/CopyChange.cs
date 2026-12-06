using System.Globalization;

namespace Truedat.Store
{
    /// <summary>Schema v7, per copy: the number of the last change to anything kept for it (track_copy.change_seq, numbered from
    /// store_meta 'change_seq', which only goes up) and when its tags were read and by which run. A reader keeps the highest number
    /// it has seen and asks for change_seq above it. Not the generation, which moves only when what the catalog shows moves.</summary>
    internal static class CopyChange
    {
        internal const string CounterKey = "change_seq";

        static long Next(StoreDal dal)
        {
            long.TryParse(dal.MetaGet(CounterKey), NumberStyles.None, CultureInfo.InvariantCulture, out var n);
            n++;
            dal.MetaSet(CounterKey, n.ToString(CultureInfo.InvariantCulture));
            return n;
        }

        /// <summary>Inside the caller's transaction: gives the copy the next number, and every copy of <paramref name="entityId"/>
        /// too when it is given (the media's description changed).</summary>
        internal static void Changed(StoreDal dal, long locationId, string? entityId = null)
        {
            long n = Next(dal);
            if (entityId != null)
                dal.ExecBound("UPDATE track_copy SET change_seq = ? WHERE location_id IN (SELECT id FROM track_location WHERE entity_id = ?);", n, entityId);
            dal.ExecBound("UPDATE track_copy SET change_seq = ? WHERE location_id = ?;", n, locationId);
            StoreLog.Trace($"change {n}: location {locationId}{(entityId != null ? " and every copy of its media" : "")}");
        }

        /// <summary>Inside the caller's transaction: the copy's tags were read now, by <paramref name="runId"/> (null = a backfill).</summary>
        internal static void TagsRead(StoreDal dal, long locationId, long? runId, string nowUtc)
            => dal.ExecBound("UPDATE track_copy SET tags_read_utc = ?, tags_read_run_id = ? WHERE location_id = ?;", nowUtc, runId, locationId);
    }
}
