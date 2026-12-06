using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat.Store
{
    /// <summary>--tag-matrix &lt;file.csv&gt;: which tags each file has, as a spreadsheet. One row per copy present on disk, one
    /// column per tag name found anywhere in the library (truedat's name, or the item's own when it has none), most files first.
    /// A cell is how many values the file has under that name; 0 when its tags were read and it has none; blank when its tags were
    /// not read by a build that keeps them, so not known. Read-only over the store; never migrates it.</summary>
    internal static class TagMatrixCommand
    {
        internal static int Run(string? storePath, string outPath, TextWriter output)
        {
            if (string.IsNullOrEmpty(storePath) || !File.Exists(storePath))
            {
                output.WriteLine($"There is no store at {storePath}. A scan with --store makes one.");
                return 1;
            }
            SqliteDb db;
            try { db = SqliteDb.OpenReadOnly(storePath!); }
            catch (Exception ex) { output.WriteLine($"The store at {storePath} could not be opened: {ex.Message}"); return 1; }
            using (db)
            {
                int version = SchemaMigrator.ReadVersion(db);
                if (version != StoreSchema.CurrentVersion)
                {
                    output.WriteLine($"The store at {storePath} is at schema {version}; this build reads schema {StoreSchema.CurrentVersion}. "
                        + (version < StoreSchema.CurrentVersion ? "A scan with this build updates it, with a backup first." : "It was written by a later build of truedat.") + " Nothing was written.");
                    return 1;
                }
                using (var tx = db.BeginRead())   // one consistent state of the store for every read below
                {
                    var names = new List<(string Name, long Files)>();
                    using (var st = db.Prepare("SELECT f.name, count(DISTINCT f.location_id) FROM tag_fact f JOIN track_location l ON l.id = f.location_id " +
                                               "WHERE l.state = 'present' GROUP BY f.name;"))
                        while (st.Step()) names.Add((st.GetString(0) ?? "", st.GetInt64(1)));
                    names = names.OrderByDescending(n => n.Files).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
                    var col = new Dictionary<string, int>(StringComparer.Ordinal);
                    for (int i = 0; i < names.Count; i++) col[names[i].Name] = i;

                    var counts = new Dictionary<long, int[]>();
                    using (var st = db.Prepare("SELECT location_id, name, count(*) FROM tag_fact GROUP BY location_id, name;"))
                        while (st.Step())
                        {
                            if (!col.TryGetValue(st.GetString(1) ?? "", out int c)) continue;
                            long loc = st.GetInt64(0);
                            if (!counts.TryGetValue(loc, out var row)) counts[loc] = row = new int[names.Count];
                            row[c] = (int)st.GetInt64(2);
                        }
                    // Known = read by a build that stamps it, or holding any tag row (read by an earlier v7 build, before the stamp).
                    var held = new HashSet<long>();
                    using (var st = db.Prepare("SELECT location_id FROM tag_item UNION SELECT location_id FROM tag_fact;"))
                        while (st.Step()) held.Add(st.GetInt64(0));

                    string tmp = outPath + ".tmp";
                    int files = 0, unknown = 0;
                    using (var w = new StreamWriter(tmp, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { NewLine = "\r\n" })
                    {
                        w.WriteLine(string.Join(",", new[] { "path", "audio_sha256", "tags_read_utc" }.Concat(names.Select(n => Csv(n.Name)))));
                        w.WriteLine(string.Join(",", new[] { "(files with the tag)", "", "" }.Concat(names.Select(n => n.Files.ToString()))));
                        using (var st = db.Prepare("SELECT location_id, display_path, audio_sha256, tags_read_utc FROM present_copy ORDER BY display_path;"))
                            while (st.Step())
                            {
                                long loc = st.GetInt64(0);
                                string? readUtc = st.GetString(3);
                                bool known = readUtc != null || held.Contains(loc);
                                counts.TryGetValue(loc, out var row);
                                var sb = new StringBuilder();
                                sb.Append(Csv(st.GetString(1) ?? "")).Append(',').Append(Csv(st.GetString(2) ?? "")).Append(',').Append(Csv(readUtc ?? ""));
                                for (int i = 0; i < names.Count; i++)
                                {
                                    sb.Append(',');
                                    if (known) sb.Append(row != null ? row[i] : 0);
                                }
                                w.WriteLine(sb.ToString());
                                files++; if (!known) unknown++;
                            }
                    }
                    tx.Complete();
                    if (File.Exists(outPath)) File.Delete(outPath);
                    File.Move(tmp, outPath);
                    output.WriteLine($"Tag matrix: {files:N0} files, {names.Count:N0} tag names -> {outPath}"
                        + (unknown > 0 ? $" ({unknown:N0} file(s) whose tags were not read have blank cells; --verify --backfill --backfill-level identity reads them)" : ""));
                    StoreLog.Debug($"tag matrix: {files} rows, {names.Count} columns, {unknown} not read, from {storePath}");
                    return 0;
                }
            }
        }

        static string Csv(string s) => s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
