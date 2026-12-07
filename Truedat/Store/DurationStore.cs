using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Schema v7: a file's lengths, each with its source (Schema/v7.sql). The container's length is the copy row's own
    /// fingerprint field; this writes the other two. Nothing here compares lengths or picks one.</summary>
    internal static class DurationStore
    {
        internal const string Library = "library", Decoded = "decoded";

        /// <summary>The decoded length an analysis measured for this copy, inside the caller's transaction. An entry that carries none
        /// (a cache hit, a catalog import) writes nothing and removes nothing; <paramref name="contentChanged"/> — the path now holds
        /// different audio — removes the length measured for the audio that was there.</summary>
        internal static bool WriteDecoded(StoreDal dal, long locationId, long runId, TrackEntry entry, bool contentChanged, string nowUtc)
        {
            if (contentChanged) dal.ExecBound("DELETE FROM track_duration WHERE location_id = ? AND source = ?;", locationId, Decoded);
            double? sec = entry.Features?.AnalyzedLengthSec;
            if (!sec.HasValue || double.IsNaN(sec.Value) || double.IsInfinity(sec.Value)) return contentChanged;
            if (sec.Value <= 0) { StoreLog.Debug($"decoded length {sec.Value} s for location {locationId} is not a length; no row written"); return contentChanged; }
            long ms = (long)Math.Round(sec.Value * 1000.0, MidpointRounding.AwayFromZero);
            var held = dal.ScalarLong("SELECT coalesce(max(ms), -1) FROM track_duration WHERE location_id = ? AND source = ?;", locationId, Decoded);   // cached and bound: once per file; -1 = no row (a held length is > 0)
            bool lengthChanged = held != ms;   // the same length again is no change, though its run is the new one
            dal.ExecBound("INSERT INTO track_duration(location_id, source, ms, run_id, updated_utc) VALUES (?, ?, ?, ?, ?) " +
                          "ON CONFLICT(location_id, source) DO UPDATE SET ms = excluded.ms, run_id = excluded.run_id, updated_utc = excluded.updated_utc;",
                          locationId, Decoded, ms, runId, nowUtc);
            return contentChanged || lengthChanged;
        }

        /// <summary>Removes every length row of a location that is about to be deleted.</summary>
        internal static void Forget(StoreDal dal, long locationId) => dal.ExecBound("DELETE FROM track_duration WHERE location_id = ?;", locationId);

        /// <summary>What the library states for each file it lists, written for every listed path the store has a present location
        /// for. A length the store already holds is left alone; a path the library lists with no length loses its row; a path the
        /// library does not list is not touched. One transaction.</summary>
        internal static (int Written, int Removed) WriteLibrary(string storePath, IEnumerable<KeyValuePair<string, int>> lengths)
        {
            string now = DateTime.UtcNow.ToString("o");
            int written = 0, removed = 0;
            using (var os = OpenStore.Open(storePath, false, VersionInfo.Display, now))
            {
                var ids = new Dictionary<string, long>(PathComparer.Instance);
                using (var st = os.Db.Prepare("SELECT id, display_path FROM track_location WHERE state = 'present';"))
                    while (st.Step()) { var p = st.GetString(1); if (p != null) ids[p] = st.GetInt64(0); }
                var held = new Dictionary<long, long>();
                using (var st = os.Db.Prepare("SELECT location_id, ms FROM track_duration WHERE source = '" + Library + "';"))
                    while (st.Step()) held[st.GetInt64(0)] = st.GetInt64(1);
                using (var tx = os.Db.BeginTransaction())
                {
                    foreach (var kv in lengths)
                    {
                        if (kv.Key == null || !ids.TryGetValue(kv.Key, out long loc)) continue;
                        bool has = held.TryGetValue(loc, out long was);
                        if (kv.Value > 0)
                        {
                            if (has && was == kv.Value) continue;
                            os.Dal.ExecBound("INSERT INTO track_duration(location_id, source, ms, run_id, updated_utc) VALUES (?, ?, ?, NULL, ?) " +
                                             "ON CONFLICT(location_id, source) DO UPDATE SET ms = excluded.ms, updated_utc = excluded.updated_utc;",
                                             loc, Library, (long)kv.Value, now);
                            held[loc] = kv.Value; written++;
                            CopyChange.Changed(os.Dal, loc);
                        }
                        else if (has)
                        {
                            os.Dal.ExecBound("DELETE FROM track_duration WHERE location_id = ? AND source = ?;", loc, Library);
                            held.Remove(loc); removed++;
                            CopyChange.Changed(os.Dal, loc);
                        }
                    }
                    tx.Complete();
                }
            }
            StoreLog.Debug($"library lengths: {written} written, {removed} removed");
            return (written, removed);
        }
    }
}
