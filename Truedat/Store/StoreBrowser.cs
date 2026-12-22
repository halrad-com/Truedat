using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>
    /// --browse: a prompt for looking through what the store holds about each file — its lengths, what its tags declare, the
    /// inventory of its tag items, its pictures and fingerprints. A read verb: the store is opened read-only, an older store is
    /// not updated, and nothing is written anywhere. It lists what is there and judges none of it.
    /// Commands are words typed at the prompt; input from a pipe or a file runs the same commands without one.
    /// </summary>
    internal sealed class StoreBrowser
    {
        internal const int Page = 25;
        const int ValueCut = 70;
        const string Present = "(SELECT id FROM track_location WHERE state = 'present')";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        readonly SqliteDb _db;
        readonly TextWriter _out;
        long? _file;
        string _filePath = "";
        List<(long Id, string Path)> _list = new List<(long, string)>();
        int _shown;

        StoreBrowser(SqliteDb db, TextWriter output) { _db = db; _out = output; }

        internal static int Run(string? storePath, TextReader input, TextWriter output, bool prompt)
        {
            if (string.IsNullOrEmpty(storePath) || !File.Exists(storePath))
            {
                output.WriteLine($"There is no store at {storePath}. A scan with --store makes one.");
                return Failure.RefusedExit;
            }
            SqliteDb db;
            try { db = SqliteDb.OpenReadOnly(storePath!); }
            catch (Exception ex) { output.WriteLine($"The store at {storePath} could not be opened: {ex.Message}"); return Failure.ExitFor(Failure.KindOf(ex) ?? Failure.Kind.StoreUnusable); }
            using (db)
            {
                int version = SchemaMigrator.ReadVersion(db);
                if (version != StoreSchema.CurrentVersion)
                {
                    output.WriteLine($"The store at {storePath} is at schema {version}; this build browses schema {StoreSchema.CurrentVersion}.");
                    output.WriteLine(version < StoreSchema.CurrentVersion
                        ? "A scan with this build updates it, with a backup first. Nothing was changed."
                        : "It was written by a later build of truedat. Nothing was changed.");
                    return Failure.RefusedExit;
                }
                var b = new StoreBrowser(db, output);
                if (prompt)
                {
                    output.WriteLine($"truedat store browser — {storePath}");
                    using (db.BeginRead()) b.Summary();
                    output.WriteLine("Type help for the commands, exit to leave.");
                }
                while (true)
                {
                    if (prompt) { output.Write(b._file == null ? "truedat> " : $"truedat [{Path.GetFileName(b._filePath)}]> "); output.Flush(); }
                    string? line = input.ReadLine();
                    if (line == null) break;
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    int sp = line.IndexOf(' ');
                    string command = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant();
                    string rest = sp < 0 ? "" : line.Substring(sp + 1).Trim();
                    if (command == "exit" || command == "quit" || command == "q") break;
                    // One read snapshot per command: a command resolves a name to its string id and then reads rows by that id in
                    // later statements, and a writer reclaiming that string and reusing its id in between would make the answer about
                    // another tag (review 2026-12-10 F1). The snapshot ends before the next line is read, so a writer is never held up.
                    try { using (db.BeginRead()) b.Do(command, rest); }
                    catch (Exception ex) { output.WriteLine($"That could not be read from the store: {ex.Message}"); }
                    if (prompt) output.WriteLine();
                }
            }
            return 0;
        }

        void Do(string command, string rest)
        {
            switch (command)
            {
                case "help": case "?": Help(); break;
                case "summary": Summary(); break;
                case "find": Find(rest); break;
                case "more": More(); break;
                case "open": Open(rest); break;
                case "close": _file = null; _filePath = ""; break;
                case "names": Names(rest); break;
                case "values": Values(rest); break;
                case "where": Where(rest); break;
                case "blocks": Blocks(); break;
                case "encodings": Encodings(); break;
                case "show": if (NeedFile()) Show(); break;
                case "lengths": if (NeedFile()) Lengths(); break;
                case "tags": if (NeedFile()) Tags(); break;
                case "items": if (NeedFile()) Items(); break;
                case "found": Found(); break;
                case "pictures": if (NeedFile()) Pictures(); break;
                case "fingerprint": if (NeedFile()) Fingerprint(); break;
                default: _out.WriteLine($"\"{command}\" is not a command. Type help for the list."); break;
            }
        }

        void Help()
        {
            _out.WriteLine("The whole store:");
            _out.WriteLine("  summary              how many files, and what is held about them");
            _out.WriteLine("  find <text>          files whose path contains the text");
            _out.WriteLine("  more                 the next page of the last list");
            _out.WriteLine("  names [text]         the tag fact names, with how many files carry each");
            _out.WriteLine("  values <name>        the values of one fact, with how many files carry each");
            _out.WriteLine("  where <name>         files that carry the fact;  where <name> = <value>  for one value");
            _out.WriteLine("  blocks               the tag blocks in use, with how many files have each");
            _out.WriteLine("  encodings            the text encodings the tags declare");
            _out.WriteLine("One file:");
            _out.WriteLine("  open <n | text>      open a file by its number in the last list, or by text only its path contains");
            _out.WriteLine("  show                 the open file at a glance");
            _out.WriteLine("  lengths              its length from each source");
            _out.WriteLine("  tags                 what its tags declare");
            _out.WriteLine("  items                every item in its tags, without the values");
            _out.WriteLine("  found                what was found in its comments and lyrics; with no file open, across the library");
            _out.WriteLine("  pictures             the pictures it carries");
            _out.WriteLine("  fingerprint          the fingerprint truedat computed, and the one in its tags");
            _out.WriteLine("  close                close the file");
            _out.WriteLine("  exit                 leave");
        }

        // ---------------------------------------------------------------- reading

        List<string?[]> Rows(string sql, int columns, params object[] binds)
        {
            var rows = new List<string?[]>();
            using (var st = _db.Prepare(sql))
            {
                for (int i = 0; i < binds.Length; i++)
                {
                    if (binds[i] is long l) st.Bind(i + 1, l); else if (binds[i] is byte[] b) st.Bind(i + 1, b); else st.Bind(i + 1, binds[i]?.ToString());   // bytes: a picture hash held as its 32 bytes (schema 8)
                }
                while (st.Step())
                {
                    var row = new string?[columns];
                    for (int c = 0; c < columns; c++) row[c] = st.GetString(c);
                    rows.Add(row);
                }
            }
            return rows;
        }

        long Count(string sql, params object[] binds)
        {
            var r = Rows(sql, 1, binds);
            return r.Count == 0 || r[0][0] == null ? 0 : long.Parse(r[0][0]!, Inv);
        }

        static string N(long n) => n.ToString("N0", Inv);
        static string N(string? n) => long.TryParse(n, NumberStyles.Integer, Inv, out long v) ? N(v) : (n ?? "");

        static string Clock(long ms) => (ms / 60000).ToString(Inv) + ":" + ((ms / 1000) % 60).ToString("00", Inv) + "." + (ms % 1000).ToString("000", Inv);

        /// <summary>A value on one line: line breaks shown as spaces, and a long one cut with its full length stated.</summary>
        static string Cut(string? value, bool sayLength = true)
        {
            string v = (value ?? "").Replace("\r", " ").Replace("\n", " ");
            return v.Length <= ValueCut ? v : v.Substring(0, ValueCut) + "..." + (sayLength ? " (" + N(v.Length) + " characters)" : "");
        }

        static string LikeText(string text) => "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

        void Table(string[] headers, List<string[]> rows)
        {
            var width = headers.Select(h => h.Length).ToArray();
            foreach (var r in rows) for (int i = 0; i < width.Length; i++) width[i] = Math.Max(width[i], (r[i] ?? "").Length);
            string Line(string[] cells) => ("  " + string.Join("  ", cells.Select((c, i) => (c ?? "").PadRight(width[i])))).TrimEnd();
            _out.WriteLine(Line(headers));
            _out.WriteLine(Line(width.Select(w => new string('-', w)).ToArray()));
            foreach (var r in rows) _out.WriteLine(Line(r));
        }

        bool NeedFile()
        {
            if (_file != null) return true;
            _out.WriteLine("No file is open. Use find <text>, then open <n>.");
            return false;
        }

        // ---------------------------------------------------------------- the whole store

        void Summary()
        {
            long files = Count("SELECT count(*) FROM track_location WHERE state = 'present';");
            var lengths = Rows($"SELECT source, count(*) FROM duration WHERE location_id IN {Present} GROUP BY source ORDER BY source;", 2);
            // Library-wide reads go to the compact tables (schema 8), a string compared by its tag_str id: through the views every row
            // would join tag_str for every string it carries.
            long read = Count($"SELECT count(DISTINCT location_id) FROM tag_item_c WHERE location_id IN {Present};");
            long facts = Count($"SELECT count(DISTINCT location_id) FROM tag_fact_c WHERE location_id IN {Present};");
            long lyrics = Count($"SELECT count(DISTINCT location_id) FROM tag_item_c WHERE kind_id = {StrId("lyrics")} AND location_id IN {Present};");
            var pic = Rows($"SELECT count(DISTINCT location_id), count(*), coalesce(sum(bytes), 0), count(DISTINCT content_sha256) FROM tag_item_c WHERE kind_id = {StrId("picture")} AND location_id IN {Present};", 4)[0];
            long computed = Count($"SELECT count(DISTINCT l.id) FROM track_location l JOIN track_content c ON c.entity_id = l.entity_id JOIN value v ON v.content_hash = c.content_key " +
                                  $"WHERE l.state = 'present' AND v.producer_key = '{ChromaprintStore.ProducerKey}' AND v.field = 'chromaprint.fingerprint';");
            long tagged = Count($"SELECT count(DISTINCT location_id) FROM tag_fact_c WHERE name_id = {StrId(TagFacts.AcoustidFingerprint)} AND location_id IN {Present};");
            long pictures = long.Parse(pic[1] ?? "0", Inv);
            _out.WriteLine($"  Files          {N(files)}");
            _out.WriteLine("  Lengths        " + (lengths.Count == 0 ? "none" : string.Join(", ", lengths.Select(r => r[0] + " " + N(r[1])))));
            _out.WriteLine($"  Tag items      {N(read)} file(s) have an inventory; {N(facts)} declare at least one fact");
            _out.WriteLine($"  Lyrics         {N(lyrics)} file(s) carry lyrics");
            _out.WriteLine($"  Pictures       {N(pic[0])} file(s) carry {N(pictures)} picture{(pictures == 1 ? "" : "s")}, {N(pic[2])} bytes, {N(pic[3])} distinct");
            _out.WriteLine($"  Fingerprints   computed for {N(computed)} file(s); in the tags of {N(tagged)}");
        }

        void SetList(List<string?[]> rows, string none)
        {
            _list = rows.Select(r => (long.Parse(r[0]!, Inv), r[1] ?? "")).ToList();
            _shown = 0;
            if (_list.Count == 0) { _out.WriteLine(none); return; }
            _out.WriteLine($"  {N(_list.Count)} file(s)");
            More();
        }

        void More()
        {
            if (_shown >= _list.Count) { _out.WriteLine(_list.Count == 0 ? "There is no list. Use find <text> or where <name>." : "Nothing more in the list."); return; }
            int end = Math.Min(_list.Count, _shown + Page);
            int digits = _list.Count.ToString(Inv).Length;
            for (int i = _shown; i < end; i++) _out.WriteLine("  " + (i + 1).ToString(Inv).PadLeft(digits) + "  " + _list[i].Path);
            _shown = end;
            if (_shown < _list.Count) _out.WriteLine($"  {N(_list.Count - _shown)} more; type more");
        }

        void Find(string text)
        {
            if (text.Length == 0) { _out.WriteLine("find <text>: give some text from the path."); return; }
            SetList(Rows("SELECT id, display_path FROM track_location WHERE state = 'present' AND display_path LIKE ? ESCAPE '\\' ORDER BY display_path;", 2, LikeText(text)),
                    $"No file's path contains \"{text}\".");
        }

        /// <summary>How to match a typed fact name: every stored spelling of it, without regard to case, as it always was — a declared
        /// name and an item kept under its own on-disk name that differs only by case (an unmapped MUSICBRAINZ_RECORDINGID beside the
        /// declared musicbrainz_recordingid) are both found. The spellings come from one read of tag_fact's (name, value) index, and
        /// the query then compares them exactly, so it uses that index; a case-blind compare in the query itself reads every fact.
        /// Choosing only the declared spelling hid the other (GO review F3, 2026-12-06).</summary>
        /// <summary>Self-test only: runs between a name's lookup and the read that uses its ids.</summary>
        internal static Action? AfterNameResolvedForTest;

        (string Sql, object[] Binds) NameMatch(string typed)
        {
            // Schema 8: the spellings are strings in tag_str that some fact names; the query then compares their ids exactly, so it
            // uses tag_fact_c's (name_id, value) index.
            var ids = Rows("SELECT s.id FROM tag_str s WHERE s.s = ? COLLATE NOCASE AND EXISTS (SELECT 1 FROM tag_fact_c f WHERE f.name_id = s.id);", 1, typed)
                .Where(r => r[0] != null).Select(r => (object)long.Parse(r[0]!, Inv)).ToArray();
            AfterNameResolvedForTest?.Invoke();
            return ids.Length == 0 ? ("0", new object[0]) : ("name_id IN (" + string.Join(", ", ids.Select(_ => "?")) + ")", ids);
        }

        /// <summary>A string's tag_str id, as SQL: the id, or NULL (which matches nothing) when the store holds no such string.</summary>
        string StrId(string s)
        {
            var r = Rows("SELECT id FROM tag_str WHERE s = ?;", 1, s);
            return r.Count == 0 || r[0][0] == null ? "NULL" : r[0][0]!;
        }

        void Where(string rest)
        {
            if (rest.Length == 0) { _out.WriteLine("where <name>, or where <name> = <value>."); return; }
            int eq = rest.IndexOf(" = ", StringComparison.Ordinal);
            string name = (eq < 0 ? rest : rest.Substring(0, eq)).Trim().TrimEnd('*').Trim();
            var (match, binds) = NameMatch(name);
            var rows = eq < 0
                ? Rows($"SELECT id, display_path FROM track_location WHERE state = 'present' AND id IN (SELECT location_id FROM tag_fact_c WHERE {match}) ORDER BY display_path;", 2, binds)
                : Rows($"SELECT id, display_path FROM track_location WHERE state = 'present' AND id IN (SELECT location_id FROM tag_fact_c WHERE {match} AND value = ?) ORDER BY display_path;", 2, binds.Concat(new object[] { rest.Substring(eq + 3).Trim() }).ToArray());
            SetList(rows, eq < 0 ? $"No file carries \"{name}\"." : $"No file carries \"{name}\" with that value.");
        }

        void Open(string rest)
        {
            if (rest.Length == 0) { _out.WriteLine("open <n> for a file in the last list, or open <text> for the one file whose path contains it."); return; }
            if (int.TryParse(rest, NumberStyles.None, Inv, out int n) && n >= 1 && n <= _list.Count) { SetFile(_list[n - 1].Id, _list[n - 1].Path); return; }
            var rows = Rows("SELECT id, display_path FROM track_location WHERE state = 'present' AND display_path LIKE ? ESCAPE '\\' ORDER BY display_path;", 2, LikeText(rest));
            if (rows.Count == 1) { SetFile(long.Parse(rows[0][0]!, Inv), rows[0][1] ?? ""); return; }
            if (rows.Count == 0) { _out.WriteLine($"No file matches \"{rest}\"."); return; }
            _out.WriteLine($"{N(rows.Count)} file(s) match \"{rest}\"; open one by its number:");
            SetList(rows, "");
        }

        void SetFile(long id, string path)
        {
            _file = id; _filePath = path;
            Show();
        }

        void Names(string text)
        {
            var rows = Rows("SELECT s.s, x.m, x.files, x.vals, n.type, n.level, n.multi FROM (SELECT name_id, max(mapped) AS m, count(DISTINCT location_id) AS files, count(*) AS vals " +
                            $"FROM tag_fact_c WHERE location_id IN {Present} GROUP BY name_id) x JOIN tag_str s ON s.id = x.name_id LEFT JOIN tag_fact_name n ON n.name = s.s " +
                            "WHERE s.s LIKE ? ESCAPE '\\' ORDER BY s.s COLLATE NOCASE;", 7, LikeText(text));
            if (rows.Count == 0) { _out.WriteLine(text.Length == 0 ? "The store holds no tag facts." : $"No fact name contains \"{text}\"."); return; }
            Table(new[] { "Name", "Files", "Values", "Declared as" },
                  rows.Select(r => new[] { r[0] + (r[1] == "0" ? " *" : ""), N(r[2]), N(r[3]), r[4] == null ? "" : r[4] + ", " + r[5] + (r[6] == "1" ? ", several allowed" : "") }).ToList());
            if (rows.Any(r => r[1] == "0")) _out.WriteLine("  * the item's own name in the file; no shared name is declared for it");
        }

        void Values(string name)
        {
            name = name.TrimEnd('*').Trim();
            if (name.Length == 0) { _out.WriteLine("values <name>: give a fact name from names."); return; }
            var (match, binds) = NameMatch(name);
            var rows = Rows($"SELECT value, count(DISTINCT location_id) FROM tag_fact_c WHERE {match} AND location_id IN {Present} GROUP BY value ORDER BY count(DISTINCT location_id) DESC, value LIMIT {Page};", 2, binds);
            if (rows.Count == 0) { _out.WriteLine($"No file carries \"{name}\"."); return; }
            long distinct = Count($"SELECT count(DISTINCT value) FROM tag_fact_c WHERE {match} AND location_id IN {Present};", binds);
            Table(new[] { "Value", "Files" }, rows.Select(r => new[] { r[0]!.Length == 0 ? "(empty)" : Cut(r[0]), N(r[1]) + " file(s)" }).ToList());
            if (distinct > rows.Count) _out.WriteLine($"  the {N(rows.Count)} carried by the most files, of {N(distinct)} values");
        }

        void Blocks()
        {
            var rows = Rows($"SELECT s.s, x.files, x.items FROM (SELECT block_id, count(DISTINCT location_id) AS files, count(*) AS items FROM tag_item_c WHERE location_id IN {Present} GROUP BY block_id) x " +
                            "JOIN tag_str s ON s.id = x.block_id ORDER BY s.s;", 3);
            if (rows.Count == 0) { _out.WriteLine("The store holds no tag inventory."); return; }
            Table(new[] { "Block", "Files", "Items" }, rows.Select(r => new[] { r[0] ?? "", N(r[1]), N(r[2]) }).ToList());
        }

        void Encodings()
        {
            var rows = Rows("SELECT b.s, coalesce(e.s, '(none)'), x.files, x.items, x.nonascii FROM (SELECT block_id, encoding_id, count(DISTINCT location_id) AS files, count(*) AS items, sum(non_ascii) AS nonascii " +
                            $"FROM tag_item_c WHERE kind_id IN ({StrId("text")}, {StrId("lyrics")}) AND location_id IN {Present} GROUP BY block_id, encoding_id) x " +
                            "JOIN tag_str b ON b.id = x.block_id LEFT JOIN tag_str e ON e.id = x.encoding_id ORDER BY b.s, e.s;", 5);
            if (rows.Count == 0) { _out.WriteLine("The store holds no tag inventory."); return; }
            Table(new[] { "Block", "Declared encoding", "Files", "Items", "Items with a character above 0x7F in single-byte text" },
                  rows.Select(r => new[] { r[0] ?? "", r[1] ?? "", N(r[2]), N(r[3]), N(r[4]) }).ToList());
        }

        // ---------------------------------------------------------------- one file

        void Show()
        {
            long id = _file!.Value;
            _out.WriteLine(_filePath);
            var lengths = Rows("SELECT source, ms FROM duration WHERE location_id = ? ORDER BY source;", 2, id);
            _out.WriteLine("  Lengths       " + (lengths.Count == 0 ? "none held" : string.Join(", ", lengths.Select(r => r[0] + " " + Clock(long.Parse(r[1]!, Inv))))));
            var blocks = Rows("SELECT block, count(*) FROM tag_item WHERE location_id = ? GROUP BY block ORDER BY min(seq);", 2, id);
            _out.WriteLine("  Tag blocks    " + (blocks.Count == 0 ? "no inventory held" : string.Join(", ", blocks.Select(r => r[0] + " (" + N(r[1]) + " item" + (r[1] == "1" ? "" : "s") + ")"))));
            var lyr = Rows("SELECT count(*), coalesce(sum(bytes), 0) FROM tag_item WHERE location_id = ? AND kind = 'lyrics';", 2, id)[0];
            var pic = Rows("SELECT count(*), coalesce(sum(bytes), 0) FROM tag_item WHERE location_id = ? AND kind = 'picture';", 2, id)[0];
            _out.WriteLine($"  Lyrics        {N(lyr[0])} item(s), {N(lyr[1])} bytes");
            _out.WriteLine($"  Pictures      {N(pic[0])}, {N(pic[1])} bytes");
            _out.WriteLine($"  Facts         {N(Count("SELECT count(*) FROM tag_fact WHERE location_id = ?;", id))}");
            bool computed = ComputedFingerprint(id).Count > 0;
            bool tagged = Count($"SELECT count(*) FROM tag_fact WHERE location_id = ? AND name = '{TagFacts.AcoustidFingerprint}';", id) > 0;
            _out.WriteLine($"  Fingerprint   computed: {(computed ? "yes" : "none")}, in the tags: {(tagged ? "yes" : "none")}");
        }

        void Lengths()
        {
            var rows = Rows("SELECT source, ms FROM duration WHERE location_id = ? ORDER BY source;", 2, _file!.Value);
            if (rows.Count == 0) { _out.WriteLine("No length is held for this file."); return; }
            Table(new[] { "Source", "Milliseconds", "Length" }, rows.Select(r => new[] { r[0] ?? "", r[1] ?? "", Clock(long.Parse(r[1]!, Inv)) }).ToList());
        }

        void Tags()
        {
            var rows = Rows("SELECT name, mapped, value, source FROM tag_fact WHERE location_id = ? ORDER BY mapped DESC, name COLLATE NOCASE, seq;", 4, _file!.Value);
            if (rows.Count == 0) { _out.WriteLine("No tag fact is held for this file."); return; }
            Table(new[] { "Name", "Value", "Read from" }, rows.Select(r => new[] { r[0] + (r[1] == "0" ? " *" : ""), r[2]!.Length == 0 ? "(empty)" : Cut(r[2]), r[3] ?? "" }).ToList());
            if (rows.Any(r => r[1] == "0")) _out.WriteLine("  * the item's own name in the file; no shared name is declared for it");
        }

        void Items()
        {
            var rows = Rows("SELECT seq, block, id, detail, kind, encoding, bytes, non_ascii FROM tag_item WHERE location_id = ? ORDER BY seq;", 8, _file!.Value);
            if (rows.Count == 0) { _out.WriteLine("No tag inventory is held for this file."); return; }
            Table(new[] { "#", "Block", "Id", "Detail", "Kind", "Declared encoding", "Bytes", "Above 0x7F" },
                  rows.Select(r => new[] { (long.Parse(r[0]!, Inv) + 1).ToString(Inv), r[1] ?? "", r[2] ?? "", Cut(r[3]), r[4] ?? "", r[5] ?? "", N(r[6]), r[7] == "1" ? "yes" : "" }).ToList());
        }

        void Found()
        {
            if (Count("SELECT count(*) FROM sqlite_master WHERE name = 'tag_found';") == 0) { _out.WriteLine("This store was made before comments and lyrics were read; a scan adds it."); return; }
            if (_file == null)
            {
                var all = Rows($"SELECT so.s, n.s, x.files, x.vals FROM (SELECT source_id, name_id, count(DISTINCT location_id) AS files, count(DISTINCT value) AS vals FROM tag_found_c WHERE location_id IN {Present} GROUP BY source_id, name_id) x " +
                               "JOIN tag_str so ON so.id = x.source_id JOIN tag_str n ON n.id = x.name_id ORDER BY so.s, n.s;", 4);
                if (all.Count == 0) { _out.WriteLine("Nothing found in any file's comments or lyrics is held."); return; }
                Table(new[] { "Found in", "Name", "Files", "Distinct values" }, all.Select(r => new[] { r[0] ?? "", r[1] ?? "", N(r[2]), N(r[3]) }).ToList());
                return;
            }
            var rows = Rows("SELECT source, name, value, origin FROM tag_found WHERE location_id = ? ORDER BY seq;", 4, _file!.Value);
            if (rows.Count == 0) { _out.WriteLine("Nothing found in this file's comments or lyrics is held."); return; }
            Table(new[] { "Found in", "Name", "Value", "From" }, rows.Select(r => new[] { r[0] ?? "", r[1] ?? "", Cut(r[2]), r[3] ?? "" }).ToList());
        }

        void Pictures()
        {
            var rows = Rows("SELECT block, id, picture_type, mime, width, height, bytes, content_sha256 FROM tag_item WHERE location_id = ? AND kind = 'picture' ORDER BY seq;", 8, _file!.Value);
            if (rows.Count == 0) { _out.WriteLine("This file carries no picture, or its inventory is not held."); return; }
            Table(new[] { "Block", "Id", "Type", "MIME", "Size", "Bytes", "SHA-256 (first 12)", "Files with the same picture" },
                  rows.Select(r => new[]
                  {
                      r[0] ?? "", r[1] ?? "", r[2] ?? "", r[3] ?? "", r[4] == "0" && r[5] == "0" ? "not stated" : r[4] + "x" + r[5], N(r[6]),
                      r[7] == null ? "" : r[7]!.Substring(0, Math.Min(12, r[7]!.Length)),
                      r[7] == null ? "" : N(Count($"SELECT count(DISTINCT location_id) FROM tag_item_c WHERE content_sha256 = ? AND location_id IN {Present};", TagStrings.HashValue(r[7])!)),
                  }).ToList());
        }

        List<string?[]> ComputedFingerprint(long id)
        {
            var r = new List<string?[]>();
            using var st = _db.Prepare("SELECT v.txt, v.vec, v.producer_version, coalesce(v.num, (SELECT d.num FROM value d WHERE d.content_hash = v.content_hash AND d.producer_key = v.producer_key AND d.producer_version = v.producer_version AND d.field = 'chromaprint.durationSec')) " +
                "FROM track_location l JOIN track_content c ON c.entity_id = l.entity_id JOIN value v ON v.content_hash = c.content_key " +
                $"WHERE l.id = ? AND v.producer_key = '{ChromaprintStore.ProducerKey}' AND v.field = 'chromaprint.fingerprint';");
            st.Bind(1, id);
            while (st.Step()) r.Add(new[] { ChromaprintStore.Text(st.GetString(0), st.GetBlob(1)), st.GetString(2), st.GetString(3) });
            return r;
        }

        void Fingerprint()
        {
            long id = _file!.Value;
            var computed = ComputedFingerprint(id);
            if (computed.Count == 0) _out.WriteLine("  Computed      none held");
            foreach (var r in computed)
                _out.WriteLine($"  Computed      {Cut(r[0], false)}  ({N((r[0] ?? "").Length)} characters; fpcalc {r[1]}; file length {r[2]} s)");
            var tagged = Rows($"SELECT value, source FROM tag_fact WHERE location_id = ? AND name = '{TagFacts.AcoustidFingerprint}' ORDER BY seq;", 2, id);
            if (tagged.Count == 0) _out.WriteLine("  In the tags   none");
            foreach (var r in tagged)
                _out.WriteLine($"  In the tags   {Cut(r[0], false)}  ({N((r[0] ?? "").Length)} characters; {r[1]})");
        }
    }
}
