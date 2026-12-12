using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    /// <summary>One writer of a library at a time (operator 2026-12-12: "only one writer"). A scan and every verb that changes the
    /// catalog, the store or the review list read the library's files, work, and write them back whole, so two at once lose one
    /// of the two results: the catalog and its parts, the sidecar, the companion, the error lists, the review list, the store.
    ///
    /// The lock is a file beside the one it guards, held open with <see cref="FileShare.Read"/>. The open handle is the lock, not
    /// the file: a run that died leaves nothing to clean up, and the next writer takes the lock and replaces the stale content.
    /// Reading is allowed, which is how the one refused learns who holds it.
    ///
    /// A run locks its catalog AND its store: two catalogs can name one store, and a verb on the store alone
    /// (<c>--store-vacuum</c>) knows no catalog. Two libraries can be written at once, and so can <c>--chunk</c> shards on two
    /// machines, whose catalogs are named for the machine; two shards on ONE machine write one file and are refused.
    /// <c>ClassifySideFile</c> does not count it: it is not data, no archive carries it, and a <c>--clear</c> / <c>--reset</c>
    /// must not meet the lock its own run holds.</summary>
    internal sealed class WriterLock : IDisposable
    {
        /// <summary>Another writer has this library. 1 failed, 2 refused, 3 source gone, 4 store unavailable.</summary>
        internal const int BusyExit = 5;

        internal const string Suffix = ".writer.lock";

        internal enum Outcome { Held, Busy, Unavailable }

        /// <summary>Who holds it, as the lock file says. A field that cannot be read is left null: the refusal is the
        /// point, and half an answer is better than none.</summary>
        internal sealed class Holder
        {
            /// <summary>What it is doing: "a scan", or the verb as typed.</summary>
            internal string? Doing;
            internal int Pid;
            internal string? StartedUtc;
            internal string? Truedat;
        }

        /// <summary>Beside the file it guards, the whole name kept so a catalog and a store never share one.</summary>
        internal static string PathFor(string guarded) => Path.GetFullPath(guarded) + Suffix;

        internal static string Describe(Holder? holder)
        {
            if (holder == null) return "process unknown";
            var when = "";
            if (!string.IsNullOrEmpty(holder.StartedUtc)
                && DateTime.TryParse(holder.StartedUtc, CultureInfo.InvariantCulture,
                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
                when = ", started " + utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            return (string.IsNullOrEmpty(holder.Doing) ? "" : holder.Doing + ", ") + "process " + holder.Pid.ToString(CultureInfo.InvariantCulture) + when;
        }

        internal const string AScan = "a scan";

        /// <summary>The whole refusal: what is already running, on which file, and what to do about it.</summary>
        internal static string BusyMessage(string guarded, Holder? holder)
            => "Another truedat is already working on this library: " + Describe(holder) + ".\n"
             + "  " + guarded + "\n"
             + "  Wait for it to finish" + (holder?.Doing == AScan ? ", or stop it with Ctrl+C in its window" : "") + ". Nothing was changed.";

        internal static string Content(string doing, int pid, string startedUtc, string truedat)
            => "{\"pid\":" + pid.ToString(CultureInfo.InvariantCulture)
             + ",\"startedUtc\":" + JsonSerializer.Serialize(startedUtc ?? "")
             + ",\"truedat\":" + JsonSerializer.Serialize(truedat ?? "")
             + ",\"doing\":" + JsonSerializer.Serialize(doing ?? "") + "}\n";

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
                if (root.TryGetProperty("doing", out var dg) && dg.ValueKind == JsonValueKind.String) h.Doing = dg.GetString();
                return h;
            }
            catch { return null; }
        }

        readonly string _path;
        bool _released;

        WriterLock(string path, FileStream stream) { _path = path; _stream = stream; }
        readonly FileStream _stream;

        /// <summary>Takes the lock for this run, or says who has it. <see cref="Outcome.Unavailable"/> (with a reason) is
        /// not a refusal: a lock that cannot be taken must never stop a run, because the run is the work and the lock
        /// is only a guard.</summary>
        internal static WriterLock? TryTake(string guarded, string doing, string startedUtc, out Outcome outcome, out Holder? holder, out string? why)
        {
            holder = null; why = null;
            string path;
            try { path = PathFor(guarded); }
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
                var bytes = new UTF8Encoding(false).GetBytes(Content(doing, System.Diagnostics.Process.GetCurrentProcess().Id, startedUtc, VersionInfo.Display));
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
                outcome = Outcome.Held;
                return new WriterLock(path, stream);
            }
            catch (Exception ex)
            {
                try { stream.Dispose(); } catch { }
                outcome = Outcome.Unavailable;
                why = ex.Message;
                return null;
            }
        }

        /// <summary>Releases this run's lock and removes the file. Only ever called on a lock this run holds: a refused
        /// run has none to dispose, so it can never remove the holder's.</summary>
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            try { _stream.Dispose(); } catch { }
            try { File.Delete(_path); } catch { }
        }
    }
}
