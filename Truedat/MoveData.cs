using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// <c>--move-data</c>: copy a library's files from its library folder to a data folder in MusicBee's storage folder, and switch to
    /// them. The old files are never changed or removed, and they stay in use until every copy has been checked: the switch is one
    /// word in <c>library.json</c>. <c>--back</c> copies what is newer to the old place and switches back.
    ///
    /// Each file is streamed, hashed while it is read, written under a temporary name, read back and compared, and put in place. Its
    /// row in <c>library.json</c> is saved before that last step, so a file under its real name always has one. A move that stopped
    /// starts again in the same folder and keeps the copies that are whole.
    ///
    /// MBXGO's files (<see cref="MatchFiles"/>) are its own to copy. The switch waits for them, but not for a catalog that MBXGO
    /// names in <c>rebuild</c> of library.json: that one has to be built again, so it is not copied.
    /// </summary>
    internal static class MoveData
    {
        internal const string Flag = "--move-data";
        const string Note = "library.json", TempSuffix = ".copying", Mine = "truedat";

        const string Help = """
            Move a library's TrueDat files out of the library folder
              truedat --move-data [library folder] [--dry-run] [--json]
              truedat --move-data [library folder] --back [--dry-run] [--json]
              truedat --move-data [library folder] --prepare [--json]
              truedat --move-data [library folder] --check [--json]

            Copies the catalog and its parts, the store, edges, review list, exclusions, reports
            and snapshots to waxmatter\<library>\truedat\ in MusicBee's storage folder, checks
            every copy, and uses them from then on. The old files stay until you remove them.
            Old logs and automatic backups are not copied. --check lists them, to remove too.
            Close MusicBee first. The files take up their space twice until the old ones are removed.

            --dry-run   list the files, their sizes and the folders. Changes nothing.
            --back      return to the old place. Files that changed since the move are copied back.
            --prepare   only make the new folder, for mbxgo to copy its files into.
            --check     count the library's tracks and test its store, before or after a move. Changes nothing.
            --json      print the result as JSON.
            --moods, --store, --musicbee, --musicbee-storage   name a folder TrueDat does not find itself.
            """;

        /// <summary>MBXGO's files that would be out of sight after the switch, relative to the folder they are in: old, new.</summary>
        static readonly (string Old, string New)[] MatchFiles =
        {
            ("waxmatter.db", "waxmatter.db"),
            (@"waxmatter\musicbrainz\musicbrainz.db", @"musicbrainz\musicbrainz.db"),
            (@"waxmatter\musicbrainz\shows.db", @"musicbrainz\shows.db"),
            (@"waxmatter\discogs\discogs.db", @"discogs\discogs.db"),
            (@"waxmatter\wikidata\wikidata.db", @"wikidata\wikidata.db"),
        };

        /// <summary>A move that ends here, with the kind of failure and what to say.</summary>
        sealed class StopException : Exception
        {
            internal readonly Failure.Kind Kind;
            internal StopException(Failure.Kind kind, string message) : base(message) { Kind = kind; }
        }

        static StopException Refuse(string why) => new StopException(Failure.Kind.Refused, why);

        sealed class Item
        {
            internal string From = "", To = "";
            internal long Size;
            internal DateTime Written;
            internal string? Sha;
        }

        sealed class Row
        {
            internal string By = "", From = "", To = "", Sha = "";
            internal long Size;
        }

        /// <summary>The folders of one library: where its files were, and where they go.</summary>
        sealed class Places
        {
            internal string Library = "", DataFolder = "", Above = "", Id = "";
            internal string OldDir = "", OldStoreDir = "", NewDir = "", NewStoreDir = "";
            internal bool StoreMoves => !Same(OldStoreDir, NewStoreDir);
            /// <summary>The library was moved and went back, which is not a move that stopped.</summary>
            internal bool WentBack;
            internal string OldCatalog => Path.Combine(OldDir, Program.MoodsFileName);
            internal string NewCatalog => Path.Combine(NewDir, Program.MoodsFileName);
            internal string OldStore => Path.Combine(OldStoreDir, StoreLocation.FileName);
            internal string NewStore => Path.Combine(NewStoreDir, StoreLocation.FileName);
            internal string NotePath => Path.Combine(DataFolder, Note);
            /// <summary>Where MBXGO's file goes: into the data folder, or beside the store when that stays off a network drive.</summary>
            internal string NewMatch((string Old, string New) file)
                => Same(NewStoreDir, NewDir) ? Path.Combine(DataFolder, file.New) : Path.Combine(NewStoreDir, file.Old);
        }

        /// <param name="args">What was typed beside <see cref="Flag"/>.</param>
        internal static int Run(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Any(a => a is "--help" or "-h" or "/?")) { Console.WriteLine(Help); return 0; }
            var locks = new List<WriterLock>();
            var held = new List<FileStream>();
            Places? places = null;
            bool check = args.Contains("--check", StringComparer.OrdinalIgnoreCase);
            string? asked = null, stuck = "unavailable";
            try
            {
                var opts = Parse(args);
                bool dryRun = opts.ContainsKey("--dry-run"), back = opts.ContainsKey("--back"), prepare = opts.ContainsKey("--prepare"), json = opts.ContainsKey("--json");
                if (prepare && (back || dryRun)) throw Refuse("--prepare makes the new folder and nothing else. Use it alone.");
                if (check && (back || dryRun || prepare)) throw Refuse("--check only reads. Use it alone.");
                asked = opts.GetValueOrDefault("--library");
                WorkFolder.Configure(ExecutableHost.BaseDirectory);
                LibraryHome.Reset();
                var install = LibraryHome.Find(ExecutableHost.BaseDirectory, opts.GetValueOrDefault("--musicbee"), opts.GetValueOrDefault("--musicbee-storage"));
                if (install.Ambiguous) stuck = "ambiguous";
                if (install.Ambiguous) throw Refuse("More than one MusicBee matches this truedat. Name its folder with --musicbee. " + string.Join(" ", install.Warnings));
                if (install.Storage == null || install.Data == null)
                    throw Refuse("No MusicBee was found for this truedat. Name MusicBee's storage folder with --musicbee-storage.");

                string? moods = opts.GetValueOrDefault("--moods"), store = opts.GetValueOrDefault("--store");
                if (moods != null && !Same(Path.GetFileName(moods), Program.MoodsFileName)) throw Refuse($"--move-data moves a catalog named {Program.MoodsFileName}. {moods} is not.");
                if (store != null && !Same(Path.GetFileName(store), StoreLocation.FileName)) throw Refuse($"--move-data moves a store named {StoreLocation.FileName}. {store} is not.");
                string library = opts.GetValueOrDefault("--library") ?? TheLibrary(install, moods);
                asked = library;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var found = LibraryLocations.Resolve(install, library, moods, store, local);
                foreach (var warning in found.Warnings) Console.Error.WriteLine("  NOTE: " + warning);
                if (found.State == "ambiguous") stuck = "ambiguous";
                switch (found.State)
                {
                    case "disconnected": throw new StopException(Failure.Kind.SourceUnreachable, found.Reason);
                    case "ambiguous" or "unavailable": throw Refuse(found.Reason + " " + string.Join(" ", found.Warnings.Except(install.Warnings)));
                }

                var storeDir = StoreDirSetting();
                if (check)
                {
                    if (HubHolds(found, library, moods, install) is string inHub && install.Libraries.Length < 2) found = LibraryLocations.Resolve(install, library, inHub, store, local);
                    return Check(found, library, install.Storage, local, store == null ? storeDir : null, json);
                }
                if (back)
                {
                    if (found.State != "ready") throw Refuse($"{library} was not moved, so there is nothing to go back from.");
                    var note = ReadNote(found.DataFolder!);
                    places = PlacesOf(note, found.DataFolder!, install.Storage, library, local, storeDir);
                    if (!dryRun) Take(locks, "--move-data --back", places);
                    return Back(places, note, held, dryRun, json);
                }

                if (found.State == "ready") return Done(json, found, library, "This library is already in its data folder.");
                string? hub = HubCatalog(install.Storage);
                if (HubHolds(found, library, moods, install) != null)
                {
                    if (install.Libraries.Length > 1)
                        throw Refuse($"{library} has no catalog, and there is one in MBXHub's folder: {hub}. If it is this library's, add --moods \"{hub}\".");
                    Console.Error.WriteLine($"  NOTE: the library folder has no catalog. Moving the one in MBXHub's folder: {hub}");
                    moods = hub;
                    found = LibraryLocations.Resolve(install, library, moods, store, local);
                }
                if (found.State == "new") return Done(json, found, library, "This library has no TrueDat files to move.");
                {
                    // A move that stopped goes on in its own folder, with the id and the old folders saved there.
                    bool again = found.State == "copying";
                    var target = again ? found.ProposedFolder! : FirstFree(install.Data, library, found.ProposedFolder!);
                    var note = again ? ReadNote(target) : new JsonObject();
                    if (again && note["state"]?.GetValue<string>() != "copying")
                        throw Refuse($"{Path.Combine(target, Note)} has a state this truedat does not know. Update truedat, then try again.");
                    if (again) places = PlacesOf(note, target, install.Storage, library, local, storeDir);
                    else
                    {
                        var oldDir = Path.GetDirectoryName(found.Catalog!)!;
                        var id = StoreLocation.LibraryId(oldDir);
                        places = Fill(new Places
                        {
                            Library = library, DataFolder = target, Id = id, OldDir = oldDir,
                            OldStoreDir = store == null && storeDir != null ? Path.Combine(storeDir, id) : Path.GetDirectoryName(found.Store!)!,
                        }, install.Storage, local, store == null ? storeDir : null);
                    }
                    if (hub != null && !Same(hub, places.OldCatalog)) Console.Error.WriteLine($"  NOTE: MBXHub's folder has a catalog too, and it is not moved: {hub}");
                    return Forward(places, note, install, locks, held, dryRun, prepare, json);
                }
            }
            catch (StopException ex) { return Fail(ex.Kind, ex.Message); }
            catch (StoreException ex) { return Fail(Failure.Kind.StoreUnusable, ex.Message); }
            catch (Exception ex) when (DiskFull.Is(ex))
            {
                Console.Error.WriteLine(DiskFull.Report(new (string, string?)[] { ("the data folder", places?.DataFolder), ("the store", places?.NewStoreDir), ("the library folder", places?.OldDir) }, null));
                Console.Error.WriteLine("  The files in use are as they were.");
                return DiskFull.Exit;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidDataException or JsonException or InvalidOperationException or FormatException)
            { return Fail(Failure.Kind.Refused, ex.Message); }
            catch (SqliteException ex) { return Fail(Failure.KindOf(ex) ?? Failure.Kind.StoreUnusable, ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail(Failure.KindOf(ex) ?? Failure.Kind.CannotWrite, ex.Message); }
            finally
            {
                foreach (var file in held) file.Dispose();
                foreach (var one in locks) one.Dispose();
            }

            int Fail(Failure.Kind kind, string why)
            {
                if (check && args.Contains("--json", StringComparer.OrdinalIgnoreCase)) Console.WriteLine(Answer(asked, stuck, null, null, null, null, null, new List<string> { why.TrimEnd() }));
                Console.Error.WriteLine("Error: " + why.TrimEnd());
                return Failure.ExitFor(kind);
            }
        }

        // ---- check ---------------------------------------------------------------------------------------

        /// <summary>MBXHub's catalog, when it is the one a move would take: the library folder has neither a catalog nor a store.</summary>
        static string? HubHolds(LibraryPaths found, string library, string? moods, InstallationPaths install)
            => moods == null && found.State is not ("copying" or "ready") && CatalogArchive.CatalogFiles(found.Catalog!).Count == 0
                && !File.Exists(found.State == "new" ? Path.Combine(library, StoreLocation.FileName) : found.Store!) ? HubCatalog(install.Storage!) : null;

        /// <summary>What the library has in the place it uses now, for a comparison of before and after a move. Reads only: no lock is
        /// taken, and nothing is made or written. A count is null when it could not be read, never 0.</summary>
        static int Check(LibraryPaths found, string library, string storage, string local, string? storeDir, bool json)
        {
            var problems = new List<string>();
            int exit = 0;
            void Problem(Failure.Kind kind, string why)
            {
                problems.Add(why);
                int code = Failure.ExitFor(kind);   // a place that does not answer says the most, then the store
                if (exit == 0 || code == 3 || (code == 7 && exit != 3)) exit = code;
            }
            bool Answers(string path)
            {
                if (Path.GetPathRoot(path) is not string drive || Directory.Exists(drive)) return true;
                Problem(Failure.Kind.SourceUnreachable, $"{drive} does not answer, so {path} could not be read.");
                return false;
            }

            string state = found.State is "ready" or "copying" ? found.State : "none";
            string? folder = state == "ready" ? found.DataFolder : state == "copying" ? found.ProposedFolder : null;
            var note = folder == null ? null : ReadNote(folder);
            string? id = note?["id"]?.GetValue<string>();
            string catalog = found.Catalog!, store = found.Store!;
            if (storeDir != null) store = Path.Combine(storeDir, id ?? StoreLocation.LibraryId(Path.GetDirectoryName(catalog)!), StoreLocation.FileName);

            long? inCatalog = null, inStore = null, generation = null;
            bool catalogThere = false, storeThere = false, opens = false;
            if (Answers(catalog))
            {
                var files = CatalogArchive.CatalogFiles(catalog);
                catalogThere = files.Count > 0;
                try { if (catalogThere) inCatalog = CountTracks(files); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException or InvalidOperationException)
                { Problem(Failure.Kind.Refused, $"The catalog {catalog} could not be read: {ex.Message}"); }
            }
            bool storeKnown = Answers(store);
            if (storeKnown && File.Exists(store))
            {
                storeThere = true;
                string? why;
                try
                {
                    why = StoreProblem(store, db =>
                    {
                        inStore = long.Parse(db.ExecScalar("SELECT count(*) FROM track_copy p JOIN track_location l ON l.id = p.location_id WHERE l.state = 'present';")!);
                        generation = long.TryParse(db.ExecScalar($"SELECT value FROM store_meta WHERE key = '{StoreDal.GenerationKey}';"), out var g) ? g : 0;
                    });
                }
                catch (Exception ex) when (ex is SqliteException or StoreException or IOException or UnauthorizedAccessException) { why = $"The store {store} could not be opened: {ex.Message}"; }
                opens = why == null;
                if (why != null) { inStore = generation = null; storeKnown = false; Problem(Failure.Kind.StoreUnusable, why); }
            }
            else if (storeKnown && state == "ready" && (note!["files"] as JsonArray ?? new JsonArray()).Any(f => f?["by"]?.GetValue<string>() == Mine
                && Same(Path.GetFullPath(f["to"]!.GetValue<string>(), folder!), store)))
            {
                storeKnown = false;
                Problem(Failure.Kind.StoreUnusable, $"The store that was moved is not there: {store}");
            }

            // The catalog's count stands in only for a library that has no store, not for a store that cannot be read.
            long? tracks = storeThere ? inStore : storeKnown ? inCatalog : null;
            var litter = state == "ready" && note!["movedFrom"] != null ? Byproducts(PlacesOf(note, folder!, storage, library, local, storeDir)) : null;
            if (json)
            {
                Console.WriteLine(Answer(library, state, id, folder, tracks,
                    new JsonObject { ["path"] = catalog, ["present"] = catalogThere, ["tracks"] = inCatalog },
                    new JsonObject { ["path"] = store, ["present"] = storeThere, ["opens"] = opens, ["generation"] = generation, ["tracks"] = inStore }, problems, litter, DidGoBack(note)));
                return exit;
            }
            static string Count(long? n) => n == null ? "could not be read" : n == 1 ? "1 track" : $"{n:N0} tracks";
            Console.WriteLine($"  Library:  {library}");
            Console.WriteLine($"  Catalog:  {catalog} ({(catalogThere ? Count(inCatalog) : "not there")})");
            Console.WriteLine($"  Store:    {store} ({(storeThere ? Count(inStore) : "not there")})");
            Console.WriteLine(state switch
            {
                "ready" => "The library is in its data folder.",
                "copying" => DidGoBack(note) ? "The library went back to its old place. The old files are in use." : "A move was started and is not finished. The old files are still in use.",
                _ => "The library was not moved.",
            });
            if (litter?.Count > 0)
            {
                Console.WriteLine($"Old logs and backups that were not copied, {Size(litter.Sum(f => f.Length))}:");
                foreach (var file in litter) Console.WriteLine($"  {Size(file.Length),10}  {file.FullName}");
            }
            foreach (var one in problems) Console.Error.WriteLine("Error: " + one);
            return exit;
        }

        static string Answer(string? library, string? state, string? id, string? folder, long? tracks, JsonObject? catalog, JsonObject? store, List<string> problems, List<FileInfo>? litter = null, bool wentBack = false)
            => new JsonObject
            {
                ["version"] = 1, ["library"] = library, ["state"] = state, ["wentBack"] = wentBack, ["id"] = id, ["dataFolder"] = folder, ["tracks"] = tracks, ["catalog"] = catalog, ["store"] = store,
                ["oldByproducts"] = litter == null ? null : new JsonArray(litter.Select(f => (JsonNode?)new JsonObject { ["path"] = f.FullName, ["size"] = f.Length }).ToArray()),
                ["problems"] = new JsonArray(problems.Select(p => (JsonNode?)p).ToArray()),
            }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        /// <summary>The tracks of a catalog, one file or numbered parts. Parts are refused when the tracks in them, counted one by one, are not as many
        /// as they declare together.</summary>
        static long CountTracks(List<string> files)
        {
            var all = new HashSet<string>(PathComparer.Instance);
            long held = 0; long? declared = null;
            foreach (var path in files)
            {
                var here = new HashSet<string>(PathComparer.Instance); long tracks = 0; var numbers = new Dictionary<string, string?>();
                using var stream = Program.OpenCatalogToRead(path);
                if (!Program.StreamCatalog(stream, (name, _) => { here.Add(name); tracks++; }, numbers, onTracksStart: () => { here.Clear(); tracks = 0; })) throw new InvalidDataException($"{Path.GetFileName(path)} has no list of tracks.");
                held += tracks;
                declared ??= Program.RootCount(numbers, "totalTrackCount");
                all.UnionWith(here);
            }
            if (files.Count > 0 && declared is long total && total != held) throw new InvalidDataException($"its parts hold {held:N0} of {total:N0} tracks.");
            return all.Count;
        }

        // ---- forward -------------------------------------------------------------------------------------

        static int Forward(Places p, JsonObject note, InstallationPaths install, List<WriterLock> locks, List<FileStream> held, bool dryRun, bool prepare, bool json)
        {
            // This truedat has to find the folder it switches to. One that does not would go on with the old files and split the data.
            string? unfound = Same(LibraryHome.Installation()?.Data, install.Data) ? null
                : $"This truedat.exe would not find the moved files, because it is not in {install.TrueDat}. Run the one in that folder.";
            var rows = Rows(note, p);
            var items = Files(p.OldCatalog, p.OldStore, p.NewDir, p.NewStoreDir, p.StoreMoves, out var left);
            if (dryRun)
            {
                if (unfound != null) Console.Error.WriteLine("  NOTE: " + unfound);
                var room = NoRoom(items.Where(i => !Kept(i, rows)));
                if (room != null) Console.Error.WriteLine("  NOTE: " + room);
                Show(json, p, "dry-run", items, left, MatchesLeft(p, rows, read: false, note: note), new[] { unfound, room });
                return 0;
            }
            if (unfound != null) throw Refuse(unfound + " Nothing was changed.");
            Take(locks, Flag, p);

            Directory.CreateDirectory(p.DataFolder);
            note["version"] = 1; note["state"] = "copying"; note["library"] = Relative(p.Library, p.Above); note["id"] = p.Id;
            var from = note["movedFrom"] as JsonObject ?? new JsonObject();
            from["library"] = Relative(p.OldDir, p.Above);
            if (p.StoreMoves) from["store"] = Relative(p.OldStoreDir, p.Above); else from.Remove("store");
            if (!from.ContainsKey("startedUtc")) from["startedUtc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            if (from.Parent == null) note["movedFrom"] = from;
            Save(note, rows, p);
            if (prepare)
            {
                Show(json, p, "copying", items, left, MatchesLeft(p, rows, read: false, note: note), Array.Empty<string?>());
                return 0;
            }
            var waiting = MatchesLeft(p, rows, read: false, note: note);
            if (waiting.Count > 0) throw Refuse(MatchesFirst(p, waiting));

            WorkFolder.Begin(p.OldDir);
            var strays = WorkFolder.MoveBack(p.OldCatalog, p.OldStore).Held;
            if (strays.Count > 0) throw new StopException(Failure.Kind.CannotWrite, "Another program has these files open: " + string.Join(", ", strays));
            FoldStores(p.OldDir, p.OldStoreDir);
            items = Files(p.OldCatalog, p.OldStore, p.NewDir, p.NewStoreDir, p.StoreMoves, out left);

            // What an earlier try left that is not wanted now, or is no longer the same. Only a file that still is what its row says.
            foreach (var row in rows.Where(r => r.By == Mine).ToList())
            {
                var item = items.Find(i => Same(i.To, row.To));
                if (item != null && Kept(item, rows)) continue;
                if (File.Exists(row.To))
                {
                    if (new FileInfo(row.To).Length != row.Size || Sha(row.To) != row.Sha) throw Refuse($"{row.To} is not the file that was copied there. Move it away, then try again.");
                    File.Delete(row.To);
                }
                rows.Remove(row);
            }
            foreach (var item in items)
                if (File.Exists(item.To) && !rows.Any(r => Same(r.To, item.To))) throw Refuse($"{item.To} is already there and is not part of this move. Move it away, then try again.");

            foreach (var item in items) held.Add(Open(item.From));   // held until the switch: nobody changes an old file in between
            foreach (var item in items.Where(i => IsStoreFile(Path.GetFileName(i.From)) && Filled(i.From + "-wal")))
                throw new StopException(Failure.Kind.CannotWrite, $"Another program has {item.From} open. Close MusicBee, then try again.");
            foreach (var item in items.Where(i => File.Exists(i.To + TempSuffix))) File.Delete(item.To + TempSuffix);   // what a copy that was cut off left
            var full = NoRoom(items.Where(i => !Kept(i, rows)));
            if (full != null) throw new StopException(Failure.Kind.OutOfSpace, full + " Nothing was copied.");

            for (int n = 0; n < items.Count; n++)
            {
                var item = items[n]; var stream = held[n];
                string label = $"[{n + 1}/{items.Count}] {Path.GetFileName(item.From)} ({Size(item.Size)})";
                if (Kept(item, rows))
                {
                    var row = rows.First(r => Same(r.To, item.To));
                    if (Sha(stream) == row.Sha && Sha(item.To) == row.Sha) { Console.Error.WriteLine($"  {label} is already copied"); continue; }
                    File.Delete(item.To);
                }
                Console.Error.WriteLine($"  {label}");
                var temp = Copy(item, stream);
                rows.RemoveAll(r => Same(r.To, item.To));
                rows.Add(new Row { By = Mine, From = item.From, To = item.To, Size = item.Size, Sha = item.Sha! });
                Save(note, rows, p);
                File.Move(temp, item.To);
            }

            foreach (var item in items.Where(i => IsStoreFile(Path.GetFileName(i.To)))) CheckStore(item.To);
            waiting = MatchesLeft(p, rows, read: true, held, note);
            if (waiting.Count > 0) throw Refuse(MatchesFirst(p, waiting));

            note["state"] = "ready";
            Save(note, rows, p);
            LibraryHome.Reset();
            if (!Same(LibraryHome.Catalog(p.OldCatalog, out var refusal), p.NewCatalog))
            {
                note["state"] = "copying"; Save(note, rows, p);
                throw Refuse($"The copies are whole, but truedat did not find them, so the old files stay in use. {refusal}");
            }
            Log(p.NewDir, $"moved here from {p.OldDir}", items);
            Show(json, p, "ready", items, left, waiting, Array.Empty<string?>());
            return 0;
        }

        /// <summary>The catalogs MBXGO did not copy because they have to be built again, by full path.</summary>
        static List<string> ToRebuild(JsonObject? note, Places p)
            => (note?["rebuild"] as JsonArray ?? new JsonArray()).Select(f => Path.GetFullPath(f!.GetValue<string>(), p.Above)).ToList();

        static string MatchesFirst(Places p, List<string> waiting)
            => $"The old files are still in use. MBXGO has files here that it copies itself: {string.Join(", ", waiting)}.{Environment.NewLine}"
             + $"  First: mbxgo move-data --store \"{p.OldStore}\" --output \"{p.DataFolder}\"{Environment.NewLine}  Then run this command again.";

        /// <summary>MBXGO's files beside the old store that are not copied yet, or changed since. <paramref name="read"/> compares the
        /// contents, and holds each old file in <paramref name="held"/>. Not a catalog named in <c>rebuild</c>; the file of matches is
        /// the user's own work and is waited for whatever that says.</summary>
        static List<string> MatchesLeft(Places p, List<Row> rows, bool read, List<FileStream>? held = null, JsonObject? note = null)
        {
            var left = new List<string>();
            if (!p.StoreMoves) return left;
            var rebuild = ToRebuild(note, p);
            foreach (var file in MatchFiles)
            {
                string old = Path.Combine(p.OldStoreDir, file.Old);
                if (!File.Exists(old) || (file != MatchFiles[0] && rebuild.Any(f => Same(f, old)))) continue;
                var row = rows.Find(r => r.By != Mine && Same(r.From, old));
                bool same = row != null && File.Exists(row.To) && new FileInfo(old).Length == row.Size && new FileInfo(row.To).Length == row.Size;
                if (same && read) { var stream = Open(old); held?.Add(stream); same = Sha(stream) == row!.Sha && Sha(row.To) == row.Sha; if (held == null) stream.Dispose(); }
                if (!same) left.Add(file.Old);
            }
            return left;
        }

        // ---- back ----------------------------------------------------------------------------------------

        static int Back(Places p, JsonObject note, List<FileStream> held, bool dryRun, bool json)
        {
            if (note["movedFrom"] == null) throw Refuse("This library started in its data folder. There is no old place to go back to.");
            if (!Directory.Exists(p.OldDir)) throw new StopException(Failure.Kind.SourceUnreachable, $"The old folder is not there: {p.OldDir}");
            var rows = Rows(note, p);
            var gone = rows.Where(r => r.By == Mine && !File.Exists(r.From)
                && (Program.ClassifySideFile(Path.GetFileName(r.From), Program.MoodsFileName, "mbxmoods.mbxs", null, StoreLocation.FileName) == Program.SideFile.AlreadyCounted
                    || WorkFolder.IsCatalogPart(Path.GetFileName(r.From), Program.MoodsFileName))).Select(r => r.From).ToList();
            if (gone.Count > 0) throw Refuse("The old files were removed, so there is nothing to go back to: " + string.Join(", ", gone));

            foreach (var file in MatchFiles)
            {
                if (!p.StoreMoves) break;
                string now = p.NewMatch(file), old = Path.Combine(p.OldStoreDir, file.Old);
                if (!File.Exists(now) || (file != MatchFiles[0] && ToRebuild(note, p).Any(f => Same(f, now)))) continue;
                if (!File.Exists(old) || new FileInfo(old).Length != new FileInfo(now).Length || Sha(old) != Sha(now))
                    throw Refuse($"MBXGO's files changed since the move. The new files are still in use.{Environment.NewLine}"
                        + $"  First: mbxgo move-data --store \"{p.OldStore}\" --output \"{p.DataFolder}\" --back{Environment.NewLine}  Then run this command again.");
            }

            if (!dryRun) FoldStores(p.NewDir, p.NewStoreDir);
            var items = Files(p.NewCatalog, p.NewStore, p.OldDir, p.OldStoreDir, p.StoreMoves, out _);
            foreach (var item in items) if (rows.Find(r => r.By == Mine && Same(r.To, item.From)) is Row known) item.To = known.From;
            var copies = new List<(Item Item, FileStream Stream)>();
            var both = new List<string>();
            foreach (var item in items)
            {
                var stream = Open(item.From); held.Add(stream);
                item.Sha = Sha(stream);
                if (File.Exists(item.To))
                {
                    string old = Sha(item.To);
                    if (old == item.Sha) continue;
                    var row = rows.Find(r => r.By == Mine && Same(r.From, item.To));
                    if (row == null || row.Sha != old) { both.Add(item.To); continue; }
                }
                copies.Add((item, stream));
            }
            if (p.StoreMoves && Filled(p.OldStore + "-wal")) both.Add(p.OldStore + "-wal");
            if (both.Count > 0)
                throw Refuse("These old files changed after the move, so an older program is still using them: " + string.Join(", ", both)
                    + ". Nothing was changed, and the new files are still in use. Move the ones you do not want away, then try again.");
            CheckBack(p, rows, copies.Select(c => c.Item).ToList());
            var full = NoRoom(copies.Select(c => c.Item));
            if (dryRun)
            {
                if (full != null) Console.Error.WriteLine("  NOTE: " + full);
                Show(json, p, "dry-run-back", copies.Select(c => c.Item).ToList(), new List<string>(), new List<string>(), new[] { full });
                return 0;
            }
            if (full != null) throw new StopException(Failure.Kind.OutOfSpace, full + " Nothing was copied.");

            for (int n = 0; n < copies.Count; n++)
            {
                var (item, stream) = copies[n];
                Console.Error.WriteLine($"  [{n + 1}/{copies.Count}] {Path.GetFileName(item.From)} ({Size(item.Size)})");
                File.Move(Copy(item, stream), item.To, overwrite: true);
            }
            // A file the library no longer has, such as a part of a catalog that is one file now, would be read again. It is kept under
            // another name. A backup only takes up room and stays.
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            foreach (var row in rows.Where(r => r.By == Mine && !File.Exists(r.To) && File.Exists(r.From)))
            {
                var kind = Program.ClassifySideFile(Path.GetFileName(row.From), Program.MoodsFileName, "mbxmoods.mbxs", null, StoreLocation.FileName);
                if (kind is Program.SideFile.Backup or Program.SideFile.StoreBackup) continue;
                File.Move(row.From, $"{row.From}.moved-{stamp}");
            }

            rows.RemoveAll(r => r.By == Mine);
            rows.AddRange(items.Select(i => new Row { By = Mine, From = i.To, To = i.From, Size = i.Size, Sha = i.Sha! }));
            (note["movedFrom"] as JsonObject)?.Remove("startedUtc");
            note["state"] = "copying";
            Save(note, rows, p);
            Log(p.OldDir, $"moved back from {p.NewDir}", copies.Select(c => c.Item).ToList());
            Show(json, p, "back", copies.Select(c => c.Item).ToList(), new List<string>(), new List<string>(), Array.Empty<string?>());
            return 0;
        }

        /// <summary>Stops going back when a file it would put over an old one is damaged, or when the store, the catalog or a part of a
        /// catalog that was moved is gone: the old one may be the only good copy. Nothing is changed before this.</summary>
        static void CheckBack(Places p, List<Row> rows, List<Item> changed)
        {
            StopException Bad(Failure.Kind kind, string what, string now, string? old) => new StopException(kind, $"{what} Nothing was changed, and the new files are still in use."
                + (old != null && File.Exists(old) ? $"{Environment.NewLine}To go on from the old file, copy {old} to {now}, then try again." : ""));
            bool Moved(Func<string, bool> which) => rows.Any(r => r.By == Mine && which(r.To));

            if (!File.Exists(p.NewStore) && Moved(to => Same(to, p.NewStore)))
                throw Bad(Failure.Kind.StoreUnusable, $"The store that was moved is not there: {p.NewStore}.", p.NewStore, p.OldStore);
            // With a store the catalog can be gone on purpose (--no-publish), and a scan writes it again.
            if (!File.Exists(p.NewStore) && CatalogArchive.CatalogFiles(p.NewCatalog).Count == 0 && Moved(to => IsMainCatalog(Path.GetFileName(to))))
                throw Bad(Failure.Kind.Refused, $"The catalog that was moved is not there: {p.NewCatalog}.", p.NewCatalog, p.OldCatalog);

            // A catalog is tested as a set: a part that is gone leaves the others as they were. One written again with fewer files is whole.
            var mine = rows.Where(r => r.By == Mine && IsCatalog(r.To)).ToList();
            foreach (var set in mine.Select(r => r.To).Concat(changed.Select(c => c.From).Where(IsCatalog)).Select(CatalogOf).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var files = CatalogArchive.CatalogFiles(set);
                var gone = mine.Where(r => Same(CatalogOf(r.To), set) && !File.Exists(r.To)).ToList();
                var written = changed.Where(c => Same(CatalogOf(c.From), set)).ToList();
                if (files.Count == 0 || gone.Count + written.Count == 0) continue;
                try { CountTracks(files); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException or InvalidOperationException)
                {
                    // An old file goes only with the others of its time.
                    var (now, old) = written.Count == 0 && gone.Count == 1 ? (gone[0].To, gone[0].From) : gone.Count == 0 && files.Count == 1 ? (written[0].From, written[0].To) : (set, null);
                    throw Bad(Failure.Kind.Refused, $"The catalog {set} cannot be read: {ex.Message}"
                        + (gone.Count > 0 ? $" Not there: {string.Join(", ", gone.Select(r => r.To))}." : ""), now, old);
                }
            }

            foreach (var item in changed)
            {
                string name = Path.GetFileName(item.From); string? why = null;
                bool store = IsStoreFile(name);
                try
                {
                    if (store) { Console.Error.WriteLine($"  checking {name}"); why = StoreProblem(item.From); }
                    else if (IsCatalog(name) || !Same(Path.GetExtension(name), ".json") || name.StartsWith("mbxedges", StringComparison.OrdinalIgnoreCase)) continue;   // the edges file is written from the store
                    else { using var file = File.OpenRead(item.From); using var doc = JsonDocument.Parse(file, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
                }
                catch (Exception ex) when (ex is SqliteException or StoreException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException or InvalidOperationException)
                { why = ex.Message; }
                if (why != null) throw Bad(store ? Failure.Kind.StoreUnusable : Failure.Kind.Refused, $"{item.From} cannot be read: {why}", item.From, item.To);
            }
        }

        /// <summary>The library's catalog or one computer's of a <c>--chunk</c> scan, or a numbered part of either.</summary>
        static bool IsCatalog(string path) => Path.GetFileName(path).StartsWith("mbxmoods.", StringComparison.OrdinalIgnoreCase) && Same(Path.GetExtension(CatalogOf(path)), ".json");

        /// <summary>The catalog a file belongs to: its path without the number of a part.</summary>
        static string CatalogOf(string path)
            => Path.GetExtension(path) is { Length: > 1 } end && Program.TryCatalogPartNumber(end.Substring(1), out _) ? path.Substring(0, path.Length - end.Length) : path;

        static bool IsMainCatalog(string name) => Same(name, Program.MoodsFileName) || WorkFolder.IsCatalogPart(name, Program.MoodsFileName);

        // ---- the files -----------------------------------------------------------------------------------

        /// <summary>Every file of the library in its catalog's folder and its store's, with the place each one goes to: the catalog and
        /// all its numbered parts, the same for each <c>--chunk</c> computer, the store, records, lists, rules, snapshots and
        /// archives. By name, so any other file is left alone. Not a log or an automatic backup (<see cref="IsByproduct"/>). Not a playlist: MusicBee writes those, and they are read from the library
        /// folder after a move. <paramref name="left"/>: files whose name is taken by one beside the store in use.</summary>
        static List<Item> Files(string catalog, string store, string toDir, string toStoreDir, bool storeMoves, out List<string> left)
        {
            string dir = Path.GetDirectoryName(catalog)!, storeDir = Path.GetDirectoryName(store)!;
            var paths = ResetCommand.Collect(ResetCommand.Verb.Reset, catalog, store, null).Select(f => f.Path).ToList();
            if (Directory.Exists(dir))
                foreach (var path in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(path);
                    if (IsArchive(name) || IsShard(name)) paths.Add(path);
                }
            var items = new List<Item>(); left = new List<string>();
            // The store's own folder first: its record is the current one when an old one is beside the catalog.
            foreach (var path in paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => Same(Path.GetDirectoryName(f), storeDir) ? 0 : 1).ThenBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(path);
                if (Same(Path.GetExtension(name), ".m3u8") || Same(Path.GetExtension(name), ".m3u") || Same(Path.GetExtension(name), ".tmp")
                    || name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) || IsByproduct(name)) continue;
                bool inStoreDir = Same(Path.GetDirectoryName(path), storeDir);
                if (!storeMoves && inStoreDir && !Same(storeDir, dir)) continue;   // it stays where it is
                var to = Path.Combine(IsStoreFamily(name) && (storeMoves || Same(storeDir, dir)) ? toStoreDir : toDir, name);
                if (Same(to, path)) continue;
                if (items.Any(i => Same(i.To, to))) { left.Add(path); continue; }
                var info = new FileInfo(path);
                items.Add(new Item { From = path, To = to, Size = info.Length, Written = info.LastWriteTimeUtc });
            }
            return items;
        }

        /// <summary>The logs and automatic backups in the old folders. A move does not copy them, so they are named for whoever removes
        /// the old files. Null when the old folder is not there to look in.</summary>
        static List<FileInfo>? Byproducts(Places p)
        {
            if (!Directory.Exists(p.OldDir)) return null;
            return ResetCommand.Collect(ResetCommand.Verb.Reset, p.OldCatalog, p.OldStore, null).Select(f => f.Path)
                .Concat(Directory.EnumerateFiles(p.OldDir).Where(f => IsShard(Path.GetFileName(f)))).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(f => IsByproduct(Path.GetFileName(f)) && (p.StoreMoves || Same(Path.GetDirectoryName(f), p.OldDir)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Select(f => new FileInfo(f)).ToList();
        }

        /// <summary>A log, an automatic backup, or a copy kept of a damaged file: it only takes up room, so a move does not copy it.</summary>
        static bool IsByproduct(string name) => name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || new[] { ".bak.", ".corrupt.", ".damaged." }.Any(mark => name.Contains(mark, StringComparison.OrdinalIgnoreCase))
            || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase);

        static bool IsArchive(string name) => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            && (name.StartsWith("mbxmoods-snapshot-", StringComparison.OrdinalIgnoreCase) || name.StartsWith(ResetCommand.ArchivePrefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(ResetCommand.ClearArchivePrefix, StringComparison.OrdinalIgnoreCase));

        /// <summary>A file one computer of a <c>--chunk</c> scan wrote: <c>mbxmoods.HOST.json</c> and its parts, <c>truedat.HOST.db</c>.</summary>
        static bool IsShard(string name)
            => !name.EndsWith(WriterLock.Suffix, StringComparison.OrdinalIgnoreCase)
            && (name.StartsWith("mbxmoods.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("mbxedges.", StringComparison.OrdinalIgnoreCase)
                || (name.StartsWith("truedat.", StringComparison.OrdinalIgnoreCase) && (IsStoreFile(name) || name.Contains(".db.", StringComparison.OrdinalIgnoreCase))));

        static bool IsStoreFile(string name) => name.StartsWith("truedat.", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            && !name.Contains(".bak.", StringComparison.OrdinalIgnoreCase) && !name.Contains(".damaged.", StringComparison.OrdinalIgnoreCase);

        /// <summary>The store and what is kept beside it: its backups and its records.</summary>
        static bool IsStoreFamily(string name) => IsStoreFile(name) || (name.StartsWith("truedat.", StringComparison.OrdinalIgnoreCase) && name.Contains(".db.", StringComparison.OrdinalIgnoreCase))
            || (name.StartsWith("store-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

        /// <summary>Puts what a store's log still holds into the store, so that its file by itself is the whole store.</summary>
        static void FoldStores(params string[] folders)
        {
            foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
                foreach (var store in Directory.GetFiles(folder, "truedat*.db").Where(f => IsStoreFile(Path.GetFileName(f))))
                {
                    if (Filled(store + "-wal") || Filled(store + "-journal")) using (SqliteDb.Open(store, create: false)) { }
                    if (Filled(store + "-wal") || Filled(store + "-journal"))
                        throw new StopException(Failure.Kind.CannotWrite, $"Another program has {store} open. Close MusicBee, then try again.");
                }
        }

        static bool Filled(string path) { var info = new FileInfo(path); return info.Exists && info.Length > 0; }

        static void CheckStore(string store)
        {
            Console.Error.WriteLine($"  checking {Path.GetFileName(store)}");
            if (StoreProblem(store) is string why) throw new StoreException(why + " The old files are still in use.");
        }

        /// <summary>What is wrong with a store, or null when it opens and passes its test. <paramref name="read"/> then reads from it.</summary>
        static string? StoreProblem(string store, Action<SqliteDb>? read = null)
        {
            using var db = SqliteDb.OpenReadOnly(store, leaveNoSideFiles: true);
            int schema = SchemaMigrator.ReadVersion(db);
            if (schema <= 0 || schema > StoreSchema.CurrentVersion)
                return $"{Path.GetFileName(store)} is not a store this truedat can read.";
            var answer = db.ExecScalar("PRAGMA quick_check;");
            if (!string.Equals(answer, "ok", StringComparison.OrdinalIgnoreCase))
                return $"{Path.GetFileName(store)} is damaged ({answer}).";
            read?.Invoke(db);
            return null;
        }

        /// <summary>Is the copy of an earlier try there, as large and as old as the file is now? Its content is compared before it is
        /// taken as copied.</summary>
        static bool Kept(Item item, List<Row> rows)
        {
            var row = rows.Find(r => r.By == Mine && Same(r.To, item.To) && Same(r.From, item.From));
            var there = new FileInfo(item.To);
            return row != null && there.Exists && row.Size == item.Size && there.Length == item.Size && there.LastWriteTimeUtc == item.Written;
        }

        /// <summary>Open for reading, with no other program able to change it meanwhile.</summary>
        static FileStream Open(string path)
        {
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan); }
            catch (Exception ex) when (Program.IsSharingViolation(ex))
            { throw new StopException(Failure.Kind.CannotWrite, $"Another program has {path} open. Close MusicBee, then try again."); }
        }

        const int Block = 4 << 20;

        static string Sha(string path) { using var file = Open(path); return Sha(file); }

        static string Sha(FileStream file)
        {
            file.Position = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[(int)Math.Min(Block, Math.Max(4096, file.Length))];
            for (int read; (read = file.Read(buffer, 0, buffer.Length)) > 0;) hash.AppendData(buffer, 0, read);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        /// <summary>Copies the file under a temporary name beside its new place, reads the copy back and compares. Returns that name.</summary>
        static string Copy(Item item, FileStream from)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(item.To)!);
            var temp = item.To + TempSuffix;
            from.Position = 0;
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var to = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan))
                {
                    to.SetLength(item.Size);
                    var buffer = new byte[(int)Math.Min(Block, Math.Max(4096, item.Size))];
                    long done = 0; int said = 0;
                    for (int read; (read = from.Read(buffer, 0, buffer.Length)) > 0;)
                    {
                        hash.AppendData(buffer, 0, read);
                        to.Write(buffer, 0, read);
                        done += read;
                        int quarter = item.Size >= 256L << 20 ? (int)(done * 4 / item.Size) : 0;
                        if (quarter > said && quarter < 4) { said = quarter; Console.Error.WriteLine($"      {quarter * 25}%"); }
                    }
                    if (done != item.Size) throw new IOException($"{item.From} changed while it was copied.");
                    to.Flush(true);
                }
                item.Sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            catch { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } throw; }
            File.SetLastWriteTimeUtc(temp, item.Written);
            if (Sha(temp) != item.Sha) { File.Delete(temp); throw new IOException($"The copy of {item.From} is not the same as the file. The files in use are as they were."); }
            return temp;
        }

        /// <summary>What to say when a drive has too little room for the files, or null. A share whose room cannot be read is not judged.</summary>
        static string? NoRoom(IEnumerable<Item> items)
        {
            foreach (var drive in items.GroupBy(i => Path.GetPathRoot(i.To)!, StringComparer.OrdinalIgnoreCase))
            {
                long need = drive.Sum(i => i.Size) + (64L << 20), free;
                try { free = new DriveInfo(drive.Key).AvailableFreeSpace; } catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { continue; }
                if (_freeForTest is long test) free = test;
                if (free < need) return $"{drive.Key} has {Size(free)} free and the copies need {Size(need)}.";
            }
            return null;
        }

        static long? _freeForTest => long.TryParse(Environment.GetEnvironmentVariable("TRUEDAT_SELFTEST_FREE"), out var n) ? n : null;

        // ---- library.json --------------------------------------------------------------------------------

        static JsonObject ReadNote(string folder)
            => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, Note)))?.AsObject() ?? throw Refuse($"{Path.Combine(folder, Note)} is empty.");

        static Places PlacesOf(JsonObject note, string folder, string storage, string library, string local, string? storeDir)
        {
            var from = note["movedFrom"] as JsonObject;
            string above = Path.GetDirectoryName(storage) ?? storage, id = note["id"]!.GetValue<string>();
            string oldDir = from?["library"]?.GetValue<string>() is string text ? Path.GetFullPath(text, above) : library;
            var p = Fill(new Places { Library = library, DataFolder = folder, Id = id, OldDir = oldDir, WentBack = DidGoBack(note) }, storage, local, null);
            // With no old store folder in the record the store is where it was: in --store-dir, or on this computer for a network drive.
            if (from?["store"]?.GetValue<string>() is string store) p.OldStoreDir = Path.GetFullPath(store, above);
            else p.OldStoreDir = p.NewStoreDir = storeDir != null ? Path.Combine(storeDir, id) : p.NewStoreDir;
            return p;
        }

        static Places Fill(Places p, string storage, string local, string? storeDir)
        {
            p.Above = Path.GetDirectoryName(storage) ?? storage;
            p.NewDir = Path.Combine(p.DataFolder, "truedat");
            p.NewStoreDir = storeDir != null ? p.OldStoreDir : StoreFolder(p.DataFolder, p.Id, local, StoreLocation.IsNetworkPath);
            return p;
        }

        /// <summary>The folder of a moved library's store: in its data folder, or on this computer when that is on a network drive.</summary>
        internal static string StoreFolder(string dataFolder, string id, string local, Func<string, bool> network)
            => network(dataFolder) ? Path.Combine(local, "truedat", id) : Path.Combine(dataFolder, "truedat");

        /// <summary>Going back takes the start time out of library.json, and a new move writes it again.</summary>
        static bool DidGoBack(JsonObject? note) => note?["movedFrom"] is JsonObject from && !from.ContainsKey("startedUtc") && note["state"]?.GetValue<string>() != "ready";

        static List<Row> Rows(JsonObject note, Places p)
        {
            var rows = new List<Row>();
            foreach (var node in note["files"] as JsonArray ?? new JsonArray())
                if (node is JsonObject row)
                    rows.Add(new Row
                    {
                        By = row["by"]!.GetValue<string>(), Sha = row["sha256"]!.GetValue<string>(), Size = row["size"]!.GetValue<long>(),
                        From = Path.GetFullPath(row["from"]!.GetValue<string>(), p.Above), To = Path.GetFullPath(row["to"]!.GetValue<string>(), p.DataFolder),
                    });
            return rows;
        }

        /// <summary>Saves library.json in one step. truedat's rows are written new; every other row and field stays as it is.</summary>
        static void Save(JsonObject note, List<Row> rows, Places p)
        {
            var files = new JsonArray();
            foreach (var node in note["files"] as JsonArray ?? new JsonArray())
                if (node is JsonObject other && other["by"]?.GetValue<string>() != Mine) files.Add(other.DeepClone());
            foreach (var row in rows.Where(r => r.By == Mine))
                files.Add(new JsonObject { ["by"] = Mine, ["from"] = Relative(row.From, p.Above), ["to"] = Relative(row.To, p.DataFolder), ["size"] = row.Size, ["sha256"] = row.Sha });
            note["files"] = files;
            SaveJson(note, p.NotePath + ".tmp", p.NotePath);
        }

        /// <summary>Saves a library.json in one step, by way of <paramref name="temp"/> beside it.</summary>
        internal static void SaveJson(JsonObject note, string temp, string path)
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(note.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
                file.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>A path as library.json holds it: from <paramref name="root"/> when it is inside, else the full path.</summary>
        internal static string Relative(string path, string root)
        {
            var relative = Path.GetRelativePath(root, path);
            return Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(@"..\", StringComparison.Ordinal) ? path : relative;
        }

        /// <summary>The folder for a library that has none: the proposed one, or an earlier name that is an empty folder, which is what a
        /// move that stopped before its first save leaves.</summary>
        internal static string FirstFree(string root, string library, string proposed)
        {
            var leaf = Path.GetFileName(library.TrimEnd('\\'));
            if (string.IsNullOrEmpty(leaf)) leaf = "Library";
            for (int n = 1; ; n++)
            {
                var folder = Path.Combine(root, n == 1 ? leaf : $"{leaf}-{n}");
                if (Same(folder, proposed)) return proposed;
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) return folder;
            }
        }

        // ---- which library -------------------------------------------------------------------------------

        static string TheLibrary(InstallationPaths install, string? moods)
        {
            if (install.Libraries.Length == 1) return install.Libraries[0];
            if (moods == null && install.Libraries.Length == 0)
            {
                var catalog = Program.ResolveMoodsCatalog(null, null, out var refusal);
                if (refusal != null) throw Refuse(refusal);
                var folder = Path.GetDirectoryName(Path.GetFullPath(catalog!))!;
                folder = LibraryHome.LibraryFolder(folder) ?? folder;
                if (LibraryHome.IsLibraryFolder(folder)) return folder;
            }
            throw Refuse("Name the library folder: truedat --move-data \"<library folder>\"."
                + (install.Libraries.Length > 1 ? " This MusicBee has: " + string.Join(", ", install.Libraries) : ""));
        }

        static string? HubCatalog(string storage)
        {
            var path = Path.Combine(storage, "MBXHub", Program.MoodsFileName);
            return CatalogArchive.CatalogFiles(path).Count > 0 ? path : null;
        }

        /// <summary>The folder config <c>store-dir</c> names. A store kept there stays there.</summary>
        static string? StoreDirSetting()
        {
            var config = TruedatConfig.Load(ExecutableHost.BaseDirectory);
            if (config.Errors.Count > 0) throw Refuse(config.Errors[0]);
            return config.Values.TryGetValue("store-dir", out var dir) ? Path.GetFullPath(dir) : null;
        }

        static void Take(List<WriterLock> locks, string doing, Places p)
        {
            foreach (var guarded in new[] { p.OldCatalog, p.OldStore, p.NewCatalog, p.NewStore }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(Path.GetDirectoryName(guarded))) continue;
                var one = WriterLock.TryTake(guarded, doing, DateTime.UtcNow.ToString("o"), out var outcome, out var holder, out var why);
                if (one != null) locks.Add(one);
                else if (outcome == WriterLock.Outcome.Busy) throw new StopException(Failure.Kind.CannotWrite, WriterLock.BusyMessage(guarded, holder));
                else throw new StopException(Failure.Kind.CannotWrite, $"Cannot lock {guarded}: {why}");
            }
        }

        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // ---- what it says --------------------------------------------------------------------------------

        static int Done(bool json, LibraryPaths found, string library, string say)
        {
            if (json) Console.WriteLine(new JsonObject { ["version"] = 1, ["library"] = library, ["state"] = found.State, ["dataFolder"] = found.State == "ready" ? found.DataFolder : null, ["files"] = new JsonArray(), ["bytes"] = 0 }.ToJsonString());
            else Console.WriteLine(say + (found.State == "ready" ? " " + found.DataFolder : ""));
            return 0;
        }

        static void Show(bool json, Places p, string state, List<Item> items, List<string> left, List<string> matches, IEnumerable<string?> problems)
        {
            long bytes = items.Sum(i => i.Size);
            if (json)
            {
                static JsonArray List(IEnumerable<string?> values) => new JsonArray(values.Where(v => v != null).Select(v => (JsonNode?)v).ToArray());
                Console.WriteLine(new JsonObject
                {
                    ["version"] = 1, ["library"] = p.Library, ["state"] = state, ["dataFolder"] = p.DataFolder,
                    ["oldCatalog"] = p.OldCatalog, ["oldStore"] = p.OldStore, ["catalog"] = p.NewCatalog, ["store"] = p.NewStore,
                    ["files"] = new JsonArray(items.Select(i => (JsonNode?)new JsonObject { ["from"] = i.From, ["to"] = i.To, ["size"] = i.Size }).ToArray()),
                    ["bytes"] = bytes, ["wentBack"] = state == "back" || (state == "dry-run" && p.WentBack), ["left"] = List(left), ["mbxgo"] = List(matches), ["problems"] = List(problems),
                }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                return;
            }
            bool back = state is "back" or "dry-run-back";
            Console.WriteLine($"  Library:  {p.Library}");
            Console.WriteLine($"  From:     {(back ? p.NewDir : p.OldDir)}");
            Console.WriteLine($"  To:       {(back ? p.OldDir : p.NewDir)}");
            if (p.StoreMoves && !Same(p.NewStoreDir, p.NewDir)) Console.WriteLine($"  Store:    {(back ? p.OldStoreDir : p.NewStoreDir)}");
            if (state is "dry-run" or "dry-run-back" or "copying")
                foreach (var item in items) Console.WriteLine($"  {Size(item.Size),10}  {item.From}");
            foreach (var one in left) Console.WriteLine($"  Not copied, the store's own folder has a newer one: {one}");
            if (matches.Count > 0) Console.WriteLine($"  MBXGO copies its own files: {string.Join(", ", matches)}{Environment.NewLine}  mbxgo move-data --store \"{p.OldStore}\" --output \"{p.DataFolder}\"");
            Console.WriteLine(state switch
            {
                "dry-run" => $"{items.Count} files, {Size(bytes)}, would be copied. Nothing was changed.",
                "dry-run-back" => $"{items.Count} files, {Size(bytes)}, changed since the move and would be copied back. Nothing was changed.",
                "copying" => "The new folder is ready for the copies. The old files are still in use.",
                "back" => $"Back in the old place. {items.Count} files, {Size(bytes)}, had changed and were copied back.",
                _ => $"Moved. {items.Count} files, {Size(bytes)}, copied and checked. The old files are no longer used and can be removed."
                    + $"{Environment.NewLine}To go back: truedat --move-data \"{p.Library}\" --back",
            });
        }

        static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):0.0} MB" : $"{(bytes + 1023) / 1024} KB";

        /// <summary>Adds the move to truedat.log in the folder that is in use now. Not being able to is no reason to fail.</summary>
        static void Log(string folder, string what, List<Item> items)
        {
            try
            {
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                File.AppendAllLines(Path.Combine(folder, ResetCommand.LogFileName),
                    new[] { $"{stamp}  --move-data: {what}" }.Concat(items.Select(i => $"    {i.From} -> {i.To} ({i.Size} bytes, sha256 {i.Sha ?? "as copied before"})")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"  NOTE: the move could not be written to {ResetCommand.LogFileName} ({ex.Message})"); }
        }

        static Dictionary<string, string> Parse(string[] args)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i].ToLowerInvariant(), value = "";
                bool positional = !key.StartsWith('-');
                if (positional) key = "--library";
                if (key is not ("--dry-run" or "--back" or "--prepare" or "--check" or "--json"))
                {
                    if (key is not ("--library" or "--moods" or "--store" or "--musicbee" or "--musicbee-storage"))
                        throw Refuse($"Unknown option '{args[i]}' for --move-data. See truedat --move-data --help.");
                    if (!positional) i++;
                    if (i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal)) throw Refuse($"Missing value for {key}.");
                    value = InstallationLocations.Normalize(Path.GetFullPath(args[i]));
                    if (key == "--moods" && Directory.Exists(value)) value = Path.Combine(value, Program.MoodsFileName);
                }
                if (!result.TryAdd(key, value)) throw Refuse($"{key} is there twice.");
            }
            return result;
        }
    }
}
