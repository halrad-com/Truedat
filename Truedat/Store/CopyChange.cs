using System.Globalization;

namespace Truedat.Store
{
    /// <summary>Schema v7, per copy: the number of the last change to anything kept for it (track_copy.change_seq, numbered from
    /// store_meta 'change_seq', which only goes up) and when its tags were read and by which run. A reader keeps the highest number
    /// it has seen and asks for change_seq above it. Not the generation, which moves only when what the catalog shows moves.</summary>
    internal static class CopyChange
    {
        internal const string CounterKey = "change_seq";
        /// <summary>store_meta: which run of numbers change_seq belongs to. Minted with the first number and minted again when the
        /// store is restored, because a restored store's numbers can repeat ones a reader already saw for a different state. A
        /// reader keeps (epoch, number); a different epoch means its number says nothing here, and it reads everything again.</summary>
        internal const string EpochKey = "change_epoch";

        /// <summary>A new epoch: the numbers so far are not comparable with any a reader kept before (a restore).</summary>
        internal static void NewEpoch(StoreDal dal) => dal.MetaSet(EpochKey, System.Guid.NewGuid().ToString("N"));

        static long Next(StoreDal dal)
        {
            if (dal.MetaGet(EpochKey) == null) NewEpoch(dal);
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

        /// <summary>Inside the caller's transaction: something kept for the media itself changed (its type), so every copy of it
        /// takes one number.</summary>
        internal static void ChangedMedia(StoreDal dal, string entityId)
        {
            long n = Next(dal);
            dal.ExecBound("UPDATE track_copy SET change_seq = ? WHERE location_id IN (SELECT id FROM track_location WHERE entity_id = ?);", n, entityId);
            StoreLog.Trace($"change {n}: every copy of media {entityId}");
        }

        /// <summary>Inside the caller's transaction: every copy under <paramref name="rootId"/> changed together (the root's path moved,
        /// which every one of them shows as root_path and display_path), so they share one number.</summary>
        internal static void ChangedUnderRoot(StoreDal dal, long rootId)
        {
            long n = Next(dal);
            dal.ExecBound("UPDATE track_copy SET change_seq = ? WHERE location_id IN (SELECT id FROM track_location WHERE root_id = ?);", n, rootId);
            StoreLog.Trace($"change {n}: every copy under root {rootId}");
        }

        /// <summary>Inside the caller's transaction: every copy <paramref name="copies"/> selects (a query of location ids) changed
        /// together, so they share one number. No number is used up when it selects none. Returns how many copies changed.</summary>
        internal static long ChangedCopies(StoreDal dal, string copies)
        {
            if (dal.Db.ExecScalar($"SELECT EXISTS (SELECT 1 FROM track_copy WHERE location_id IN ({copies}));") != "1") return 0;
            long n = Next(dal);
            dal.Db.Exec($"UPDATE track_copy SET change_seq = {n} WHERE location_id IN ({copies});");
            long changed = dal.Db.Changes;
            StoreLog.Trace($"change {n}: {changed} copies together");
            return changed;
        }

        /// <summary>Inside the caller's transaction: the copy's tags were read now, by <paramref name="runId"/> (null = a backfill).
        /// True when they had not been read before: "not known" became "known" (S7-2), which is a change for a reader even when the
        /// read found no tags.</summary>
        internal static bool TagsRead(StoreDal dal, long locationId, long? runId, string nowUtc)
        {
            bool first = dal.ScalarLong("SELECT count(*) FROM track_copy WHERE location_id = ? AND tags_read_utc IS NULL;", locationId) == 1;   // cached and bound: once per file
            dal.ExecBound("UPDATE track_copy SET tags_read_utc = ?, tags_read_run_id = ? WHERE location_id = ?;", nowUtc, runId, locationId);
            return first;
        }

        /// <summary>Inside the caller's transaction: the file is not the one whose tags were read (other audio, or written since), and
        /// this run did not read them. The facts stay, as an option that is off never removes what the store holds, but the copy goes
        /// back to "not read", so the next capture reads the file (<see cref="TagsReadIndex"/>; review 2026-12-12, TD-TAGS). True when
        /// they had been read: "known" became "not known", which is a change for a reader.</summary>
        internal static bool TagsOutdated(StoreDal dal, long locationId)
        {
            if (dal.ScalarLong("SELECT count(*) FROM track_copy WHERE location_id = ? AND tags_read_utc IS NOT NULL;", locationId) != 1) return false;
            dal.ExecBound("UPDATE track_copy SET tags_read_utc = NULL, tags_read_run_id = NULL WHERE location_id = ?;", locationId);
            StoreLog.Trace($"tags of location {locationId}: the file changed and they were not read; to be read by the next capture");
            return true;
        }
    }
}
