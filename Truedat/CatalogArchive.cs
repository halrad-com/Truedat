using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    /// <summary>
    /// Compression + snapshot/restore for mbxmoods.json BACKUPS and deliberate
    /// snapshots. The LIVE catalog stays plain JSON — MBXHub's tolerant reader
    /// consumes it as plain JSON, so compressing it is a cross-repo contract change
    /// (the gated "compressed live catalog" stretch in BACKLOG). This half touches
    /// only backups and snapshots.
    ///
    /// Write: ZIP (DEFLATE), because Windows Explorer opens .zip natively and a ZIP
    /// is a container (a snapshot bundles catalog + manifest + exclude file in one
    /// double-clickable archive). Read: self-describing — sniff the first bytes so
    /// zip, gz, and plain all load (backward-compatible, reversible). Streaming
    /// throughout, so memory stays O(1) like SaveResults; net48 ships ZipArchive and
    /// GZipStream, so zero new dependencies.
    /// </summary>
    internal static class CatalogArchive
    {
        /// <summary>A backup was not written because its source is not a whole catalog. Nothing was changed.</summary>
        internal sealed class BackupRefusedException : IOException
        {
            internal BackupRefusedException(string message) : base(message) { }
        }

        /// <summary>Test seam: runs on the finished temp zip before it is read back. Null in production.</summary>
        internal static Action<string>? TamperBeforeVerifyForTest;

        internal const string CatalogEntryName = "mbxmoods.json";
        internal const string ExcludeEntryName = "mbxmoods-exclude.json";
        internal const string ManifestEntryName = "manifest.json";

        /// <summary>store-v3 T09: a snapshot taken with a store in force carries the STORE as well, so the archive
        /// restores the authority and not just the files derived from it. The member is produced by
        /// <c>StoreTransfer.VacuumInto</c> — a consistent SQLite copy, never a file copy of a live WAL store.</summary>
        internal readonly struct StoreMember
        {
            internal StoreMember(string file, string entryName, int schema, long generation, int entries, string sha256)
            { File = file; EntryName = entryName; Schema = schema; Generation = generation; Entries = entries; Sha256 = sha256; }
            internal string File { get; }
            internal string EntryName { get; }
            internal int Schema { get; }
            internal long Generation { get; }
            internal int Entries { get; }
            internal string Sha256 { get; }
        }

        // trackCount is written before the tracks object (SaveResults order:
        // version, generatedAt, trackCount, tracks), so a leading window always
        // carries it for real catalogs. Bounded so a pathological property order
        // can't drag the whole file into memory — the field is convenience, not the
        // archive's verification anchor (contentSha256 is).
        private const int PrefixWindowBytes = 1 << 20; // 1 MiB

        internal enum CatalogFormat { Plain, Gzip, Zip }

        /// <summary>Sniff a catalog/archive format from its first bytes: PK (50 4B) =
        /// ZIP, 1F 8B = gzip, anything else = plain JSON (a UTF-8 BOM or leading
        /// whitespace can only be plain — neither collides with the two magic pairs).
        /// A seekable stream is left rewound to where it started.</summary>
        internal static CatalogFormat SniffStream(Stream s)
        {
            long start = s.CanSeek ? s.Position : 0;
            int b0 = s.ReadByte();
            int b1 = s.ReadByte();
            if (s.CanSeek) s.Position = start;
            if (b0 == 0x50 && b1 == 0x4B) return CatalogFormat.Zip;   // "PK"
            if (b0 == 0x1F && b1 == 0x8B) return CatalogFormat.Gzip;
            return CatalogFormat.Plain;
        }

        internal static CatalogFormat SniffFile(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return SniffStream(fs);
        }

        /// <summary>Compress an existing plain-JSON catalog file into a ZIP at
        /// <paramref name="bakPath"/> (entry name mbxmoods.json), staged to a .tmp and
        /// atomically moved into place. Returns the backup path written.</summary>
        internal static string WriteZipBackup(string catalogPath, string bakPath)
            => WriteZipBackup(new[] { (catalogPath, CatalogEntryName) }, bakPath);

        /// <summary>The multi-file form: each (path, entry name) pair becomes one entry, staged and swapped the same way. A split
        /// catalog (mbxmoods.json.1, .2, …) is pinned as one zip holding every part under its own file name.</summary>
        /// <remarks>Fail-safe (operator 2026-11-06: "make sure a backup is never overwritten with a corrupted file. like its clobbered
        /// with a zero or 2k file"), three guards, in order: every JSON entry must be a WHOLE document (non-empty, opens with '{',
        /// closes with '}' — a zeroed, emptied or truncated catalog is refused with <see cref="BackupRefusedException"/>, and since
        /// every verb backs up before it rewrites, the verb stops with nothing changed); the zip is read back and each entry's bytes
        /// compared by SHA-256 with what was read from the source, so a short write never becomes a backup; and the finished file is
        /// MOVED into place, which fails when the name exists — a backup is never written over. A failure removes the temp.</remarks>
        internal static string WriteZipBackup(IReadOnlyList<(string Path, string EntryName)> files, string bakPath, bool requireWholeDocuments = true)
        {
            if (File.Exists(bakPath)) throw new IOException($"backup not written: {bakPath} already exists (a backup is never written over)");
            if (requireWholeDocuments)   // false only for the .damaged copy a --restore keeps of the catalog it replaces
                foreach (var f in files)
                    if (IsJsonEntry(f.EntryName)) RequireWholeDocument(f.Path);
            var tmp = bakPath + ".tmp";
            try { File.Delete(tmp); } catch { }
            var expected = new List<(string Entry, long Length, string Sha)>();
            try
            {
                using (var zfs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var zip = new ZipArchive(zfs, ZipArchiveMode.Create))
                {
                    foreach (var f in files)
                    {
                        var entry = zip.CreateEntry(f.EntryName, CompressionLevel.Optimal);
                        // The file's own time, not the time of the backup: a restore that puts a file back (a reset's rule
                        // files) puts its time back too. Outside the zip format's range the default stands.
                        try { entry.LastWriteTime = File.GetLastWriteTime(f.Path); } catch (ArgumentOutOfRangeException) { }
                        using var es = entry.Open();
                        using var src = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                        using var sha = SHA256.Create();
                        var buf = new byte[65536];
                        long len = 0; int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0) { sha.TransformBlock(buf, 0, n, null, 0); es.Write(buf, 0, n); len += n; }
                        sha.TransformFinalBlock(buf, 0, 0);
                        expected.Add((f.EntryName, len, Hex(sha.Hash!)));
                    }
                }
                TamperBeforeVerifyForTest?.Invoke(tmp);
                VerifyZip(tmp, expected);
                File.Move(tmp, bakPath);   // not Replace: a name that appeared meanwhile fails here instead of being written over
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
            return bakPath;
        }

        /// <summary>The catalog and its parts (<c>&lt;name&gt;.json</c>, <c>&lt;name&gt;.json.N</c> — each part is its own document) and
        /// the edges companion are JSON; the sidecar is not, and is not checked.</summary>
        static bool IsJsonEntry(string entryName)
            => entryName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || TryPartName(entryName, out _, out _);

        /// <summary>Refuses a file that is not a whole JSON document: empty (or only whitespace / zeros), not opening with '{', or not
        /// closing with '}' — a zeroed file, a truncated write, a 2 KB stub where a catalog was. Reads the first and last 4 KB only.
        /// A BOM and NUL bytes are skipped, so UTF-16 is judged by its characters.</summary>
        internal static void RequireWholeDocument(string path)
        {
            long length = new FileInfo(path).Length;
            if (length == 0) throw new BackupRefusedException($"backup refused: {path} is empty (0 bytes) — a damaged catalog is never backed up; nothing was changed");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var head = new byte[(int)Math.Min(4096, length)];
            ReadFully(fs, head);
            var tail = new byte[(int)Math.Min(4096, length)];
            fs.Position = length - tail.Length;
            ReadFully(fs, tail);
            static bool Skip(byte b) => b == 0 || b == 0xEF || b == 0xBB || b == 0xBF || b == 0xFE || b == 0xFF || b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';
            int first = -1, last = -1;
            for (int i = 0; i < head.Length; i++) if (!Skip(head[i])) { first = head[i]; break; }
            for (int i = tail.Length - 1; i >= 0; i--) if (!Skip(tail[i])) { last = tail[i]; break; }
            if (first < 0 || last < 0)
                throw new BackupRefusedException($"backup refused: {path} holds no document ({length:N0} bytes of whitespace or zeros) — a damaged catalog is never backed up; nothing was changed");
            if (first != '{' || last != '}')
                throw new BackupRefusedException($"backup refused: {path} is not a whole document ({length:N0} bytes; {(first != '{' ? "does not open with {" : "ends mid-document")}) — a damaged catalog is never backed up; nothing was changed");
        }

        static void ReadFully(Stream s, byte[] buf)
        {
            int off = 0, n;
            while (off < buf.Length && (n = s.Read(buf, off, buf.Length - off)) > 0) off += n;
        }

        /// <summary>The finished zip, read back: every entry present, the right length, the same SHA-256 as the source bytes.</summary>
        static void VerifyZip(string zipPath, List<(string Entry, long Length, string Sha)> expected)
        {
            using var zfs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(zfs, ZipArchiveMode.Read);
            foreach (var x in expected)
            {
                var entry = zip.GetEntry(x.Entry) ?? throw new IOException($"backup not written: {x.Entry} is missing from the archive on read-back");
                using var es = entry.Open();
                using var sha = SHA256.Create();
                var buf = new byte[65536];
                long len = 0; int n;
                while ((n = es.Read(buf, 0, buf.Length)) > 0) { sha.TransformBlock(buf, 0, n, null, 0); len += n; }
                sha.TransformFinalBlock(buf, 0, 0);
                if (len != x.Length || Hex(sha.Hash!) != x.Sha)
                    throw new IOException($"backup not written: {x.Entry} did not read back as written ({len:N0} of {x.Length:N0} bytes, hash {(Hex(sha.Hash!) == x.Sha ? "equal" : "different")})");
            }
        }

        /// <summary>The catalog bytes a backup holds, for rotation: a zip's entries summed (from its directory — nothing decompressed),
        /// a gzip's recorded size, a plain file's length. Null when the file cannot be read as a backup.</summary>
        static long? BackupCatalogBytes(string path)
        {
            try
            {
                switch (SniffFile(path))
                {
                    case CatalogFormat.Zip:
                        using (var zip = ZipFile.OpenRead(path))
                        {
                            if (zip.Entries.Count == 0) return null;
                            return zip.Entries.Sum(e => e.Length);
                        }
                    case CatalogFormat.Gzip:
                        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            if (fs.Length < 18) return null;
                            fs.Position = fs.Length - 4;
                            var b = new byte[4];
                            ReadFully(fs, b);
                            return BitConverter.ToUInt32(b, 0);
                        }
                    default:
                        RequireWholeDocument(path);   // a plain backup from an older build counts only when it is a whole document
                        return new FileInfo(path).Length;
                }
            }
            catch { return null; }
        }

        /// <summary>The files a catalog path means on disk: the single file when it exists, otherwise the numbered parts
        /// <c>&lt;catalog&gt;.1</c>, <c>.2</c>, … exactly as the reader stitches them (<see cref="Program.EnumerateCatalogParts"/>: every
        /// numbered part present, in order, a missing number tolerated — the INVARIANT is one file or parts, never both). Empty when
        /// neither exists. One rule for the reader, the import's hash and its pin: a contiguous-only rule here pinned fewer parts than
        /// the import had loaded, and publication then deleted the unpinned one (codex 2026-10-25, gapped split catalog).</summary>
        internal static List<string> CatalogFiles(string catalogPath)
        {
            if (File.Exists(catalogPath)) return new List<string> { catalogPath };
            return Program.EnumerateCatalogParts(catalogPath).Select(p => p.Value).ToList();
        }

        /// <summary>A numbered catalog part's entry name split into its catalog name and part number (<c>custom.json.3</c> → custom.json, 3),
        /// whatever the catalog is called (--moods names it); false when the name is not <c>&lt;name&gt;.json.&lt;N&gt;</c>.</summary>
        static bool TryPartName(string entryName, out string catalogName, out int part)
        {
            catalogName = ""; part = 0;
            int dot = entryName.LastIndexOf('.');
            if (dot <= 0 || !Program.TryCatalogPartNumber(entryName.Substring(dot + 1), out part)) return false;
            catalogName = entryName.Substring(0, dot);
            return catalogName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>A catalog kept as numbered parts, as ONE catalog: the parts' track objects stitched in part order (a later part wins a
        /// repeated path, as the reader does), under the first part's header with the count of them all. Streaming per part; the merged
        /// track set is held once. Parts that hold fewer tracks than they declare are refused: one is missing.</summary>
        internal static void MergeCatalogParts(IEnumerable<Func<Stream>> parts, Stream dest)
        {
            var docs = new List<JsonDocument>();
            try
            {
                var docOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                foreach (var open in parts) { using var es = open(); docs.Add(JsonDocument.Parse(es, docOptions)); }
                var tracks = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                long read = 0;
                var order = new List<string>();
                foreach (var d in docs)
                {
                    if (d.RootElement.ValueKind != JsonValueKind.Object || !d.RootElement.TryGetProperty("tracks", out var t) || t.ValueKind != JsonValueKind.Object) continue;
                    foreach (var prop in t.EnumerateObject())
                    {
                        read++;
                        if (!tracks.ContainsKey(prop.Name)) order.Add(prop.Name);
                        tracks[prop.Name] = prop.Value;
                    }
                }
                bool header = docs.Count > 0 && docs[0].RootElement.ValueKind == JsonValueKind.Object;
                if (header && docs[0].RootElement.TryGetProperty("totalTrackCount", out var total) && total.TryGetInt64(out var declared) && read < declared)
                    throw new InvalidDataException($"the catalog's numbered parts hold {read:N0} of its {declared:N0} tracks, so a part is missing");
                using var jw = new Utf8JsonWriter(dest);
                jw.WriteStartObject();
                if (header)
                    foreach (var prop in docs[0].RootElement.EnumerateObject())
                        if (!prop.NameEquals("tracks") && !prop.NameEquals("trackCount") && !prop.NameEquals("totalTrackCount") && !prop.NameEquals("partIndex")) prop.WriteTo(jw);
                jw.WriteNumber("trackCount", order.Count);
                jw.WritePropertyName("tracks");
                jw.WriteStartObject();
                foreach (var name in order) { jw.WritePropertyName(name); tracks[name].WriteTo(jw); }
                jw.WriteEndObject();
                jw.WriteEndObject();
            }
            finally { foreach (var d in docs) d.Dispose(); }
        }

        /// <summary>The fail-safe for a catalog a store imports (operator 2026-10-25): once the store holds it, every scan publishes over
        /// mbxmoods.json from the store with no backup, and the editing verbs' zips rotate out after keep-backups. So the imported file is
        /// zipped beside itself first as <c>&lt;catalog&gt;.imported.&lt;sha256 prefix&gt;.zip</c>: named by content, so importing the same
        /// bytes again writes nothing new, and never matched by <see cref="RotateBackups"/> (its prefix is ".bak."). Restores with --restore
        /// like any backup. A split catalog (numbered parts) is pinned whole — every part in the one zip, each under its own file
        /// name — because publication deletes the parts (one file OR parts, never both); codex 2026-10-25 N1 reproduced the parts
        /// being deleted with no copy kept. Returns the pin's path (existing or new); null when there is no catalog file to pin.</summary>
        internal static string? PinImported(string catalogPath, string sha256)
        {
            if (string.IsNullOrEmpty(sha256)) return null;
            var files = CatalogFiles(catalogPath);
            if (files.Count == 0) return null;
            // A working file: in the library's work folder (WorkFolder). A pin of the same bytes written beside the catalog by an
            // earlier build is found there too, and trusted the same way, so importing the same catalog never pins it twice.
            var catalogDir = Path.GetDirectoryName(Path.GetFullPath(catalogPath)) ?? ".";
            var pinName = $"{Path.GetFileName(catalogPath)}.imported.{sha256.Substring(0, Math.Min(16, sha256.Length))}";
            var besideCatalog = Path.Combine(catalogDir, pinName + ".zip");
            long sourceBytesBeside = files.Sum(f => new FileInfo(f).Length);
            if (File.Exists(besideCatalog) && BackupCatalogBytes(besideCatalog) == sourceBytesBeside) return besideCatalog;
            var stem = WorkFolder.Write(catalogDir, pinName);
            var pin = stem + ".zip";
            // An existing pin is trusted only if it holds this catalog's bytes (fail-safe, operator 2026-11-06): a damaged file at the
            // name used to be returned as the pin forever. A damaged one is left where it is and a good pin is written beside it.
            long sourceBytes = files.Sum(f => new FileInfo(f).Length);
            for (int n = 2; File.Exists(pin); n++)
            {
                if (BackupCatalogBytes(pin) == sourceBytes) return pin;
                pin = $"{stem}-{n}.zip";
            }
            if (files.Count == 1) WriteZipBackup(files[0], pin);
            else WriteZipBackup(files.Select(f => (f, Path.GetFileName(f))).ToList(), pin);
            return pin;
        }

        /// <summary>Keep the newest <paramref name="keepN"/> timestamped backups for a
        /// catalog (names matching "&lt;catalog file name&gt;.bak.*"), deleting older
        /// ones. Rotation, never truncation: keepN &lt;= 0 keeps everything. The
        /// transient SaveResults ".bak" (no timestamp) and the live catalog are never
        /// matched — the prefix requires the trailing dot that only timestamped backups
        /// carry. <paramref name="protect"/> is never deleted. Returns how many were deleted.</summary>
        internal static int RotateBackups(string catalogPath, int keepN, string? protect = null)
        {
            if (keepN <= 0) return 0;
            var dir = Path.GetDirectoryName(Path.GetFullPath(catalogPath));
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;

            // "mbxmoods.json.bak." — the trailing dot excludes the transient
            // "mbxmoods.json.bak" and the live "mbxmoods.json".
            var prefix = Path.GetFileName(catalogPath) + ".bak.";
            // Fail-safe (operator 2026-11-06): a run of tiny or emptied catalogs must not rotate the real ones out — with keep 2 that
            // took two bad runs. So rotation keeps the newest N AND the newest N whose catalog is at least half the largest one held:
            // a bounded 2N, and the full backups survive any number of small ones. A backup it cannot read is never deleted and never
            // counted, so it cannot use up the quota either.
            // Both folders (WorkFolder): backups are written to the work folder, and one written beside the catalog before the
            // move, or held when it ran, still counts against the quota and is still trimmed.
            var backups = WorkFolder.Files(dir!, "*")
                .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(f => (Path: f, Key: StampKey(Path.GetFileName(f).Substring(prefix.Length)), Bytes: BackupCatalogBytes(f)))
                .Where(b => b.Bytes.HasValue)
                .OrderByDescending(b => b.Key.Stamp, StringComparer.Ordinal).ThenByDescending(b => b.Key.N)
                .ToList();
            if (backups.Count <= keepN) return 0;
            long largest = backups.Max(b => b.Bytes!.Value);
            var keep = new HashSet<string>(backups.Take(keepN).Select(b => b.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var b in backups.Where(b => b.Bytes!.Value * 2 >= largest).Take(keepN)) keep.Add(b.Path);
            var spared = protect == null ? null : Path.GetFullPath(protect);

            int deleted = 0;
            foreach (var old in backups.Where(b => !keep.Contains(b.Path) && !string.Equals(Path.GetFullPath(b.Path), spared, StringComparison.OrdinalIgnoreCase)))
            {
                try { File.Delete(old.Path); deleted++; } catch { }
            }
            return deleted;
        }

        /// <summary>Age from a backup's name (after ".bak."): the fixed-width yyyyMMdd.HHmmss stamp, then the "-N" a second backup in
        /// the same second carries (a name sort put ".zip" after "-2", so the newer of the two looked older).</summary>
        static (string Stamp, int N) StampKey(string rest)
        {
            if (rest.Length < 15) return (rest, 0);
            var stamp = rest.Substring(0, 15);
            int n = 0;
            if (rest.Length > 16 && rest[15] == '-')
            {
                int end = 16;
                while (end < rest.Length && char.IsDigit(rest[end])) end++;
                int.TryParse(rest.Substring(16, end - 16), out n);
            }
            return (stamp, n);
        }

        /// <summary>The names a zip's catalog member can have, in the order they are looked for: the canonical name; the destination
        /// catalog's own name (a reset of a catalog <c>--moods</c> named keeps it under that name); and the name the archive's own file
        /// name declares — <c>&lt;catalog&gt;.bak.</c>, <c>.retired.</c>, <c>.imported.</c>, <c>.damaged.</c>, which is how a retired or pinned
        /// custom-named catalog is found when it is restored somewhere else. Nothing else is a catalog. Until 2026-11-22 an archive
        /// holding none of these restored its FIRST entry as the catalog: a reset archive holding only the exclusion rules installed
        /// the rules as mbxmoods.json and exited 0, and a custom catalog's reset archive installed apply-result.json (review #1).
        /// A name that is one of the operator's files, the manifest or the edges companion is never a candidate.</summary>
        internal static List<string> CatalogEntryCandidates(string archivePath, string? destCatalogName)
        {
            var names = new List<string>();
            void Add(string? n)
            {
                if (string.IsNullOrEmpty(n) || names.Contains(n!, StringComparer.OrdinalIgnoreCase)) return;
                if (n!.IndexOf('/') >= 0 || n.IndexOf('\\') >= 0) return;
                if (ResetCommand.IsOperatorFile(n) || string.Equals(n, ManifestEntryName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, global::Truedat.Edges.EdgeCompanion.FileName, StringComparison.OrdinalIgnoreCase)) return;
                names.Add(n);
            }
            Add(CatalogEntryName);
            Add(destCatalogName);
            var file = Path.GetFileName(archivePath) ?? "";
            foreach (var marker in new[] { ".bak.", ".retired.", ".imported.", ".damaged." })
            {
                int at = file.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (at > 0) { Add(file.Substring(0, at)); break; }
            }
            return names;
        }

        /// <summary>The catalog inside an open zip: for each candidate name in order, the single top-level entry of that name, else the
        /// numbered parts of that name (<c>&lt;name&gt;.N</c>, one file OR parts, never both). Null when the zip holds no catalog.</summary>
        static (List<ZipArchiveEntry> Entries, bool Parts)? LocateCatalog(ZipArchive zip, IReadOnlyList<string> candidates)
        {
            foreach (var name in candidates)
            {
                var single = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));
                if (single != null) return (new List<ZipArchiveEntry> { single }, false);
                var parts = new List<(ZipArchiveEntry Entry, int Part)>();
                foreach (var e in zip.Entries)
                    if (TryPartName(e.FullName, out var catalogName, out var part) && string.Equals(catalogName, name, StringComparison.OrdinalIgnoreCase))
                        parts.Add((e, part));
                if (parts.Count > 0) return (parts.OrderBy(p => p.Part).Select(p => p.Entry).ToList(), true);
            }
            return null;
        }

        /// <summary>Does this archive hold a catalog a restore into <paramref name="destCatalogName"/> would install? A gzip or a plain file
        /// is a catalog by construction; a zip only when <see cref="CatalogEntryCandidates"/> finds one. Asked BEFORE anything is staged,
        /// so an archive without one (a reset of a library that had only its rules) never reaches the catalog.</summary>
        internal static bool HoldsCatalog(string archivePath, string? destCatalogName)
        {
            if (SniffFile(archivePath) != CatalogFormat.Zip) return true;
            using var zip = ZipFile.OpenRead(archivePath);
            return LocateCatalog(zip, CatalogEntryCandidates(archivePath, destCatalogName)) != null;
        }

        /// <summary>Decompress/copy the catalog JSON out of an archive (zip/gz/plain) into <paramref name="dest"/>. Streaming — never
        /// materializes the whole catalog. A zip's catalog is found by name only (<see cref="CatalogEntryCandidates"/>), never by
        /// position; a zip that holds none throws <see cref="InvalidDataException"/> and writes nothing to <paramref name="dest"/>.</summary>
        internal static void ExtractCatalogTo(string archivePath, Stream dest, string? destCatalogName = null)
        {
            var fmt = SniffFile(archivePath);
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            switch (fmt)
            {
                case CatalogFormat.Zip:
                    using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
                    {
                        var candidates = CatalogEntryCandidates(archivePath, destCatalogName);
                        var found = LocateCatalog(zip, candidates)
                            ?? throw new InvalidDataException($"{archivePath} holds no catalog (looked for {string.Join(", ", candidates)} and their numbered parts)");
                        // A pinned or retired split catalog: <name>.json.1, .3, … — restored as one catalog.
                        if (found.Parts) { MergeCatalogParts(found.Entries.Select(e => (Func<Stream>)e.Open), dest); break; }
                        using var es = found.Entries[0].Open();
                        es.CopyTo(dest);
                    }
                    break;
                case CatalogFormat.Gzip:
                    using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                        gz.CopyTo(dest);
                    break;
                default:
                    fs.CopyTo(dest);
                    break;
            }
        }

        /// <summary>Why the catalog taken out of an archive must not be installed, or null when it may be: it does not read as a catalog
        /// to its end, or it is not the one the archive's own manifest describes.</summary>
        internal static string? NotInstallable(string archivePath, string extracted)
        {
            try
            {
                using var fs = new FileStream(extracted, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                if (!Program.StreamCatalog(fs, (_, __) => { }, new Dictionary<string, string?>())) return "it holds no track list";
            }
            catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException || ex is InvalidDataException || ex is FormatException) { return ex.Message.TrimEnd('.'); }
            var described = ManifestCatalogHash(archivePath);
            if (described == null) return null;
            using (var fs = new FileStream(extracted, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            using (var sha = SHA256.Create())
                return string.Equals(Hex(sha.ComputeHash(fs)), described, StringComparison.OrdinalIgnoreCase) ? null : "it is not the catalog the archive's manifest describes";
        }

        /// <summary>The catalog hash a snapshot's manifest records; null for an archive without one.</summary>
        static string? ManifestCatalogHash(string archivePath)
        {
            if (SniffFile(archivePath) != CatalogFormat.Zip) return null;
            using var zip = ZipFile.OpenRead(archivePath);
            var entry = zip.GetEntry(ManifestEntryName);
            if (entry == null || zip.GetEntry(CatalogEntryName) == null) return null;
            try
            {
                using var es = entry.Open();
                using var doc = JsonDocument.Parse(es);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("contentSha256", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>True when a ZIP archive carries an mbxmoods-exclude.json entry.</summary>
        internal static bool ArchiveContainsExclude(string archivePath)
        {
            if (SniffFile(archivePath) != CatalogFormat.Zip) return false;
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            return zip.GetEntry(ExcludeEntryName) != null;
        }

        /// <summary>Best-effort read of the top-level "trackCount" from a JSON prefix
        /// window (SaveResults writes it before the tracks object, so the leading bytes
        /// carry it). Tolerates a leading UTF-8 BOM; returns null when the value isn't
        /// in the window or isn't an integer. Only depth-1 properties count — a nested
        /// "trackCount" is ignored.</summary>
        internal static int? TryReadTrackCountFromPrefix(byte[] prefix, int len)
        {
            if (prefix == null || len <= 0) return null;
            int start = 0;
            // Utf8JsonReader treats a UTF-8 BOM as invalid content rather than skipping it.
            if (len >= 3 && prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF) start = 3;
            var span = new ReadOnlySpan<byte>(prefix, start, len - start);
            // isFinalBlock:false so a window that cuts mid-value stops (returns false)
            // instead of throwing.
            var reader = new Utf8JsonReader(span, isFinalBlock: false, state: default);
            try
            {
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.PropertyName
                        && reader.CurrentDepth == 1
                        && reader.ValueTextEquals("trackCount"))
                    {
                        if (reader.Read() && reader.TokenType == JsonTokenType.Number
                            && reader.TryGetInt32(out var n))
                            return n;
                        return null;
                    }
                }
            }
            catch (JsonException) { /* window cut mid-token — best effort */ }
            return null;
        }

        /// <summary>A catalog kept as numbered parts, written whole to <paramref name="tmp"/>.</summary>
        internal static void WriteWhole(IEnumerable<string> parts, string tmp)
        {
            using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            MergeCatalogParts(parts.Select(p => (Func<Stream>)(() => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))), fs);
        }

        internal readonly struct SnapshotInfo
        {
            internal SnapshotInfo(int? trackCount, string contentSha256, long catalogBytes)
            {
                TrackCount = trackCount;
                ContentSha256 = contentSha256;
                CatalogBytes = catalogBytes;
            }
            internal int? TrackCount { get; }
            internal string ContentSha256 { get; }
            internal long CatalogBytes { get; }
        }

        /// <summary>Stream the live catalog into a snapshot ZIP at
        /// <paramref name="outPath"/> — entry mbxmoods.json, a manifest.json
        /// (trackCount, generatedAt, content SHA-256, byte size, tool version), and
        /// mbxmoods-exclude.json when <paramref name="excludePath"/> exists — so the
        /// archive is a complete, self-verifying, restorable state in one file.
        /// Read-only over the live catalog. Returns the computed manifest facts.</summary>
        internal static SnapshotInfo WriteSnapshot(string catalogPath, string? excludePath, string outPath, string toolVersion,
            StoreMember? store = null)
        {
            var files = CatalogFiles(catalogPath);
            if (files.Count == 0 || string.Equals(files[0], catalogPath, StringComparison.Ordinal)) return WriteSnapshotOf(catalogPath, excludePath, outPath, toolVersion, store);
            var whole = outPath + ".catalog.tmp";
            try { WriteWhole(files, whole); return WriteSnapshotOf(whole, excludePath, outPath, toolVersion, store); }
            finally { try { File.Delete(whole); } catch { } }
        }

        static SnapshotInfo WriteSnapshotOf(string catalogPath, string? excludePath, string outPath, string toolVersion, StoreMember? store)
        {
            var tmp = outPath + ".tmp";
            try { File.Delete(tmp); } catch { }

            string sha;
            long catalogBytes;
            int? trackCount;
            var prefixBuf = new byte[PrefixWindowBytes];
            int prefixLen = 0;

            using (var zfs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var zip = new ZipArchive(zfs, ZipArchiveMode.Create))
            {
                // 1) catalog entry — stream it in once while hashing and capturing a
                //    leading window for the trackCount read (single read pass).
                using (var sha256 = SHA256.Create())
                {
                    var catEntry = zip.CreateEntry(CatalogEntryName, CompressionLevel.Optimal);
                    using (var es = catEntry.Open())
                    using (var src = new FileStream(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                    {
                        var buf = new byte[81920];
                        long total = 0;
                        int read;
                        while ((read = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            es.Write(buf, 0, read);
                            sha256.TransformBlock(buf, 0, read, null, 0);
                            total += read;
                            if (prefixLen < prefixBuf.Length)
                            {
                                int copy = Math.Min(read, prefixBuf.Length - prefixLen);
                                Array.Copy(buf, 0, prefixBuf, prefixLen, copy);
                                prefixLen += copy;
                            }
                        }
                        catalogBytes = total;
                    }
                    sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    sha = Hex(sha256.Hash!);
                }

                trackCount = TryReadTrackCountFromPrefix(prefixBuf, prefixLen);

                // 2) manifest entry — the self-verifying facts.
                var manEntry = zip.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                using (var ms = manEntry.Open())
                using (var jw = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    jw.WriteStartObject();
                    jw.WriteString("kind", "catalog-snapshot");
                    jw.WriteNumber("schemaVersion", 1);
                    jw.WriteString("generatedAt", DateTime.UtcNow.ToString("o"));
                    if (trackCount.HasValue) jw.WriteNumber("trackCount", trackCount.Value);
                    else jw.WriteNull("trackCount");
                    jw.WriteString("contentSha256", sha);
                    jw.WriteNumber("catalogBytes", catalogBytes);
                    jw.WriteString("catalogEntry", CatalogEntryName);
                    jw.WriteBoolean("hasExclusions", !string.IsNullOrEmpty(excludePath) && File.Exists(excludePath));
                    jw.WriteString("truedatVersion", toolVersion ?? "");
                    // store-v3 T09: the store's own facts, so a restore can say what it is about to install before
                    // it opens it, and a transfer between machines is verifiable by hash like the catalog is.
                    if (store.HasValue)
                    {
                        var st = store.Value;
                        jw.WriteString("storeEntry", st.EntryName);
                        jw.WriteNumber("storeBytes", new FileInfo(st.File).Length);
                        jw.WriteString("storeSha256", st.Sha256);
                        jw.WriteNumber("storeSchema", st.Schema);
                        jw.WriteNumber("storeGeneration", st.Generation);
                        jw.WriteNumber("storeEntries", st.Entries);
                    }
                    jw.WriteEndObject();
                }

                // 3) exclusion file, when present — makes the snapshot a complete state.
                if (!string.IsNullOrEmpty(excludePath) && File.Exists(excludePath))
                {
                    var exEntry = zip.CreateEntry(ExcludeEntryName, CompressionLevel.Optimal);
                    using var exs = exEntry.Open();
                    using var exsrc = new FileStream(excludePath!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                    exsrc.CopyTo(exs);
                }

                // 4) the store (T09), when one is in force — the consistent copy the caller already made.
                if (store.HasValue)
                {
                    var stEntry = zip.CreateEntry(store.Value.EntryName, CompressionLevel.Optimal);
                    using var sts = stEntry.Open();
                    using var stsrc = new FileStream(store.Value.File, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                    stsrc.CopyTo(sts);
                }
            }

            // The zip + underlying FileStream are closed here, so the .tmp is complete
            // and unlocked — now swap it into place atomically.
            Program.AtomicReplace(tmp, outPath);
            return new SnapshotInfo(trackCount, sha, catalogBytes);
        }

        internal static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }
    }
}
