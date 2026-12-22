using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    /// <summary>An AIFF file's audio hash covers its sound chunk only, so adding, editing or removing its tags leaves the hash
    /// as it was. A hash an earlier build saved for the same bytes still counts as the same audio.</summary>
    internal static class AiffHashSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("An AIFF file's audio hash is of its sound chunk");
            Regions(assert);
            var dir = Path.Combine(SelfTestTemp.Root, "aiff-hash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try { Files(assert, dir); }
            catch (Exception ex) { assert(false, $"aiff hash: threw {ex.GetType().Name}: {ex.Message}"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static byte[] Be(int n) => new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n };

        /// <summary>One chunk: its name, its length, its bytes, and a pad byte when the length is odd.</summary>
        static byte[] Chunk(string id, int length, int? says = null)
            => Encoding.ASCII.GetBytes(id).Concat(Be(says ?? length)).Concat(new byte[length + (length & 1)]).ToArray();

        static byte[] Form(string type, params byte[][] chunks)
        {
            var body = chunks.SelectMany(c => c).ToArray();
            return Encoding.ASCII.GetBytes("FORM").Concat(Be(4 + body.Length)).Concat(Encoding.ASCII.GetBytes(type)).Concat(body).ToArray();
        }

        static void Regions(Action<bool, string> assert)
        {
            void Case(string name, long start, long end, byte[] file)
            {
                var got = Program.GetAiffSoundRegionCore(new MemoryStream(file));
                assert(got.Start == start && got.End == end, $"aiff hash: {name}: the sound is from {start} to {end} ({got.Start} to {got.End})");
            }
            Case("a plain file", 46, 154, Form("AIFF", Chunk("COMM", 18), Chunk("SSND", 108)));
            Case("a compressed-form file", 46, 154, Form("AIFC", Chunk("COMM", 18), Chunk("SSND", 108)));
            Case("a tag chunk of odd length in front", 58, 166, Form("AIFF", Chunk("ID3 ", 3), Chunk("COMM", 18), Chunk("SSND", 108)));
            Case("a tag chunk after the sound", 46, 154, Form("AIFF", Chunk("COMM", 18), Chunk("SSND", 108), Chunk("ID3 ", 500)));
            Case("a sound chunk that says it is longer than the file", 46, 154, Form("AIFF", Chunk("COMM", 18), Chunk("SSND", 108, says: 9000)));
            Case("no sound chunk", -1, -1, Form("AIFF", Chunk("COMM", 18), Chunk("ID3 ", 40)));
            Case("a chunk that runs past the end before any sound", -1, -1, Form("AIFF", Chunk("COMM", 18, says: 9000)));
            Case("another kind of file", -1, -1, Encoding.ASCII.GetBytes("RIFF").Concat(Be(100)).Concat(Encoding.ASCII.GetBytes("WAVE")).Concat(Chunk("SSND", 108)).ToArray());
            Case("a file too short to say what it is", -1, -1, new byte[] { 70, 79, 82, 77, 0 });
        }

        static void Files(Action<bool, string> assert, string dir)
        {
            var tools = AppDomain.CurrentDomain.BaseDirectory;
            string ffmpeg = Path.Combine(tools, "ffmpeg.exe"), exe = typeof(Program).Assembly.Location;
            if (!File.Exists(ffmpeg)) { Console.WriteLine("  NOT RUN  aiff hash: needs ffmpeg.exe beside the test binary to make the files"); return; }
            var music = Path.Combine(dir, "music"); Directory.CreateDirectory(music);
            var track = Path.Combine(music, "tone.aiff"); var catalog = Path.Combine(dir, "mbxmoods.json");
            ListRecordSelfTest.RunChild(ffmpeg, music, "-v error -f lavfi -i sine=frequency=440:duration=25 -ac 2 -ar 44100 -c:a pcm_s16be -y tone.aiff", out _);
            ListRecordSelfTest.RunChild(ffmpeg, music, "-v error -f lavfi -i sine=frequency=880:duration=25 -ac 2 -ar 44100 -c:a pcm_s16be -y other.aiff", out _);
            var otherTrack = Path.Combine(music, "other.aiff");

            (string? Sha, string Source, string? Earlier) Hash(string path)
            {
                var (_, sha, source) = Program.ComputeFileMd5AndAudioSha(path, new FileInfo(path).Length, false, out _, out var earlier, out _);
                return (sha, source, earlier);
            }
            // What a build before this one gave the file: the hash of the region the tag library names, or of the whole file.
            string? Before(string path)
            {
                long size = new FileInfo(path).Length, s, e;
                using (var f = TagLib.File.Create(path)) { s = f.InvariantStartPosition; e = f.InvariantEndPosition; }
                if (e <= s || s < 0 || e > size) { s = 0; e = size; }
                return Program.ComputeMd5AndShas(path, size, false, out _, out _, (s, e)).shas[0];
            }
            void Tag(string path, string title, int comment)
            {
                using var f = TagLib.File.Create(path);
                f.Tag.Title = title; f.Tag.Comment = new string('c', comment);
                f.Save();
            }

            var plain = Hash(track); string? plainBefore = Before(track);
            assert(plain.Sha != null && plain.Source == "invariant", $"aiff hash: a file with no tags is hashed over its sound ({plain.Source})");
            assert(plain.Earlier != null && plain.Earlier == plainBefore && plain.Earlier != plain.Sha, "aiff hash: the hash an earlier build gave a file with no tags is known beside it");

            Tag(track, "One", 50);
            var tagged = Hash(track); string? taggedBefore = Before(track);
            assert(tagged.Sha == plain.Sha && tagged.Source == plain.Source, $"aiff hash: the first tag leaves the hash as it was ({plain.Sha?.Substring(0, 8)}, {tagged.Sha?.Substring(0, 8)})");
            assert(tagged.Earlier != null && tagged.Earlier == taggedBefore && tagged.Earlier != plain.Earlier, "aiff hash: the hash an earlier build gave a tagged file is known beside it");

            Tag(otherTrack, "One", 50);
            var other = Hash(otherTrack);
            assert(other.Sha != null && other.Sha != tagged.Sha, "aiff hash: a file with other sound and the same tags has another hash");

            Tag(track, "Another title, longer than the first", 4000);
            var edited = Hash(track);
            assert(edited.Sha == plain.Sha, $"aiff hash: an edit to the tags leaves the hash as it was ({edited.Sha?.Substring(0, 8)})");
            using (var f = TagLib.File.Create(track)) { f.RemoveTags(TagLib.TagTypes.AllTags); f.Save(); }
            var bare = Hash(track);
            assert(bare.Sha == plain.Sha, $"aiff hash: removing the tags leaves the hash as it was ({bare.Sha?.Substring(0, 8)})");

            if (!File.Exists(Path.Combine(tools, "essentia_streaming_extractor_music.exe"))) { Console.WriteLine("  NOT RUN  aiff hash: the scan cases need the extractor beside the test binary"); return; }
            var otherMusic = Path.Combine(dir, "other"); Directory.CreateDirectory(otherMusic);
            File.Move(otherTrack, Path.Combine(otherMusic, "other.aiff")); otherTrack = Path.Combine(otherMusic, "other.aiff");
            const double Marked = 77.7;
            string Child(string args, out int exit) => ListRecordSelfTest.RunChild(exe, dir, "--no-config " + args + " --moods \"" + catalog + "\"", out exit);
            ConcurrentDictionary<string, TrackEntry> Load()
            {
                var d = new ConcurrentDictionary<string, TrackEntry>(PathComparer.Instance);
                Program.LoadExistingMoodsForStore(catalog, d);
                return d;
            }
            TrackEntry? Entry(string name) => Load().Where(kv => Path.GetFileName(kv.Key) == name).Select(kv => kv.Value).FirstOrDefault();
            // The catalog as an earlier build left it: its hash and its word for it, and no head hash to go by. The tempo is
            // one no analysis of a tone gives, so an entry that still has it was not analyzed again.
            void AsBefore(string name, string hash, bool wholeFile)
            {
                var d = Load();
                var e = d.First(kv => Path.GetFileName(kv.Key) == name).Value;
                e.AudioStreamSha256 = hash; e.AudioStreamSha256Source = wholeFile ? "whole-file" : null;
                e.Features.Bpm = Marked;
                e.FingerprintV1!.AudioHead64kMd5 = new string('0', 32); e.FingerprintV1.AudioHead64kMd5Source = wholeFile ? "whole-file-start" : "invariant";
                Program.SaveResultsForStore(catalog, d);
                var sidecar = Path.ChangeExtension(catalog, ".mbxs"); if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            string scan = "--no-store --folder \"" + music + "\"";
            Child(scan, out int first);
            var saved = Entry("tone.aiff");
            assert(first == 0 && saved?.AudioStreamSha256 == plain.Sha && saved?.AudioStreamSha256Source == null,
                $"aiff hash: a scan saves the hash of the sound alone (exit {first}, {saved?.AudioStreamSha256Source})");
            assert(saved?.FingerprintV1?.AudioHead64kMd5Source == "invariant", $"aiff hash: the head hash is of the start of the sound ({saved?.FingerprintV1?.AudioHead64kMd5Source})");

            // A tag added after the scan: the file changed, its audio did not, and it is not analyzed again.
            Tag(track, "Tagged after the scan", 300);
            var output = Child(scan, out int afterTag);
            assert(afterTag == 0 && output.Contains("1 cached, 0 analyzed") && Entry("tone.aiff")?.AudioStreamSha256 == plain.Sha, $"aiff hash: a file tagged after its scan is not analyzed again (exit {afterTag})");

            // A tagged file an earlier build scanned: its saved hash is of its tags.
            string old = Hash(track).Earlier!;
            AsBefore("tone.aiff", old, wholeFile: false);
            Child("--no-store --verify", out int verify);
            assert(verify == 0 && Entry("tone.aiff")?.AudioStreamSha256 == old, $"aiff hash: a verify finds nothing wrong with the earlier hash and leaves it (exit {verify})");
            File.SetLastWriteTimeUtc(track, DateTime.UtcNow.AddMinutes(-5));
            output = Child(scan, out int again);
            assert(again == 0 && output.Contains("1 cached, 0 analyzed") && Entry("tone.aiff")?.AudioStreamSha256 == plain.Sha && Entry("tone.aiff")?.AudioStreamSha256Source == null,
                $"aiff hash: a changed file with the earlier hash is known by it, gets the hash of its sound and is not analyzed again (exit {again}, {Entry("tone.aiff")?.AudioStreamSha256?.Substring(0, 8)})");

            // The earlier hash of a tagged file says nothing of its sound, so it finds no other file's entry: a file with other
            // sound and the same tags is analyzed.
            AsBefore("tone.aiff", old, wholeFile: false);
            File.Delete(track);
            using (var f = TagLib.File.Create(otherTrack)) { f.RemoveTags(TagLib.TagTypes.AllTags); f.Save(); }
            Tag(otherTrack, "Tagged after the scan", 300);
            File.Move(otherTrack, Path.Combine(music, "other.aiff"));
            assert(Hash(Path.Combine(music, "other.aiff")).Earlier == old, "aiff hash: two files with other sound and the same tags had the same earlier hash");
            output = Child(scan, out int elsewhere);
            assert(elsewhere == 0 && output.Contains("0 cached, 1 analyzed") && Entry("other.aiff")?.AudioStreamSha256 == other.Sha,
                $"aiff hash: a file is not taken for another by the earlier hash of its tags (exit {elsewhere}, {Entry("other.aiff")?.AudioStreamSha256?.Substring(0, 8)})");

            // A file with no tags an earlier build scanned, in a library with a store: the hash of the whole file is replaced.
            var bareTrack = Path.Combine(music, "other.aiff");
            using (var f = TagLib.File.Create(bareTrack)) { f.RemoveTags(TagLib.TagTypes.AllTags); f.Save(); }
            Child(scan, out _);
            var whole = Hash(bareTrack);
            AsBefore("other.aiff", whole.Earlier!, wholeFile: true);
            File.SetLastWriteTimeUtc(bareTrack, DateTime.UtcNow.AddMinutes(-9));
            string withStore = "--store --folder \"" + music + "\"";
            output = Child(withStore, out int stored);
            var kept = Entry("other.aiff");
            assert(stored == 0 && output.Contains("0 analyzed") && kept?.AudioStreamSha256 == whole.Sha && kept?.AudioStreamSha256Source == null,
                $"aiff hash: with a store, a file with no tags and the earlier hash of the whole file gets the hash of its sound and is not analyzed again (exit {stored}, {kept?.AudioStreamSha256?.Substring(0, 8)}, {kept?.AudioStreamSha256Source})");
            output = Child(withStore, out int settled);
            assert(settled == 0 && output.Contains("0 analyzed") && Entry("other.aiff")?.AudioStreamSha256 == whole.Sha, $"aiff hash: the next scan with the store keeps that hash (exit {settled})");

            // The other two kinds of scan: a library scan and a scan of one file. Each knows a tagged file by its earlier hash,
            // gives it the hash of its sound and does not analyze it again.
            var lib = Directory.CreateDirectory(Path.Combine(dir, "Library")).FullName;
            var libMusic = Directory.CreateDirectory(Path.Combine(dir, "library-music")).FullName;
            var libTrack = Path.Combine(libMusic, "tone.aiff");
            ListRecordSelfTest.RunChild(ffmpeg, libMusic, "-v error -f lavfi -i sine=frequency=660:duration=25 -ac 2 -ar 44100 -c:a pcm_s16be -y tone.aiff", out _);
            Tag(libTrack, "In a library", 120);
            File.WriteAllText(Path.Combine(lib, "iTunes Music Library.xml"),
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<plist version=\"1.0\">\n<dict>\n\t<key>Tracks</key>\n\t<dict>\n"
                + "\t\t<key>1</key>\n\t\t<dict>\n\t\t\t<key>Track ID</key><integer>1</integer>\n\t\t\t<key>Name</key><string>tone</string>\n"
                + "\t\t\t<key>Artist</key><string>Fixture</string>\n\t\t\t<key>Total Time</key><integer>25000</integer>\n"
                + "\t\t\t<key>Location</key><string>" + new Uri(libTrack).AbsoluteUri + "</string>\n\t\t</dict>\n\t</dict>\n</dict>\n</plist>\n");
            catalog = Path.Combine(lib, Program.MoodsFileName);   // the helpers above now read and write the library's catalog
            var libHash = Hash(libTrack);
            string Library(out int exit) => ListRecordSelfTest.RunChild(exe, lib, "--no-config --no-store -p 1", out exit);
            Library(out int libFirst);
            assert(libFirst == 0 && Entry("tone.aiff")?.AudioStreamSha256 == libHash.Sha, $"aiff hash: a library scan saves the hash of the sound alone (exit {libFirst})");
            void Route(string name, Func<int> run)
            {
                AsBefore("tone.aiff", libHash.Earlier!, wholeFile: false);
                File.SetLastWriteTimeUtc(libTrack, File.GetLastWriteTimeUtc(libTrack).AddMinutes(-7));
                int exit = run();
                var e = Entry("tone.aiff");
                assert(exit == 0 && e?.AudioStreamSha256 == libHash.Sha && e?.AudioStreamSha256Source == null && e?.Features.Bpm == Marked,
                    $"aiff hash: {name} knows a tagged file by its earlier hash, gives it the hash of its sound and does not analyze it again (exit {exit}, {e?.AudioStreamSha256?.Substring(0, 8)}, {e?.AudioStreamSha256Source}, tempo {e?.Features.Bpm})");
            }
            Route("a library scan", () => { Library(out int x); return x; });
            Route("a scan of one file", () => { Child("--no-store --analyze-file \"" + libTrack + "\"", out int x); return x; });
        }
    }
}
