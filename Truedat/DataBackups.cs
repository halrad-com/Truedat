using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Truedat;

internal sealed record BackupFile(string Path, string Kind, long Bytes, DateTime LastWriteUtc, bool Eligible, string Reason);
internal sealed record BackupPlan(string CatalogPath, string? StorePath, int Keep, IReadOnlyList<BackupFile> Files, string Token);

/// <summary>Apply the same two limits during automatic rotation and manual review.
/// Visit valid backups newest first, once per group. Small backups still count toward
/// the newest limit but cannot displace the most recent full-sized recovery copies.</summary>
internal sealed class BackupRetention(int keep, long largest)
{
    private int newest, substantial;

    internal (bool Recent, bool Full) Next(long bytes)
    {
        bool recent = ++newest <= keep;
        bool full = bytes >= largest - largest / 2 && ++substantial <= keep;
        return (recent, full);
    }

    internal static HashSet<string> KeptPaths(List<(string Path, long Bytes)> backups, int limit)
    {
        var selection = new BackupRetention(limit, backups.Max(b => b.Bytes));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var backup in backups)
        {
            var (recent, full) = selection.Next(backup.Bytes);
            if (recent || full) paths.Add(backup.Path);
        }
        return paths;
    }
}

/// <summary>Manual cleanup is limited to automatic backups beside the selected files.
/// A legacy locator, a wildcard or a snapshot cannot extend its reach.</summary>
internal static class DataBackups
{
    private sealed record Candidate(BackupFile File, DateTime Stamp, int Sequence, long LogicalBytes, string Identity);

    internal static BackupPlan Inspect(string catalogPath, string? storePath, int keep)
        => Review(Path.GetFullPath(catalogPath), storePath == null ? null : Path.GetFullPath(storePath), keep, null, null);

