using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>An unchanged cache hit reads a file's tags only where the store lacks them (<see cref="TagsReadIndex.NeedsRead"/>).</summary>
    internal static class TagsReadIndexSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var read = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var index = new Dictionary<string, DateTime>(PathComparer.Instance) { [@"D:\m\read.flac"] = read, [@"D:\m\unread.flac"] = DateTime.MinValue };
            var files = new Dictionary<string, DateTime>(PathComparer.Instance);
            FileStat Stat(string p) => files.TryGetValue(p, out var t) ? new FileStat { Exists = true, LastWriteTimeUtc = t } : default;

            assert(!TagsReadIndex.NeedsRead(index, @"d:/M/READ.flac", Stat), "tags-read: a copy whose tags were read, with no lyrics file beside it, is not read again (any spelling of its path)");
            assert(TagsReadIndex.NeedsRead(index, @"D:\m\unread.flac", Stat), "tags-read: a copy whose tags were never read is read");
            assert(TagsReadIndex.NeedsRead(index, @"D:\m\new.flac", Stat), "tags-read: a copy the store does not hold is read");
            files[@"D:\m\read.lrc"] = read.AddMinutes(-1);
            assert(!TagsReadIndex.NeedsRead(index, @"D:\m\read.flac", Stat), "tags-read: a lyrics file older than the read is not a reason to read again");
            files[@"D:\m\read.lrc"] = read.AddMinutes(1);
            assert(TagsReadIndex.NeedsRead(index, @"D:\m\read.flac", Stat), "tags-read: a lyrics file written after the read is");
            assert(!TagsReadIndex.NeedsRead(null, @"D:\m\unread.flac", Stat), "tags-read: with no index (the store could not be read) no hit reads tags on its account");
            Collision(assert);
            FileChangedWhileOff(assert);
            LyricsFileRemoved(assert);
            AdoptedLibrary(assert);
        }

        // Review 2026-12-12, TD-TAGS: a file replaced, or only retagged, while the capture is off. The store keeps the tags it read
        // before, but they are no longer this file's: the next scan with the capture on must read them again.
        static void FileChangedWhileOff(Action<bool, string> assert)
        {
            string root = Path.Combine(SelfTestTemp.Root, "tagsoff-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var what in new[] { "replaced by other audio", "replaced, its date unchanged", "retagged, its audio unchanged", "not changed" })
                foreach (bool cacheHit in new[] { false, true })
                {
                    string dir = Path.Combine(root, Guid.NewGuid().ToString("N")), music = Path.Combine(dir, "m"); Directory.CreateDirectory(music);
                    string file = Path.Combine(music, "x.flac"), store = Path.Combine(dir, "truedat.db");
                    var day = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
                    TrackEntry Make(char sha, DateTime modified, string? title) => new TrackEntry
                    {
                        Features = new TrackFeatures { Artist = "Fixture", Title = "x", Bpm = 120, Danceability = 0.5, Mfcc = new[] { 1.5, -2.25 } },
                        AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames", LastModified = modified,
                        TagFacts = title == null ? null : new List<TagFacts.Fact> { new TagFacts.Fact { Name = "title", Value = title, Source = "TITLE" } },
                        TagItems = title == null ? null : new List<TagItems.Row>(),
                    };
                    void Scan(TrackEntry e, bool hit) => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [file] = e },
                        music, "primary", !hit, hit ? "import" : "essentia", hit ? "1" : "tagsoff-selftest", hit ? ImportCommand.ScanCachePrefix + "fixture" : "fixture", null, null);
                    string Title() { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar("SELECT value FROM tag_fact WHERE name = 'title';") ?? "(none)"; }
                    long Seq() { using var db = SqliteDb.OpenReadOnly(store); return long.Parse(db.ExecScalar("SELECT change_seq FROM track_copy;") ?? "0"); }
                    bool Needs() => TagsReadIndex.NeedsRead(TagsReadIndex.Load(store), file, _ => default);
                    string label = $"tags-read: a file {what} while the capture is off ({(cacheHit ? "cached" : "analyzed")})";

                    Scan(Make('a', day, "First"), false);
                    assert(!Needs() && Title() == "First", label + ": the fixture's tags were read");
                    long before = Seq();
                    var off = what[0] == 'n' ? Make('a', day, null) : what.StartsWith("retagged") ? Make('a', day.AddDays(1), null) : Make('b', what.Contains("date") ? day : day.AddDays(1), null);
                    Scan(off, cacheHit);
                    bool changed = what != "not changed";
                    assert(Needs() == changed, label + (changed ? ": the next scan with it on reads the tags again" : ": the tags are not read again"));
                    assert(Title() == "First", label + ": what was captured before is kept until then");
                    if (changed) assert(Seq() > before, label + ": a reader of changes is told the copy's tags are not known any more");
                    if (!changed) continue;
                    off.TagFacts = new List<TagFacts.Fact> { new TagFacts.Fact { Name = "title", Value = "Second", Source = "TITLE" } }; off.TagItems = new List<TagItems.Row>();
                    Scan(off, true);
                    assert(Title() == "Second" && !Needs(), label + ": that read replaces them and is not repeated (" + Title() + ")");
                }
            }
            catch (Exception ex) { assert(false, "tags-read: a file changed while the capture is off threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        static TrackEntry Plain(List<TagMining.Found>? found = null) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = "x", Bpm = 120, Danceability = 0.5, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string('d', 64), AudioStreamSha256Source = "flac-frames", LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagFacts = new List<TagFacts.Fact>(), TagItems = new List<TagItems.Row>(), TagFound = found,
        };

        // Implementation review 2026-12-12: a lyrics file deleted since the read left what was found in it in the store for good.
        static void LyricsFileRemoved(Action<bool, string> assert)
        {
            string root = Path.Combine(SelfTestTemp.Root, "tagslrc-" + Guid.NewGuid().ToString("N"));
            try
            {
                string music = Path.Combine(root, "m"); Directory.CreateDirectory(music);
                string file = Path.Combine(music, "x.flac"), lrc = Path.Combine(music, "x.lrc"), store = Path.Combine(root, "truedat.db");
                File.WriteAllText(lrc, "[00:01.00]one\n[00:02.00]two\n");
                File.SetLastWriteTimeUtc(lrc, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc));
                FileStat Stat(string p) => File.Exists(p) ? new FileStat { Exists = true, LastWriteTimeUtc = File.GetLastWriteTimeUtc(p) } : default;
                void Scan() => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [file] = Plain(TagMining.FromLyricsFiles(file)) },
                    music, "primary", true, "essentia", "tagslrc-selftest", "fixture", null, null);
                string Held() { using var db = SqliteDb.OpenReadOnly(store); return db.ExecScalar("SELECT count(*) FROM tag_found WHERE source = 'lyrics-file';") ?? ""; }
                Scan();
                assert(Held() != "0" && !TagsReadIndex.NeedsRead(TagsReadIndex.Load(store), file, Stat), "tags-read: a lyrics file still there and not written since is not read again (" + Held() + " rows)");
                File.Delete(lrc);
                assert(TagsReadIndex.NeedsRead(TagsReadIndex.Load(store), file, Stat), "tags-read: a lyrics file the store has facts from, now gone, is a reason to read again");
                Scan();
                assert(Held() == "0" && !TagsReadIndex.NeedsRead(TagsReadIndex.Load(store), file, Stat), "tags-read: that read removes them and is not repeated (" + Held() + " rows)");
            }
            catch (Exception ex) { assert(false, "tags-read: a lyrics file removed threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // Implementation review 2026-12-12: a store that came from another computer, whose library folder is still that computer's
        // because this one had the same path as a mirror. A scan here writes that copy, so it is the one whose read counts.
        static void AdoptedLibrary(Action<bool, string> assert)
        {
            string root = Path.Combine(SelfTestTemp.Root, "tagsadopt-" + Guid.NewGuid().ToString("N"));
            try
            {
                string music = Path.Combine(root, "m"); Directory.CreateDirectory(music);
                string file = Path.Combine(music, "x.flac"), store = Path.Combine(root, "truedat.db"), now = DateTime.UtcNow.ToString("o");
                void Scan() => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [file] = Plain() },
                    music, "primary", true, "essentia", "tagsadopt-selftest", "fixture", null, null);
                Scan();
                using (var os = OpenStore.Open(store, false, "selftest", now))
                using (var tx = os.Db.BeginTransaction())
                {
                    string other = Uuid7.New(); os.Dal.InsertMachine(other, "FORMER-HOST", now);
                    os.Dal.ExecBound("UPDATE library_root SET machine_id = ?;", other);
                    os.Dal.ExecBound("INSERT INTO library_root(machine_id, path, role, created_utc) VALUES ((SELECT value FROM store_meta WHERE key = 'machine_id'), (SELECT path FROM library_root LIMIT 1), 'mirror', ?);", now);
                    tx.Complete();
                }
                Scan();
                using (var db = SqliteDb.OpenReadOnly(store))
                    assert(db.ExecScalar("SELECT count(*) || '|' || max(root_role) || '|' || max(hostname) FROM present_copy;") == "1|primary|FORMER-HOST",
                        "tags-read: the fixture's copy is the former computer's, and a scan here writes that one (" + db.ExecScalar("SELECT count(*) || '|' || max(root_role) || '|' || max(hostname) FROM present_copy;") + ")");
                assert(!TagsReadIndex.NeedsRead(TagsReadIndex.Load(store), file, _ => default), "tags-read: its tags were read, so an unchanged file is not read again on every scan");
            }
            catch (Exception ex) { assert(false, "tags-read: an adopted library threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // CR-2 (code review 2026-12-07): present_copy holds every machine's copies, and two machines can hold the same path. The index is
        // this computer's view: the library's own (primary) folders of this host, or of the store's home a scan here adopts. Another
        // machine's copy at the same path must not stand in for this one's, whichever of the two rows the view returns last.
        static void Collision(Action<bool, string> assert)
        {
            string root = Path.Combine(SelfTestTemp.Root, "tagsread-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (bool localRead in new[] { true, false })
                {
                    string music = Path.Combine(root, localRead ? "a" : "b", "m"); Directory.CreateDirectory(music);
                    string file = Path.Combine(music, "x.flac");
                    string store = Path.Combine(root, localRead ? "a" : "b", "truedat.db");
                    var entry = new TrackEntry
                    {
                        Features = new TrackFeatures { Artist = "Fixture", Title = "x", Bpm = 120, Danceability = 0.5, Mfcc = new[] { 1.5, -2.25 } },
                        AudioStreamSha256 = new string('c', 64), AudioStreamSha256Source = "flac-frames",
                        LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                        TagFacts = new List<TagFacts.Fact>(), TagItems = new List<TagItems.Row>(),
                    };
                    ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [file] = entry },
                        music, "primary", true, "essentia", "tagsread-selftest", "fixture", null, null);
                    string now = DateTime.UtcNow.ToString("o"), read = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).ToString("o");
                    using (var os = OpenStore.Open(store, false, "selftest", now))
                    using (var tx = os.Db.BeginTransaction())
                    {
                        var dal = os.Dal;
                        string other = Uuid7.New();
                        dal.InsertMachine(other, "OTHER-HOST", now);
                        long otherRoot = dal.EnsureRoot(other, music, "mirror", now);   // a machine that mirrors this library at the same path
                        long local; using (var st = os.Db.Prepare("SELECT id FROM track_location;")) { st.Step(); local = st.GetInt64(0); }
                        var cols = new List<string>();
                        using (var st = os.Db.Prepare("PRAGMA table_info(track_location);")) while (st.Step()) cols.Add(st.GetString(1)!);
                        string copy = string.Join(", ", cols.Where(c => c != "id"));
                        string pick = string.Join(", ", cols.Where(c => c != "id").Select(c => c == "root_id" ? otherRoot.ToString() : c));
                        os.Db.Exec($"INSERT INTO track_location({copy}) SELECT {pick} FROM track_location WHERE id = {local};");
                        long foreign; using (var st = os.Db.Prepare("SELECT max(id) FROM track_location;")) { st.Step(); foreign = st.GetInt64(0); }
                        var ccols = new List<string>();
                        using (var st = os.Db.Prepare("PRAGMA table_info(track_copy);")) while (st.Step()) ccols.Add(st.GetString(1)!);
                        string ccopy = string.Join(", ", ccols);
                        string cpick = string.Join(", ", ccols.Select(c => c == "location_id" ? foreign.ToString() : c));
                        os.Db.Exec($"INSERT INTO track_copy({ccopy}) SELECT {cpick} FROM track_copy WHERE location_id = {local};");
                        // One copy's tags were read, the other's not. The other machine's row is the later one, so it is the one a
                        // path-only index keeps.
                        dal.ExecBound("UPDATE track_copy SET tags_read_utc = ? WHERE location_id = ?;", localRead ? read : null, local);
                        dal.ExecBound("UPDATE track_copy SET tags_read_utc = ? WHERE location_id = ?;", localRead ? null : read, foreign);
                        tx.Complete();
                    }
                    var index = TagsReadIndex.Load(store, Environment.MachineName);
                    FileStat None(string p) => default;
                    bool needs = TagsReadIndex.NeedsRead(index, file, None);
                    assert(index != null && needs == !localRead,
                        localRead ? "tags-read: this computer's copy was read and another machine's copy at the same path was not: no read"
                                  : "tags-read: this computer's copy was never read and another machine's copy at the same path was: it is read");
                }
            }
            catch (Exception ex) { assert(false, "tags-read: the same path on two machines threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
