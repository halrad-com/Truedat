using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat.Store
{
    /// <summary>--tag-matrix &lt;file.csv&gt;: the view tag_presence written out as a spreadsheet. One row per copy present on disk, one
    /// column per tag name found anywhere in the library (truedat's name, or the item's own when it has none), most files first.
    /// A cell is how many values the file has under that name; 0 when its tags were read and it has none; blank when its tags were
    /// not read by a build that keeps them, so not known. Read-only over the store; never migrates it.</summary>
    internal static class TagMatrixCommand
    {
        internal static int Run(string? storePath, string outPath, TextWriter output)
        {
            try { return Write(storePath, outPath, output); }
            catch (Exception ex) when (Failure.KindOf(ex) is Failure.Kind)
            {
                try { File.Delete(outPath + ".tmp"); } catch { }
                output.WriteLine($"Error: {outPath} could not be written: {ex.Message} Close it if it is open in another program, and run this again.");
                return Failure.ExitFor(Failure.KindOf(ex)!.Value);
            }
        }

        static int Write(string? storePath, string outPath, TextWriter output)
        {
            if (string.IsNullOrEmpty(storePath) || !File.Exists(storePath))
            {
                output.WriteLine($"There is no store at {storePath}. A scan with --store makes one.");
                return Failure.RefusedExit;
            }
            SqliteDb db;
            try { db = SqliteDb.OpenReadOnly(storePath!); }
            catch (Exception ex) { output.WriteLine($"The store at {storePath} could not be opened: {ex.Message}"); return Failure.ExitFor(Failure.KindOf(ex) ?? Failure.Kind.StoreUnusable); }
            using (db)
            {
                int version = SchemaMigrator.ReadVersion(db);
                if (version != StoreSchema.CurrentVersion)
                {
                    output.WriteLine($"The store at {storePath} is at schema {version}; this build reads schema {StoreSchema.CurrentVersion}. "
                        + (version < StoreSchema.CurrentVersion ? "A scan with this build updates it, with a backup first." : "It was written by a later build of truedat.") + " Nothing was written.");
                    return Failure.RefusedExit;
                }
                using (var tx = db.BeginRead())   // one consistent state of the store for every read below
                {
                    // Schema 8: read by name id from tag_fact_c (what tag_presence is a view of), and each name looked up once.
                    var names = new List<(long Id, string Name, long Files)>();
                    using (var st = db.Prepare("SELECT x.name_id, s.s, x.files FROM (SELECT p.name_id, count(*) AS files FROM (SELECT location_id, name_id FROM tag_fact_c GROUP BY location_id, name_id) p " +
                                               "JOIN track_location l ON l.id = p.location_id WHERE l.state = 'present' GROUP BY p.name_id) x JOIN tag_str s ON s.id = x.name_id;"))
                        while (st.Step()) names.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetInt64(2)));
                    names = names.OrderByDescending(n => n.Files).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
                    var col = new Dictionary<long, int>();
                    for (int i = 0; i < names.Count; i++) col[names[i].Id] = i;

                    var counts = new Dictionary<long, int[]>();
                    using (var st = db.Prepare("SELECT location_id, name_id, count(*) FROM tag_fact_c GROUP BY location_id, name_id;"))
                        while (st.Step())
                        {
                            if (!col.TryGetValue(st.GetInt64(1), out int c)) continue;
                            long loc = st.GetInt64(0);
                            if (!counts.TryGetValue(loc, out var row)) counts[loc] = row = new int[names.Count];
                            row[c] = (int)st.GetInt64(2);
                        }
                    // Known = read by a build that stamps it, or holding any tag row (read by an earlier v7 build, before the stamp).
                    var held = new HashSet<long>();
                    using (var st = db.Prepare("SELECT location_id FROM tag_item_c UNION SELECT location_id FROM tag_fact_c;"))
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
