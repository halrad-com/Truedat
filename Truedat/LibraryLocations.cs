using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Truedat.Store;

namespace Truedat
{
    internal sealed record LibraryPaths(string State, string Reason, string? DataFolder, string? ProposedFolder,
        string? Catalog, string? Store, string? Id, string[] Warnings);

    // A preview of v1. Nothing here creates a directory, opens SQLite or chooses the active MusicBee library.
    internal static class LibraryLocations
    {
        private sealed record Binding(string Folder, string Library, string Id, bool Ready,
            string? OldLibrary, string? OldStore);

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static string Full(string path) => InstallationLocations.Normalize(path);
        private static string Catalog(string dir) => Path.Combine(dir, Program.MoodsFileName);
        private static string Database(string dir) => Path.Combine(dir, StoreLocation.FileName);

        internal static LibraryPaths Resolve(InstallationPaths install, string library, string? moods, string? store,
            string localAppData, Func<string, bool>? network = null)
        {
            library = Full(library);
            if (moods != null) moods = Full(moods);
            if (store != null) store = Full(store);
            network ??= StoreLocation.IsNetworkPath;
            var warnings = new List<string>(install.Warnings);
            LibraryPaths Stop(string state, string reason) =>
                new(state, reason, null, null, null, null, null, warnings.ToArray());
            if (install.Ambiguous) return Stop("ambiguous", "Specify the installation before selecting data.");
            if (!Directory.Exists(library))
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

            var root = install.Data;
            var bindings = new List<Binding>();
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool unreadable = false;
            var parent = Path.GetDirectoryName(install.Storage) ?? install.Storage;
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
            catch (DirectoryNotFoundException) when (Directory.Exists(install.Storage)
                && Directory.Exists(Path.GetDirectoryName(root))) { } // New installation without a data root.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Stop("unavailable", $"Cannot inspect {root}: {ex.Message}");
            }

            var matches = bindings.Where(b => Same(b.Library, library)).ToList();
            var ready = matches.Where(b => b.Ready).ToList();
            if (ready.Count > 1)
                return Stop("ambiguous", "Several ready folders name this library: " +
                    string.Join(" | ", ready.Select(b => b.Folder)));
            if (ready.Count == 0 && unreadable)
                return Stop("unavailable", "Cannot establish the data location. Check the library files listed below.");
            if (ready.Count == 1)
            {
                var binding = ready[0];
                var folder = Path.Combine(binding.Folder, "truedat");
                var catalog = Catalog(folder);
                var db = network(install.Storage) ? LocalStore(binding.Id) : Database(folder);
                bool oldCatalog = binding.OldLibrary != null && Same(moods, Catalog(binding.OldLibrary));
                bool oldStore = binding.OldStore != null && Same(store, Database(binding.OldStore));
                if (moods != null && !oldCatalog) catalog = moods;
                if (store != null && !oldStore) db = store;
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
                string copying = Path.Combine(pending.Folder, "truedat");
                if (Same(moods, Catalog(copying))) moods = null;
                if (Same(store, Database(copying)) || (network(install.Storage) && Same(store, LocalStore(pending.Id))))
                    store = null;
                return Legacy("copying", "The copy is incomplete. Continue using the old data.", pending.Folder,
                    pending.OldLibrary, pending.OldStore);
            }

            // A folder name is only a suggestion for a new binding, never proof of identity.
            var leaf = Path.GetFileName(library);
            if (string.IsNullOrEmpty(leaf)) leaf = "Library";
            var target = Path.Combine(root, leaf);
            for (int n = 2; occupied.Contains(target); n++) target = Path.Combine(root, $"{leaf}-{n}");
            var old = Legacy("legacy", "Existing data has no ready replacement.", target);
            if (moods != null || store != null || File.Exists(old.Catalog) || File.Exists(old.Store) ||
                File.Exists(Path.Combine(library, "mbxmoods-exclude.json")) || File.Exists(Path.Combine(library, "waxmatter.db")) ||
                Directory.EnumerateFiles(library, "mbxmoods*").Any() || Directory.EnumerateFiles(library, "truedat.db.*").Any())
                return old;
            var newId = StoreLocation.LibraryId(library);
            var dest = Path.Combine(target, "truedat");
            return new("new", "Proposed location only. No data folder has been created.", null, target,
                Catalog(dest), network(install.Storage) ? LocalStore(newId) : Database(dest), newId, warnings.ToArray());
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
            if (json.TryGetProperty("movedFrom", out var moved))
            {
                oldLibrary = BoundPath(moved, "library");
                if (moved.TryGetProperty("store", out _)) oldStore = BoundPath(moved, "store");
            }
            return new(Path.GetDirectoryName(note)!, library, id, ready, oldLibrary, oldStore);
        }
    }
}
