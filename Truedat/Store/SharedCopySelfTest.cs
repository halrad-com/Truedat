using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>Files with the same audio share one description in the store. When one of them gets other audio, it leaves with
    /// its own description and the files that did not change keep theirs.</summary>
    internal static class SharedCopySelfTest
    {
        const string Root = @"D:\Music", A = Root + @"\a\x.wav", B = Root + @"\b\x.wav", C = Root + @"\c\x.wav";
        static readonly string Old = new string('a', 64), New = new string('b', 64);

        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Files that share their audio, when one of them changes");
            One(assert, "the first copy changes", A, B);
            One(assert, "the second copy changes", B, A);
            Both(assert);
            Alone(assert);
        }

        static void One(Action<bool, string> assert, string name, string changed, string kept)
        {
            using var s = new Fixture();
            s.Put((A, Old, 120), (B, Old, 120));
            assert(s.EntityOf(A) == s.EntityOf(B), $"shared copy: {name}: two files with the same audio share one entity");
            s.Put((changed, New, 90));
            assert(s.Is(changed, New, 90) && s.Is(kept, Old, 120), $"shared copy: {name}: each file has its own hash and values ({s})");
            s.Put((kept, Old, 120));
            assert(s.Is(changed, New, 90) && s.Is(kept, Old, 120), $"shared copy: {name}: seeing the unchanged file again changes neither ({s})");
        }

        static void Both(Action<bool, string> assert)
        {
            using var s = new Fixture();
            s.Put((A, Old, 120), (B, Old, 120));
            s.Put((A, New, 90), (B, New, 90));
            assert(s.Is(A, New, 90) && s.Is(B, New, 90) && s.EntityOf(A) == s.EntityOf(B),
                $"shared copy: two copies replaced by the same new audio share one entity again ({s})");
        }

        static void Alone(Action<bool, string> assert)
        {
            using var s = new Fixture();
            s.Put((A, Old, 120));
            var before = s.EntityOf(A);
            s.Put((A, New, 90));
            assert(s.EntityOf(A) == before && s.Is(A, New, 90), $"shared copy: a file with no other copy keeps its entity when its audio changes ({s})");
            s.Put((C, Old, 120));
            assert(s.Is(A, New, 90) && s.Is(C, Old, 120), $"shared copy: a new file with the audio another file used to have gets its own description ({s})");
            s.Put((A, Old, 120));
            assert(s.Is(A, Old, 120) && s.EntityOf(A) == s.EntityOf(C), $"shared copy: a file that gets its old audio back is described by it ({s})");
        }

        sealed class Fixture : IDisposable
        {
            readonly string _dir = Path.Combine(SelfTestTemp.Root, "shared-copy-" + Guid.NewGuid().ToString("N"));
            string Store => Path.Combine(_dir, "truedat.db");
            internal Fixture() => Directory.CreateDirectory(_dir);

            internal void Put(params (string Path, string Sha, int Bpm)[] files)
            {
                var d = new Dictionary<string, TrackEntry>(PathComparer.Instance);
                foreach (var f in files)
                    d[f.Path] = new TrackEntry
                    {
                        AudioStreamSha256 = f.Sha, LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                        Features = new TrackFeatures { Artist = "A", Title = "T", Bpm = f.Bpm },
                    };
                ImportCommand.ExecuteEntries(Store, d, Root, "primary", true, "essentia", "output-x64.5", "scan", null, null);
            }

            T Read<T>(Func<OpenStore, T> read) { using var os = OpenStore.Open(Store, false, "selftest", DateTime.UtcNow.ToString("o")); return read(os); }
            internal string? EntityOf(string path) => Read(os => os.Db.ExecScalar("SELECT entity_id FROM track_location WHERE display_path = '" + path + "';"));
            Dictionary<string, TrackEntry> All() => Read(os => os.Dal.ReadAllLocationEntries().ToDictionary(e => e.DisplayPath, e => e.Entry, StringComparer.OrdinalIgnoreCase));
            internal bool Is(string path, string sha, double bpm) => All().TryGetValue(path, out var e) && e.AudioStreamSha256 == sha && e.Features?.Bpm == bpm;
            public override string ToString() => string.Join(", ", All().Select(kv => $"{kv.Key.Substring(Root.Length + 1)}={kv.Value.AudioStreamSha256?.Substring(0, 1)}/{kv.Value.Features?.Bpm}"));
            public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
        }
    }
}
