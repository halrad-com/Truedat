using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>
    /// Where a library's files are for this run. A library whose data was moved has a folder of its own in MusicBee's storage
    /// folder, named by a <c>library.json</c> in state <c>ready</c>; every other library has its files beside its iTunes XML.
    /// A new library gets its data folder from the first run that writes (<see cref="Make"/>); nothing else here writes.
    /// The rules are <see cref="InstallationLocations"/> and <see cref="LibraryLocations"/>; this class asks them once and keeps
    /// the answer.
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
            lock (_gate)
            {
                _installs.Clear(); _homes.Clear(); _said.Clear(); _unmade.Clear();
                _musicBee = _storage = _library = null; _named = null; _placeNamed = false;
            }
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
                    found = IsOwn(exeDir) ? Find(exeDir, _musicBee, _storage) : Find(exeDir);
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
        /// another file name is used as named, except in the folder of an unfinished move. <paramref name="refusal"/> says why no
        /// place can be given, and then nothing may be read or written; a folder that is no library folder is not refused.
        /// </summary>
        internal static string Catalog(string path, out string? refusal, string? exeDir = null)
        {
            refusal = null;
            string folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            var home = For(folder, null, exeDir);
            if (!string.Equals(Path.GetFileName(path), Program.MoodsFileName, StringComparison.OrdinalIgnoreCase)
                && !(home?.State == "copying" && LibraryLocations.IsIn(folder, home.ProposedFolder!))) return path;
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

        // ---- the folders a run names -----------------------------------------------------------------------

        static string? _musicBee, _storage, _library;
        static bool _placeNamed;                    // --moods or --store names a place, so a new library does not get its own
        static LibraryPaths? _named;                // what --library stands for
        static readonly Dictionary<string, LibraryPaths> _unmade = new(StringComparer.OrdinalIgnoreCase);   // by catalog folder

        /// <summary>The library --library names, or null.</summary>
        internal static string? NamedLibrary => _library;

        /// <summary>
        /// Takes the folders a run names with --musicbee, --musicbee-storage and --library. <paramref name="moods"/> is what --moods
        /// says: with a library named and no --moods it becomes that library's catalog, so every command that takes a catalog takes
        /// the library's. Returns why the run cannot go on, with its exit code, or null.
        /// </summary>
        internal static string? Name(string? musicBee, string? storage, string? library, ref string? moods, string? store, out int exit)
        {
            int code = exit = Failure.RefusedExit;
            string? why = null;
            string? Folder(string flag, string? value)
            {
                if (value == null || why != null) return null;
                try
                {
                    var folder = InstallationLocations.Normalize(Path.GetFullPath(value));
                    if (Directory.Exists(folder)) return folder;
                    code = Program.MissingExit(folder);
                    why = $"the folder {flag} names is not there: {folder}.";
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { why = $"{flag}: {ex.Message}"; }
                return null;
            }
            string? Stop(string say) => $"Error: {say} Nothing was changed.";

            bool theWord = string.Equals(moods, "library", StringComparison.OrdinalIgnoreCase) && !File.Exists(moods);   // the library's own catalog
            string? typed = string.IsNullOrEmpty(moods) || theWord ? null : moods;
            string? typedStore = string.IsNullOrWhiteSpace(store) || Program.StoreValueIsSettingWord(store!) ? null : store;
            _placeNamed = typed != null || typedStore != null;
            if (musicBee == null && storage == null && library == null) return null;
            _musicBee = Folder("--musicbee", musicBee);
            _storage = Folder("--musicbee-storage", storage);
            _library = Folder("--library", library);
            exit = code;
            if (why != null) return Stop(why);

            InstallationPaths install;
            try { install = Find(ExecutableHost.BaseDirectory, _musicBee, _storage); }
            catch (ArgumentException ex) { return Stop(ex.Message); }
            if (_musicBee != null || _storage != null)
            {
                if (install.Ambiguous) return Stop("more than one MusicBee matches. Name its storage folder with --musicbee-storage. " + string.Join(" ", install.Warnings));
                if (install.Storage == null || !Directory.Exists(install.Storage))
                    return Stop($"MusicBee's storage folder is not there{(install.Storage == null ? "" : ": " + install.Storage)}. Name it with --musicbee-storage.");
            }
            if (_library == null || typed?.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) == true) return null;

            LibraryPaths found;
            try
            {
                string? catalog = typed == null ? null : Path.GetFullPath(Directory.Exists(typed) ? Path.Combine(typed, Program.MoodsFileName) : typed);
                typedStore = typedStore == null ? null : Path.GetFullPath(typedStore);
                found = LibraryLocations.Resolve(install, _library, catalog, typedStore, LocalAppData);
                if (found.State == "new" && HubCatalog(install) is string hub)
                {
                    if (install.Libraries.Length > 1)
                        return Stop($"{_library} has no catalog, and there is one in MBXHub's folder: {hub}. If it is this library's, add --moods \"{hub}\".");
                    found = LibraryLocations.Resolve(install, _library, hub, typedStore, LocalAppData);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return Stop(ex.Message); }
            if (found.Catalog == null)
                return Stop($"cannot tell where the data of the library {_library} is. {found.Reason} {string.Join(" ", found.Warnings.Except(install.Warnings))}".TrimEnd());
            foreach (var warning in found.Warnings) Say(warning);
            _named = found.State == "new" ? Begins(install, found, _library) : found;
            Program.LogNote($"  library: {_library}, {found.State}, catalog {_named.Catalog}");
            if (typed == null) moods = _named.Catalog;
            return null;
        }

        /// <summary>The folders this run was given, for another truedat it starts on the same library.</summary>
        internal static IEnumerable<string> Arguments()
        {
            foreach (var (flag, folder) in new[] { ("--musicbee", _musicBee), ("--musicbee-storage", _storage), ("--library", _library) })
                if (folder != null) { yield return flag; yield return folder; }
        }

        /// <summary>Where the search for a library starts: truedat's own folder, or the one it would have in the MusicBee the run names.</summary>
        internal static string? SearchFrom(string? exeDir)
            => (_musicBee ?? _storage) != null && IsOwn(exeDir) && Installation()?.Storage is string storage ? Path.Combine(storage, "truedat") : exeDir;

        static bool IsOwn(string? exeDir)
            => exeDir == null || string.Equals(exeDir.TrimEnd('\\', '/'), ExecutableHost.BaseDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        internal static string? HubCatalog(InstallationPaths install)
        {
            if (install.Storage == null) return null;
            var path = Path.Combine(install.Storage, "MBXHub", Program.MoodsFileName);
            return CatalogArchive.CatalogFiles(path).Count > 0 || StoreCatalog.Derived(path) != null ? path : null;
        }

        // ---- a library that starts in its data folder ------------------------------------------------------

        /// <summary>The catalog of the library in <paramref name="folder"/>: the one of the library this run names; for a library with no
        /// files yet, its place in the data folder; else <see cref="Catalog"/>.</summary>
        internal static string CatalogOf(string folder, out string? refusal)
        {
            refusal = null;
            return _named?.Catalog ?? StartsIn(folder) ?? Catalog(Path.Combine(folder, Program.MoodsFileName), out refusal);
        }

        /// <summary>The catalog a library with no files yet will have, or null when it has some or keeps to its library folder. A
        /// library no argument names starts in a data folder only when it is a MusicBee library and this truedat is the one in the
        /// storage folder. Nothing is made until <see cref="Make"/>.</summary>
        internal static string? StartsIn(string folder)
        {
            if (_placeNamed || _library != null || Installation() is not { Storage: not null, Ambiguous: false } install) return null;
            if (!string.Equals(Path.Combine(install.Storage, "truedat"), ExecutableHost.BaseDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return null;
            if (!File.Exists(Path.Combine(folder, Program.LibraryMarkerName)) && !File.Exists(Path.Combine(folder, Program.LibraryDbName))) return null;
            lock (_gate)
            {
                folder = InstallationLocations.Normalize(Path.GetFullPath(folder));
                if (_unmade.Values.FirstOrDefault(p => string.Equals(p.Library, folder, StringComparison.OrdinalIgnoreCase)) is LibraryPaths known) return known.Catalog;
                try
                {
                    var found = LibraryLocations.Resolve(install, folder, null, null, LocalAppData);
                    return found.State == "new" && HubCatalog(install) == null ? Begins(install, found, folder).Catalog : null;
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
            }
        }

        /// <summary>The places of a library that will start in a data folder. The run uses them as if the folder were there.</summary>
        static LibraryPaths Begins(InstallationPaths install, LibraryPaths found, string library)
        {
            var folder = MoveData.FirstFree(install.Data!, library, found.ProposedFolder!);
            var dir = Path.Combine(folder, "truedat");
            bool besideCatalog = string.Equals(Path.GetDirectoryName(found.Store), Path.GetDirectoryName(found.Catalog), StringComparison.OrdinalIgnoreCase);
            var paths = found with
            {
                State = "ready", Library = library, DataFolder = folder, ProposedFolder = null, Catalog = Path.Combine(dir, Program.MoodsFileName),
                Store = besideCatalog ? Path.Combine(dir, global::Truedat.Store.StoreLocation.FileName) : found.Store,
            };
            lock (_gate) { _unmade[dir] = paths; _homes[$"|{dir}|"] = paths; }
            return paths;
        }

        /// <summary>Whether <paramref name="folder"/> is in a data folder that has no library.json yet, so nothing may be written there.</summary>
        internal static bool IsUnmade(string? folder)
        {
            lock (_gate) return !string.IsNullOrEmpty(folder) && _unmade.ContainsKey(Path.GetFullPath(folder!).TrimEnd('\\', '/'));
        }

        /// <summary>Makes the data folder of a library that starts in it, before the first file is written there. Null when it is made
        /// or none is needed, else the kind of failure and what to say.</summary>
        internal static (Failure.Kind Kind, string Say)? Make(string? catalog)
        {
            if (string.IsNullOrEmpty(catalog)) return null;
            string dir = Path.GetDirectoryName(Path.GetFullPath(catalog!)) ?? ".";
            LibraryPaths? start;
            lock (_gate) if (!_unmade.TryGetValue(dir, out start)) return null;
            var install = Installation()!;
            string note = Path.Combine(start.DataFolder!, "library.json"), temp = note + ".tmp";
            try
            {
                Directory.CreateDirectory(install.Data!);
                using (One(Path.Combine(install.Data!, "library.starting")))
                {
                    // Another truedat may have made a folder for this library, or taken this one, since the places were worked out.
                    var now = LibraryLocations.Resolve(install, start.Library!, null, null, LocalAppData);
                    bool same = now.State == "ready" ? Same(now.Catalog!, start.Catalog!)
                        : now.State == "new" && string.Equals(MoveData.FirstFree(install.Data!, start.Library!, now.ProposedFolder!), start.DataFolder, StringComparison.OrdinalIgnoreCase);
                    if (!same) return (Failure.Kind.CannotWrite, $"Another program has just set up the data of {start.Library}. Nothing was changed. Run this command again.");
                    if (now.State == "new")
                    {
                        Directory.CreateDirectory(start.DataFolder!);
                        var json = new System.Text.Json.Nodes.JsonObject
                        {
                            ["version"] = 1, ["state"] = "ready", ["id"] = start.Id,
                            ["library"] = MoveData.Relative(start.Library!, Path.GetDirectoryName(install.Storage!) ?? install.Storage!),
                        };
                        MoveData.SaveJson(json, temp, note);
                    }
                    Directory.CreateDirectory(dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(temp); if (!File.Exists(note)) Directory.Delete(start.DataFolder!); } catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
                return (Failure.KindOf(ex) ?? Failure.Kind.CannotWrite, $"The data folder {start.DataFolder} could not be made: {ex.Message} Nothing was changed. "
                    + $"To keep this library's data somewhere else, name the file with --moods <folder>\\{Program.MoodsFileName}.");
            }
            // What was worked out before the folder was there no longer holds: the library's own folder leads here now.
            lock (_gate) { _unmade.Remove(dir); _homes.Clear(); _homes[$"|{dir}|"] = start; }
            Console.Error.WriteLine($"  Data:       \"{start.DataFolder}\" is this library's data folder");
            return null;
        }

        /// <summary>Opens a file no other truedat has open, waiting a few seconds for one that has. It is gone when it is closed.</summary>
        static FileStream One(string path)
        {
            for (int tries = 0; ; tries++)
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
                catch (Exception ex) when ((ex is IOException && tries < 50 && File.Exists(path)) || (ex is UnauthorizedAccessException && tries < 10)) { System.Threading.Thread.Sleep(100); }   // the second while it is being removed
        }

        static bool Same(string a, string b)
            => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }
}
