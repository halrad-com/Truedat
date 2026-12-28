using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Truedat.Store;

namespace Truedat
{
    internal sealed record LibraryPaths(string State, string Reason, string? DataFolder, string? ProposedFolder,
        string? Catalog, string? Store, string? Id, string[] Warnings)
    {
        /// <summary>The library folder, when a library.json names it.</summary>
        public string? Library { get; init; }
    }

    // A preview of v1. Nothing here creates a directory, opens SQLite or chooses the active MusicBee library.
    internal static class LibraryLocations
    {
        private sealed record Binding(string Folder, string Library, string Id, bool Ready,
            string? OldLibrary, string? OldStore, bool OldLibraryMoves, bool OldStoreMoves);

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>A portable MusicBee can get another drive letter. <paramref name="folder"/> under the letter of
        /// <paramref name="place"/>, unless there is a folder where it says.</summary>
        private static string? Today(string? folder, string place) =>
            folder is { Length: > 2 } && folder[1] == ':' && place[1] == ':' && !Directory.Exists(folder) ? place[0] + folder[1..] : folder;

        /// <summary>Whether <paramref name="folder"/> is <paramref name="place"/> or in it, also under the drive letter from before.</summary>
        internal static bool IsIn(string? folder, string place) =>
            Today(folder, place) is string now && (now + "\\").StartsWith(place.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether <paramref name="file"/> is the one of that name in <paramref name="place"/>, also under the drive letter from before.</summary>
        private static bool IsFileOf(string? file, string name, string place) =>
            file != null && Same(Path.GetFileName(file), name) && Same(Today(Path.GetDirectoryName(file), place), place);

        /// <summary>Whether <paramref name="folder"/> is the old place. Only one saved relative goes with a portable MusicBee.</summary>
        private static bool IsOld(string? folder, string? old, bool moves) =>
            folder != null && old != null && Same(moves ? Today(folder, old) : folder, old);
        private static bool IsOldCatalog(string? path, Binding b) =>
            path != null && Same(Path.GetFileName(path), Program.MoodsFileName) && IsOld(Path.GetDirectoryName(path), b.OldLibrary, b.OldLibraryMoves);
        private static bool IsOldStore(string? path, Binding b) =>
            path != null && Same(Path.GetFileName(path), StoreLocation.FileName) && IsOld(Path.GetDirectoryName(path), b.OldStore, b.OldStoreMoves);

        private static string Full(string path) => InstallationLocations.Normalize(path);
        private static string Catalog(string dir) => Path.Combine(dir, Program.MoodsFileName);
        private static string Database(string dir) => Path.Combine(dir, StoreLocation.FileName);

        internal static LibraryPaths Resolve(InstallationPaths install, string library, string? moods, string? store,
            string localAppData, Func<string, bool>? network = null)
            => ResolveBinding(install, library, moods, store, localAppData, network, null);

        private static LibraryPaths ResolveBinding(InstallationPaths install, string library, string? moods, string? store,
            string localAppData, Func<string, bool>? network, LibraryIndex? known)
        {
            library = Full(library);
            if (moods != null) moods = Full(moods);
            if (store != null) store = Full(store);
            network ??= StoreLocation.IsNetworkPath;
            var warnings = known?.Warnings ?? new List<string>(install.Warnings);
            LibraryPaths Stop(string state, string reason) =>
                new(state, reason, null, null, null, null, null, warnings.ToArray());
            if (install.Ambiguous) return Stop("ambiguous", "Specify the installation before selecting data.");
            if (known == null && !Directory.Exists(library))
                return Stop("disconnected", "Library folder unavailable: " + library);

            string LocalStore(string id)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(localAppData);
                return Database(Path.Combine(localAppData, "truedat", id));
            }

            LibraryPaths Legacy(string state, string reason, string? proposed, string? oldLibrary = null,
                string? oldStore = null)
            {
                var catalog = moods ?? Catalog(oldLibrary ?? library);
                var dir = Path.GetDirectoryName(catalog)!;
                var id = StoreLocation.LibraryId(dir);
                var db = store ?? (oldStore != null ? Database(oldStore) :
                    network(dir) ? LocalStore(id) : Database(dir));
                return new(state, reason, dir, proposed, catalog, db, id, warnings.ToArray());
            }

            if (install.Storage == null || install.Data == null)
                return Legacy("legacy", "No version 1 installation. Using the existing layout.", null);

            var root = install.Data;   // its drive decides where the store is; MusicBee's settings can be on another one
            var index = known ?? ReadAll(root, install.Storage, warnings);
            if (index.Problem != null) return Stop("unavailable", index.Problem);

            var matches = index.Bindings.Where(b => Same(b.Library, library)).ToList();
            var ready = matches.Where(b => b.Ready).ToList();
            if (ready.Count > 1)
                return Stop("ambiguous", "Several ready folders name this library: " +
                    string.Join(" | ", ready.Select(b => b.Folder)));
            if (ready.Count == 0 && index.Unreadable)
                return Stop("unavailable", "Cannot establish the data location. Check the library files listed below.");
            if (ready.Count == 1)
            {
                var binding = ready[0];
                var folder = Path.Combine(binding.Folder, "truedat");
                var catalog = Catalog(folder);
                var db = network(root) ? LocalStore(binding.Id) : Database(folder);
                bool oldCatalog = IsOldCatalog(moods, binding), oldStore = IsOldStore(store, binding);
                if (moods != null && !oldCatalog && !IsFileOf(moods, Program.MoodsFileName, folder)) catalog = moods;
                if (store != null && !oldStore && !IsFileOf(store, StoreLocation.FileName, Path.GetDirectoryName(db)!)) db = store;
                return new("ready", oldCatalog || oldStore
                    ? "A saved path names the previous location. The ready library takes precedence."
                    : "Matched the library path in library.json.", binding.Folder, null, catalog, db, binding.Id, warnings.ToArray());
            }

            if (matches.Count > 1)
                return Stop("ambiguous", "Several unfinished moves name this library: " +
                    string.Join(" | ", matches.Select(b => b.Folder)));
            if (matches.Count == 1)
            {
                var pending = matches[0];
                // Nothing in the unfinished folder is used, whatever its name.
                if (IsIn(Path.GetDirectoryName(moods), pending.Folder) || IsOldCatalog(moods, pending)) moods = null;
                if (IsIn(Path.GetDirectoryName(store), pending.Folder) || IsOldStore(store, pending) || (network(root) && Same(store, LocalStore(pending.Id))))
                    store = null;
                return Legacy("copying", "The copy is incomplete. Continue using the old data.", pending.Folder,
                    pending.OldLibrary, pending.OldStore);
            }

            // A folder name is only a suggestion for a new binding, never proof of identity.
            var leaf = Path.GetFileName(library);
            if (string.IsNullOrEmpty(leaf)) leaf = "Library";
            var target = Path.Combine(root, leaf);
            for (int n = 2; index.Occupied.Contains(target); n++) target = Path.Combine(root, $"{leaf}-{n}");
            var old = Legacy("legacy", "Existing data has no ready replacement.", target);
            if (moods != null || store != null || File.Exists(old.Catalog) || File.Exists(old.Store) ||
                File.Exists(Path.Combine(library, "mbxmoods-exclude.json")) || File.Exists(Path.Combine(library, "waxmatter.db")) ||
                Directory.EnumerateFiles(library, "mbxmoods*").Any() || Directory.EnumerateFiles(library, "truedat.db.*").Any())
                return old;
            var newId = StoreLocation.LibraryId(library);
            var dest = Path.Combine(target, "truedat");
            return new("new", "Proposed location only. No data folder has been created.", null, target,
                Catalog(dest), network(root) ? LocalStore(newId) : Database(dest), newId, warnings.ToArray());
        }

