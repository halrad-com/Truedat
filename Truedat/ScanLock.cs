using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    /// <summary>One scan of a library at a time. Two scans of the same catalog race on every write it makes — the catalog
    /// and its parts, the sidecar, the companion, the error and skipped lists, the review ledger, the store — and on the
    /// start-of-run sweep of an earlier run's temporary files, which cannot tell a live run's staged copy from a dead
    /// one's. Nothing refused that before (restfulbee 2026-12-12: the hub looks for a running truedat itself, but only for
    /// the scans it starts, which covers neither a console nor a script).
    ///
    /// The lock is a file beside the catalog, held open for the run with <see cref="FileShare.Read"/>: the file's
    /// existence means nothing, the handle is the lock, so a run that died leaves nothing to clean up — the OS released
    /// its handle and the next scan takes the lock and writes over the stale content. Readers are allowed, which is how
    /// the second scan reads who holds it.
    ///
    /// Keyed on the CATALOG, not the machine: two libraries scan at once, and so do <c>--chunk</c> shards on two machines,
    /// whose catalogs are named for the machine. Two shards on ONE machine write the same file and are refused. <c>ClassifySideFile</c>
    /// deliberately does not count it: it is a runtime artifact, not data, so no archive carries it and
    /// <c>--clear</c> / <c>--reset</c> (which run inside the scan that holds it) cannot refuse themselves over it.</summary>
    internal sealed class ScanLock : IDisposable
    {
        /// <summary>A second scan of this library was refused. 1 failed, 2 refused, 3 source gone, 4 store unavailable.</summary>
        internal const int AlreadyRunningExit = 5;

        internal const string Suffix = "-scan.lock";

        internal enum Outcome { Held, Busy, Unavailable }

        /// <summary>Who holds it, as the lock file says. A field that cannot be read is left null: the refusal is the
        /// point, and half an answer is better than none.</summary>
        internal sealed class Holder
        {
            internal int Pid;
            internal string? StartedUtc;
            internal string? Truedat;
        }

        /// <summary>Beside the catalog, named after it: <c>mbxmoods.json</c> gives <c>mbxmoods-scan.lock</c>, and a shard's
        /// <c>mbxmoods.BOXA.json</c> gives <c>mbxmoods.BOXA-scan.lock</c>.</summary>
        internal static string PathFor(string catalogPath)
        {
            var full = Path.GetFullPath(catalogPath);
            var dir = Path.GetDirectoryName(full) ?? ".";
            var stem = Path.GetFileNameWithoutExtension(full);
            return Path.Combine(dir, stem + Suffix);
        }

        internal static string Describe(Holder? holder)
        {
            if (holder == null) return "another truedat";
            var when = "";
            if (!string.IsNullOrEmpty(holder.StartedUtc)
                && DateTime.TryParse(holder.StartedUtc, CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
                when = ", started " + utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return "process " + holder.Pid.ToString(CultureInfo.InvariantCulture) + when;
        }

        /// <summary>The whole refusal: what is already running, which library, and what to do about it.</summary>
        internal static string BusyMessage(string catalogPath, Holder? holder)
            => "Another truedat is already scanning this library: " + Describe(holder) + "." + "\n"
             + "  Library: " + catalogPath + "\n"
             + "  Wait for it to finish, or stop it with Ctrl+C in its window. Nothing was scanned.";

        internal static string Content(int pid, string startedUtc, string truedat, string catalogPath)
            => "{\"pid\":" + pid.ToString(CultureInfo.InvariantCulture)
             + ",\"startedUtc\":" + JsonSerializer.Serialize(startedUtc ?? "")
             + ",\"truedat\":" + JsonSerializer.Serialize(truedat ?? "")
             + ",\"catalog\":" + JsonSerializer.Serialize(catalogPath ?? "") + "}\n";

        /// <summary>Who the lock file says holds it, or null when it cannot be read or makes no sense. Shared-mode read:
        /// the holder keeps the file open, and that is the point.</summary>
        internal static Holder? ReadHolder(string lockPath)
        {
            try
            {
                string text;
                using (var f = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(f, Encoding.UTF8, true))
                    text = r.ReadToEnd();
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var h = new Holder();
                if (root.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number) h.Pid = pid.GetInt32();
                if (root.TryGetProperty("startedUtc", out var st) && st.ValueKind == JsonValueKind.String) h.StartedUtc = st.GetString();
                if (root.TryGetProperty("truedat", out var tv) && tv.ValueKind == JsonValueKind.String) h.Truedat = tv.GetString();
                return h;
            }
            catch { return null; }
        }

        readonly string _path;
        bool _released;

        ScanLock(string path, FileStream stream) { _path = path; _stream = stream; }
        readonly FileStream _stream;

        /// <summary>Takes the lock for this run, or says who has it. <see cref="Outcome.Unavailable"/> (with a reason) is
        /// not a refusal: a lock that cannot be taken must never stop a scan, because the scan is the work and the lock
        /// is only a guard.</summary>
        internal static ScanLock? TryTake(string catalogPath, string startedUtc, out Outcome outcome, out Holder? holder, out string? why)
        {
            holder = null; why = null;
            string path;
            try { path = PathFor(catalogPath); }
            catch (Exception ex) { outcome = Outcome.Unavailable; why = ex.Message; return null; }

            FileStream? stream = null;
            try
            {
                // FileShare.Read: nobody else may write or take it, everybody may read who holds it.
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1024, FileOptions.None);
            }
            catch (Exception ex) when (Program.IsSharingViolation(ex))
            {
                outcome = Outcome.Busy;
                holder = ReadHolder(path);
                return null;
            }
            catch (Exception ex)
            {
                outcome = Outcome.Unavailable;
                why = ex.Message;
                return null;
            }

            try
            {
                // A run that died leaves its content behind; this run's replaces it whole.
                var bytes = new UTF8Encoding(false).GetBytes(Content(System.Diagnostics.Process.GetCurrentProcess().Id, startedUtc, VersionInfo.Display, Path.GetFullPath(catalogPath)));
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
                outcome = Outcome.Held;
                return new ScanLock(path, stream);
            }
            catch (Exception ex)
            {
                try { stream.Dispose(); } catch { }
                outcome = Outcome.Unavailable;
                why = ex.Message;
                return null;
            }
        }

        /// <summary>Releases this run's lock and removes the file. Only ever called on a lock this run holds — a refused
        /// scan has no lock to dispose, so it can never remove the running scan's.</summary>
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            try { _stream.Dispose(); } catch { }
            try { File.Delete(_path); } catch { }
        }
    }
}
