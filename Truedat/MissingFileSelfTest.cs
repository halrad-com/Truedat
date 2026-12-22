using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>An entry is removed or replaced only when its file is really gone, and a dry run changes
    /// nothing.</summary>
    internal static class MissingFileSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Missing files: a long path is not a missing file, a fixup keeps a file's own entry, and a dry run changes nothing");
            Guard(assert, "long path", TestLongPath);
            Guard(assert, "fixup target", TestFixupKeepsOwnEntry);
            Guard(assert, "dry run", TestDryRunRefused);
            Guard(assert, "no catalog", TestNoCatalog);
            Guard(assert, "one file", TestAnalyzeFileExits);
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>, string> test)
        {
            var dir = Path.Combine(SelfTestTemp.Root, "missing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { test(assert, dir); }
            catch (Exception ex) { assert(false, $"missing file ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(Program.ExtendedLengthPath(dir), true); } catch { } }
        }

        static string Q(string s) => "\"" + s + "\"";
        static string Child(string dir, string args, out int exit) => ListRecordSelfTest.RunChild(typeof(Program).Assembly.Location, dir, "--no-config --no-store " + args, out exit);

        static TrackEntry Entry(string path, char sha) => new TrackEntry
        {
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), AudioStreamSha256 = new string(sha, 64),
            Features = new TrackFeatures { FilePath = path, Artist = "Artist", Title = "Same", Album = "Album", Genre = "Rock", Bpm = 100 },
        };

        static string Save(string dir, params (string Path, char Sha)[] entries)
        {
            var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            foreach (var e in entries) d[e.Path] = Entry(e.Path, e.Sha);
            var catalog = Path.Combine(dir, "mbxmoods.json");
            Program.SaveResultsForStore(catalog, d);
            return catalog;
        }

        static Dictionary<string, string> Read(string catalog)
        {
            var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            Program.LoadExistingMoodsForStore(catalog, d);
            return d.ToDictionary(kv => kv.Key, kv => (kv.Value.AudioStreamSha256 ?? " ").Substring(0, 1), StringComparer.OrdinalIgnoreCase);
        }

        static string Library(string dir, params string[] files)
        {
            var xml = Path.Combine(dir, "iTunes Music Library.xml");
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n");
            for (int i = 0; i < files.Length; i++)
                sb.Append("\t\t<key>").Append(i + 1).Append("</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>").Append(i + 1).Append("</integer>\n")
                  .Append("\t\t\t<key>Name</key><string>Same</string>\n\t\t\t<key>Artist</key><string>Artist</string>\n\t\t\t<key>Album</key><string>Album</string>\n")
                  .Append("\t\t\t<key>Genre</key><string>Rock</string>\n\t\t\t<key>Total Time</key><integer>25000</integer>\n")
                  .Append("\t\t\t<key>Location</key><string>file://localhost/").Append(files[i].Replace('\\', '/')).Append("</string>\n\t\t</dict>\n");
            File.WriteAllText(xml, sb.Append("\t</dict>\n</dict>\n</plist>\n").ToString());
            return xml;
        }

        static void TestLongPath(Action<bool, string> assert, string dir)
        {
            var folder = Path.Combine(dir, new string('L', 90), new string('M', 90));
            var path = Path.Combine(folder, new string('x', 60) + ".wav");
            Directory.CreateDirectory(Program.ExtendedLengthPath(folder));
            File.WriteAllText(Program.ExtendedLengthPath(path), "RIFF");
            var stat = new FileInfo(Program.ExtendedLengthPath(path));
            assert(path.Length > 260 && stat.Exists, $"missing file: (fixture) a file with a path of {path.Length} characters is there");

            var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            d[path] = Entry(path, 'a');
            var outcome = Program.RemoveIfMoved(d, path);
            assert(outcome == Program.MovedOutcome.KeptDuplicate && d.ContainsKey(path), $"missing file: the entry of a file with a long path is kept when its audio turns up elsewhere ({outcome})");

            var quick = new QuickVerify().Check(path, stat.LastWriteTimeUtc, stat.Length);
            assert(quick == QuickVerify.Matched, $"missing file: a quick verify finds a file with a long path ({quick})");

            var other = Path.Combine(dir, "short.wav"); File.WriteAllText(other, "RIFF");
            var catalog = Save(dir, (path, 'a'), (other, 'b'));
            Child(dir, "--verify --moods " + Q(catalog), out _);
            var csv = Directory.GetFiles(dir, "mbxmoods-verify.csv").FirstOrDefault();
            var row = csv == null ? "no report" : File.ReadAllLines(csv).FirstOrDefault(l => l.Contains("LLLL")) ?? "";
            assert(csv != null && !row.Contains("MISSING"), $"missing file: a verify does not call a file with a long path missing ({(row.Length > 20 ? row.Substring(0, 20) : row)})");

            Child(dir, "--fixup " + Q(Library(dir, path, other)) + " --moods " + Q(catalog), out int exit);
            assert(exit == 0 && Read(catalog).ContainsKey(path), $"missing file: a fixup keeps the entry of a file with a long path (exit {exit}, {Read(catalog).Count} of 2 entries left)");
        }

        static void TestFixupKeepsOwnEntry(Action<bool, string> assert, string dir)
        {
            foreach (var (here, gone) in new[] { ("P", "Q"), ("Q", "P") })
            {
                var there = Path.Combine(dir, here, "x.wav"); var old = Path.Combine(dir, gone, "x.wav");
                Directory.CreateDirectory(Path.GetDirectoryName(there)!); File.WriteAllText(there, "RIFF"); try { File.Delete(old); } catch (DirectoryNotFoundException) { }
                var catalog = Save(dir, (there, 'n'), (old, 'o'));
                Child(dir, "--fixup " + Q(Library(dir, there)) + " --moods " + Q(catalog), out int exit);
                var now = Read(catalog);
                assert(exit == 0 && now.Count == 1 && now.TryGetValue(there, out var sha) && sha == "n",
                    $"missing file: a fixup leaves a file's own entry in place when an entry for a gone file matches it, {here} there and {gone} gone (exit {exit}, {string.Join(", ", now.Select(kv => kv.Key.Substring(dir.Length + 1) + "=" + kv.Value))})");
            }
            // With no entry of its own, the file takes the one of the file it used to be.
            var moved = Path.Combine(dir, "new", "y.wav"); Directory.CreateDirectory(Path.GetDirectoryName(moved)!); File.WriteAllText(moved, "RIFF");
            var cat = Save(dir, (Path.Combine(dir, "old", "y.wav"), 'm'));
            Child(dir, "--fixup " + Q(Library(dir, moved)) + " --moods " + Q(cat), out _);
            assert(Read(cat).TryGetValue(moved, out var kept) && kept == "m", "missing file: a file that moved still takes its entry with it");
        }

        static void TestDryRunRefused(Action<bool, string> assert, string dir)
        {
            var there = Path.Combine(dir, "a.wav"); File.WriteAllText(there, "RIFF");
            var catalog = Save(dir, (there, 'a'), (Path.Combine(dir, "b.wav"), 'b'));
            var xml = Library(dir, there);
            var before = File.ReadAllBytes(catalog);
            bool Same() => File.ReadAllBytes(catalog).SequenceEqual(before);
            foreach (var verb in new[] { "--fixup " + Q(xml), "--migrate", "--folder " + Q(dir), "--verify --backfill" })
            {
                var output = Child(dir, verb + " --dry-run --moods " + Q(catalog), out int exit);
                assert(exit == 2 && Same() && output.Contains("--dry-run"), $"missing file: {verb.Split(' ')[0]} --dry-run is refused and changes nothing (exit {exit}, {(Same() ? "unchanged" : "CHANGED")})");
                if (!Same()) File.WriteAllBytes(catalog, before);
            }
            Child(dir, "--strip-smfm " + Q(catalog) + " --dry-run", out int strip);
            assert(strip == 0 && Same(), $"missing file: a verb that has a dry run still takes it (exit {strip})");

            var two = Child(dir, "--fixup --moods " + Q(catalog) + " --remap " + Q(dir + "=Z:\\one") + " --remap " + Q("Y:\\none=Y:\\two"), out int remap);
            assert(remap == 2 && Same() && two.Contains("--remap"), $"missing file: --fixup with two --remap is refused, not run with the last one (exit {remap}, {(Same() ? "unchanged" : "CHANGED")})");
        }

        static void TestAnalyzeFileExits(Action<bool, string> assert, string dir)
        {
            var catalog = Path.Combine(dir, "mbxmoods.json"); var skipped = Path.Combine(dir, "mbxmoods-skipped.csv"); var record = Path.Combine(dir, "store-result.json");
            string Analyze(string file, out int exit) => Child(dir, "--analyze-file " + Q(file) + " --moods " + Q(catalog), out exit);
            string Record() => File.Exists(record) ? File.ReadAllText(record) : "";
            var offline = Enumerable.Range('A', 26).Select(i => (char)i + @":\").FirstOrDefault(r => !Environment.GetLogicalDrives().Contains(r, StringComparer.OrdinalIgnoreCase));
            if (offline != null)
            {
                Analyze(offline + "x.flac", out int away);
                assert(away == 3 && !File.Exists(skipped) && Record().Contains("failure:source-unreachable"),
                    $"missing file: --analyze-file on a drive that does not answer ends with exit 3 and records no skip (exit {away}, skip recorded: {File.Exists(skipped)})");
            }
            Analyze(Path.Combine(dir, "gone.flac"), out int gone);
            assert(gone == 0 && File.Exists(skipped) && File.ReadAllText(skipped).Contains("gone.flac"), $"missing file: --analyze-file on a file that is not there is a skip (exit {gone})");

            if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "essentia_streaming_extractor_music.exe"))) return;
            var bad = Path.Combine(dir, "bad.mp3"); File.WriteAllBytes(bad, Enumerable.Range(0, 20000).Select(i => (byte)(i * 7 % 251)).ToArray());
            Analyze(bad, out int failed);
            assert(failed == 6 && Record().Contains("failure:tracks-failed"), $"missing file: --analyze-file on a file that cannot be decoded ends with exit 6, as a scan of it does (exit {failed})");
        }

        static void TestNoCatalog(Action<bool, string> assert, string dir)
        {
            var there = Path.Combine(dir, "a.wav"); File.WriteAllText(there, "RIFF");
            var xml = Library(dir, there);
            var none = Path.Combine(dir, "none", "mbxmoods.json"); Directory.CreateDirectory(Path.GetDirectoryName(none)!);
            foreach (var verb in new[] { "--fixup " + Q(xml), "--migrate", "--duplicates" })
            {
                Child(dir, verb + " --moods " + Q(none), out int exit);
                assert(exit == 2, $"missing file: {verb.Split(' ')[0]} on a catalog that is not there ends with exit 2 (exit {exit})");
            }
        }
    }
}
