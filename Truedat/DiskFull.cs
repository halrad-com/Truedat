using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Truedat
{
    /// <summary>A full disk, said in words a person can act on. It used to end a run as "an unexpected error" with
    /// the runtime's stack: the operator saw four runs end "exited with code 1" and had to ask what that meant.
    /// So it has its own exit code (his ruling, 2026-12-15), its own id in the run record, and a report that names
    /// the volume that ran out, what of truedat's sits there, and how much room was left when it was read.</summary>
    internal static class DiskFull
    {
        /// <summary>Its own code, because a launcher reads the code and 1 says nothing. 2 is a refusal, 3 is
        /// --fixup's unreachable root, 5 is another writer, 130 is Ctrl+C.</summary>
        internal const int Exit = 4;

        /// <summary>The id in <c>store-result.json</c>'s messages, so a hub can say what happened instead of
        /// "the last scan stopped".</summary>
        /// Every kind of failure carries an id under one prefix, so a hub admits the family once rather than being
        /// told about a kind at a time (restfulbee, 2026-12-15).
        internal const string Family = "failure:";
        internal const string MessageId = Family + "disk-full";

        /// <summary>The checkpoint path's own test — one definition, so the two cannot come to disagree.</summary>
        internal static bool Is(Exception? ex) => CheckpointCause.IsDiskFull(ex);

        /// <summary>Stand-in for the free-space reading, for the self-test's layout cases only.</summary>
        internal static Func<string, string?>? _volumeNoteForTest;

        /// <summary>The report: a headline, then one line per volume naming what of truedat's sits on it and how
        /// much room it had, then what to do. A volume truedat cannot name is left out rather than guessed at, and
        /// a reading is stamped with the moment it was taken — it is read here and looked at minutes or hours
        /// later, where an unstamped figure reads as a current fact and is not one (restfulbee, 2026-12-15).</summary>
        internal static string Report(IEnumerable<(string Role, string? Path)> places, string? detailsAt)
        {
            var sb = new StringBuilder();
            sb.Append("A disk is full — truedat stopped before it could finish writing.");
            foreach (var line in VolumeLines(places))
            {
                sb.AppendLine();
                sb.Append("  " + line);
            }
            sb.AppendLine();
            sb.Append("  Free space where it was writing, then run it again.");
            if (!string.IsNullOrEmpty(detailsAt))
            {
                sb.AppendLine();
                sb.Append("  The details are in " + detailsAt + ".");
            }
            return sb.ToString();
        }

        /// <summary>The same facts on one line, for the run record's message and its reason — a reader of the record
        /// is a program, and a paragraph with newlines in it is worse there than a sentence.</summary>
        internal static string Summary(IEnumerable<(string Role, string? Path)> places)
        {
            var lines = VolumeLines(places);
            return "a disk is full — truedat stopped before it could finish writing"
                 + (lines.Count == 0 ? "" : ": " + string.Join("; ", lines.ToArray()));
        }

        static List<string> VolumeLines(IEnumerable<(string Role, string? Path)> places)
        {
            var lines = new List<string>();

            // Grouped by volume, in the order the caller gave, so the line order follows what matters most.
            var roots = new List<string>();
            var roles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var sample = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var place in places)
            {
                if (string.IsNullOrEmpty(place.Path)) continue;
                string root, full;
                try { full = Path.GetFullPath(place.Path!); root = Path.GetPathRoot(full) ?? ""; } catch { continue; }
                if (root.Length == 0) continue;
                if (!roles.ContainsKey(root)) { roots.Add(root); roles[root] = new List<string>(); sample[root] = full; }
                if (!roles[root].Contains(place.Role)) roles[root].Add(place.Role);
            }

            var when = DateTime.Now.ToString("HH:mm:ss");
            foreach (var root in roots)
            {
                var note = (_volumeNoteForTest ?? CheckpointCause.VolumeNote)(sample[root]);
                if (string.IsNullOrEmpty(note)) continue;
                bool read = note!.IndexOf("not readable", StringComparison.Ordinal) < 0;
                lines.Add(string.Join(" and ", roles[root].ToArray()) + ": " + note + (read ? " (read at " + when + ")" : ""));
            }
            return lines;
        }
    }
}
