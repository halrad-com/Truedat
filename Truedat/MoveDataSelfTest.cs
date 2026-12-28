using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bee = Truedat.LibraryHomeSelfTest.Bee;

namespace Truedat
{
    /// <summary><see cref="MoveData"/> through the command line, on portable MusicBees made of small files: what is copied, when the
    /// new place is used, what stops a move, going on after a stop, and going back.</summary>
    internal static class MoveDataSelfTest
    {
        const string Free = "TRUEDAT_SELFTEST_FREE";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Move data: a library's files are copied, checked and switched to in one step, and back");
            var root = Path.Combine(SelfTestTemp.Root, "move-" + Guid.NewGuid().ToString("N"));
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "move data: " + what); }
            try
            {
                foreach (var test in new Action<string, Action<bool, string>>[] { Moves, Parts, Stopped, Stops, Matches, Back, BackFromBad, BackFromParts, WentBack, Refusals, Which, Checks, Scans })
                    try { test(root, Check); }
                    catch (Exception ex) { Check(false, $"{test.Method.Name} threw {ex}"); }
            }
            finally
            {
                Environment.SetEnvironmentVariable(Free, null);
                if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } }
            }
        }

        // ---- helpers -------------------------------------------------------------------------------------

        static int Move(Bee bee, string args, out string text, string? cwd = null)
        {
            text = SmfmCaptureSelfTest.Child(bee.Exe, cwd ?? bee.Folder, MoveData.Flag + " " + args, out int exit, out _);
            return exit;
        }

        static JsonObject Json(Bee bee, string args)
        {
            SmfmCaptureSelfTest.Child(bee.Exe, bee.Folder, MoveData.Flag + " --json " + args, out _, out string stdout, out _);
            return JsonNode.Parse(stdout)!.AsObject();
        }

        static string NotePath(Bee bee, string folder = "Library") => Path.Combine(bee.Storage, "waxmatter", folder, "library.json");
        static JsonObject Note(Bee bee, string folder = "Library") => JsonNode.Parse(File.ReadAllText(NotePath(bee, folder)))!.AsObject();
        static void Edit(Bee bee, Action<JsonObject> change) { var note = Note(bee); change(note); File.WriteAllText(NotePath(bee), note.ToJsonString()); }
        static string State(Bee bee) => (string)Note(bee)["state"]!;
        static string New(Bee bee, string name) => Path.Combine(bee.Data, "truedat", name);
        static string Old(Bee bee, string name) => Path.Combine(bee.Library, name);
        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static string InUse(Bee bee) => bee.At("catalog", "", out _, out _);

        /// <summary>Every file under a folder with its content and time, to see that nothing changed.</summary>
        static Dictionary<string, string> Snap(string folder) => !Directory.Exists(folder) ? new Dictionary<string, string>()
            : Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f),
                f => Store.StoreTransfer.Sha256File(f) + File.GetLastWriteTimeUtc(f).Ticks, StringComparer.OrdinalIgnoreCase);

        static bool Equal(Dictionary<string, string> a, Dictionary<string, string> b) => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

        static readonly string[] Ours =
        {
            "mbxmoods.json", "truedat.db", "mbxmoods-review.json", "mbxmoods-exclude.json", "mbxmoods-errors.csv", "mbxmoods.BOXA.json",
            "mbxmoods.BOXB.json.1", "mbxmoods.BOXB.json.2", "truedat.BOXA.db", "mbxmoods-snapshot-20260101-000000.zip", "mbxmoods-reset-20260101-000000.zip",
            "mbxmoods-scan-20260101-1.txt",
        };
        /// <summary>Not moved: other programs' files, and logs and automatic backups, which only take up room.</summary>
        static readonly string[] Theirs = { "truedat.log", "mbxmoods.json.bak.20260101-000000.zip", "truedat.db.bak.v7.20260101", "truedat.BOXA.db.bak.v7.20260101",
            "truedat.db.damaged.20260101-000000.db", "mbxmoods.json.corrupt.20260101.000000", "notes.txt", "mbxmoods-exclude.m3u8", "truedat.db-shm", "mbxmoods-schema.json", "waxmatter.txt", "MusicBee3Settings.ini" };

        /// <summary>A library with a store and one of each kind of file.</summary>
        static Bee Full(string root, string name)
        {
            var bee = new Bee(root, name, null);
            bee.Run($"--store-import --moods \"{bee.Old}\" --store \"{Old(bee, "truedat.db")}\"", out int exit, out var err);
            if (exit != 0) throw new InvalidOperationException($"no store was made (exit {exit}) {err}");
            File.Copy(Old(bee, "truedat.db"), Old(bee, "truedat.BOXA.db"));
            foreach (var file in Ours.Concat(Theirs))
                if (!File.Exists(Old(bee, file))) File.WriteAllText(Old(bee, file), file == "mbxmoods-review.json" ? "{\"version\":1,\"records\":[]}" : file == "mbxmoods-exclude.json" ? "{}" : file);
            File.Delete(Old(bee, "truedat.db-shm"));
            return bee;
        }

        // ---- the cases -----------------------------------------------------------------------------------

        static void Moves(string root, Action<bool, string> check)
        {
            var bee = Full(root, "plain");
            var before = Snap(bee.Folder);
            var dry = Json(bee, "--dry-run");
            var listed = dry["files"]!.AsArray().Select(f => Path.GetFileName((string)f!["from"]!)).ToList();
            check(Equal(before, Snap(bee.Folder)), "--dry-run changes nothing");
            check(Ours.All(f => listed.Contains(f)) && !Theirs.Any(f => listed.Contains(f)),
                $"and lists the library's files, and no other: missing {string.Join(", ", Ours.Except(listed))}; extra {string.Join(", ", listed.Intersect(Theirs))}");
            check((long)dry["bytes"]! == dry["files"]!.AsArray().Sum(f => new FileInfo((string)f!["from"]!).Length) && Same((string)dry["dataFolder"]!, bee.Data),
                "with their size and the new folder");

            before = Snap(bee.Library);
            int exit = Move(bee, "", out var text);
            var after = Snap(bee.Library);
            check(exit == 0 && State(bee) == "ready", $"a move ends with the new place in use (exit {exit}) {text}");
            check(before.All(p => after.TryGetValue(p.Key, out var v) && v == p.Value), "every old file is as it was");
            var made = Snap(Path.Combine(bee.Data, "truedat"));
            check(listed.All(f => made.TryGetValue(f, out var v) && v == before[f]), "every copy has the content and time of its file");
            check(!made.Keys.Any(f => f.EndsWith(".copying", StringComparison.Ordinal) || f.EndsWith(".lock", StringComparison.Ordinal)), "and no temporary file stays: " + string.Join(", ", made.Keys));
            check(Same(InUse(bee), New(bee, "mbxmoods.json")) && Same(bee.At("store", "", out _, out _), New(bee, "truedat.db")), "the commands use the new catalog and store");
            bee.Run("--stats", out exit, out var err);
            check(exit == 0, $"and read them (exit {exit}) {err}");

            var note = Note(bee);
            check((string)note["library"]! == "Library" && (string)note["movedFrom"]!["library"]! == "Library" && (string)note["movedFrom"]!["store"]! == "Library"
                && (string)note["id"]! == Store.StoreLocation.LibraryId(bee.Library), "library.json has the library, its id and the old folders, relative to MusicBee: " + note.ToJsonString());
            check(note["files"]!.AsArray().Any(f => (string)f!["from"]! == @"Library\mbxmoods.json" && (string)f["to"]! == @"truedat\mbxmoods.json" && (string)f["by"]! == "truedat"
                && (string)f["sha256"]! == Store.StoreTransfer.Sha256File(bee.Old)), "and a row with the SHA-256 for each file");

            var state = Snap(bee.Data);
            check(Move(bee, "", out text) == 0 && Equal(state, Snap(bee.Data)), "a second move has nothing to do: " + text);

            // The folder above MusicBee can move, and the drive letter with it.
            var elsewhere = Path.Combine(root, "carried"); Directory.Move(bee.Folder, elsewhere);
            var stats = SmfmCaptureSelfTest.Child(Path.Combine(elsewhere, "AppData", "truedat", Path.GetFileName(bee.Exe)), elsewhere, "--no-config --paths --json", out exit, out _);
            check(exit == 0 && stats.Contains(JsonEncodedText.Encode(Path.Combine(elsewhere, "AppData", "waxmatter", "Library", "truedat", "mbxmoods.json")).ToString(), StringComparison.OrdinalIgnoreCase),
                $"a portable MusicBee carried to another folder finds its moved library (exit {exit}) {stats}");
        }

        /// <summary>A large catalog is numbered parts and no mbxmoods.json.</summary>
        static void Parts(string root, Action<bool, string> check)
        {
            var bee = new Bee(root, "parts", null);
            File.Move(bee.Old, bee.Old + ".1");
            LibraryHomeSelfTest.Catalog(bee.Old + ".2", "second.mp3", "third.mp3");
            int exit = Move(bee, "", out var text);
            check(exit == 0 && File.Exists(New(bee, "mbxmoods.json.1")) && File.Exists(New(bee, "mbxmoods.json.2")) && !File.Exists(New(bee, "mbxmoods.json")),
                $"a catalog in parts is moved, every part (exit {exit}) {text}");
            var report = bee.Run($"--duplicates --moods \"{bee.Old}\"", out exit, out var err);
            check(exit == 0 && report.Contains("across 3 entries"), $"and is read from its parts (exit {exit}) {err}{report}");

            // The catalog is one file now. The old parts would be read beside it.
            foreach (var part in new[] { ".1", ".2" }) File.Delete(New(bee, "mbxmoods.json" + part));
            LibraryHomeSelfTest.Catalog(New(bee, "mbxmoods.json"), "one.mp3");
            exit = Move(bee, "--back", out text);
            check(exit == 0 && File.ReadAllText(bee.Old).Contains("one.mp3") && !File.Exists(bee.Old + ".1") && !File.Exists(bee.Old + ".2")
                && Directory.GetFiles(bee.Library, "mbxmoods.json.?.moved-*").Length == 2, $"going back with one catalog file puts the old parts aside (exit {exit}) {text}");
        }

        /// <summary>A move that ended early goes on: in the same folder, with what is already whole.</summary>
        static void Stopped(string root, Action<bool, string> check)
        {
            var bee = Full(root, "stopped");
            int exit = Move(bee, "--prepare", out var text);
            check(exit == 0 && State(bee) == "copying" && Same(InUse(bee), bee.Old) && !Directory.Exists(Path.Combine(bee.Data, "truedat")),
                $"--prepare makes the folder and its library.json, and the old files stay in use (exit {exit}) {text}");
            Edit(bee, n => { n["later"] = "kept"; n["movedFrom"]!["also"] = 1; });
            exit = Move(bee, "", out text);
            check(exit == 0 && (string?)Note(bee)["later"] == "kept" && (int?)Note(bee)["movedFrom"]!["also"] == 1 && State(bee) == "ready", $"the move goes on from there and keeps fields it does not know (exit {exit}) {text}");

            // As after a power cut: not ready, one copy damaged, one gone, one half made.
            Edit(bee, n => n["state"] = "copying");
            var spoiled = New(bee, "mbxmoods-errors.csv"); var time = File.GetLastWriteTimeUtc(spoiled);
            File.WriteAllText(spoiled, new string('x', (int)new FileInfo(spoiled).Length)); File.SetLastWriteTimeUtc(spoiled, time);
            File.Delete(New(bee, "mbxmoods-review.json"));
            File.WriteAllText(New(bee, "mbxmoods-review.json.copying"), "half");
            check(Same(InUse(bee), bee.Old), "a move that stopped leaves the old files in use");
            exit = Move(bee, "", out text);
            check(exit == 0 && text.Contains("truedat.db (") && text.Contains("already copied") && File.ReadAllText(spoiled) == "mbxmoods-errors.csv"
                && File.Exists(New(bee, "mbxmoods-review.json")) && !File.Exists(New(bee, "mbxmoods-review.json.copying")),
                $"run again, it keeps the whole copies and makes the others again (exit {exit}) {text}");
            check(!Directory.Exists(bee.Data + "-2"), "in the same folder");

            Edit(bee, n => n["state"] = "copying");
            LibraryHomeSelfTest.Catalog(bee.Old, "changed.mp3");
            File.Delete(Old(bee, "mbxmoods-errors.csv"));
            // The store is behind the catalog now, which is a scan's business and not the move's.
            exit = Move(bee, "", out text);
            check(exit == 0 && File.ReadAllText(bee.Moved).Contains("changed.mp3") && !File.Exists(spoiled), $"an old file that changed is copied again, and the copy of one that is gone goes (exit {exit}) {text}");

            Edit(bee, n => { n["state"] = "copying"; n["files"]!.AsArray().Clear(); });
            exit = Move(bee, "", out text);
            check(exit == Failure.RefusedExit && File.ReadAllText(bee.Moved).Contains("changed.mp3") && text.Contains("is already there"), $"a file that library.json does not list is not written over (exit {exit}) {text}");
        }

        /// <summary>What ends a move, each with the old files as they were and in use.</summary>
        static void Stops(string root, Action<bool, string> check)
        {
            void Case(string name, int expect, string says, Func<Bee, IDisposable?> spoil)
            {
                var bee = Full(root, name);
                string text; int exit; bool same = true;
                using (var hold = spoil(bee))
                {
                    var before = hold == null ? Snap(bee.Library) : null;
                    exit = Move(bee, "", out text);
                    if (before != null) same = Equal(before, Snap(bee.Library));
                }
                check(exit == expect && text.Contains(says, StringComparison.OrdinalIgnoreCase), $"{name}: exit {expect} and says why (exit {exit}) {text}");
                check(same && Same(InUse(bee), bee.Old), $"{name}: the old files are as they were and in use");
                check(!Directory.Exists(bee.Data) || !Directory.EnumerateFiles(bee.Data, "*.copying", SearchOption.AllDirectories).Any(), $"{name}: no half copy stays");
            }
            Case("open file", 5, "mbxmoods-errors.csv", b => new FileStream(Old(b, "mbxmoods-errors.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));
            Case("scan running", 5, "already working", b => WriterLock.TryTake(b.Old, "a scan", "2026-01-01T00:00:00Z", out _, out _, out _));
            Case("no room", 4, "free", b => { Environment.SetEnvironmentVariable(Free, "1000"); return null; });
            Environment.SetEnvironmentVariable(Free, null);
            Case("damaged store", 7, "truedat.db", b =>
            {
                using var file = new FileStream(Old(b, "truedat.db"), FileMode.Open, FileAccess.Write);
                file.Position = 3 * 4096; file.Write(Enumerable.Repeat((byte)0xEE, (int)(file.Length - file.Position)).ToArray());
                return null;
            });
        }

        /// <summary>MBXGO's files are its own to copy, and the switch waits for them.</summary>
        static void Matches(string root, Action<bool, string> check)
        {
            var bee = Full(root, "matches");
            string old = Old(bee, "waxmatter.db"), now = Path.Combine(bee.Data, "waxmatter.db");
            File.WriteAllText(old, "matches");
            check(Json(bee, "--dry-run")["mbxgo"]!.AsArray().Count == 1, "--dry-run says MBXGO has a file to copy");
            int exit = Move(bee, "", out var text);
            check(exit == Failure.RefusedExit && State(bee) == "copying" && text.Contains("mbxgo move-data") && text.Contains(bee.Data) && !File.Exists(now),
                $"the move waits for MBXGO's copy and gives its command (exit {exit}) {text}");
            void Copied()
            {
                File.Copy(old, now, true);
                Edit(bee, n =>
                {
                    var files = n["files"]!.AsArray();
                    foreach (var row in files.Where(r => (string)r!["by"]! == "mbxgo").ToList()) files.Remove(row);
                    files.Add(new JsonObject { ["by"] = "mbxgo", ["from"] = @"Library\waxmatter.db", ["to"] = "waxmatter.db", ["size"] = new FileInfo(old).Length, ["sha256"] = Store.StoreTransfer.Sha256File(old), ["more"] = true });
                });
            }
            Copied(); File.WriteAllText(old, "MATCHES");
            exit = Move(bee, "", out text);
            check(exit == Failure.RefusedExit && State(bee) == "copying", $"a file that changed after MBXGO copied it is waited for too (exit {exit}) {text}");
            Copied();
            exit = Move(bee, "", out text);
            check(exit == 0 && State(bee) == "ready" && Note(bee)["files"]!.AsArray().Any(r => (string)r!["by"]! == "mbxgo" && (bool?)r["more"] == true),
                $"with its copy there the move ends, and its row is kept (exit {exit}) {text}");

            File.WriteAllText(now, "newer matches");
            exit = Move(bee, "--back", out text);
            check(exit == Failure.RefusedExit && State(bee) == "ready" && text.Contains("--back") && text.Contains("mbxgo move-data"), $"going back waits for MBXGO's newer file (exit {exit}) {text}");
            File.Copy(now, old, true);
            check(Move(bee, "--back", out text) == 0 && State(bee) == "copying", "and goes on when it is copied: " + text);

            // A built catalog is waited for too, unless MBXGO says in library.json that it has to be built again.
            bee = Full(root, "catalogs");
            foreach (var one in new[] { "musicbrainz", "discogs" })
            {
                Directory.CreateDirectory(Old(bee, @"waxmatter\" + one));
                File.WriteAllText(Old(bee, $@"waxmatter\{one}\{one}.db"), one);
            }
            exit = Move(bee, "", out text);
            check(exit == Failure.RefusedExit && State(bee) == "copying" && text.Contains("musicbrainz.db") && text.Contains("discogs.db"), $"the move waits for built catalogs (exit {exit}) {text}");
            Edit(bee, n => n["rebuild"] = new JsonArray(@"Library\waxmatter\discogs\discogs.db"));
            exit = Move(bee, "", out text);
            check(exit == Failure.RefusedExit && State(bee) == "copying" && text.Contains("musicbrainz.db") && !text.Contains("discogs.db"), $"but not for one that has to be built again (exit {exit}) {text}");
            Edit(bee, n => n["rebuild"] = new JsonArray(@"Library\waxmatter\discogs\discogs.db", @"Library\waxmatter\musicbrainz\musicbrainz.db"));
            exit = Move(bee, "", out text);
            check(exit == 0 && State(bee) == "ready" && Note(bee)["rebuild"]!.AsArray().Count == 2, $"with none left to copy the move ends, and the list is kept (exit {exit}) {text}");
            var built = Path.Combine(bee.Data, "discogs", "discogs.db");
            Directory.CreateDirectory(Path.GetDirectoryName(built)!); File.WriteAllText(built, "cut off");
            exit = Move(bee, "--back", out text);
            check(exit == Failure.RefusedExit && State(bee) == "ready", $"going back waits for a catalog that differs (exit {exit}) {text}");
            Edit(bee, n => n["rebuild"] = new JsonArray(Path.GetRelativePath(Path.GetDirectoryName(bee.Storage)!, built)));
            exit = Move(bee, "--back", out text);
            check(exit == 0 && State(bee) == "copying", $"but not for one that has to be built again (exit {exit}) {text}");
        }

        static void Back(string root, Action<bool, string> check)
        {
            var bee = Full(root, "back");
            int exit = Move(bee, "--back", out var text);
            check(exit == Failure.RefusedExit, $"--back of a library that was not moved is refused (exit {exit}) {text}");
            Move(bee, "", out _);
            var before = Snap(bee.Library);
            var back = Json(bee, "--back --dry-run")["files"]!.AsArray();
            check(back.Count == 0 && State(bee) == "ready" && Equal(before, Snap(bee.Library)),
                "--back --dry-run lists nothing when nothing changed, and changes nothing: " + back.ToJsonString());
            exit = Move(bee, "--back", out text);
            var after = Snap(bee.Library);
            check(exit == 0 && State(bee) == "copying" && Same(InUse(bee), bee.Old) && before.All(p => p.Key == "truedat.log" || after[p.Key] == p.Value),
                $"--back returns to the old files as they were (exit {exit}) {text}");
            exit = Move(bee, "", out text);
            check(exit == 0 && State(bee) == "ready" && text.Contains("already copied"), $"and the library can move again (exit {exit}) {text}");

            File.WriteAllText(New(bee, "mbxmoods-exclude.json"), "{ }");
            File.WriteAllText(New(bee, "mbxmoods-verify.csv"), "made after the move");
            bee.Run("--prettify", out _, out _);
            var pretty = File.ReadAllBytes(bee.Moved);
            var listed = Json(bee, "--back --dry-run")["files"]!.AsArray().Select(f => Path.GetFileName((string)f!["from"]!)).ToList();
            check(listed.Contains("mbxmoods.json") && listed.Contains("mbxmoods-exclude.json") && listed.Contains("mbxmoods-verify.csv") && !listed.Contains("mbxmoods-errors.csv"),
                "--back --dry-run lists what changed since the move: " + string.Join(", ", listed));
            exit = Move(bee, "--back", out text);
            check(exit == 0 && File.ReadAllBytes(bee.Old).SequenceEqual(pretty) && File.ReadAllText(Old(bee, "mbxmoods-exclude.json")) == "{ }" && File.Exists(Old(bee, "mbxmoods-verify.csv")),
                $"--back copies the newer files to the old place (exit {exit}) {text}");
            check(Move(bee, "", out text) == 0 && File.ReadAllBytes(bee.Moved).SequenceEqual(pretty), "and a move after that has them too: " + text);

            File.WriteAllText(New(bee, "mbxmoods-exclude.json"), "{  }"); File.WriteAllText(Old(bee, "mbxmoods-exclude.json"), "{   }");
            exit = Move(bee, "--back", out text);
            check(exit == Failure.RefusedExit && State(bee) == "ready" && text.Contains(Old(bee, "mbxmoods-exclude.json")) && File.ReadAllText(Old(bee, "mbxmoods-exclude.json")) == "{   }",
                $"a file that changed in both places is not written over (exit {exit}) {text}");
            File.Copy(New(bee, "mbxmoods-exclude.json"), Old(bee, "mbxmoods-exclude.json"), true);
            File.Delete(Old(bee, "truedat.db"));
            exit = Move(bee, "--back", out text);
            check(exit == Failure.RefusedExit && State(bee) == "ready", $"with the old store removed there is no way back (exit {exit}) {text}");
        }

        /// <summary>Going back puts the new files over the old ones, so a new one that is damaged or gone stops it.</summary>
        static void BackFromBad(string root, Action<bool, string> check)
        {
            void Case(string name, string file, int expect, Action<string> harm)
            {
                var bee = Full(root, "bad " + name);
                Move(bee, "", out _);
                var whole = File.ReadAllBytes(New(bee, file));
                harm(New(bee, file));
                var before = Snap(bee.Library);
                foreach (var args in new[] { "--back --dry-run", "--back" })
                {
                    int exit = Move(bee, args, out var text);
                    check(exit == expect && Equal(before, Snap(bee.Library)) && State(bee) == "ready" && text.Contains(New(bee, file), StringComparison.OrdinalIgnoreCase),
                        $"{args} with {name} is refused, and the old files stay as they were (exit {exit}) {text}");
                }
                File.WriteAllBytes(New(bee, file), whole);
                int again = Move(bee, "--back", out var said);
                check(again == 0 && State(bee) == "copying" && File.ReadAllBytes(Old(bee, file)).SequenceEqual(whole), $"and goes back once {file} is whole again (exit {again}) {said}");
            }
            Case("a store that is not one", "truedat.db", 7, f => File.WriteAllText(f, "not a database file"));
            Case("a damaged store", "truedat.db", 7, f => { var b = File.ReadAllBytes(f); for (int i = 3 * 4096; i < b.Length; i++) b[i] = 0xEE; File.WriteAllBytes(f, b); });
            Case("a store that is gone", "truedat.db", 7, File.Delete);
            Case("an empty store", "truedat.db", 7, f => File.WriteAllBytes(f, Array.Empty<byte>()));
            Case("a damaged catalog", "mbxmoods.json", 2, f => File.WriteAllText(f, "{ \"tracks\": { \"a"));
            Case("a damaged exclusion file", "mbxmoods-exclude.json", 2, f => File.WriteAllText(f, "{ \"rules\": ["));

            var bare = new Bee(root, "bad no store", null);   // with no store the catalog is all there is
            Move(bare, "", out _);
            File.Delete(bare.Moved);
            var old = File.ReadAllBytes(bare.Old);
            int left = Move(bare, "--back", out var why);
            check(left == 2 && File.Exists(bare.Old) && File.ReadAllBytes(bare.Old).SequenceEqual(old) && State(bare) == "ready", $"a catalog that is gone, with no store, stops it too (exit {left}) {why}");
        }

        /// <summary>A part of a split catalog that is gone stops going back, for the library's catalog and for one computer's. A catalog
        /// written again with fewer parts, or as one file, does not.</summary>
        static void BackFromParts(string root, Action<bool, string> check)
        {
            void Write(string path, int total, params string[] tracks)
            {
                LibraryHomeSelfTest.Catalog(path, tracks);
                var part = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                part["totalTrackCount"] = total; part["trackCount"] = tracks.Length;
                File.WriteAllText(path, part.ToJsonString());
            }
            foreach (var catalog in new[] { "mbxmoods.json", "mbxmoods.BOXC.json" })
            {
                Bee Moved(string name)
                {
                    var bee = new Bee(root, $"split {name} {catalog}", null);
                    if (catalog == "mbxmoods.json") File.Delete(bee.Old);
                    Write(Old(bee, catalog + ".1"), 3, "one.mp3"); Write(Old(bee, catalog + ".2"), 3, "two.mp3"); Write(Old(bee, catalog + ".3"), 3, "three.mp3");
                    int exit = Move(bee, "", out var text);
                    check(exit == 0 && File.Exists(New(bee, catalog + ".3")), $"{catalog} in three parts is moved (exit {exit}) {text}");
                    return bee;
                }
                foreach (var part in catalog == "mbxmoods.json" ? new[] { ".1", ".3" } : new[] { ".2" })
                {
                    var bee = Moved("without " + part);
                    string now = New(bee, catalog + part), aside = Path.Combine(root, "aside"); File.Move(now, aside, true);
                    var before = Snap(bee.Library);
                    foreach (var args in new[] { "--back --dry-run", "--back" })
                    {
                        int exit = Move(bee, args, out var text);
                        check(exit == 2 && Equal(before, Snap(bee.Library)) && State(bee) == "ready" && text.Contains($"copy {Old(bee, catalog + part)} to {now}", StringComparison.OrdinalIgnoreCase),
                            $"{args} without {catalog + part} is refused, says how to put it back, and changes nothing (exit {exit}) {text}");
                    }
                    File.Move(aside, now);
                    int again = Move(bee, "--back", out var said);
                    var after = Snap(bee.Library);
                    check(again == 0 && State(bee) == "copying" && before.All(f => after.TryGetValue(f.Key, out var v) && v == f.Value), $"and goes back once {catalog + part} is there again (exit {again}) {said}");
                }

                var torn = Moved("written again");   // the others were written since, so the old part does not belong to them
                Write(New(torn, catalog + ".1"), 4, "one.mp3", "four.mp3"); Write(New(torn, catalog + ".2"), 4, "two.mp3"); File.Delete(New(torn, catalog + ".3"));
                var old = Snap(torn.Library);
                int left = Move(torn, "--back", out var why);
                check(left == 2 && Equal(old, Snap(torn.Library)) && why.Contains(New(torn, catalog + ".3"), StringComparison.OrdinalIgnoreCase) && !why.Contains("copy " + Old(torn, ""), StringComparison.OrdinalIgnoreCase),
                    $"nor do newer parts of {catalog} go back with one missing, and the old part is not offered for it (exit {left}) {why}");

                var less = Moved("short");   // whole JSON that says it holds a track it does not
                File.WriteAllText(New(less, catalog + ".3"), "{\"version\":\"1.0\",\"trackCount\":1,\"totalTrackCount\":3,\"tracks\":{}}");
                old = Snap(less.Library);
                foreach (var args in catalog == "mbxmoods.json" ? new[] { "--check", "--back --dry-run", "--back" } : new[] { "--back --dry-run", "--back" })
                {
                    left = Move(less, args, out why);
                    check(left == 2 && Equal(old, Snap(less.Library)) && State(less) == "ready" && why.Contains("2 of 3"), $"{args} counts the tracks of {catalog} itself, and changes nothing when one is missing (exit {left}) {why}");
                }

                var fewer = Moved("fewer");
                Write(New(fewer, catalog + ".1"), 2, "one.mp3"); Write(New(fewer, catalog + ".2"), 2, "two.mp3"); File.Delete(New(fewer, catalog + ".3"));
                left = Move(fewer, "--back", out why);
                check(left == 0 && File.Exists(Old(fewer, catalog + ".2")) && !File.Exists(Old(fewer, catalog + ".3")) && Directory.GetFiles(fewer.Library, catalog + ".3.moved-*").Length == 1,
                    $"{catalog} written again in two parts goes back (exit {left}) {why}");

                var single = Moved("single");
                foreach (var part in new[] { ".1", ".2", ".3" }) File.Delete(New(single, catalog + part));
                LibraryHomeSelfTest.Catalog(New(single, catalog), "one.mp3", "two.mp3");
                left = Move(single, "--back", out why);
                check(left == 0 && File.Exists(Old(single, catalog)) && Directory.GetFiles(single.Library, catalog + ".?.moved-*").Length == 3, $"and so does one that is a single file now (exit {left}) {why}");
            }
        }

        /// <summary>A library that went back is told from a move that stopped, and moves again with what it has then.</summary>
        static void WentBack(string root, Action<bool, string> check)
        {
            var bee = Full(root, "went back");
            bool? Dry() => (bool?)Json(bee, "--dry-run")["wentBack"];
            bool? Checked() => (bool?)Json(bee, "--check")["wentBack"];
            check(Dry() == false && Checked() == false, "a library that was never moved did not go back");
            Move(bee, "--prepare", out _);
            check(Dry() == false && Checked() == false, "nor did one whose move is not finished");
            Move(bee, "", out _);
            check(Checked() == false, "nor one that is moved");
            Move(bee, "--back", out _);
            check(State(bee) == "copying" && Dry() == true && Checked() == true, "one that went back says so");
            Move(bee, "--check", out var text);
            check(text.Contains("went back") && !text.Contains("not finished"), "and in words: " + text);
            LibraryHomeSelfTest.Catalog(bee.Old, "old.mp3", "added since.mp3");
            File.Delete(Old(bee, "truedat.db"));
            bee.Run($"--store-import --moods \"{bee.Old}\" --store \"{Old(bee, "truedat.db")}\"", out _, out _);
            check(Move(bee, "--prepare", out _) == 0 && Checked() == false, "a new move ends that");
            int exit = Move(bee, "", out text);
            check(exit == 0 && (long?)Json(bee, "--check")["tracks"] == 2, $"and takes the tracks added since (exit {exit}) {text}");
        }

        static void Refusals(string root, Action<bool, string> check)
        {
            var bee = new Bee(root, "refusals", null);
            var before = Snap(bee.Folder);
            void Case(string args, int expect, string says)
            {
                int exit = Move(bee, args, out var text);
                check(exit == expect && text.Contains(says, StringComparison.OrdinalIgnoreCase), $"{args}: exit {expect} and says why (exit {exit}) {text}");
            }
            Case("--forward", 2, "--forward");
            Case("--dry-run --dry-run", 2, "twice");
            Case("--prepare --dry-run", 2, "alone");
            Case("--library", 2, "--library");
            Case($"\"{Path.Combine(root, "nowhere")}\"", 3, "nowhere");
            Case($"--moods \"{Old(bee, "other.json")}\"", 2, "other.json");
            check(Equal(before, Snap(bee.Folder)), "a refused move changes nothing");
            string said;
            said = SmfmCaptureSelfTest.Child(bee.Exe, bee.Folder, $"\"{bee.Library}\" --dry-run {MoveData.Flag}", out int late, out _);
            check(late == 0 && said.Contains("would be copied") && Equal(before, Snap(bee.Folder)), $"the option can stand after the folder (exit {late}) {said}");
            check(Move(bee, "--help", out var help) == 0 && help.Contains("--dry-run"), "--help is there");

            var alone = Path.Combine(root, "alone"); Directory.CreateDirectory(alone);
            var exe = RuntimeCompatibilitySelfTest.CopyHost(alone);
            said = SmfmCaptureSelfTest.Child(exe, alone, MoveData.Flag, out int none, out _);
            check(none == 2 && said.Contains("--musicbee-storage"), $"a truedat with no MusicBee is refused and says what to name (exit {none}) {said}");
            // It could copy, but would then go on with the old files.
            said = SmfmCaptureSelfTest.Child(exe, alone, $"{MoveData.Flag} --library \"{bee.Library}\" --musicbee-storage \"{bee.Storage}\"", out none, out _);
            check(none == 2 && !Directory.Exists(bee.Data), $"and one that would not find the moved files does not move them (exit {none}) {said}");
        }

        /// <summary>Which library, and which folder it gets.</summary>
        static void Which(string root, Action<bool, string> check)
        {
            var bee = Full(root, "which");
            check(Move(bee, "", out var text) == 0, "the first library is moved: " + text);
            var other = Path.Combine(bee.Folder, "Other", "Library"); Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(other, Program.LibraryMarkerName), "");
            LibraryHomeSelfTest.Catalog(Path.Combine(other, "mbxmoods.json"), "other.mp3");
            Directory.CreateDirectory(bee.Data + "-2");   // what a move that stopped at once leaves
            int exit = Move(bee, $"\"{other}\"", out text);
            check(exit == 0 && (string)Note(bee, "Library-2")["library"]! == @"Other\Library" && File.Exists(Path.Combine(bee.Data + "-2", "truedat", "mbxmoods.json")),
                $"a second library of the same name gets a folder of its own (exit {exit}) {text}");
            check(Same(bee.At("catalog", $"--moods \"{Path.Combine(other, "mbxmoods.json")}\"", out _, out _), Path.Combine(bee.Data + "-2", "truedat", "mbxmoods.json")) && Same(InUse(bee), bee.Moved),
                "and each is found by its own folder");

            var hub = new Bee(root, "hub", null);
            var there = Path.Combine(hub.Storage, "MBXHub", "mbxmoods.json");
            LibraryHomeSelfTest.Catalog(there, "hub.mp3");
            exit = Move(hub, "--dry-run", out text);
            check(exit == 0 && text.Contains("not moved: " + there), $"a catalog in MBXHub's folder beside the library's own is named and left (exit {exit}) {text}");
            File.Delete(hub.Old);
            exit = Move(hub, $"\"{hub.Library}\"", out text);
            check(exit == 0 && File.ReadAllText(hub.Moved).Contains("hub.mp3") && Same(InUse(hub), hub.Moved), $"and is the one that moves when the library folder has none (exit {exit}) {text}");
        }

        /// <summary>--check: the same library before and after its move, and what is wrong with one that cannot be read. It writes nothing.</summary>
        static void Checks(string root, Action<bool, string> check)
        {
            JsonObject Ask(Bee bee, out int exit, string args = "")
            {
                SmfmCaptureSelfTest.Child(bee.Exe, bee.Folder, MoveData.Flag + " --check --json " + args, out exit, out string stdout, out string err);
                try { return JsonNode.Parse(stdout)!.AsObject(); } catch (JsonException) { return new JsonObject { ["state"] = "no JSON: " + stdout + err, ["problems"] = new JsonArray() }; }
            }
            static string Path_(JsonObject answer, string file) => (string?)answer[file]?["path"] ?? "";
            static bool Fine(JsonObject answer) => answer["problems"]!.AsArray().Count == 0;

            var bee = Full(root, "check");
            var before = Snap(bee.Folder);
            var a = Ask(bee, out int exit);
            check(exit == 0 && Fine(a) && (string?)a["state"] == "none" && a["dataFolder"] == null && a["id"] == null && Same((string?)a["library"], bee.Library) && (int?)a["version"] == 1,
                $"--check of a library that was not moved (exit {exit}) {a.ToJsonString()}");
            check((long?)a["tracks"] == 1 && (long?)a["store"]?["tracks"] == 1 && (long?)a["catalog"]?["tracks"] == 1 && (bool?)a["store"]?["opens"] == true && a["store"]?["generation"] != null
                && Same(Path_(a, "catalog"), bee.Old) && Same(Path_(a, "store"), Old(bee, "truedat.db")), "counts its tracks and names its files: " + a.ToJsonString());
            check(Equal(before, Snap(bee.Folder)), "and changes nothing");
            Move(bee, "--prepare", out _);
            var c = Ask(bee, out exit);
            check(exit == 0 && (string?)c["state"] == "copying" && Same((string?)c["dataFolder"], bee.Data) && (string?)c["id"] == (string?)Note(bee)["id"] && Same(Path_(c, "store"), Old(bee, "truedat.db")),
                $"an unfinished move still has the old files in use (exit {exit}) {c.ToJsonString()}");
            Move(bee, "", out _);
            before = Snap(bee.Folder);
            var b = Ask(bee, out exit);
            check(exit == 0 && Fine(b) && (string?)b["state"] == "ready" && Same((string?)b["dataFolder"], bee.Data) && (long?)b["tracks"] == (long?)a["tracks"]
                && b["store"]!["generation"]!.ToJsonString() == a["store"]!["generation"]!.ToJsonString() && Same(Path_(b, "catalog"), bee.Moved) && Same(Path_(b, "store"), New(bee, "truedat.db")),
                $"after the move it has the same tracks in the new place (exit {exit}) {b.ToJsonString()}");
            check(Equal(before, Snap(bee.Folder)), "and that changes nothing either");
            var litter = Theirs.Take(6).ToList();
            var named = b["oldByproducts"]?.AsArray().Select(f => (string)f!["path"]!).ToList() ?? new List<string>();
            check(a["oldByproducts"] == null && c["oldByproducts"] == null && named.Count == litter.Count && litter.All(f => named.Contains(Old(bee, f), StringComparer.OrdinalIgnoreCase))
                && b["oldByproducts"]!.AsArray().All(f => (long)f!["size"]! == new FileInfo((string)f["path"]!).Length), "after the move it names the old logs and backups, and no other file: " + string.Join(", ", named));
            check(Move(bee, "--check", out var text) == 0 && text.Contains(bee.Moved, StringComparison.OrdinalIgnoreCase) && text.Contains("1 track"), "it reads as text too: " + text);
            foreach (var other in new[] { "--back", "--dry-run", "--prepare" })
                check(Move(bee, "--check " + other, out text) == Failure.RefusedExit && text.Contains("alone"), $"--check with {other} is refused: {text}");

            // The catalog alone would give the same count, so a store that is gone or damaged has to be said.
            var store = New(bee, "truedat.db"); var whole = File.ReadAllBytes(store);
            File.Delete(store);
            b = Ask(bee, out exit);
            check(exit == 7 && !Fine(b) && b["tracks"] == null && (bool?)b["store"]?["present"] == false, $"a moved store that is gone (exit {exit}) {b.ToJsonString()}");
            var bad = (byte[])whole.Clone(); for (int i = 3 * 4096; i < bad.Length; i++) bad[i] = 0xEE;
            File.WriteAllBytes(store, bad);
            b = Ask(bee, out exit);
            check(exit == 7 && !Fine(b) && b["tracks"] == null && (bool?)b["store"]?["opens"] == false, $"a damaged one (exit {exit}) {b.ToJsonString()}");
            File.WriteAllBytes(store, whole);
            File.WriteAllText(bee.Moved, "{ \"tracks\": { \"a");
            b = Ask(bee, out exit);
            check(exit == 2 && !Fine(b) && b["catalog"]?["tracks"] == null && (long?)b["tracks"] == 1 && !Directory.GetFiles(Path.GetDirectoryName(bee.Moved)!, "*.corrupt.*").Any(),
                $"a damaged catalog, with no copy made of it (exit {exit}) {b.ToJsonString()}");

            var parts = new Bee(root, "check parts", null);
            File.WriteAllText(parts.Old + ".1", "{\"trackCount\":1,\"totalTrackCount\":3,\"tracks\":{\"X:\\\\a.mp3\":{}}}");
            File.WriteAllText(parts.Old + ".2", "{\"trackCount\":2,\"totalTrackCount\":3,\"tracks\":{\"X:\\\\b.mp3\":{},\"X:\\\\c.mp3\":{}}}");
            File.Delete(parts.Old);
            b = Ask(parts, out exit);
            check(exit == 0 && (long?)b["tracks"] == 3 && (bool?)b["store"]?["present"] == false, $"a catalog in parts and no store (exit {exit}) {b.ToJsonString()}");
            File.Delete(parts.Old + ".2");
            b = Ask(parts, out exit);
            check(exit == 2 && b["tracks"] == null && !Fine(b), $"a part that is missing (exit {exit}) {b.ToJsonString()}");
            File.Delete(parts.Old + ".1");
            b = Ask(parts, out exit, $"--library \"{parts.Library}\"");
            check(exit == 0 && Fine(b) && b["tracks"] == null && (string?)b["state"] == "none" && !Directory.Exists(parts.Data), $"a library with no files yet (exit {exit}) {b.ToJsonString()}");
            b = Ask(parts, out exit, $"\"{Path.Combine(root, "nowhere")}\"");
            check(exit == 3 && !Fine(b) && (string?)b["state"] == "unavailable" && Same((string?)b["library"], Path.Combine(root, "nowhere")), $"a library folder that is not there (exit {exit}) {b.ToJsonString()}");
        }

        /// <summary>After a move a scan has nothing to analyze again.</summary>
        static void Scans(string root, Action<bool, string> check)
        {
            var bee = new Bee(root, "scan", null);
            var extractor = Path.Combine(ExecutableHost.BaseDirectory, Program.ExtractorExeName);
            if (!File.Exists(extractor)) { Console.WriteLine("  NOT RUN  move data: a scan needs the extractor beside the test binary"); return; }
            File.Copy(extractor, Path.Combine(Path.GetDirectoryName(bee.Exe)!, Program.ExtractorExeName));
            File.Delete(bee.Old);
            var song = Path.Combine(bee.Folder, "music", "chord.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(song)!);
            KnownAnswerSelfTest.WriteWav(song, KnownAnswerSelfTest.Chord(6, 4, 20));
            File.WriteAllText(Path.Combine(bee.Library, Program.ITunesXmlName), "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>Tracks</key><dict><key>1</key><dict>"
                + "<key>Track ID</key><integer>1</integer><key>Name</key><string>chord</string><key>Artist</key><string>test</string><key>Total Time</key><integer>6000</integer>"
                + "<key>Location</key><string>" + new Uri(song).AbsoluteUri.Replace("file:///", "file://localhost/") + "</string></dict></dict></dict></plist>");
            string Line(string text, string start) => text.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith(start, StringComparison.Ordinal))?.Trim() ?? "";
            var first = bee.Run($"--store --moods \"{bee.Old}\"", out int exit, out var err);   // named, so that it is not a new library
            check(exit == 0 && Line(first, "Analyzed:").EndsWith(" 1"), $"the library is scanned in its old place (exit {exit}, {Line(first, "Analyzed:")}) {err}");
            exit = Move(bee, "", out var moved);
            check(exit == 0, $"and moved (exit {exit}) {moved}");
            var old = Snap(bee.Library);
            var second = bee.Run("--store", out exit, out err);
            check(exit == 0 && Line(second, "Analyzed:").EndsWith(" 0") && Line(second, "Cached:").EndsWith(" 1") && Equal(old, Snap(bee.Library)),
                $"the next scan analyzes nothing and leaves the library folder alone (exit {exit}, {Line(second, "Analyzed:")}, {Line(second, "Cached:")}) {err}");
            exit = Move(bee, "--back", out moved);
            check(exit == 0 && Same(InUse(bee), bee.Old), $"going back after the scan (exit {exit}) {moved}");
            var third = bee.Run("--store", out exit, out err);
            check(exit == 0 && Line(third, "Analyzed:").EndsWith(" 0"), $"loses no analysis either (exit {exit}, {Line(third, "Analyzed:")}) {err}");
        }
    }
}