        /// <summary>What a folder means to an installed truedat, when it is a data folder's truedat folder, a library folder or a folder
        /// a library was moved from: the paths <see cref="Resolve"/> gives for that library. Null when no library.json has anything to
        /// say about it. The library folder itself may be gone, as on a computer that holds the data and not the music.</summary>
        internal static LibraryPaths? ForFolder(InstallationPaths install, string folder, string? store, string localAppData,
            Func<string, bool>? network = null)
        {
            folder = Full(folder);
            var warnings = new List<string>(install.Warnings);
            LibraryPaths Stop(string state, string reason) =>
                new(state, reason, null, null, null, null, null, warnings.ToArray());
            if (install.Ambiguous) return Stop("ambiguous", "More than one MusicBee matches this truedat.");
            if (install.Storage == null || install.Data == null) return null;
            if (!Directory.Exists(install.Data))
                return install.Source != "layout" && !Directory.Exists(Path.GetDirectoryName(install.Data))   // another drive can have the letter
                    ? Stop("unavailable", $"The data folder {install.Data} cannot be reached.") : null;

            var index = ReadAll(install.Data, install.Storage, warnings);
            if (index.Problem != null) return Stop("unavailable", index.Problem);
            var bindings = index.Bindings;
            string? storeFolder = store == null ? null : Path.GetDirectoryName(Full(store));
            var named = bindings.Find(b => Same(Path.Combine(b.Folder, "truedat"), folder))
                ?? bindings.Find(b => Same(b.Library, folder))
                ?? bindings.Find(b => Same(Today(folder, b.Folder), Path.Combine(b.Folder, "truedat")))
                ?? bindings.Find(b => !b.Ready && IsIn(folder, b.Folder))
                ?? bindings.Find(b => IsOld(folder, b.OldLibrary, b.OldLibraryMoves))
                ?? bindings.Find(b => IsOld(storeFolder, b.OldStore, b.OldStoreMoves));
            if (named == null)
                return index.Unreadable ? Stop("unavailable", "A library.json cannot be read, and no other one names this library.") : null;
            bool byLibrary = Same(named.Library, folder);
            return ResolveBinding(install, named.Library, byLibrary ? null : Catalog(folder), store, localAppData, network, index)
                with { Library = named.Library };
        }

