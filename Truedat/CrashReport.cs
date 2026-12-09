using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>What an error nothing handled leaves behind. The runtime prints such an error on the console and ends the
    /// process, and that text scrolls away or closes with the window (operator, 2026-12-08: "its kind of lost at the console"),
    /// while <c>store-result.json</c> keeps only its message. This writes the whole of it — time, build, command line, the
    /// error with its stack — as one block in <c>truedat.log</c> beside the catalog, added to what the file holds.</summary>
    internal static class CrashReport
    {
        internal const string LogName = "truedat.log";

        /// <summary>The block. Pure: the caller supplies the time.</summary>
        internal static string Block(Exception ex, string version, string[] args, DateTime when)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}  truedat stopped on an unexpected error");
            sb.AppendLine($"  build:   {version}");
            sb.AppendLine($"  command: {string.Join(" ", (args ?? new string[0]).Select(Quote))}");
            sb.Append("  ").Append(ex.ToString().Replace("\n", "\n  "));
            return sb.ToString();
        }

        /// <summary>The one line for a store error no nearer code handled: which store, what SQLite said, the way out for this
        /// run's own store and catalog, and where the details went when they were written.</summary>
        internal static string StoreErrorLine(string? storePath, string? catalogPath, string message, string? detailsPath)
            => $"Error: The store{(string.IsNullOrEmpty(storePath) ? "" : " " + storePath)} could not be used ({message}). "
               + global::Truedat.Store.StoreScan.RebuildAdvice(storePath, catalogPath)
               + (detailsPath == null ? "" : $" The details are in {detailsPath}");

        static string Quote(string a) => a.Length == 0 || a.Any(char.IsWhiteSpace) ? "\"" + a + "\"" : a;

        /// <summary>Adds the block to <c>truedat.log</c> in the catalog folder and returns the file's path. Null when no library
        /// was settled yet (there is no folder this run belongs to) or the file cannot be written; it never throws, because it
        /// runs while another error is already ending the run.</summary>
        internal static string? Append(string? catalogDir, string block)
        {
            if (string.IsNullOrEmpty(catalogDir)) return null;
            try
            {
                if (!Directory.Exists(catalogDir)) return null;
                var path = Path.Combine(catalogDir, LogName);
                File.AppendAllText(path, block + Environment.NewLine, new UTF8Encoding(false));
                return path;
            }
            catch { return null; }
        }
    }
}