    private static BackupPlan Review(string catalog, string? store, int keep, HashSet<string>? remove,
        Dictionary<string, FileStream>? pinned)
    {
        if (keep < 0) throw new ArgumentOutOfRangeException(nameof(keep));
        if (store != null && SamePath(catalog, store))
            throw new InvalidDataException("The catalog and store resolve to the same file.");
        var results = new List<Candidate>();
        ReadGroup(catalog, "catalog");
        if (store != null) ReadGroup(store, "store");

        // Bind approval to the observed files as well as the retention setting. A second
        // invocation with a changed keeper, destination, or candidate needs a new preview.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { catalog, store, keep, results });
        return new BackupPlan(catalog, store, keep, results.Select(c => c.File).ToArray(),
            Convert.ToHexStringLower(SHA256.HashData(bytes)));

        void ReadGroup(string live, string kind)
        {
            var dir = new DirectoryInfo(Path.GetDirectoryName(live) ?? throw new IOException($"Missing file name: {live}"));
            if (!dir.Exists) return;
            CheckFolder(dir);
            var name = Path.GetFileName(live);
            if (name.Length == 0 || ResetCommand.IsOperatorFile(name)) return;
            var prefix = name + ".bak.";
            // Standalone backups may be the only recovery route if the live file went missing.
            var current = kind == "catalog" ? CatalogArchive.CatalogFiles(live) : new List<string> { live };
            bool hasLive = current.Count > 0 && current.All(path =>
            {
                var info = new FileInfo(path);
                return info.Exists && info.Length > 0 && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
            });
            var candidates = new List<Candidate>();
            foreach (var info in dir.EnumerateFiles())
            {
                if (!info.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || !TryStamp(info.Name.Substring(prefix.Length), kind, out var stamp, out var sequence)) continue;
                var row = new BackupFile(info.FullName, kind, info.Length, info.LastWriteTimeUtc, false, "");
                long size = 0;
                string id = "";
                FileStream? stream = null;
                try
                {
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || SamePath(row.Path, catalog) || SamePath(row.Path, store))
                        throw new InvalidDataException("Link or live file");
                    if (HasCompanion(row.Path)) throw new InvalidDataException("Backup has companion files");
                    stream = Open(row.Path, remove?.Contains(row.Path) == true);
                    var meta = Metadata(stream);
                    if (meta.Links != 1 || (meta.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                        throw new InvalidDataException("Linked file or directory");
                    if (stream.Length != row.Bytes || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != row.LastWriteUtc)
                        throw new InvalidDataException("File changed while reading");
                    // ChangeTime catches same-length rewrites with a restored write time.
                    if (!GetFileInformationByHandleEx(stream.SafeFileHandle, 0 /* FileBasicInfo */, out var basic, Marshal.SizeOf<BasicInfo>()))
                        throw new IOException(new Win32Exception().Message);
                    id = $"{meta.Volume:x8}:{meta.IndexHigh:x8}{meta.IndexLow:x8}:{meta.Created:x16}:{basic.Changed:x16}";
                    size = kind == "catalog" ? CatalogSize(stream, name) : StoreSize(stream);
                    if ((meta.Attributes & FileAttributes.ReadOnly) != 0) row = row with { Reason = "Read-only file" };
                    if (pinned != null)
                    {
                        pinned.Add(row.Path, stream);
                        stream = null;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
                {
                    row = row with { Reason = $"Protected: {ex.Message}" };
                    size = 0;
                }
                finally { stream?.Dispose(); }
                candidates.Add(new Candidate(row, kind == "catalog" ? stamp : row.LastWriteUtc, sequence, size, id));
            }

            // CatalogArchive.RotateBackups uses the stamp and numeric collision suffix.
            // StoreTransfer.RotateStoreBackups uses write time across all store backup labels.
            var ordered = candidates.OrderByDescending(c => c.Stamp)
                .ThenByDescending(c => kind == "catalog" ? c.Sequence : 0)
                .ThenByDescending(c => c.File.Path, StringComparer.Ordinal).ToList();
            long largest = ordered.Count == 0 ? 0 : ordered.Max(c => c.LogicalBytes);
            var retention = new BackupRetention(keep, largest);
            foreach (var item in ordered)
            {
                var row = item.File;
                if (item.LogicalBytes > 0)
                {
                    var (recent, full) = retention.Next(item.LogicalBytes);
                    if (row.Reason.Length == 0)
                    {
                        string why = !hasLive ? "Missing or empty live file" :
                            keep == 0 ? "Keep all" : recent ? "Newest backup" :
                            full ? "At least half the largest backup" : "Older than the retention limit";
                        row = row with { Eligible = hasLive && keep > 0 && !recent && !full, Reason = why };
                    }
                }
                results.Add(item with { File = row });
            }
        }
    }

    private static bool SamePath(string a, string? b) => b != null && WorkFolder.SameEntry(a, b);

    private static bool TryStamp(string suffix, string kind, out DateTime stamp, out int sequence)
    {
        stamp = default;
        sequence = 1;
        var match = Regex.Match(suffix, kind == "catalog"
            ? @"\A([0-9]{8}\.[0-9]{6})(?:-([1-9][0-9]*))?\.zip\z"
            : @"\A([0-9]{8}\.[0-9]{6})(?:-([1-9][0-9]*))?\.db\z", RegexOptions.CultureInvariant);
        if (!match.Success && kind == "store")
        {
            match = Regex.Match(suffix, @"\A(?:v([1-9][0-9]*)|roots|remap|purge-([a-z-]+))\.([0-9]{8}-[0-9]{6})(?:-([1-9][0-9]*))?\z");
            if (!match.Success || (match.Groups[1].Success && (!int.TryParse(match.Groups[1].Value, out int v) || v > Store.StoreSchema.CurrentVersion))
                || (match.Groups[2].Success && !Store.PurgeCommand.Captures.Contains(match.Groups[2].Value))) return false;
            return Stamp(match.Groups[3], match.Groups[4], "yyyyMMdd-HHmmss", out stamp, out sequence);
        }
        return match.Success && Stamp(match.Groups[1], match.Groups[2], "yyyyMMdd.HHmmss", out stamp, out sequence);

        static bool Stamp(Group time, Group collision, string format, out DateTime value, out int n)
        {
            n = 1;
            return DateTime.TryParseExact(time.Value, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
                && (!collision.Success || (int.TryParse(collision.Value, out n) && n >= 2));
        }
    }

    // Automatic catalog archives hold only the catalog or its numbered parts. A snapshot
    // has a manifest and remains protected even if renamed to look like a backup.
    private static long CatalogSize(FileStream stream, string name)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var parts = new HashSet<int>();
        long size = 0;
        foreach (var entry in zip.Entries)
        {
            bool whole = zip.Entries.Count == 1 && entry.FullName == CatalogArchive.CatalogEntryName;
            if (entry.Length < 2 || (!whole && (!entry.FullName.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)
                || !Program.TryCatalogPartNumber(entry.FullName[(name.Length + 1)..], out int part) || !parts.Add(part))))
                throw new InvalidDataException("Not an automatic catalog backup");
            size = checked(size + entry.Length);
        }
        return size > 0 ? size : throw new InvalidDataException("Empty ZIP");
    }

    private static long StoreSize(FileStream stream)
    {
        Span<byte> header = stackalloc byte[100];
        stream.ReadExactly(header);
        if (!header[..16].SequenceEqual("SQLite format 3\0"u8))
            throw new InvalidDataException("Not a SQLite database");
        int page = BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
        if (page == 1) page = 65536;
        if (page < 512 || (page & (page - 1)) != 0 || stream.Length % page != 0)
            throw new InvalidDataException("Invalid or incomplete SQLite page");
        // The header page count is authoritative only when the version-valid-for
        // field matches the change counter. A truncated file can still end on a page boundary.
        uint count = BinaryPrimitives.ReadUInt32BigEndian(header[28..]);
        if (count != 0 && header[24..28].SequenceEqual(header[92..96]) && stream.Length / page != count)
            throw new InvalidDataException("SQLite page count does not match the file size");
        return stream.Length;
    }

    // The preview reads only ZIP directories. Before deleting any catalog backup,
    // stream each keeper and check the ZIP checksum without extracting to disk.
    private static void CheckCatalogKeepers(BackupPlan plan, Dictionary<string, FileStream> pinned)
    {
        if (!plan.Files.Any(f => f.Kind == "catalog" && f.Eligible)) return;
        foreach (string part in CatalogArchive.CatalogFiles(plan.CatalogPath))
            CatalogArchive.RequireWholeDocument(part);

        var crcTable = new uint[256];
        for (uint i = 0; i < crcTable.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0xedb88320u);
            crcTable[i] = value;
        }
        byte[] buffer = new byte[65536];
        foreach (var file in plan.Files)
        {
            if (file.Kind != "catalog" || file.Eligible || !pinned.TryGetValue(file.Path, out var stream)) continue;
            try
            {
                stream.Position = 0;
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                foreach (var entry in zip.Entries)
                {
                    using var input = entry.Open();
                    uint crc = uint.MaxValue;
                    long size = 0;
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        size += read;
                        if (size > entry.Length) throw new InvalidDataException("Unexpected ZIP entry size");
                        for (int i = 0; i < read; i++) crc = (crc >> 8) ^ crcTable[(byte)(crc ^ buffer[i])];
                    }
                    if (size != entry.Length || ~crc != entry.Crc32)
                        throw new InvalidDataException("ZIP length or checksum mismatch");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                throw new IOException($"Cannot verify retained backup {file.Path}: {ex.Message}", ex);
            }
        }
    }

    private static bool HasCompanion(string path)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal", WriterLock.Suffix })
        {
            try { File.GetAttributes(path + suffix); return true; }
            catch (FileNotFoundException) { }
        }
        return false;
    }

