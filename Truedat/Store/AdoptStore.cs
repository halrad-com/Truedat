using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>--adopt-store: take the finished store of another computer that scanned the same music, so this one need not analyze
    /// it again (operator 2026-12-13). It is a restore whose source is a live library elsewhere and whose folders move on the way in:
    /// <see cref="StoreTransfer.RestoreStore"/> does the staging, the validation, the copy of the store it replaces and the swap; this
    /// class supplies the two steps that differ — <see cref="CopyTo"/> and <see cref="Prepare"/> — and both run before anything here
    /// is replaced.
    ///
    /// <para>The other computer's store is only ever read as a file. SQLite is not opened on it: it usually sits on a share, where a
    /// write-ahead log's shared memory does not reach another computer, and an open would leave files beside it. What makes a plain
    /// copy whole is that nothing is in flight: no truedat is writing it, and its log is empty before and after.</para></summary>
    internal sealed class AdoptStore
    {
        internal string Source { get; }
        readonly List<(string Old, string New)> _moves;
        readonly Action? _beforeReplace;

        /// <summary>Filled by <see cref="Prepare"/>: what moved, whose it was, and how much of the music was found here.</summary>
        internal readonly List<(string From, string To)> Folders = new List<(string, string)>();
        internal string FromHost = "?";
        internal int Files, Sampled, Found;

        /// <param name="source">The store, or the folder it is in.</param>
        /// <param name="remaps">Each --remap as typed, old=new.</param>
        /// <param name="beforeReplace">Runs once their store has passed every check: keeps what only this library's files hold.</param>
        internal AdoptStore(string source, IEnumerable<string> remaps, Action? beforeReplace)
        {
            string full;
            try { full = Path.GetFullPath(source); } catch (Exception ex) { throw StoreException.Refused($"{source} is not a path ({ex.Message})"); }
            Source = Directory.Exists(full) ? Path.Combine(full, StoreTransfer.StoreEntryName) : full;
            _beforeReplace = beforeReplace;
            _moves = new List<(string, string)>();
            foreach (var r in remaps)
            {
                int eq = r.IndexOf('=');
                string from = eq < 0 ? "" : CanonicalPath.Root(r.Substring(0, eq).Trim()), to = eq < 0 ? "" : CanonicalPath.Root(r.Substring(eq + 1).Trim());
                if (from.Length == 0 || to.Length == 0) throw StoreException.Refused($"--remap takes old=new, their folder and the one here: \"{r}\"");
                if (!Path.IsPathRooted(to)) throw StoreException.Refused($"--remap: {to} is not a full path");
                _moves.Add((from, to));
            }
        }

        /// <summary>Why the store cannot be copied now, or null.</summary>
        internal string? NotReady(string here)
        {
            if (!File.Exists(Source)) return $"there is no store at {Source}";
            if (string.Equals(Source, Path.GetFullPath(here), StringComparison.OrdinalIgnoreCase)) return $"{Source} is this library's own store";
            if (!StoreTransfer.LooksLikeStore(Source)) return $"{Source} is not a truedat store";
            var writer = WriterLock.PathFor(Source);
            if (File.Exists(writer))
                // Held open by the run that has it; a file left by a run that died opens. Read access is all a share may give.
                try { using (new FileStream(writer, FileMode.Open, FileAccess.Read, FileShare.None)) { } }
                catch (Exception ex) when (Program.IsSharingViolation(ex)) { return $"a truedat is writing {Source}; wait for it to finish"; }
                catch (Exception) { }
            // The store here is swapped as a file, which Windows refuses while anything has it open. Asked first: the copy, and the copy
            // kept of this one, take as long as the store is big.
            if (File.Exists(here))
                try { using (new FileStream(here, FileMode.Open, FileAccess.Read, FileShare.None)) { } }
                catch (Exception ex) when (Program.IsSharingViolation(ex)) { throw new StoreException($"{here} is in use: close MBXHub, or whatever else has it open, and try again", ex); }
                catch (Exception) { }
            return Unfolded();
        }

        string? Unfolded()
        {
            foreach (var side in new[] { Source + "-wal", Source + "-journal" })
                try
                {
                    var f = new FileInfo(side);
                    if (f.Exists && f.Length > 0)
                        return $"{side} still holds changes: run truedat on that computer once, let it finish, and try again";
                }
                catch (Exception ex) { return $"{side} could not be checked ({ex.Message})"; }
            return null;
        }

        /// <summary>Copy their store to the staging file.</summary>
        internal void CopyTo(string staged)
        {
            var before = new FileInfo(Source);
            long length = before.Length; var written = before.LastWriteTimeUtc;
            using (var from = new FileStream(Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            using (var to = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                from.CopyTo(to, 1 << 20);
            var after = new FileInfo(Source);
            if (after.Length != length || after.LastWriteTimeUtc != written || Unfolded() != null)
                throw StoreException.Refused($"{Source} changed while it was being copied; try again when nothing on that computer is writing it");
        }

        /// <summary>On the staged copy, in the caller's transaction: move the library folders, check the music is here, and make the
        /// store this computer's. Every refusal is thrown from here, with nothing on this computer changed.</summary>
        internal void Prepare(OpenStore os, bool dryRun)
        {
            FromHost = os.Dal.MetaGet("created_by_host") ?? "?";
            var roots = os.Dal.LibraryRoots();
            string theirs = string.Join(", ", roots.Select(r => r.Path));
            var target = roots.ToDictionary(r => r.Id, r => CanonicalPath.Root(r.Path));
            foreach (var (old, @new) in _moves)
            {
                var hit = roots.Where(r => Holds(old, CanonicalPath.Root(r.Path))).ToList();
                if (hit.Count == 0) throw StoreException.Refused($"--remap: {old} is not a library folder of that store. Its library folder: {theirs}");
                foreach (var r in hit) target[r.Id] = @new + CanonicalPath.Root(r.Path).Substring(old.Length);
            }
            if (target.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != target.Count)
                throw StoreException.Refused("--remap puts two of that store's library folders in one folder here: " + string.Join(", ", roots.Select(r => r.Path + " -> " + target[r.Id])));
            foreach (var r in roots)
            {
                if (!string.Equals(target[r.Id], r.Path, StringComparison.Ordinal)) os.Dal.MoveRoot(r.Id, target[r.Id]);
                Folders.Add((r.Path, target[r.Id]));
            }

            var files = new List<string>();
            using (var st = os.Db.Prepare("SELECT l.display_path FROM track_location l JOIN library_root r ON r.id = l.root_id WHERE r.role = 'primary' AND l.state = 'present' ORDER BY l.canonical_path;"))
                while (st.Step()) files.Add(st.GetString(0)!);
            Files = files.Count;
            if (Files == 0) throw StoreException.Refused("that store holds no files");
            string? missing = null;
            foreach (var i in ResetCommand.SampleIndexes(Files, 200))
            {
                Sampled++;
                if (File.Exists(files[i])) Found++; else missing ??= files[i];
            }
            if (ResetCommand.LibraryLooksAbsent(Sampled, Found))
                throw StoreException.Refused($"{Found} of {Sampled} files checked are on this computer, so that store would not fit this library. Not found: {missing}. "
                    + $"Name their folder and the one here: --remap \"{roots[0].Path}=<the folder here>\"");
            if (dryRun) return;
            _beforeReplace?.Invoke();
            os.Machine.ForWrites(os.Dal, adopt: true, DateTime.UtcNow.ToString("o"));
        }

        /// <summary>Is <paramref name="folder"/> this path, or under it.</summary>
        static bool Holds(string path, string folder)
            => folder.StartsWith(path, StringComparison.OrdinalIgnoreCase) && (folder.Length == path.Length || folder[path.Length] == '\\');
    }
}
