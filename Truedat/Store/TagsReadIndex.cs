using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Truedat.Store
{
    /// <summary>When the store last read each copy's tags, so a scan's unchanged cache hit reads them again only where the store
    /// lacks them (GO review 2026-12-07, after b0d91b6 stopped the reread on every hit): a copy whose tags were never read (a store
    /// seeded from a catalog, or a copy the store does not hold), or one whose lyrics file was written after that read or is gone. An
    /// unchanged file whose tags were read stays a hit with no tag read.</summary>
    internal static class TagsReadIndex
    {
        /// <summary>Path -> when its tags were read; <see cref="DateTime.MinValue"/> = never. Null when the store cannot be read, in
        /// which case no hit reads tags on account of it.
        /// The copies are the ones a scan here writes: those under the library's own (primary) folders, whichever computer recorded
        /// them (<see cref="StoreDal.LibraryRoots"/>). A store that moved can keep the former computer's folder row, and leaving that
        /// copy out read its tags again on every scan (implementation review 2026-12-12). Never a mirror's: another computer's copy at
        /// the same path must not stand in for this one's (code review 2026-12-07 CR-2).</summary>
        internal static Index? Load(string storePath) => Load(storePath, Environment.MachineName);

        /// <summary>Path -> when its tags were read, and the lyrics files the store holds facts from.</summary>
        internal sealed class Index : Dictionary<string, DateTime>
        {
            internal readonly Dictionary<string, List<string>> LyricsFiles = new Dictionary<string, List<string>>(PathComparer.Instance);
            internal Index() : base(PathComparer.Instance) { }
        }

        internal static Index? Load(string storePath, string currentHost)
        {
            if (!File.Exists(storePath)) return new Index();
            try
            {
                var map = new Index();
                using var db = SqliteDb.OpenReadOnly(storePath);
                using (var st = db.Prepare(
                    "SELECT display_path, tags_read_utc FROM present_copy WHERE root_role = 'primary' " +
                    "ORDER BY hostname = ?1 COLLATE NOCASE;").Bind(1, currentHost))   // this host's row last, so it wins a path two hold
                    while (st.Step())
                    {
                        var path = st.GetString(0);
                        if (path == null) continue;
                        var at = st.GetString(1);
                        map[path] = at != null && DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.MinValue;
                    }
                using (var st = db.Prepare("SELECT DISTINCT p.display_path, f.origin FROM tag_found f JOIN track_location p ON p.id = f.location_id " +
                    "JOIN library_root r ON r.id = p.root_id WHERE f.source = ? AND r.role = 'primary' AND p.state = 'present';").Bind(1, TagMining.LyricsFile))
                    while (st.Step())
                    {
                        string? path = st.GetString(0), name = st.GetString(1);
                        if (path == null || string.IsNullOrEmpty(name)) continue;
                        if (!map.LyricsFiles.TryGetValue(path, out var names)) map.LyricsFiles[path] = names = new List<string>();
                        names.Add(name!);
                    }
                StoreLog.Debug($"tags-read index: {map.Count} copies, {map.LyricsFiles.Count} with a lyrics file");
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
            if (index is Index held && held.LyricsFiles.TryGetValue(path, out var files))
                foreach (var name in files)
                    try { if (!stat(Path.Combine(Path.GetDirectoryName(path) ?? "", name)).Exists) return true; } catch { }
            return false;
        }
    }
}
