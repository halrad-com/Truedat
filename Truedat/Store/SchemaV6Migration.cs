using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Data step of the v5 → v6 migration, run by <see cref="SchemaMigrator"/> right after v6.sql inside the same
    /// transaction. Ten fields hold more decimal places from v6 on (<see cref="FieldPrecision.StoreDpBeforeV6"/>). A fixed-place
    /// field is stored as an integer, the value times 10^places, so each of those columns is multiplied by
    /// 10^(new places - old places). No value changes: 3 at two places and 30000 at six are both 0.03.
    ///
    /// Only a store that already held typed columns is rescaled. A store that started this run below v3 had its values
    /// written by the v3 step a moment ago, through the mapper, at the places this build declares — multiplying those again
    /// would be the error.</summary>
    internal static class SchemaV6Migration
    {
        /// <summary>Test seam: throw after the columns were rescaled, to prove the migration's transaction rolls back whole.</summary>
        internal static bool FailAfterRescaleForTest;

        internal static void RunDataStep(SqliteDb db, int version, int startedFrom)
        {
            if (version != 6) return;
            if (startedFrom < 3)
            {
                StoreLog.Debug($"v6 data step: the store started this run at v{startedFrom}; its typed values were just written at the current places, nothing to rescale");
                return;
            }
            long rows = 0;
            var done = new List<string>();
            foreach (var kv in FieldPrecision.StoreDpBeforeV6)
            {
                int now = FieldPrecision.StoreDp(kv.Key);
                if (now <= kv.Value) throw new StoreException($"v6 migration: {kv.Key} is declared at {now} places, not more than the {kv.Value} a v5 store holds; nothing was changed.");
                long factor = 1; for (int i = kv.Value; i < now; i++) factor *= 10;
                // A value that would not fit a 64-bit integer after the multiply cannot be a real one (the largest is an energy in the
                // tens at six places); refuse rather than wrap.
                var over = db.ExecScalar($"SELECT count(*) FROM track_content WHERE \"{kv.Key}\" IS NOT NULL AND abs(\"{kv.Key}\") > {long.MaxValue / factor};");
                if (over != "0") throw new StoreException($"v6 migration: {over} value(s) of {kv.Key} are too large to hold at {now} places; nothing was changed.");
                db.Exec($"UPDATE track_content SET \"{kv.Key}\" = \"{kv.Key}\" * {factor} WHERE \"{kv.Key}\" IS NOT NULL;");
                rows = Math.Max(rows, long.Parse(db.ExecScalar($"SELECT count(*) FROM track_content WHERE \"{kv.Key}\" IS NOT NULL;") ?? "0"));
                done.Add($"{kv.Key} {kv.Value}->{now}");
            }
            if (FailAfterRescaleForTest) throw new InvalidOperationException("v6 migration test seam: failing after the rescale");
            if (rows > 0)
                StoreLog.Info($"v6 places: {done.Count} fields now hold more decimal places ({string.Join(", ", done)}); the values of {rows:N0} descriptions are unchanged. Tracks gain the extra digits when they are analyzed again.");
        }
    }
}
