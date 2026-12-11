using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Which copy a file read on this computer is. present_copy lists every machine's copies, and another machine can hold a
    /// copy at the same path (a mirror of this library); a write keyed by path alone landed on whichever row the store listed last
    /// (review 2026-12-11 N2). This computer's copies are the ones under the library's own (primary) folders recorded for this host,
    /// or for the store's home, whose primary folders a scan here adopts; this host's row wins a path both hold.</summary>
    internal static class LocalCopies
    {
        /// <summary>The filter over present_copy, with the host bound as ?1.</summary>
        internal const string Where = "root_role = 'primary' AND (hostname = ?1 COLLATE NOCASE OR machine_id = (SELECT value FROM store_meta WHERE key = 'machine_id'))";

        /// <summary>The order that puts this host's row last, so a dictionary filled in order keeps it.</summary>
        internal const string ThisHostLast = "ORDER BY hostname = ?1 COLLATE NOCASE";

        /// <summary>Path -> location id of this computer's copy at that path.</summary>
        internal static Dictionary<string, long> Ids(SqliteDb db, string currentHost)
        {
            var ids = new Dictionary<string, long>(PathComparer.Instance);
            using (var st = db.Prepare($"SELECT location_id, display_path FROM present_copy WHERE {Where} {ThisHostLast};").Bind(1, currentHost))
                while (st.Step()) { var p = st.GetString(1); if (p != null) ids[p] = st.GetInt64(0); }
            return ids;
        }
    }
}
