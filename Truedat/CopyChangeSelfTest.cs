using System;
using System.Collections.Generic;
using System.IO;
using Truedat.Store;

namespace Truedat
{
    /// <summary>Store schema v7, per copy: when its tags were read and by which run (track_copy.tags_read_utc / tags_read_run_id),
    /// and the number of the last change to anything kept for it (track_copy.change_seq, from store_meta 'change_seq'), so a reader
    /// can ask exactly which copies changed since a number it kept. Plus the views present_copy and tag_fact_typed.</summary>
    internal static class CopyChangeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var root = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "copychange-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                using (StoreLog.Quiet())
                {
                    Stamps(assert, root);
                    Locations(assert, root);
                    RootOwner(assert, root);
                    Codec(assert, root);
                    Hashes(assert, root);
                    EmbeddedNul(assert, root);
                }
            }
            catch (Exception ex) { assert(false, "copy-change: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // A stored text value comes back whole: SQLite keeps what was bound by its byte count, and the read must use that count too, not
        // stop at the first NUL. A tag value holding U+0000 read back cut short compared unequal to the same value read again, so an
        // unchanged copy took a new change number on every scan (MBXGO review DB1).
        static void EmbeddedNul(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "m5"); Directory.CreateDirectory(music);
            string f = Path.Combine(music, "n.flac");
            var store = Path.Combine(root, "l5", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "l5"));
            string value = "a" + (char)0 + "b";
            TrackEntry WithNul() { var e = Entry('n', 0.5); e.TagFacts!.Add(new TagFacts.Fact { Name = "comment-free", Value = value, Source = "fixture", Mapped = false }); return e; }
            Scan(store, music, f, WithNul());
            string held;
            using (var db = SqliteDb.Open(store, create: false))
            using (var st = db.Prepare("SELECT value FROM tag_fact WHERE name = 'comment-free';"))
                held = st.Step() ? st.GetString(0) ?? "NULL" : "none";
            long first = long.Parse(Seq(store, f));
            Scan(store, music, f, WithNul());
            long second = long.Parse(Seq(store, f));
            string empty;
            using (var db = SqliteDb.Open(store, create: false))
            using (var st = db.Prepare("SELECT ?;"))
            {
                st.Bind(1, "");
                empty = st.Step() ? (st.IsNull(0) ? "NULL" : "'" + st.GetString(0) + "'") : "none";
            }
            assert(held == value && second == first && empty == "''",
                $"copy-change: a text value holding U+0000 reads back whole ({held.Length} chars, want 3) and the same tags read again are no change ({first} -> {second}); '' stays '' ({empty})");
        }

        static TrackEntry Entry(char sha, double dance, string? title = "t", bool tagsRead = true) => new TrackEntry
        {
            Features = new TrackFeatures { Artist = "Fixture", Title = title!, Bpm = 120, Danceability = dance, Mfcc = new[] { 1.5, -2.25 } },
            AudioStreamSha256 = new string(sha, 64), AudioStreamSha256Source = "flac-frames",
            LastModified = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            TagFacts = tagsRead ? new List<TagFacts.Fact>() : null,
            TagItems = tagsRead ? new List<TagItems.Row>() : null,
            TagFound = tagsRead ? new List<TagMining.Found>() : null,
        };

        static void Scan(string store, string music, string path, TrackEntry e, string producer = "essentia")
            => ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [path] = e },
                   music, "primary", true, producer, producer == "essentia" ? "copychange-selftest" : "1", "fixture", null, null);

        static string Q(string store, string sql)
        {
            using var db = SqliteDb.Open(store, create: false);
            return db.ExecScalar(sql) ?? "NULL";
        }

        static string Seq(string store, string path) => Q(store, $"SELECT coalesce(c.change_seq, 'NULL') FROM track_copy c JOIN track_location l ON l.id = c.location_id WHERE l.display_path = '{path}';");

        // C1: a change to where a copy sits is a change. A root folded into the one around it, and a root moved to a new path, give
        // the copies they touch new numbers, so a reader asking for changes after N sees the new path.
        static void Locations(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "m2"), sub = Path.Combine(music, "sub"); Directory.CreateDirectory(sub);
            string x = Path.Combine(music, "x.flac"), y = Path.Combine(sub, "y.flac");
            var store = Path.Combine(root, "l2", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "l2"));
            Scan(store, sub, y, Entry('y', 0.6));   // y's root first: the inner folder
            long beforeFold = long.Parse(Seq(store, y));
            string rootsBefore = Q(store, "SELECT count(*) FROM library_root;");
            Scan(store, music, x, Entry('x', 0.5));  // then the folder around it, which folds the inner root; y itself is not written
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o"))) { }   // and a writing open folds what is left
            string rootsAfter = Q(store, "SELECT count(*) FROM library_root;");
            long afterFold = long.Parse(Seq(store, y));
            assert(rootsBefore == "1" && rootsAfter == "1" && afterFold > beforeFold && Q(store, $"SELECT root_path FROM present_copy WHERE display_path = '{y}';") == music,
                $"copy-change: a copy whose root is folded into the root around it gets a new number and shows the outer root (roots {rootsBefore} -> {rootsAfter}, {beforeFold} -> {afterFold})");

            long beforeMove = long.Parse(Seq(store, x));
            string moved = Path.Combine(root, "m3");
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            using (var tx = os.Db.BeginTransaction())
            {
                long rootId = long.Parse(os.Db.ExecScalar("SELECT id FROM library_root;")!);
                os.Dal.MoveRoot(rootId, moved);
                tx.Complete();
            }
            string xMoved = Path.Combine(moved, "x.flac"), yMoved = Path.Combine(moved, "sub", "y.flac");
            string after = Seq(store, xMoved) + "/" + Seq(store, yMoved);
            assert(after != "NULL/NULL" && long.Parse(Seq(store, xMoved)) > beforeMove && Seq(store, xMoved) == Seq(store, yMoved),
                $"copy-change: moving a root numbers every copy under it, all with one number ({beforeMove} -> {after})");
            string pc = Q(store, $"SELECT root_path || '|' || display_path FROM present_copy WHERE display_path = '{xMoved}';");
            assert(pc.StartsWith(moved + "|", StringComparison.OrdinalIgnoreCase), $"copy-change: present_copy shows the moved path ({pc})");
        }

        // D4 (2026-12-07): a root's role or owner is part of what present_copy shows for every copy under it (root_role, machine_id,
        // hostname). A mirror root promoted to primary by a later import, and the library's folders handed to the computer that adopts
        // the store, change that for copies the write never touches, so those copies must take a new number too.
        static void RootOwner(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "m6"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac");
            var store = Path.Combine(root, "l6", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "l6"));
            string Meta() => Q(store, "SELECT value FROM store_meta WHERE key = 'change_seq';");
            string Shown(string path) => Q(store, $"SELECT root_role || '|' || hostname FROM present_copy WHERE display_path = '{path}';");

            ImportCommand.ExecuteEntries(store, new Dictionary<string, TrackEntry>(PathComparer.Instance) { [a] = Entry('a', 0.5) },
                music, "mirror", true, "essentia", "copychange-selftest", "fixture", null, null);
            long baseline = long.Parse(Meta());
            string before = Shown(a);
            Scan(store, music, b, Entry('b', 0.6));   // b imported as primary at the same folder: the mirror row becomes primary
            string after = Shown(a);
            assert(before.StartsWith("mirror|") && after.StartsWith("primary|") && long.Parse(Seq(store, a)) > baseline,
                $"copy-change: a copy under a mirror root promoted to primary by another copy's import takes a new number ({before} -> {after}, seq {Seq(store, a)} vs baseline {baseline})");

            baseline = long.Parse(Meta());
            int handed;
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            {
                var carried = MachineIdentity.EnsureMinted(os.Dal, "CARRIED-TO", DateTime.UtcNow.ToString("o"));
                using var tx = os.Db.BeginTransaction();
                string hostBefore = os.Db.ExecScalar("SELECT value FROM store_meta WHERE key = 'machine_id';") ?? "";
                carried.ForWrites(os.Dal, adopt: true, DateTime.UtcNow.ToString("o"));
                handed = int.Parse(os.Db.ExecScalar($"SELECT count(*) FROM library_root WHERE machine_id <> '{hostBefore}' AND role = 'primary';") ?? "0");
                tx.Complete();
            }
            string adopted = Shown(a);
            assert(handed == 1 && adopted.EndsWith("|CARRIED-TO", StringComparison.OrdinalIgnoreCase) && long.Parse(Seq(store, a)) > baseline
                   && long.Parse(Seq(store, b)) > baseline,
                $"copy-change: adopting the store hands the library's folder to this computer and every copy under it takes a new number ({after} -> {adopted}, seq a {Seq(store, a)} b {Seq(store, b)} vs baseline {baseline})");

            // The count of folders handed over is what the adoption reports, and numbering the copies under them must not change it.
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            using (var tx = os.Db.BeginTransaction())
            {
                string now = os.Db.ExecScalar("SELECT machine_id FROM library_root WHERE role = 'primary';") ?? "";
                string other = os.Db.ExecScalar($"SELECT id FROM machine WHERE id <> '{now}' ORDER BY created_utc LIMIT 1;") ?? "";
                int back = os.Dal.HandLibraryRootsTo(now, other);
                tx.Complete();
                assert(back == 1, $"copy-change: handing one folder with two copies under it reports one folder ({back})");
            }
        }

        // A codec an earlier build held as 'other' (its raw TagLib type now has a name) is renamed when the copy is next written, and
        // the stored 'other' is not hidden by the reader, so a write sees the difference and makes it.
        static void Codec(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "m4"); Directory.CreateDirectory(music);
            string w = Path.Combine(music, "w.asf");
            var store = Path.Combine(root, "l4", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "l4"));
            TrackEntry E() { var e = Entry('w', 0.5); e.FingerprintV1 = new Program.FingerprintV1 { AudioHead64kMd5 = new string('0', 32), Codec = "other", CodecRaw = "taglib/asf" }; return e; }
            Scan(store, music, w, E());
            string first = Q(store, "SELECT fingerprint_v1_codec FROM track_copy;");
            using (var db = SqliteDb.Open(store, create: false)) db.Exec("UPDATE track_copy SET fingerprint_v1_codec = 'other';");   // as an earlier build left it
            var loaded = global::Truedat.Store.StoreDictionary.Load(store, null, out _);
            string read = loaded.TryGetValue(w, out var le) ? le.FingerprintV1?.Codec ?? "none" : "missing";
            long before = long.Parse(Seq(store, w));
            Scan(store, music, w, E());
            string after = Q(store, "SELECT fingerprint_v1_codec FROM track_copy;");
            assert(first == "wma" && read == "other" && after == "wma" && long.Parse(Seq(store, w)) > before,
                $"codec: written under its name, read as stored, and a stored 'other' renamed by the next write with a change number ({first}, read {read}, then {after})");
        }

        // S7-4 coverage: present_copy gives exactly one audio hash per copy, ranked as the resolver ranks kinds (FacetKinds.Rank):
        // the current hash, then the whole-file fallback, then the pre-2026-07-21 FLAC region hash, then the lowest facet id.
        static void Hashes(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "m5"); Directory.CreateDirectory(music);
            string old = Path.Combine(music, "old.flac");
            var store = Path.Combine(root, "l5", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "l5"));
            var legacy = Entry('r', 0.5); legacy.AudioStreamSha256Source = null;   // a FLAC hashed before the source tag existed
            Scan(store, music, old, legacy);
            string View() => Q(store, $"SELECT count(*) || '|' || coalesce(max(audio_sha256), 'NULL') || '|' || coalesce(max(audio_sha256_kind), 'NULL') FROM present_copy WHERE display_path = '{old}';");
            string region = View();
            assert(region == "1|" + new string('r', 64) + "|content_hash:audio-stream-sha256:taglib-region",
                $"hashes: a legacy FLAC hash is given, with its kind ({region})");

            string entity = Q(store, $"SELECT entity_id FROM track_location WHERE display_path = '{old}';");
            void Facet(string kind, char v)
            {
                using var db = SqliteDb.Open(store, create: false);
                db.Exec($"INSERT INTO identity_facet (entity_id, kind, value, is_primary, source, first_seen_utc, last_seen_utc) VALUES ('{entity}', '{kind}', '{new string(v, 64)}', 1, 'selftest', '2026-12-06', '2026-12-06');");
            }
            Facet("content_hash:audio-stream-sha256:whole-file", 'w');
            string whole = View();
            assert(whole == "1|" + new string('w', 64) + "|content_hash:audio-stream-sha256:whole-file",
                $"hashes: with two primary hashes, one row; the whole-file hash ranks above the legacy FLAC region hash ({whole})");
            Facet("content_hash:audio-stream-sha256", 'c');
            Facet("content_hash:audio-stream-sha256", 'b');   // two of the top kind: the lower facet id wins, not the lower value
            string current = View();
            assert(current == "1|" + new string('c', 64) + "|content_hash:audio-stream-sha256",
                $"hashes: with four primary hashes, still one row; the current hash ranks first, and between two of one kind the earlier facet ({current})");
        }

        static void Stamps(Action<bool, string> assert, string root)
        {
            string music = Path.Combine(root, "music"); Directory.CreateDirectory(music);
            string a = Path.Combine(music, "a.flac"), b = Path.Combine(music, "b.flac"), a2 = Path.Combine(music, "copy of a.flac");
            var store = Path.Combine(root, "lib", "truedat.db"); Directory.CreateDirectory(Path.Combine(root, "lib"));

            Scan(store, music, a, Entry('a', 0.5));
            Scan(store, music, b, Entry('b', 0.7, tagsRead: false), producer: "import");
            string readA = Q(store, $"SELECT (c.tags_read_utc IS NOT NULL) || ':' || (r.producer_key) FROM track_copy c JOIN track_location l ON l.id = c.location_id JOIN run r ON r.id = c.tags_read_run_id WHERE l.display_path = '{a}';");
            string readB = Q(store, $"SELECT coalesce(c.tags_read_utc, 'NULL') FROM track_copy c JOIN track_location l ON l.id = c.location_id WHERE l.display_path = '{b}';");
            assert(readA == "1:essentia", $"copy-change: a copy whose tags were read carries when and the run that read them ({readA})");
            assert(readB == "NULL", $"copy-change: a copy whose tags were not read has no stamp, so a reader can tell 'not read' from 'read, declares none' ({readB})");

            long sa = long.Parse(Seq(store, a)), sb = long.Parse(Seq(store, b));
            assert(sa > 0 && sb > sa, $"copy-change: each changed copy takes the next change number ({sa}, {sb})");
            string counter = Q(store, "SELECT value FROM store_meta WHERE key = 'change_seq';");
            assert(counter == sb.ToString(), $"copy-change: the store keeps the last number given ({counter})");

            Scan(store, music, a, Entry('a', 0.5));
            assert(Seq(store, a) == sa.ToString(), $"copy-change: the same copy arriving unchanged keeps its number ({Seq(store, a)})");

            Scan(store, music, a2, Entry('a', 0.5));
            long s2 = long.Parse(Seq(store, a2));
            Scan(store, music, a, Entry('a', 1.4));
            long sa3 = long.Parse(Seq(store, a)), s2b = long.Parse(Seq(store, a2));
            assert(sa3 > s2 && s2b == sa3, $"copy-change: a new description of the media changes every copy of it ({sa3}, the other copy {s2b})");
            string since = Q(store, $"SELECT group_concat(location_id) FROM (SELECT location_id FROM track_copy WHERE change_seq > {s2} ORDER BY location_id);");
            assert(since.Split(',').Length == 2, $"copy-change: 'changed since N' finds exactly the copies changed after N ({since})");

            // S7-2: the first read of a copy's tags is a change, even when it finds none ("not known" became "known").
            long before = long.Parse(Seq(store, b));
            Scan(store, music, b, Entry('b', 0.7), producer: "import");
            long firstRead = long.Parse(Seq(store, b));
            assert(firstRead > before, $"copy-change: a copy's first tags read is a change, even with no tags found ({before} -> {firstRead})");
            Scan(store, music, b, Entry('b', 0.7), producer: "import");
            assert(long.Parse(Seq(store, b)) == firstRead, "copy-change: reading the same tags again is no change");

            // S7-2: leaving the disk is a change; the copy row stays and track_location says retired.
            string retired;
            using (var os = OpenStore.Open(store, false, "selftest", DateTime.UtcNow.ToString("o")))
            using (var tx = os.Db.BeginTransaction())
            {
                long loc = long.Parse(os.Db.ExecScalar($"SELECT id FROM track_location WHERE display_path = '{a2}';")!);
                os.Dal.RetireLocation(loc, DateTime.UtcNow.ToString("o"));
                tx.Complete();
                retired = os.Db.ExecScalar($"SELECT l.state || ':' || (c.change_seq > {firstRead}) FROM track_location l JOIN track_copy c ON c.location_id = l.id WHERE l.id = {loc};") ?? "";
            }
            assert(retired == "retired:1", $"copy-change: a retired copy gets the next change number and leaves present_copy ({retired})");

            // S7-3: the numbers belong to an epoch; a restored store starts a new one.
            string epoch = Q(store, "SELECT value FROM store_meta WHERE key = 'change_epoch';");
            assert(epoch.Length == 32, $"copy-change: the store names the epoch of its change numbers ({epoch})");
            var restored = Path.Combine(root, "restored", "truedat.db"); Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
            StoreTransfer.RestoreStore(store, restored, keepBackups: 1);
            string epoch2 = Q(restored, "SELECT value FROM store_meta WHERE key = 'change_epoch';");
            assert(epoch2.Length == 32 && epoch2 != epoch, $"copy-change: a restored store starts a new epoch, so a reader's kept number is not reused ({epoch} -> {epoch2})");

            // S7-4: exactly one hash per copy, with its kind; a whole-file fallback hash is not left blank.
            string w = Path.Combine(music, "w.flac");
            var whole = Entry('e', 0.5); whole.AudioStreamSha256Source = "whole-file";
            Scan(store, music, w, whole);
            string wv = Q(store, $"SELECT audio_sha256 || '|' || audio_sha256_kind FROM present_copy WHERE display_path = '{w}';");
            assert(wv == new string('e', 64) + "|content_hash:audio-stream-sha256:whole-file", $"copy-change: present_copy gives a whole-file hash and says so ({wv})");

            string view = Q(store, $"SELECT display_path || '|' || audio_sha256 || '|' || audio_sha256_kind || '|' || entity_state || '|' || (hostname IS NOT NULL) || '|' || root_role FROM present_copy WHERE display_path = '{b}';");
            assert(view == $"{b}|{new string('b', 64)}|content_hash:audio-stream-sha256|active|1|primary", $"copy-change: present_copy lists a copy with its audio hash, media state, machine and root ({view})");
            string count = Q(store, "SELECT count(*) FROM present_copy;");
            assert(count == "3", $"copy-change: present_copy has one row per present copy: a and b, and w; the retired copy is gone ({count})");

            using (var db = SqliteDb.Open(store, create: false))
            {
                var loc = db.ExecScalar($"SELECT id FROM track_location WHERE display_path = '{a}';");
                // v8: the facts are held by string id (tag_fact_c); tag_fact_typed reads them back by name.
                db.Exec("INSERT OR IGNORE INTO tag_str(s) VALUES ('isrc'), ('ID3v2.4 TSRC'), ('DISCOGS_RELEASE_ID'), ('ID3v2.4 TXXX');");
                db.Exec($"INSERT INTO tag_fact_c(location_id, name_id, seq, value, source_id, mapped) SELECT {loc}, n.id, 0, 'X', s.id, 1 FROM tag_str n, tag_str s WHERE n.s = 'isrc' AND s.s = 'ID3v2.4 TSRC';");
                db.Exec($"INSERT INTO tag_fact_c(location_id, name_id, seq, value, source_id, mapped) SELECT {loc}, n.id, 0, '9', s.id, 0 FROM tag_str n, tag_str s WHERE n.s = 'DISCOGS_RELEASE_ID' AND s.s = 'ID3v2.4 TXXX';");
            }
            string typed = Q(store, "SELECT group_concat(name || ':' || coalesce(type, 'NULL') || ':' || mapped, ',') FROM (SELECT * FROM tag_fact_typed ORDER BY name);");
            assert(typed == "DISCOGS_RELEASE_ID:NULL:0,isrc:code:1", $"copy-change: tag_fact_typed gives each fact its declared type and keeps a name with none ({typed})");
        }
    }
}
