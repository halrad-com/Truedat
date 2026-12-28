using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// Where a library's files are for this run. A library whose data was moved has a folder of its own in MusicBee's storage
    /// folder, named by a <c>library.json</c> in state <c>ready</c>; every other library has its files beside its iTunes XML.
    /// The rules are <see cref="InstallationLocations"/> and <see cref="LibraryLocations"/>; this class asks them once and keeps
    /// the answer. It only reads.
    /// </summary>
    internal static class LibraryHome
    {
        static readonly object _gate = new object();
        static readonly Dictionary<string, InstallationPaths?> _installs = new(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, LibraryPaths?> _homes = new(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> _said = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Forgets what an earlier run in this process found.</summary>
        internal static void Reset()
        {
            lock (_gate) { _installs.Clear(); _homes.Clear(); _said.Clear(); }
        }

        static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        /// <summary>The MusicBee this truedat belongs to, or null when none is found. A truedat in the library folder, where it was
        /// installed before, belongs to the MusicBee above it, so it finds a library that was moved after it was put there.</summary>
        internal static InstallationPaths? Installation(string? exeDir = null)
        {
            exeDir ??= ExecutableHost.BaseDirectory;
            lock (_gate)
            {
                if (_installs.TryGetValue(exeDir, out var known)) return known;
                InstallationPaths? found = null;
                try
                {
                    found = Find(exeDir);
                    if (found.Storage == null && !found.Ambiguous) found = null;
                }
                catch (ArgumentException ex) { Program.LogNote($"  no installation found for {exeDir}: {ex.Message}"); }
                if (found != null)
                {
                    Program.LogNote($"  installation: {found.Source}, storage {found.Storage}, data {found.Data}, tools {found.Tools}");
                    foreach (var warning in found.Warnings) Say(warning);
                }
                return _installs[exeDir] = found;
            }
        }

        /// <summary>The installation this truedat belongs to, or the one the folders name. Its storage folder is null when there is none.</summary>
        internal static InstallationPaths Find(string exeDir, string? musicBee = null, string? storage = null)
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var found = InstallationLocations.Resolve(exeDir, musicBee, storage, roaming, LocalAppData);
            if (found.Storage == null && !found.Ambiguous && Program.MusicBeeFolderAbove(exeDir) is string above)
                found = InstallationLocations.Resolve(exeDir, above, null, roaming, LocalAppData);
            return found;
        }

        static void Say(string line)
        {
            if (_said.Add(line)) Console.Error.WriteLine("  NOTE: " + line);
        }

        /// <summary>What <see cref="LibraryLocations.ForFolder"/> says of a folder: the library's data folder, its library folder or
        /// the folder it was moved from. Null when there is nothing to say and the folder is used as it is.</summary>
        static LibraryPaths? For(string folder, string? store = null, string? exeDir = null)
        {
            var install = Installation(exeDir);
            if (install == null) return null;
            string key = $"{exeDir}|{folder.TrimEnd('\\', '/')}|{store}";
            lock (_gate)
            {
                if (_homes.TryGetValue(key, out var known)) return known;
                LibraryPaths? found = null;
                try { found = LibraryLocations.ForFolder(install, Path.GetFullPath(folder), store == null ? null : Path.GetFullPath(store), LocalAppData); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
                if (found?.State == "ready") foreach (var warning in found.Warnings.Except(install.Warnings)) Say(warning);
                return _homes[key] = found;
            }
        }

        /// <summary>The library whose moved data is in <paramref name="catalogDir"/>, or null.</summary>
        internal static LibraryPaths? Ready(string? catalogDir)
        {
            if (string.IsNullOrEmpty(catalogDir) || For(catalogDir!) is not { State: "ready" } home) return null;
            return string.Equals(Path.GetDirectoryName(home.Catalog), Path.GetFullPath(catalogDir!).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ? home : null;
        }

        /// <summary>
        /// The catalog to use for <paramref name="path"/>, a catalog's usual place beside a library or one that was named: the moved
        /// one when the library's data was moved, the old one while a move is unfinished, else the path itself. A catalog with
        /// another file name is used as named. <paramref name="refusal"/> says why no place can be given, and then nothing may be
        /// read or written; a folder that is no library folder is not refused.
        /// </summary>
        internal static string Catalog(string path, out string? refusal, string? exeDir = null)
        {
            refusal = null;
            if (!string.Equals(Path.GetFileName(path), Program.MoodsFileName, StringComparison.OrdinalIgnoreCase)) return path;
            string folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            var home = For(folder, null, exeDir);
            if (home == null) return path;
            if (home.Catalog != null) return Same(home.Catalog, path) ? path : home.Catalog;
            if (!IsLibraryFolder(folder)) return path;
            refusal = $"Error: cannot tell where the data of the library {folder} is. {home.Reason}{Environment.NewLine}"
                + string.Concat(home.Warnings.Select(w => "  " + w + Environment.NewLine)) + "  Nothing was changed.";
            return path;
        }

        /// <summary>The store to use for one named with <c>--store</c>: the moved one when it names the place a moved library's
        /// store was in, the old one when it names an unfinished copy, else the path itself.</summary>
        internal static string Store(string store, string catalogDir)
            => (For(catalogDir, store) ?? For(Path.GetDirectoryName(store) ?? ".", store))?.Store ?? store;

        /// <summary>The library folder of the data in <paramref name="catalogDir"/>, or null when the catalog is beside its library.</summary>
        internal static string? LibraryFolder(string? catalogDir)
        {
            var home = Ready(catalogDir);
            return home?.Library;
        }

        /// <summary>The hub's folder for the library whose moved data is in <paramref name="catalogDir"/>, or null.</summary>
        internal static string? HubFolder(string? catalogDir)
            => Ready(catalogDir) == null || Installation()?.Storage is not string storage ? null : Path.Combine(storage, "MBXHub");

        /// <summary>The library folders <c>locations.json</c> lists for this MusicBee, the one whose database changed last first.
        /// <paramref name="onlyOne"/>: none unless it lists exactly one, for the commands that rewrite a catalog.</summary>
        internal static IEnumerable<string> Libraries(string exeDir, bool onlyOne)
        {
            var listed = Installation(exeDir)?.Libraries ?? [];
            if (onlyOne && listed.Length != 1) return [];
            return listed.OrderByDescending(Changed).ThenBy(folder => folder, StringComparer.OrdinalIgnoreCase);
        }

        static DateTime Changed(string library)
        {
            try { return File.GetLastWriteTimeUtc(Path.Combine(library, Program.LibraryDbName)); } catch { return DateTime.MinValue; }
        }

        internal static bool IsLibraryFolder(string folder)
            => File.Exists(Path.Combine(folder, Program.LibraryMarkerName)) || File.Exists(Path.Combine(folder, Program.ITunesXmlName));

        static bool Same(string a, string b)
            => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }
}