        // Identifying a folder and resolving its library must use the same read of library.json.
        // Keep this local to one lookup so the next call can see a completed migration.
        private sealed record LibraryIndex(List<Binding> Bindings, HashSet<string> Occupied,
            List<string> Warnings, bool Unreadable, string? Problem);

        private static LibraryIndex ReadAll(string root, string storage, List<string> warnings)
        {
            var bindings = new List<Binding>();
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool unreadable = false;
            string? problem = null;
            var parent = Path.GetDirectoryName(storage) ?? storage;
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(root).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    occupied.Add(path);
                    string note = Path.Combine(path, "library.json");
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if (!attributes.HasFlag(FileAttributes.Directory)) continue;
                        if (attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new InvalidDataException("Linked data directory. Inspect its target separately.");
                        Binding? binding = Read(note, parent);
                        if (binding != null) bindings.Add(binding);
                    }
                    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                        or InvalidDataException or ArgumentException or InvalidOperationException or FormatException)
                    {
                        unreadable = true;
                        warnings.Add($"{note}: {ex.Message}");
                    }
                }
            }
            catch (DirectoryNotFoundException) when (Directory.Exists(storage)
                && Directory.Exists(Path.GetDirectoryName(root))) { } // New installation without a data root.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = $"Cannot inspect {root}: {ex.Message}";
            }
            return new(bindings, occupied, warnings, unreadable, problem);
        }

        private static Binding? Read(string note, string parent)
        {
            try
            {
                if (File.GetAttributes(note).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Linked metadata file.");
            }
            catch (FileNotFoundException) { return null; }

            using var input = File.OpenRead(note);
            using var doc = JsonDocument.Parse(input, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var json = doc.RootElement;
            if (!json.TryGetProperty("version", out var v) || v.GetInt32() != 1)
                throw new InvalidDataException("Unsupported library version. Check for an update.");
            string BoundPath(JsonElement obj, string name)
            {
                if (!obj.TryGetProperty(name, out var value) || string.IsNullOrWhiteSpace(value.GetString()))
                    throw new InvalidDataException($"Missing {name}.");
                var text = value.GetString()!;
                if (Path.IsPathRooted(text)) return Full(text);
                var full = Full(Path.Combine(parent, text));
                if (Path.GetRelativePath(parent, full).Split('\\')[0] == "..")
                    throw new InvalidDataException($"Relative {name} leaves the installation.");
                return full;
            }

            var library = BoundPath(json, "library");
            string? id = json.TryGetProperty("id", out var ident) ? ident.GetString() : null;
            if (id == null || id.Length != 16 || !id.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Invalid library id.");
            var ready = json.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
                && state.GetString() == "ready";
            string? oldLibrary = null, oldStore = null;
            bool libraryMoves = false, storeMoves = false;
            if (json.TryGetProperty("movedFrom", out var moved))
            {
                oldLibrary = BoundPath(moved, "library");
                libraryMoves = !Path.IsPathRooted(moved.GetProperty("library").GetString()!);
                if (moved.TryGetProperty("store", out var from))
                {
                    oldStore = BoundPath(moved, "store");
                    storeMoves = !Path.IsPathRooted(from.GetString()!);
                }
            }
            return new(Path.GetDirectoryName(note)!, library, id, ready, oldLibrary, oldStore, libraryMoves, storeMoves);
        }
    }
}
