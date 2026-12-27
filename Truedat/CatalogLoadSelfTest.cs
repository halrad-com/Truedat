using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>A catalog that is there and cannot be read whole ends the run with nothing written. It never counts as an empty
    /// catalog, which the next save would replace with only what that run looked at.</summary>
    internal static class CatalogLoadSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Guard(assert, "held", TestHeld);
            Guard(assert, "store verb", TestStoreVerbReadBack);
            Guard(assert, "parts", TestParts);
            Guard(assert, "part names", TestPartNames);
            Guard(assert, "seed", TestSeed);
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>, string> test)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "catalog-load-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { test(assert, dir); }
            catch (Exception ex) { assert(false, $"catalog load ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static TrackEntry Entry(string path, char sha, double bpm) => new TrackEntry
        {
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(sha, 64),
            Features = new TrackFeatures { FilePath = path, Artist = "Artist", Title = Path.GetFileNameWithoutExtension(path), Bpm = bpm },
        };

        static ConcurrentDictionary<string, TrackEntry> Three(string music) => new ConcurrentDictionary<string, TrackEntry>(
            new[] { ("a.flac", 'a', 101.0), ("b.flac", 'b', 102.0), ("c.flac", 'c', 103.0) }
                .Select(x => new KeyValuePair<string, TrackEntry>(Path.Combine(music, x.Item1), Entry(Path.Combine(music, x.Item1), x.Item2, x.Item3))),
            PathComparer.Instance);

        static string Q(string s) => "\"" + s + "\"";

        /// <summary>The way another program holds a file it is writing: readers that do not allow a writer are refused, while the file
        /// can still be replaced under it.</summary>
        static FileStream HoldForWriting(string path) => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

        static void TestHeld(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var music = Path.Combine(dir, "music"); Directory.CreateDirectory(music);
            Program.SaveResultsForStore(catalog, Three(music));
            // A file that is not audio: the scan has something to look at and nothing to analyze.
            File.WriteAllText(Path.Combine(music, "new.flac"), "not audio");
            var before = File.ReadAllBytes(catalog);
            string output; int exit;
            using (HoldForWriting(catalog))
                output = ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir,
                    "--no-config --no-store --folder " + Q(music) + " --moods " + Q(catalog), out exit);
            bool same = File.Exists(catalog) && File.ReadAllBytes(catalog).SequenceEqual(before);
            assert(exit == 2 && same, $"catalog load: a scan whose catalog another program is writing stops with exit 2 and leaves it as it was (exit {exit}, {(same ? "unchanged" : "CHANGED")})");
            assert(output.Contains("could not be read") && output.Contains(catalog), "catalog load: the message names the catalog that could not be read");

            var read = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            int n = Program.LoadExistingMoodsForStore(catalog, read);
            assert(n == 3, $"catalog load: the same catalog reads whole once nothing holds it ({n})");

            // A short hold is waited out.
            var hold = HoldForWriting(catalog);
            var letGo = System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(400); hold.Dispose(); });
            var waited = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            int m = Program.LoadExistingMoodsForStore(catalog, waited);
            letGo.Wait();
            assert(m == 3, $"catalog load: a catalog held for a moment is read once it is let go ({m})");
        }

        static void TestStoreVerbReadBack(Action<bool, string> assert, string dir)
        {
            var savedStore = Program._storePath;
            var savedExit = Environment.ExitCode;
            FileStream? hold = null;
            try
            {
                var store = Path.Combine(dir, "truedat.db"); var catalog = Path.Combine(dir, "mbxmoods.json");
                const string music = @"D:\music";
                using (Store.StoreLog.Quiet())
                    Store.ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(Three(music), PathComparer.Instance), music, "primary", true, "essentia", "x", "fixture", null, null);
                Program._storePath = store;
                string Present()
                {
                    using (Store.StoreLog.Quiet())
                    using (var os = Store.OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                        return os.Db.ExecScalar("SELECT count(*) FROM track_location WHERE state = 'present';") ?? "none";
                }
                int Verb(Func<int> body)
                {
                    var quiet = Console.Out; var quietErr = Console.Error; Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null);
                    try { using (Store.StoreLog.Quiet()) return Program.RunStoreBackedVerb("strip", "--strip-smfm", catalog, body); }
                    finally { Console.SetOut(quiet); Console.SetError(quietErr); hold?.Dispose(); hold = null; }
                }
                int held = Verb(() => { hold = HoldForWriting(catalog); return 0; });
                assert(held != 0 && Present() == "3", $"catalog load: a result that cannot be read back retires nothing in the store (exit {held}, {Present()} of 3 present)");
                int gone = Verb(() => { File.Delete(catalog); return 0; });
                assert(gone != 0 && Present() == "3", $"catalog load: a result that is no longer there retires nothing in the store (exit {gone}, {Present()} of 3 present)");
                int clean = Verb(() => 0);
                assert(clean == 0 && Present() == "3" && File.Exists(catalog), $"catalog load: the next run of the verb completes (exit {clean}, {Present()} present)");
            }
            finally { hold?.Dispose(); Program._storePath = savedStore; Environment.ExitCode = savedExit; }
        }

        static void TestParts(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var savedMax = Program.CatalogMaxBytes;
            var quiet = Console.Out;
            string Load()
            {
                var into = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Console.SetOut(TextWriter.Null);
                try { return Program.LoadExistingMoodsForStore(catalog, into) + " tracks"; }
                catch (IOException ex) { return "refused: " + ex.Message; }
                finally { Console.SetOut(quiet); }
            }
            try
            {
                Program.CatalogMaxBytes = 400;
                Program.SaveResultsForStore(catalog, Three(Path.Combine(dir, "music")));
                var parts = Program.EnumerateCatalogParts(catalog);
                assert(parts.Count >= 2 && Load() == "3 tracks", $"catalog load: a whole set of numbered files reads whole ({parts.Count} files, {Load()})");
                var last = parts[parts.Count - 1].Value;
                var bytes = File.ReadAllBytes(last);
                File.WriteAllBytes(last, bytes.Take(bytes.Length / 2).ToArray());
                var damaged = Load();
                assert(damaged.StartsWith("refused") && damaged.Contains(Path.GetFileName(last)), $"catalog load: a set with a damaged file is refused, naming the file ({damaged})");
                File.Delete(last);
                var missing = Load();
                assert(missing.StartsWith("refused"), $"catalog load: a set with a file missing is refused ({missing})");
            }
            finally { Program.CatalogMaxBytes = savedMax; Console.SetOut(quiet); }
        }

        static void TestPartNames(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            foreach (var suffix in new[] { "1", "2", "10", "20261201", "007", "+3", " 4", "0", "tmp", "bak" })
                File.WriteAllText(catalog + "." + suffix, "{}");
            var got = string.Join(",", Program.EnumerateCatalogParts(catalog).Select(p => p.Key));
            assert(got == "1,2,10", $"catalog load: only the names truedat gives its numbered files are read as them ({got})");
            Program.SaveResultsForStore(catalog, Three(Path.Combine(dir, "music")));
            assert(!File.Exists(catalog + ".1") && File.Exists(catalog + ".20261201") && File.Exists(catalog + ".007"),
                "catalog load: a save clears its own numbered files and leaves a copy a person named with a number");
        }

        static void TestSeed(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json");
            var music = Path.Combine(dir, "music");
            Program.SaveResultsForStore(catalog, Three(music));
            var whole = File.ReadAllText(catalog).TrimEnd();
            var xml = Path.Combine(dir, "lib.xml"); var seeds = Path.Combine(dir, "seed.jsonl");
            File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\"><dict><key>Tracks</key><dict><key>1</key><dict>" +
                "<key>Track ID</key><integer>1</integer><key>Name</key><string>Song</string><key>Artist</key><string>Art</string>" +
                "<key>Location</key><string>file://localhost/" + Path.Combine(music, "new.flac").Replace('\\', '/') + "</string></dict></dict></dict></plist>", new UTF8Encoding(false));
            File.WriteAllText(seeds, "{\"artist\":\"Art\",\"title\":\"Song\",\"bpm\":120,\"key\":\"C\",\"mode\":\"major\"}\n");
            string Seed(out int exit) => ListRecordSelfTest.RunChild(ExecutableHost.CurrentExecutablePath, dir,
                "--no-config " + Q(xml) + " --seed-moods --seed-catalog " + Q(seeds) + " --seed-target " + Q(catalog), out exit);
            string Held()
            {
                var names = new List<string>();
                try
                {
                    using var fs = File.OpenRead(catalog);
                    Program.StreamCatalog(fs, (name, track) => names.Add(Path.GetFileName(name)), new Dictionary<string, string?>());
                }
                catch (System.Text.Json.JsonException) { return "unreadable"; }
                names.Sort(StringComparer.Ordinal);
                return string.Join(",", names);
            }

            File.WriteAllText(catalog, whole.Substring(0, whole.Length - 1) + ",}");
            var output = Seed(out int seeded);
            assert(seeded == 0 && Held() == "a.flac,b.flac,c.flac,new.flac",
                $"catalog load: --seed-moods adds to a catalog the other verbs can read and keeps what it holds (exit {seeded}, holds {Held()})" + (seeded == 0 ? "" : ": " + output));
            assert(Directory.GetFiles(dir, "mbxmoods.json.bak.*.zip").Length == 1, "catalog load: --seed-moods keeps a backup of the catalog it changes");
            var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(catalog))!.AsObject();
            assert(root.ContainsKey("generatedBy"), "catalog load: --seed-moods writes the catalog's header");

            var cut = whole.Substring(0, whole.Length / 2);
            File.WriteAllText(catalog, cut);
            Seed(out int refused);
            assert(refused == 2 && File.ReadAllText(catalog) == cut, $"catalog load: --seed-moods refuses a damaged catalog and leaves it as it was (exit {refused})");
        }
    }
}
