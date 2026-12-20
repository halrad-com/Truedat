using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Truedat.Store;

namespace Truedat
{
    /// <summary>--defer-publish, through the real command line and the installed extractor: a one-file run that saves to the store and
    /// leaves the published files as they are, for the next run to bring level (operator 2026-12-12, at MBXGO's ask).</summary>
    internal static class DeferPublishSelfTest
    {
        internal static void Tone(string path, double hz)
        {
            const int rate = 44100, n = rate * 40;
            using var w = new BinaryWriter(File.Create(path));
            w.Write(0x46464952); w.Write(36 + n * 2); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(0x61746164); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(6000 * Math.Sin(2 * Math.PI * hz * i / rate) * (i % 22050 < 11025 ? 1 : 0.4)));
        }

        static string Digest(string path) { using var h = System.Security.Cryptography.SHA256.Create(); using var f = File.OpenRead(path); return BitConverter.ToString(h.ComputeHash(f)); }

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Deferred publication self-test (--analyze-file --defer-publish)");
            var exe = typeof(Program).Assembly.Location;
            if (!File.Exists(Path.Combine(Path.GetDirectoryName(exe) ?? ".", "essentia_streaming_extractor_music.exe")))
            { Console.WriteLine("  NOT RUN  deferred publication: needs essentia_streaming_extractor_music.exe beside the test binary"); return; }
            var root = Path.Combine(SelfTestTemp.Root, "defer-" + Guid.NewGuid().ToString("N")); bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, "defer publish: " + what); }
            try
            {
                var lib = Path.Combine(root, "lib"); var music = Path.Combine(root, "music"); Directory.CreateDirectory(lib); Directory.CreateDirectory(music);
                string a = Path.Combine(music, "a.wav"), b = Path.Combine(music, "b.wav"), c = Path.Combine(music, "c.wav");
                Tone(a, 440); Tone(b, 330); Tone(c, 550);
                string moods = Path.Combine(lib, "mbxmoods.json"), store = Path.Combine(lib, "truedat.db"), record = Path.Combine(lib, "store-result.json");
                string err = "";
                string One(string file, string more, string with = "--edges")
                {
                    SmfmCaptureSelfTest.Child(exe, root, $"--no-config --analyze-file \"{file}\" --moods \"{moods}\" --store \"{store}\" {with} {more}", out int exit, out err);
                    return exit + " " + (err.Contains("Done (analyzed)") ? "analyzed" : err.Contains("Done (cached)") ? "cached" : err.Trim());
                }
                string Files() => string.Join(" ", Directory.GetFiles(lib).Where(f => !Path.GetFileName(f).StartsWith("truedat.db") && Path.GetFileName(f) != "store-result.json")
                    .OrderBy(f => f, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + ":" + new FileInfo(f).Length + ":" + File.GetLastWriteTimeUtc(f).Ticks + ":" + Digest(f)));
                string? Ask(string sql) { using var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")); return os.Db.ExecScalar(sql); }
                (bool Performed, bool Says) Record()
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(record));
                    var r = doc.RootElement;
                    return (r.GetProperty("export").GetProperty("performed").GetBoolean(), r.TryGetProperty("messages", out var m) && m.EnumerateArray().Any(x => x.GetProperty("id").GetString() == "publication-deferred"));
                }
                long CatalogGeneration() => CatalogOrigin.TryRead(moods, out var o) ? o!.Generation : -1;

                var setup = One(a, "");
                Check(setup == "0 analyzed" && CatalogGeneration() > 0 && File.Exists(Path.Combine(lib, "mbxmoods.mbxs")) && File.Exists(Path.Combine(lib, "mbxedges.v1.json")),
                    $"a library published from its store ({setup}, generation {CatalogGeneration()})");
                var before = Files();

                var fresh = One(b, "--defer-publish");
                var rec = Record();
                Check(fresh == "0 analyzed" && Files() == before, $"a new analysis leaves every published file exactly as it was ({fresh})");
                Check(Ask("SELECT count(*) FROM track_copy;") == "2" && long.Parse(Ask("SELECT value FROM store_meta WHERE key = 'generation';") ?? "0") > CatalogGeneration(),
                    "and is in the store, which is ahead of the files");
                Check(!rec.Performed && rec.Says && err.Contains("Publication deferred"), $"the run says so, on the console and in its record (performed {rec.Performed}, message {rec.Says})");

                var tags = One(a, "--defer-publish --tag-capture");
                Check(tags == "0 cached" && Files() == before && Ask("SELECT count(*) FROM track_copy WHERE tags_read_utc IS NOT NULL;") == "1",
                    $"a tag read of a file already analyzed: in the store, no analysis, files untouched ({tags})");

                // Only this file's track is looked up, so a full library costs a one-file run nothing: the catalog's tracks are not read at all.
                Check(err.Contains("found in the store"), "the tag read looked up its own track only");
                string twin = Path.Combine(music, "twin.wav"); File.Copy(a, twin);
                var copy = One(twin, "--defer-publish");
                Check(copy.StartsWith("0 ") && err.Contains("Done (cached") && err.Contains("not in the store yet") && Ask("SELECT count(*) FROM track_copy;") == "3" && Ask("SELECT count(*) FROM track_content;") == "2",
                    $"a copy of audio the store already has takes its analysis, found by its hash ({copy})");
                string elsewhere = Path.Combine(root, "elsewhere"); Directory.CreateDirectory(elsewhere); string far = Path.Combine(elsewhere, "far.wav"); Tone(far, 220);
                var outside = One(far, "--defer-publish");
                Check(outside == "0 analyzed" && !err.Contains("in the store yet") && Files() == before && Ask("SELECT count(*) FROM track_copy;") == "4",
                    $"a file outside the library's folders loads the library as before, which is what decides its folder ({outside})");

                var next = One(a, "");
                using (var doc = JsonDocument.Parse(File.ReadAllText(moods)))
                    Check(next == "0 cached" && Files() != before && doc.RootElement.GetProperty("tracks").EnumerateObject().Count() == 4,
                        $"the next run without it is not refused and publishes all four ({next})");

                // the safeguard: a catalog that names no store state would refuse the next scan, so the run publishes it
                using (var doc = JsonDocument.Parse(File.ReadAllText(moods)))
                using (var fs = File.Create(moods + ".new"))
                using (var w = new Utf8JsonWriter(fs))
                { w.WriteStartObject(); foreach (var p in doc.RootElement.EnumerateObject()) if (p.Name != "origin") p.WriteTo(w); w.WriteEndObject(); }
                File.Delete(moods); File.Move(moods + ".new", moods);
                bool bare = CatalogGeneration() == -1;
                var guarded = One(c, "--defer-publish");
                rec = Record();
                Check(bare && guarded == "0 analyzed" && CatalogGeneration() > 0 && rec.Performed && !rec.Says && err.Contains("published"),
                    $"a catalog with no origin is published instead, and the run says why ({guarded}, generation {CatalogGeneration()})");
                var after = One(a, "");
                Check(after == "0 cached", $"so the next run is not refused ({after})");

                // Review TD-DEFER-1: a catalog and store at one generation that do not list the same files. The deferred run moves the store
                // on, so the next run must still make the comparison this one skipped, or it would publish over a track only the catalog has.
                string renamed = Path.Combine(music, "renamed.wav"); File.Move(c, renamed);
                var move = One(renamed, "--defer-publish"); var afterMove = One(a, "");
                Check(move.StartsWith("0 ") && afterMove == "0 cached" && Ask("SELECT group_concat(display_path) FROM track_location WHERE state = 'retired';") == c, $"a moved file, found by its hash: the old path the run retired is no disagreement ({move.Substring(0, 8)}; {afterMove})");
                // Both a path the store never held and one it dropped before the deferred run (a catalog entry put back by hand).
                foreach (var (only, why) in new[] { ("ghost.wav", "the store never held"), ("c.wav", "the store had already dropped") })
                {
                    var text = File.ReadAllText(moods); var key = JsonSerializer.Serialize(Path.Combine(music, only));
                    var own = text.IndexOf(JsonSerializer.Serialize(a) + ":{", StringComparison.Ordinal); int open = text.IndexOf('{', own), depth = 0, end = open;
                    do { if (text[end] == '{') depth++; else if (text[end] == '}') depth--; end++; } while (depth > 0);
                    File.WriteAllText(moods, text.Insert(own, key + ":" + text.Substring(open, end - open) + ","));
                    string late = Path.Combine(music, "late-" + only); Tone(late, only[0] * 6);
                    var over = One(late, "--defer-publish");
                    var refused = One(a, "");
                    Check(over == "0 analyzed" && refused.StartsWith("2 ") && refused.Contains("1 only in the catalog") && File.ReadAllText(moods).Contains(only),
                        $"the next run is refused before it publishes over a track only the catalog holds, one {why} ({over}; {refused})");
                    File.WriteAllText(moods, text); var repaired = One(a, "");
                    Check(repaired == "0 cached", $"and not once the catalog is right ({repaired})");
                }

                // Review TD-DEFER-2: a store upgraded from an earlier build analyzes its old tracks again; a copy of one is not filled from it.
                using (var os = OpenStore.Open(store, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
                { os.Dal.MetaSet(StoreScan.RescanPendingKey, "selftest"); os.Db.Exec("UPDATE track_content SET chromaFold = 4;"); }
                string second = Path.Combine(music, "second.wav"); File.Copy(a, second);
                var pending = One(second, "--defer-publish");
                Check(pending == "0 analyzed", $"a copy of a track from before a store's upgrade is analyzed, not given the old values ({pending})");

                // where it means nothing it is refused, before anything is written
                before = Files();
                var noStore = One(b, "--defer-publish", "--no-store");
                SmfmCaptureSelfTest.Child(exe, root, $"--no-config --folder \"{music}\" --moods \"{moods}\" --store \"{store}\" --defer-publish", out int folderExit, out var folderErr);
                Check(noStore.StartsWith("2 ") && folderExit == 2 && folderErr.Contains("--analyze-file") && Files() == before, $"refused without a store, and outside --analyze-file ({noStore}; exit {folderExit})");
                Check(!TruedatConfig.Settings.Any(x => x.Key == "defer-publish"), "never a config key");
            }
            catch (Exception ex) { keep = true; assert(false, "defer publish: threw " + ex); }
            finally { if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } } }
        }
    }
}
