using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Truedat.Store
{
    /// <summary>When the store last read each copy's tags, so a scan's unchanged cache hit reads them again only where the store
    /// lacks them (GO review 2026-12-07, after b0d91b6 stopped the reread on every hit): a copy whose tags were never read (a store
    /// seeded from a catalog, or a copy the store does not hold), or one with a lyrics file beside it written after that read. An
    /// unchanged file whose tags were read stays a hit with no tag read.</summary>
    internal static class TagsReadIndex
    {
        /// <summary>Path -> when its tags were read; <see cref="DateTime.MinValue"/> = never. Null when the store cannot be read, in
        /// which case no hit reads tags on account of it.
        /// The index is THIS computer's view: copies under the library's own (primary) folders recorded for this host, or for the
        /// store's home, whose primary folders a scan here adopts. present_copy lists every machine's copies, and another machine's
        /// copy at the same path (a mirror of this library, say) must not stand in for this one's (code review 2026-12-07 CR-2).</summary>
        internal static Dictionary<string, DateTime>? Load(string storePath) => Load(storePath, Environment.MachineName);

        internal static Dictionary<string, DateTime>? Load(string storePath, string currentHost)
        {
            if (!File.Exists(storePath)) return new Dictionary<string, DateTime>(PathComparer.Instance);
            try
            {
                var map = new Dictionary<string, DateTime>(PathComparer.Instance);
                using (var db = SqliteDb.OpenReadOnly(storePath))
                using (var st = db.Prepare(
                    "SELECT display_path, tags_read_utc FROM present_copy WHERE root_role = 'primary' " +
                    "AND (hostname = ?1 COLLATE NOCASE OR machine_id = (SELECT value FROM store_meta WHERE key = 'machine_id')) " +
                    "ORDER BY hostname = ?1 COLLATE NOCASE;").Bind(1, currentHost))   // this host's row last, so it wins a path both hold
                    while (st.Step())
                    {
                        var path = st.GetString(0);
                        if (path == null) continue;
                        var at = st.GetString(1);
                        map[path] = at != null && DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.MinValue;
                    }
                StoreLog.Debug($"tags-read index: {map.Count} copies");
                return map;
            }
            catch (Exception ex) { StoreLog.Debug("tags-read index not read: " + ex.Message); return null; }
        }

        /// <summary>True when an unchanged cache hit at <paramref name="path"/> should read the file's tags for the store.</summary>
        internal static bool NeedsRead(Dictionary<string, DateTime>? index, string path, Func<string, FileStat> stat)
        {
            if (index == null) return false;
            if (!index.TryGetValue(path, out var readAt) || readAt == DateTime.MinValue) return true;
            foreach (var ext in TagMining.LyricsFileExtensions)
            {
                string sibling;
                try { sibling = Path.ChangeExtension(path, ext); } catch { continue; }
                var s = stat(sibling);
                if (s.Exists && s.LastWriteTimeUtc > readAt) return true;
            }
            return false;
        }
    }
}