    private static void CheckFolder(DirectoryInfo folder)
    {
        for (DirectoryInfo? d = folder; d != null; d = d.Parent)
            if ((File.GetAttributes(d.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Cannot inspect a linked folder: {d.FullName}");
    }

    internal static int Trim(BackupPlan reviewed)
    {
        var remove = reviewed.Files.Where(f => f.Eligible).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        if (remove.Count == 0) return 0;
        var pinned = new Dictionary<string, FileStream>(StringComparer.Ordinal);
        var locks = new List<FileStream>();
        int removed = 0;
        try
        {
            foreach (string live in new[] { reviewed.CatalogPath, reviewed.StorePath }.OfType<string>())
            {
                var dir = new DirectoryInfo(Path.GetDirectoryName(live)!);
                if (!dir.Exists) continue;
                CheckFolder(dir);
                // Reserve the same lock as every other writer. CreateNew refuses even
                // a stale lock so cleanup cannot truncate an existing file or link.
                locks.Add(new FileStream(WriterLock.PathFor(live), FileMode.CreateNew, FileAccess.Write,
                    FileShare.Read, 1, FileOptions.DeleteOnClose));
            }
            var current = Review(reviewed.CatalogPath, reviewed.StorePath, reviewed.Keep, remove, pinned);
            if (current.Token != reviewed.Token || !current.Files.SequenceEqual(reviewed.Files))
                throw new IOException("The backup list changed or a file is busy. Review the backups again.");
            CheckCatalogKeepers(current, pinned);
            if (current.StorePath != null && current.Files.Any(f => f.Kind == "store" && f.Eligible))
            {
                using var liveStore = Open(current.StorePath, false);
                try { StoreSize(liveStore); }
                catch (InvalidDataException ex) { throw new IOException("Cannot verify the live store. " + ex.Message, ex); }
            }
            foreach (string path in remove)
            {
                CheckFolder(new DirectoryInfo(Path.GetDirectoryName(path)!));
                if (!pinned.TryGetValue(path, out var file) || Metadata(file).Links != 1 || HasCompanion(path))
                    throw new IOException($"Backup changed or in use: {path}");
            }

            // Delete only through the exact handles checked above. Nothing is marked
            // until all candidates and retained copies have passed preflight.
            foreach (string path in remove)
            {
                int delete = 1;
                if (!SetFileInformationByHandle(pinned[path].SafeFileHandle, 4 /* FileDispositionInfo */, ref delete, sizeof(int)))
                    throw new IOException($"Cannot remove {path}: {new Win32Exception().Message}");
                removed++;
                Trace.TraceInformation("Trimmed backup {0}", path);
            }
            return removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Backup cleanup stopped after removing {removed} of {remove.Count}. {ex.Message}", ex);
        }
        finally
        {
            foreach (var file in pinned.Values) file.Dispose();
            foreach (var file in locks) file.Dispose();
        }
    }

    private static FileStream Open(string path, bool remove)
    {
        const uint read = 0x80000000, delete = 0x10000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(Program.PathForFileIO(path), remove ? read | delete : read, FileShare.Read,
            IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception();
            handle.Dispose();
            throw new IOException(error.Message);
        }
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    private static FileDetails Metadata(FileStream stream)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info)) throw new IOException(new Win32Exception().Message);
        return info;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileDetails
    {
        internal FileAttributes Attributes;
        internal long Created, Accessed, Written;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long Created, Accessed, Written, Changed;
        internal FileAttributes Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileDetails info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int data, int size);
}
