using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Which copy a write keyed by a file's path lands on: the present copy under one of the library's own (primary)
    /// folders, whichever machine recorded that folder — the same set every other library write and publication use
    /// (<see cref="StoreDal.LibraryRoots"/>). Another machine's mirror at the same path is never it (review 2026-12-11 N2), and a
    /// primary folder still recorded under the machine the library moved from is (R1: after an adoption, a folder this computer
    /// had already registered as a mirror keeps the old machine's primary row beside it).</summary>
    internal static class LibraryCopies
    {
        /// <summary>Path -> location id of the library's copy at that path.</summary>
        internal static Dictionary<string, long> Ids(SqliteDb db)
        {
            var ids = new Dictionary<string, long>(PathComparer.Instance);
            using (var st = db.Prepare("SELECT location_id, display_path FROM present_copy WHERE root_role = 'primary' ORDER BY location_id;"))
                while (st.Step()) { var p = st.GetString(1); if (p != null && !ids.ContainsKey(p)) ids[p] = st.GetInt64(0); }
            return ids;
        }
    }
}
