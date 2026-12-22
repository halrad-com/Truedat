using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat
{
    /// <summary>Names stay as the disk spells them, one name the store cannot hold does not cost the others, and nothing writes over
    /// a file it did not make or leaves half of one behind.</summary>
    internal static class SafeWriteSelfTest
    {
        const string Decomposed = "cafe\u0301.wav";

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Safe writes: names as the disk spells them, no file written over, none left half written");
            var root = Path.Combine(SelfTestTemp.Root, "safe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Guard(assert, "move", a => Move(a, root));
                Guard(assert, "surrogate", a => Surrogate(a, root));
                Guard(assert, "convert", a => Convert(a, root));
                Guard(assert, "synthesize", a => Synthesize(a, root));
                Guard(assert, "reports", a => Reports(a, Path.Combine(root, "reports")));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static void Guard(Action<bool, string> assert, string label, Action<Action<bool, string>> test)
        {
            try { test(assert); }
            catch (Exception ex) { assert(false, $"safe ({label}): threw {ex.GetType().Name}: {ex.Message}"); }
        }

        static TrackEntry Entry() => new TrackEntry
        {
            AudioStreamSha256 = new string('a', 64), LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            Features = new TrackFeatures { Title = "T", Bpm = 100 },
        };

        internal static global::Truedat.Store.ImportReport Put(string store, string[] paths, string[]? gone = null, List<global::Truedat.Store.ScanFailure>? failures = null)
        {
            var d = new Dictionary<string, TrackEntry>(PathComparer.Instance);
            foreach (var p in paths) { d[p] = Entry(); d[p].AudioStreamSha256 = p.Length.ToString("x").PadLeft(64, '0'); }
            return global::Truedat.Store.ImportCommand.ExecuteEntries(store, d, @"D:\Music", "primary", true, "essentia", "output-x64.5", "scan", failures, null, retirePaths: gone);
        }

        static string Present(string store)
        {
            using var os = global::Truedat.Store.OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o"));
            return os.Db.ExecScalar("SELECT group_concat(display_path, '|') FROM (SELECT display_path FROM track_location WHERE state = 'present' ORDER BY display_path);") ?? "";
        }

        static void Move(Action<bool, string> assert, string dir)
        {
            var now = DateTime.UtcNow.ToString("o");
            var whole = Path.Combine(dir, "whole.db");
            Put(whole, new[] { @"D:\Music\a\" + Decomposed, @"D:\Music\a\b.wav" });
            using (var os = global::Truedat.Store.OpenStore.Open(whole, false, "selftest", now))
            using (var tx = os.Db.BeginTransaction())
            {
                long id = os.Dal.LibraryRoots().Single().Id;
                int same = os.Dal.MoveRoot(id, @"D:\Music"), moved = os.Dal.MoveRoot(id, @"E:\New");
                assert(same == 0 && moved == 2, $"safe: moving a root counts the files that moved ({same} and {moved})");
                tx.Complete();
            }
            assert(Present(whole) == @"E:\New\a\b.wav|E:\New\a\" + Decomposed, "safe: moving a root keeps each file name as the disk spells it");

            var part = Path.Combine(dir, "part.db");
            string from = @"D:\Music\a\" + Decomposed, to = @"D:\Music\z\" + Decomposed;
            Put(part, new[] { from, @"D:\Music\b.wav" });
            using (var os = global::Truedat.Store.OpenStore.Open(part, false, "selftest", now))
            using (var tx = os.Db.BeginTransaction())
            {
                os.Dal.RemapLocations(new Dictionary<string, string>(PathComparer.Instance) { [to] = from, [@"D:\Music\b.wav"] = @"D:\Music\b.wav" },
                    new[] { from, @"D:\Music\b.wav" }, @"D:\Music\a", @"D:\Music\z", os.Machine.ForWrites(os.Dal, false, now), now);
                tx.Complete();
            }
            assert(Present(part) == @"D:\Music\b.wav|" + to, "safe: so does moving one folder");
        }

        static void Surrogate(Action<bool, string> assert, string dir)
        {
            var store = Path.Combine(dir, "surrogate.db");
            const string broken = "D:\\Music\\bad\ud800name.wav";
            var r = Put(store, new[] { @"D:\Music\good.wav", broken }, new[] { broken + ".old.wav" },
                new List<global::Truedat.Store.ScanFailure> { new global::Truedat.Store.ScanFailure { Path = broken, Components = "decode", Error = "failed" } });
            assert(r.Unstorable == 1 && Present(store) == @"D:\Music\good.wav", $"safe: a name with half a character in it is reported, and the other files are stored ({r.Unstorable} reported)");
        }

        static void Convert(Action<bool, string> assert, string dir)
        {
            var ffmpeg = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? ".", "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  safe: conversion needs ffmpeg.exe beside the test binary"); return; }
            string bad = Path.Combine(dir, "bad.wav"), good = Path.Combine(dir, "good.wav"), there = Path.Combine(dir, "there.flac"), made = Path.Combine(dir, "made.flac");
            File.WriteAllText(bad, "not audio"); File.WriteAllText(there, "kept");
            WriteTone(good);
            int rc = Program.ConvertToFlac(ffmpeg, bad, there, 5);
            assert(rc != 0 && File.ReadAllText(there) == "kept", $"safe: a conversion that fails leaves the file that has its name (exit {rc}, still there: {File.Exists(there)})");
            rc = Program.ConvertToFlac(ffmpeg, good, made, 5);
            assert(rc == 0 && File.Exists(made) && File.ReadAllBytes(made).Take(4).SequenceEqual(new byte[] { 0x66, 0x4C, 0x61, 0x43 }), $"safe: one that works leaves a FLAC file (exit {rc})");
            var left = Directory.GetFiles(dir, "*.flac*").Select(f => Path.GetFileName(f)!).OrderBy(n => n).ToList();
            assert(left.SequenceEqual(new[] { "made.flac", "there.flac" }), $"safe: and nothing else ({string.Join(" ", left)})");
        }

        /// <summary>One second of a tone, mono, 16 bits, 44.1 kHz.</summary>
        internal static void WriteTone(string path)
        {
            using var w = new BinaryWriter(File.Create(path));
            w.Write(0x46464952); w.Write(36 + 88200); w.Write(0x45564157); w.Write(0x20746d66); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(44100); w.Write(88200); w.Write((short)2); w.Write((short)16); w.Write(0x61746164); w.Write(88200);
            for (int i = 0; i < 44100; i++) w.Write((short)(6000 * Math.Sin(i * 0.06)));
        }

        static void Synthesize(Action<bool, string> assert, string dir)
        {
            string mine = Path.Combine(dir, "mine.mp3"), ours = Path.Combine(dir, "ours.mp3"), half = Path.Combine(dir, "half.mp3");
            byte[] stub;
            using (var s = typeof(Program).Assembly.GetManifestResourceStream(typeof(Program).Assembly.GetManifestResourceNames().First(n => n.EndsWith("stub.mp3"))))
            using (var ms = new MemoryStream()) { s!.CopyTo(ms); stub = ms.ToArray(); }
            foreach (var (path, comment) in new[] { (mine, "ripped by hand"), (ours, "SYNTH:1:abc") })
            {
                File.WriteAllBytes(path, stub);
                using var f = TagLib.File.Create(path);
                f.Tag.Comment = comment; f.Save();
            }
            File.WriteAllBytes(half, stub);
            assert(!SynthesizeCommand.MayReplace(mine, stub), "safe: --synthesize does not write over a file it did not make");
            assert(SynthesizeCommand.MayReplace(ours, stub) && SynthesizeCommand.MayReplace(half, stub) && SynthesizeCommand.MayReplace(Path.Combine(dir, "none.mp3"), stub),
                "safe: it does write over its own, finished or not, and where there is nothing");
        }

        static void Reports(Action<bool, string> assert, string dir)
        {
            Directory.CreateDirectory(dir);
            var exe = typeof(Program).Assembly.Location;
            File.WriteAllText(Path.Combine(dir, "mbxmoods.json"), "{\"trackCount\":1,\"tracks\":{\"D:\\\\m\\\\a.wav\":{\"bpm\":100,\"valence\":0.5,\"arousal\":0.5,\"lastModified\":\"2026-05-01T00:00:00Z\"}}}");
            foreach (var (verb, file) in new[] { ("--list-speech", "mbxmoods-speech.csv"), ("--list-missing-smfm", "mbxmoods-smfm-missing.csv"), ("--list-smfm", "mbxmoods-smfm.csv"), ("--list-formats", "mbxmoods-formats.csv") })
            {
                var csv = Path.Combine(dir, file); File.WriteAllText(csv, "open elsewhere");
                string log; int exit;
                using (new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.Read))
                    log = ListRecordSelfTest.RunChild(exe, dir, $"--no-config {verb} mbxmoods.json", out exit);
                bool ok = exit == Failure.ExitFor(Failure.Kind.CannotWrite) && log.Contains(file) && !log.Contains("unexpected error");
                assert(ok, $"safe: {verb} with its report open in another program says so (exit {exit}) {(ok ? "" : log)}");
            }
            var store = Path.Combine(dir, "truedat.db"); Put(store, new[] { @"D:\Music\good.wav" });
            var matrix = Path.Combine(dir, "matrix.csv"); File.WriteAllText(matrix, "open elsewhere");
            using (new FileStream(matrix, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var printed = new StringWriter();
                int rc = global::Truedat.Store.TagMatrixCommand.Run(store, matrix, printed);
                assert(rc == Failure.ExitFor(Failure.Kind.CannotWrite) && printed.ToString().Contains("matrix.csv") && !File.Exists(matrix + ".tmp"), $"safe: so does --tag-matrix, and leaves nothing beside it (exit {rc})");
            }
        }
    }
}
