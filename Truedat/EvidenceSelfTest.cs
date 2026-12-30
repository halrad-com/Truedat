using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// A run goes by what it can prove, through the real command line. A start-over removes nothing unless the scan after it can
    /// run on the whole library. A stored analysis is not kept for a file a person or a check found changed. A review decision
    /// goes to the list of the catalog it was made for. A copy never takes the tags of the file it was matched to.
    /// </summary>
    internal static class StartOverSelfTest { internal static void Run(Action<bool, string> assert) => EvidenceSelfTest.RunStartOver(assert); }
    internal static class ChangedFileSelfTest { internal static void Run(Action<bool, string> assert) => EvidenceSelfTest.RunChangedFile(assert); }
    internal static class CopyTagsSelfTest { internal static void Run(Action<bool, string> assert) => EvidenceSelfTest.RunCopyTags(assert); }

    internal static class EvidenceSelfTest
    {
        const string Extractor = "essentia_streaming_extractor_music.exe";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Evidence: what verify reports say about a file, and one review list per catalog");
            Part(assert, "verify reports", VerifyReports);
            Part(assert, "review list", ListPerCatalog);
        }

        internal static void RunStartOver(Action<bool, string> assert) => Part(assert, "start over", StartOver);
        internal static void RunChangedFile(Action<bool, string> assert) => Part(assert, "changed file", ChangedFile);
        internal static void RunCopyTags(Action<bool, string> assert) => Part(assert, "copy's tags", CopyTags);

        internal static void Part(Action<bool, string> assert, string name, Action<Action<bool, string>, string> body)
        {
            var root = Directory.CreateDirectory(Path.Combine(SelfTestTemp.Root, "evidence-" + Guid.NewGuid().ToString("N"))).FullName;
            bool keep = false;
            void Check(bool ok, string what) { if (!ok) keep = true; assert(ok, name + ": " + what); }
            try { body(Check, root); }
            catch (Exception ex) { Check(false, "threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { if (keep) Console.WriteLine("  fixture kept: " + root); else { try { Directory.Delete(root, true); } catch { } } }
        }

        static bool Has(params string[] tools)
        {
            var here = Path.GetDirectoryName(ExecutableHost.CurrentExecutablePath) ?? ".";
            var absent = tools.FirstOrDefault(t => !File.Exists(Path.Combine(here, t)));
            if (absent != null) Console.WriteLine("  NOT RUN  evidence: needs " + absent + " beside the test binary");
            return absent == null;
        }

        static string Q(string p) => "\"" + p + "\"";
        static string Digest(string path) { using var h = SHA256.Create(); using var f = File.OpenRead(path); return Convert.ToHexString(h.ComputeHash(f)); }

        /// <summary>Every file of a folder with its content, but the files a refused run may write: the lock and the run's record.</summary>
        static string State(string dir) => string.Join("\n", Directory.GetFiles(dir)
            .Where(f => !f.EndsWith(WriterLock.Suffix, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f) != "store-result.json" && !f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + ":" + Digest(f)));

        static string Catalog(IEnumerable<string> tracks, int? total = null)
        {
            var list = new JsonObject();
            foreach (var t in tracks) list[t] = new JsonObject();
            var doc = new JsonObject { ["version"] = 1, ["trackCount"] = list.Count };
            if (total != null) doc["totalTrackCount"] = total;
            doc["tracks"] = list;
            return doc.ToJsonString();
        }

        // ---- --clear and --reset ----------------------------------------------------------------------------

        static void StartOver(Action<bool, string> check, string root)
        {
            if (!Has(Extractor)) return;
            string lib = Path.Combine(root, "Library"), here = Path.Combine(lib, "truedat"), music = Path.Combine(root, "music"), locked = Path.Combine(root, "locked");
            foreach (var d in new[] { lib, here, music, locked }) Directory.CreateDirectory(d);
            // truedat runs from a folder inside the library: that is where a bare --clear finds a catalog with no iTunes XML.
            var inside = RuntimeCompatibilitySelfTest.CopyHost(here);
            File.Copy(Path.Combine(Path.GetDirectoryName(ExecutableHost.CurrentExecutablePath) ?? ".", Extractor), Path.Combine(here, Extractor));
            var tracks = Enumerable.Range(1, 3).Select(i => Path.Combine(music, i + ".wav")).ToArray();
            foreach (var t in tracks) File.WriteAllText(t, "not audio");
            var catalog = Path.Combine(lib, Program.MoodsFileName);
            string rules = Path.Combine(lib, ExclusionStore.FileName), playlist = Path.Combine(lib, "mbxmoods-exclude.m3u8");

            void Library(params int[] parts)
            {
                foreach (var f in Directory.GetFiles(lib)) File.Delete(f);
                if (parts.Length == 0) File.WriteAllText(catalog, Catalog(tracks));
                foreach (var n in parts) File.WriteAllText(catalog + "." + n, Catalog(new[] { tracks[n - 1] }, 3));
                File.WriteAllText(Path.Combine(lib, "truedat.db"), "the store of this library");
            }
            int Zips() => Directory.GetFiles(lib, "mbxmoods-*.zip").Length;
            string Go(string exe, string args, out int exit)
                => ListRecordSelfTest.RunChild(exe, Path.GetDirectoryName(exe)!, "--no-config --no-store -p 1 --stage-dir " + Q(Path.Combine(root, "stage")) + " " + args, out exit);
            void Refused(string exe, string args, int want, string says, string what)
            {
                var before = State(lib);
                var log = Go(exe, args, out int exit);
                check(exit == want && log.Contains(says) && log.Contains("Nothing was changed") && Zips() == 0 && State(lib) == before,
                    $"{what} (exit {exit}, {Zips()} archive(s), files {(State(lib) == before ? "as they were" : "CHANGED")})");
            }

            foreach (var verb in new[] { "--clear", "--reset" })
            {
                Library(1, 3);
                Refused(inside, verb + " --imeanit", 2, "2 of 3", verb + " of a split catalog whose middle part is gone is refused, and removes nothing");
                Library(1, 2);
                Refused(inside, verb + " --imeanit", 2, "2 of 3", verb + " of a split catalog whose last part is gone is refused, and removes nothing");
                Library(1, 2, 3);
                Go(inside, verb + " --imeanit", out _);
                var lists = Directory.GetFiles(lib, "mbxmoods-*.txt");
                check(Zips() == 1 && lists.Any(l => File.ReadAllLines(l).SequenceEqual(tracks)), $"{verb} of a complete split catalog archives it and scans its three tracks ({Zips()} archive(s))");
                Library();
                Go(inside, verb + " --imeanit", out _);
                check(Zips() == 1, $"{verb} of a catalog in one file goes ahead ({Zips()} archive(s))");
            }

            var exe = ExecutableHost.CurrentExecutablePath;
            string folder = " --imeanit --folder " + Q(music) + " --moods " + Q(catalog);
            Library(); File.WriteAllText(rules, "{ broken");
            Refused(exe, "--clear" + folder, 2, rules, "--clear with exclusion rules the scan after it would refuse is refused first");
            Go(exe, "--clear --no-exclusions" + folder, out _);
            check(Zips() == 1, "--clear --no-exclusions does not read them and goes ahead");
            Library(); File.WriteAllText(playlist, "#EXTM3U\r\n");
            Refused(exe, "--clear" + folder, 2, playlist, "--clear with an exclusion playlist the scan after it would refuse is refused first");
            Library(); File.WriteAllText(rules, "{ broken"); File.WriteAllText(playlist, "#EXTM3U\r\n");
            Go(exe, "--reset" + folder, out _);
            check(Zips() == 1 && !File.Exists(rules) && !File.Exists(playlist), "--reset takes the library's own rule files, so broken ones do not stop it");
            var elsewhere = Path.Combine(root, "rules.json"); File.WriteAllText(elsewhere, "{ broken");
            Library();
            Refused(exe, "--reset --exclusions " + Q(elsewhere) + folder, 2, elsewhere, "--reset with broken rules named from elsewhere is refused first");

            Library();
            var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
            var acl = new DirectoryInfo(locked).GetAccessControl(); acl.AddAccessRule(deny); new DirectoryInfo(locked).SetAccessControl(acl);
            try { Refused(exe, "--clear" + folder + " --folder " + Q(locked), 3, locked, "--clear with a second folder that cannot be read is refused first"); }
            finally { acl.RemoveAccessRule(deny); new DirectoryInfo(locked).SetAccessControl(acl); }
        }

        // ---- a file somebody found changed --------------------------------------------------------------------

        static void Decide(string list, string file, string evidence)
        {
            var now = DateTime.UtcNow.AddDays(-1);
            var led = new ReviewLedger();
            led.Upsert(new ReviewRecord { Path = file, Disposition = ReviewDisposition.Failed, Reason = "decode failed" }, now, false);
            var held = File.ReadAllBytes(file); var time = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, evidence);
            led.Decide(file, ReviewDecision.Corrupt, null);
            File.WriteAllBytes(file, held); File.SetLastWriteTimeUtc(file, time);
            File.WriteAllText(list, led.ToJson("test", now).ToJsonString());
        }

        static void ChangedFile(Action<bool, string> check, string root)
        {
            if (!Has(Extractor)) return;
            var exe = ExecutableHost.CurrentExecutablePath;
            foreach (bool store in new[] { false, true })
            {
                string with = store ? "store, publication deferred: " : "no store: ";
                string lib = Path.Combine(root, store ? "s" : "n"), music = Path.Combine(lib, "music"); Directory.CreateDirectory(music);
                string file = Path.Combine(music, "a.wav"), good = Path.Combine(root, "good.wav"), other = Path.Combine(root, "other.wav");
                string moods = Path.Combine(lib, Program.MoodsFileName), list = Path.Combine(lib, ReviewLedger.FileName);
                DeferPublishSelfTest.Tone(good, 440); DeferPublishSelfTest.Tone(other, 330);
                string One(string more, out string log)
                {
                    log = ListRecordSelfTest.RunChild(exe, root, $"--no-config --analyze-file {Q(file)} --moods {Q(moods)} {(store ? "--store " + Q(Path.Combine(lib, "truedat.db")) : "--no-store")} {more}", out int exit);
                    var done = log.Split('\n').FirstOrDefault(l => l.StartsWith("Done (", StringComparison.Ordinal)) ?? "";
                    return exit + " " + (done.Length > 0 ? done.Substring(6, done.IndexOf(')') - 6) : "failed");
                }
                bool Decided() => ReviewLedger.Load(list, out _).Decision(file) != null;
                string more = store ? "--defer-publish" : "";

                File.Copy(good, file, true);
                var first = One("", out _);
                check(first == "0 analyzed", with + "the fixture is analyzed (" + first + ")");
                var time = File.GetLastWriteTimeUtc(file);

                // Marked corrupt, then a different recording of the same size and time in its place.
                File.Copy(other, file, true); File.SetLastWriteTimeUtc(file, time);
                Decide(list, file, "the damaged version");
                var said = One(more, out _);
                check(said == "0 analyzed" && !Decided(), with + $"a file marked corrupt and replaced by one with the stored size and time is analyzed, and the mark ends ({said}, mark {(Decided() ? "held" : "ended")})");

                // Marked corrupt, and the audio differs only past the part the quick check reads.
                var bytes = File.ReadAllBytes(file);
                for (int i = 400000; i < 1200000; i++) bytes[i] = (byte)(i * 7);
                File.WriteAllBytes(file, bytes);
                Decide(list, file, "the damaged version");
                said = One(more, out _);
                check(said == "0 analyzed" && !Decided(), with + $"and one whose beginning is unchanged ({said}, mark {(Decided() ? "held" : "ended")})");

                // The replacement cannot be analyzed: the mark stays.
                time = File.GetLastWriteTimeUtc(file);
                File.WriteAllBytes(file, new byte[bytes.Length]); File.SetLastWriteTimeUtc(file, time);
                Decide(list, file, "the damaged version");
                said = One(more, out _);
                check(!said.StartsWith("0 ", StringComparison.Ordinal) && Decided(), with + $"an analysis that fails leaves the mark ({said}, mark {(Decided() ? "held" : "ended")})");
            }
        }

        static void VerifyReports(Action<bool, string> check, string root)
        {
            string file = Path.Combine(root, "a.flac"), moods = Path.Combine(root, Program.MoodsFileName);
            string now = new string('a', 64), old = new string('b', 64);
            var entry = new TrackEntry { Features = new TrackFeatures(), AudioStreamSha256 = now };
            bool Found(string firstReport, string secondReport)
            {
                foreach (var (name, hash) in new[] { ("mbxmoods-verify-1.csv", firstReport), ("mbxmoods-verify-2.csv", secondReport) })
                    File.WriteAllText(Path.Combine(root, name), "status\tpath\tdetail\r\nDRIFT\t" + file + "\tcached=" + hash.Substring(0, 12) + ".. now=cccccccccccc..\r\n");
                Program.LoadVerifyFindings(moods);
                try { return Program.VerifyFoundChanged(file, entry); }
                finally { Program.LoadVerifyFindings(null); }
            }
            check(Found(now, now), "a file a report found changed is found");
            check(Found(old, now) && Found(now, old), "whichever of two reports is read last");
            check(!Found(old, old), "reports about an earlier analysis say nothing about this one");
        }

        // ---- one review list per catalog ----------------------------------------------------------------------

        static void ListPerCatalog(Action<bool, string> check, string root)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            string lib = Directory.CreateDirectory(Path.Combine(root, "lib")).FullName, music = Directory.CreateDirectory(Path.Combine(root, "music")).FullName;
            string outDir = Directory.CreateDirectory(Path.Combine(root, "merged")).FullName;
            string F(string n) { var f = Path.Combine(music, n + ".flac"); if (!File.Exists(f)) File.WriteAllText(f, n); return f; }
            string Moods(string s) => Path.Combine(lib, "mbxmoods" + s + ".json");
            string List(string s) => Path.Combine(lib, "mbxmoods-review" + s + ".json");
            var when = DateTime.UtcNow.AddDays(-1);
            foreach (var s in new[] { "", ".PC1", ".PC2" })
            {
                File.WriteAllText(Moods(s), Catalog(new[] { F("good" + s) }));
                var led = new ReviewLedger();
                foreach (var n in new[] { "bad", "late" })
                    led.Upsert(new ReviewRecord { Path = F(n + s), Disposition = ReviewDisposition.Failed, Reason = "decode failed" }, when, false);
                File.WriteAllText(List(s), led.ToJson("test", when).ToJsonString());
            }
            string Go(string args, out int exit) => ListRecordSelfTest.RunChild(exe, root, "--no-config --no-store " + args, out exit);
            string? Decision(string list, string file) => ReviewLedger.Load(list, out _).Decision(file)?.Action;

            var library = File.ReadAllText(List(""));
            var said = new List<string>();
            foreach (var s in new[] { ".PC1", ".PC2" }) { Go("--moods " + Q(Moods(s)) + " --review-corrupt " + Q(F("bad" + s)), out int exit); said.Add(s + " exit " + exit); }
            check(Decision(List(".PC1"), F("bad.PC1")) == "corrupt" && Decision(List(".PC2"), F("bad.PC2")) == "corrupt" && File.ReadAllText(List("")) == library,
                "a decision goes to the list of the catalog it was made for, and the library's own is as it was (" + string.Join(", ", said) + ")");
            var listed = Go("--moods " + Q(Moods(".PC1")) + " --list-review", out _);
            check(listed.Contains(F("bad.PC1")) && !listed.Contains(F("bad.PC2")) && !listed.Contains(F("late") + Environment.NewLine), "--list-review reads that list");
            Go("--moods " + Q(Moods("")) + " --review-corrupt " + Q(F("bad")), out int own);
            check(own == 0 && Decision(List(""), F("bad")) == "corrupt", $"a decision for the library's catalog goes to the library's list (exit {own})");

            var target = Path.Combine(outDir, Program.MoodsFileName);
            Go("--merge-moods " + string.Join(" ", new[] { "", ".PC1", ".PC2" }.Select(s => "--merge-source " + Q(Moods(s)))) + " --merge-output " + Q(target), out int merged);
            var all = Path.Combine(outDir, ReviewLedger.FileName);
            check(merged == 0 && new[] { "bad", "bad.PC1", "bad.PC2" }.All(n => Decision(all, F(n)) == "corrupt"), $"a merge into a new folder keeps every one of them (exit {merged})");

            if (Has(Extractor))
            {
                var junk = Path.Combine(root, "junk"); Directory.CreateDirectory(junk); var bad = Path.Combine(junk, "junk.flac"); File.WriteAllText(bad, "junk");
                library = File.ReadAllText(List(""));
                Go("--folder " + Q(junk) + " --moods " + Q(Moods(".PC1")) + " -p 1", out int scan);
                check(ReviewLedger.Load(List(".PC1"), out _).Find(bad) != null && File.ReadAllText(List("")) == library, $"a scan into that catalog records its failures in that list (exit {scan})");
                var one = ReviewLedger.Load(List(".PC1"), out _); one.Decide(F("late.PC1"), ReviewDecision.Ignore, null);
                File.WriteAllText(List(".PC1"), one.ToJson("test", when).ToJsonString());
                Go("--clear --imeanit --folder " + Q(junk) + " --moods " + Q(Moods(".PC1")) + " -p 1", out int cleared);
                check(ReviewLedger.Load(List(".PC1"), out _).Find(F("late.PC1"))?.State == ReviewState.Ignore && File.Exists(List("")) && File.ReadAllText(List("")) == library
                    && Decision(List(".PC2"), F("bad.PC2")) == "corrupt" && Directory.GetFiles(lib, "mbxmoods-clear-*.zip").Length == 1,
                    $"--clear of that catalog keeps its ignore decisions and leaves the other lists alone (exit {cleared})");
            }
        }

        // ---- the tags of a copy -------------------------------------------------------------------------------

        /// <summary>The same FLAC with a picture block no tag reader accepts: the audio is read, the tags are not.</summary>
        static byte[] TagsUnreadable(byte[] flac)
        {
            const int afterStreamInfo = 4 + 4 + 34;
            return flac.Take(afterStreamInfo).Concat(new byte[] { 6, 0, 0, 4, 1, 2, 3, 4 }).Concat(flac.Skip(afterStreamInfo)).ToArray();
        }

        static void CopyTags(Action<bool, string> check, string root)
        {
            var held = new System.Collections.Concurrent.ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
            TrackEntry E(string? sha) => new TrackEntry { Features = new TrackFeatures(), AudioStreamSha256 = sha };
            held["same"] = E("aa"); held["unknown"] = E(null); held["other"] = E("bb");
            check(Program.HeldFor(held, "same", E("AA")) == held["same"] && Program.HeldFor(held, "unknown", E("aa")) == held["unknown"]
                && Program.HeldFor(held, "other", E("aa")) == null && Program.HeldFor(held, "none", E("aa")) == null,
                "a file's own entry gives the text unless it is of another recording");
            if (!Has(Extractor, "ffmpeg.exe")) return;
            var exe = ExecutableHost.CurrentExecutablePath; var ffmpeg = Path.Combine(Path.GetDirectoryName(exe) ?? ".", "ffmpeg.exe");
            string source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
            byte[] Tone(int hz, string tags)
            {
                var f = Path.Combine(source, "t.flac");
                var said = ListRecordSelfTest.RunChild(ffmpeg, source, $"-v error -y -f lavfi -i sine=frequency={hz}:duration=24:sample_rate=44100 -ac 2 {tags} " + Q(f), out int made);
                if (made != 0) throw new InvalidOperationException(said);
                return File.ReadAllBytes(f);
            }
            string T(string who) => $"-metadata artist={who} -metadata title={who} -metadata album={who} -metadata genre={who}";
            byte[] first = Tone(440, T("Alpha")), plain = Tone(440, "-map_metadata -1"), delta = Tone(550, T("Delta"));
            foreach (bool folder in new[] { true, false })
            foreach (bool store in new[] { true, false })
            {
                string mode = (folder ? "--folder" : "--analyze-file") + (store ? ", store: " : ", no store: ");
                string lib = Path.Combine(root, (folder ? "f" : "o") + (store ? "s" : "n")), music = Path.Combine(lib, "music"); Directory.CreateDirectory(music);
                string moods = Path.Combine(lib, Program.MoodsFileName), db = Path.Combine(lib, "truedat.db");
                string P(string n) => Path.Combine(music, n + ".flac");
                string Scan(params string[] names)
                {
                    string with = "--no-config -p 1 --moods " + Q(moods) + " " + (store ? "--store " + Q(db) : "--no-store") + " ";
                    return string.Join("\n", (folder ? new[] { "--folder " + Q(music) } : names.Select(n => "--analyze-file " + Q(P(n))))
                        .Select(a => ListRecordSelfTest.RunChild(exe, root, with + a, out _)));
                }
                string Text(string n)
                {
                    var t = JsonNode.Parse(File.ReadAllText(moods))!["tracks"]?[P(n)];
                    return t == null ? "<absent>" : string.Join("|", new[] { "artist", "title", "album", "genre" }.Select(k => (string?)t[k] ?? ""));
                }
                string Stored(string n)
                {
                    using var os = OpenStore.Open(db, false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
                    return os.Db.ExecScalar("SELECT coalesce(c.artist, 'NULL') || '|' || coalesce(c.title, 'NULL') || '|' || coalesce(c.album, 'NULL') || '|' || coalesce(c.genre, 'NULL') FROM track_copy c JOIN track_location l ON l.id = c.location_id WHERE l.display_path = '"
                        + P(n).Replace("'", "''") + "' AND l.state <> 'retired';") ?? "<absent>";
                }
                File.WriteAllBytes(P("a"), first); File.WriteAllBytes(P("d"), delta);
                Scan("a", "d");
                check(Text("a") == "Alpha|Alpha|Alpha|Alpha" && Text("d") == "Delta|Delta|Delta|Delta", mode + "the fixture has its own tags (" + Text("a") + ", " + Text("d") + ")");

                File.WriteAllBytes(P("b"), TagsUnreadable(first)); File.WriteAllBytes(P("c"), plain); File.WriteAllBytes(P("d"), TagsUnreadable(first));
                var log = Scan("b", "c", "d");
                check(Text("b") == "|||", mode + "a copy whose tags cannot be read has none, not those of the file it was matched to (" + Text("b") + ")");
                check(Text("c") == "|||", mode + "a copy that has no tags has none (" + Text("c") + ")");
                check(Text("d") == "|||", mode + "a file whose recording was replaced by such a copy has neither its old recording's tags nor the other file's (" + Text("d") + ")");
                check(Text("a") == "Alpha|Alpha|Alpha|Alpha", mode + "the file they were matched to is as it was (" + Text("a") + ")");
                if (store)
                    check(Stored("b") == "NULL|NULL|NULL|NULL" && Stored("c") == "|||" && Stored("d") == "NULL|NULL|NULL|NULL",
                        mode + "the store holds nothing for tags nobody read, and empty text for tags that are empty (" + Stored("b") + ", " + Stored("c") + ", " + Stored("d") + ")");
            }
        }
    }
}
