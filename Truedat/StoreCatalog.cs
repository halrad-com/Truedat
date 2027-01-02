using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// A library that has its store and no catalog files, as after a run with publication off. A command that reads a library asks
    /// here when its catalog is not on disk, and takes the tracks from the store. Nothing here writes to the store.
    /// </summary>
    internal static class StoreCatalog
    {
        /// <summary>The store to read in place of <paramref name="catalog"/>: the one in force, else the library's own. Null when the
        /// catalog is there, when there is no store, or under <c>--no-store</c>.</summary>
        internal static string? For(string? catalog)
        {
            if (string.IsNullOrEmpty(catalog) || Program._noStoreTyped || CatalogArchive.CatalogFiles(catalog!).Count > 0) return null;
            return string.IsNullOrEmpty(Program._storePath) ? Derived(catalog) : IsThere(Program._storePath!) ? Program._storePath : null;
        }

        /// <summary>The library's own store when its catalog is not there, whatever store this run names: how a library with no catalog
        /// files is found.</summary>
        internal static string? Derived(string? catalog)
        {
            if (string.IsNullOrEmpty(catalog) || Program._noStoreTyped || CatalogArchive.CatalogFiles(catalog!).Count > 0) return null;
            try { return StoreLocation.Resolve(null, Program._storeDirOpt, catalog!, out _) is var store && IsThere(store) ? store : null; }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
        }

        static bool IsThere(string store)
        {
            try { return new FileInfo(store) is { Exists: true, Length: > 0 }; }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>Loads the tracks of a library from its catalog, or from its store when there is no catalog, and then says so.
        /// Throws <see cref="StoreException"/> when that store cannot be read.</summary>
        internal static int Load(string catalog, ConcurrentDictionary<string, TrackEntry> tracks)
        {
            if (For(catalog) is not string store) return Program.LoadExistingMoods(catalog, tracks);
            foreach (var kv in FromStore(store)) tracks[kv.Key] = kv.Value;
            return tracks.Count;
        }

        internal static ConcurrentDictionary<string, TrackEntry> FromStore(string store)
        {
            var held = StoreDictionary.Load(store, null, out var root);
            Console.WriteLine($"Source: store {store} ({root})");
            return held;
        }

        /// <summary>The store's tracks as the document a catalog file holds, for a dry run.</summary>
        internal static JsonObject Document(string store)
        {
            var tracks = new JsonObject();
            foreach (var kv in FromStore(store))
            {
                var one = JsonNode.Parse(ExportCommand.EntryJson(kv.Key, kv.Value))!.AsObject().First();
                tracks[one.Key] = one.Value?.DeepClone();
            }
            return new JsonObject { ["tracks"] = tracks };
        }

        /// <summary>The path of every track the library holds, from a store of any schema, so that a scan which is to update the store
        /// knows its tracks before it does.</summary>
        internal static List<string> Paths(string store)
        {
            using var db = SqliteDb.OpenReadOnly(store, leaveNoSideFiles: true);
            using var st = db.Prepare("SELECT l.display_path FROM track_location l JOIN library_root r ON r.id = l.root_id WHERE r.role = 'primary' AND l.state = 'present';");
            var paths = new HashSet<string>(PathComparer.Instance);
            while (st.Step()) if (st.GetString(0) is { Length: > 0 } path) paths.Add(PathHelper.NormalizeSeparators(path));
            return paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Writes the catalog a publication of the store would write, without the sidecar, to <paramref name="path"/>.</summary>
        internal static void Write(string store, string path)
        {
            using var os = OpenStore.OpenToRead(store);
            var roots = ExportCommand.PickRoots(os, null);
            var items = os.Dal.ReadEntries(roots.Select(r => r.Id)).Select(e => new KeyValuePair<string, TrackEntry>(e.DisplayPath, e.Entry)).ToArray();
            var now = DateTime.UtcNow.ToString("o");
            var origin = new CatalogOrigin
            {
                Kind = "export", MachineId = os.Machine.Id, StoreSchema = SchemaMigrator.ReadVersion(os.Db), Truedat = VersionInfo.Display,
                ExportedAt = now, Generation = os.Dal.Generation(),
                RootPath = roots.Count == 1 ? roots[0].Path : null, RootRole = roots.Count == 1 ? roots[0].Role : null,
            };
            if (Program.WriteCatalogSingleTemp(path, items, items.Length, now, origin))
                throw new InvalidDataException("the catalog is too large for one file");
        }
    }
}
