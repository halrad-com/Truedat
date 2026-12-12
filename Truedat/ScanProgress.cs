using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Truedat
{
    /// <summary>What a scan is doing, for a caller that cannot see its console (`--progress &lt;path&gt;`). A small JSON
    /// document rewritten every few seconds from the scan's own counters — written to a temp name beside it and renamed,
    /// so a reader never sees half a file — and left behind on exit in a final state. The hub starts truedat in a window
    /// of its own and can read neither the console nor the keyboard (restfulbee 2026-12-12), and the store is not a
    /// progress feed: a reader polling it per second is a reader holding the scan's own file.
    /// The document names the build, which is also how a caller tells a truedat that knows these flags from one that
    /// does not — an older build refuses an unknown option, so a caller must learn the answer before it passes them
    /// (`truedat --help all` lists every flag a build has).</summary>
    internal sealed class ScanProgress : IDisposable
    {
        internal enum State { Running, Pausing, Paused, Stopping, Finished, Stopped, Failed }

        /// <summary>One reading of the scan's counters. The scan owns the numbers; this class only writes them.</summary>
        internal sealed class Snapshot
        {
            internal string Phase = "";
            internal State State;
            internal long Done, Total, Analyzed, Cached, Failed;
            /// <summary>Seconds left, or null when the scan has no honest estimate yet (ComputeEtaSecs returns negative).</summary>
            internal double? EtaSeconds;
        }

        /// <summary>The state a scan's file is left in: what the run came to, the saving included (review 2026-12-12,
        /// TD-PROGRESS-1). <paramref name="saveFailed"/> comes first: a stop that could not save did not end well.</summary>
        internal static State Ending(bool stopped, bool sourceLost, int failedTracks, bool saveFailed)
            => saveFailed ? State.Failed : stopped ? State.Stopped : sourceLost || failedTracks > 0 ? State.Failed : State.Finished;

        static readonly int Pid = System.Diagnostics.Process.GetCurrentProcess().Id;

        static string Word(State s) => s.ToString().ToLowerInvariant();
        static string Str(string s) => JsonSerializer.Serialize(s ?? "");
        static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

        internal static string Json(Snapshot s, string startedUtc, string updatedUtc, int pid)
        {
            var sb = new StringBuilder(320);
            sb.Append("{\"truedat\":").Append(Str(VersionInfo.Display))
              .Append(",\"pid\":").Append(Num(pid))
              .Append(",\"state\":").Append(Str(Word(s.State)))
              .Append(",\"phase\":").Append(Str(s.Phase))
              .Append(",\"done\":").Append(Num(s.Done))
              .Append(",\"total\":").Append(Num(s.Total))
              .Append(",\"analyzed\":").Append(Num(s.Analyzed))
              .Append(",\"cached\":").Append(Num(s.Cached))
              .Append(",\"failed\":").Append(Num(s.Failed))
              .Append(",\"etaSeconds\":")
              .Append(s.EtaSeconds.HasValue && s.EtaSeconds.Value >= 0 ? Num((long)Math.Round(s.EtaSeconds.Value)) : "null")
              .Append(",\"startedUtc\":").Append(Str(startedUtc))
              .Append(",\"updatedUtc\":").Append(Str(updatedUtc))
              .Append("}\n");
            return sb.ToString();
        }

        /// <summary>Is another line due? Kept pure so the period is tested by arithmetic rather than by racing a clock.</summary>
        internal static bool DueForWrite(DateTime last, DateTime now, double periodSeconds)
            => (now - last).TotalSeconds >= periodSeconds;

        readonly string _path, _tmp, _startedUtc;
        readonly Func<Snapshot> _read;
        readonly double _period;
        readonly object _gate = new object();
        Thread? _thread;
        volatile bool _stop, _final;
        DateTime _last = DateTime.MinValue;
        bool _noted;

        ScanProgress(string path, string startedUtc, Func<Snapshot> read, double periodSeconds)
        {
            _path = path; _tmp = path + ".writing"; _startedUtc = startedUtc; _read = read;
            _period = periodSeconds > 0 ? periodSeconds : 2.0;
        }

        /// <summary>Starts reporting, or returns null with one note: the scan is the work, the file is only its report.</summary>
        internal static ScanProgress? Start(string path, string startedUtc, Func<Snapshot> read, double periodSeconds = 2.0)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    throw new DirectoryNotFoundException("the folder " + dir + " does not exist");
                var p = new ScanProgress(full, startedUtc, read, periodSeconds);
                p.Emit(p._read(), DateTime.UtcNow, rethrow: true);   // the first line at once, and the probe that the path can be written
                p._thread = new Thread(p.Loop) { IsBackground = true, Name = "truedat-progress" };
                p._thread.Start();
                return p;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  note: the progress file at {path} could not be written ({ex.Message}); the scan goes on without one.");
                return null;
            }
        }

        void Loop()
        {
            while (!_stop)
            {
                Thread.Sleep(250);
                if (_stop) return;
                DateTime now = DateTime.UtcNow;
                bool due;
                lock (_gate) due = !_final && DueForWrite(_last, now, _period);
                if (due) Nudge();
            }
        }

        /// <summary>Write a line now: a state change, or the heartbeat that keeps updatedUtc moving while paused.</summary>
        internal void Nudge()
        {
            lock (_gate)
            {
                if (_final) return;
                try { Emit(_read(), DateTime.UtcNow, rethrow: false); } catch { }
            }
        }

        /// <summary>The last line: the state a caller finds after truedat has exited.</summary>
        internal void Final(State state, string phase)
        {
            lock (_gate)
            {
                if (_final) return;
                Snapshot s;
                try { s = _read(); } catch { s = new Snapshot(); }
                s.State = state; s.Phase = phase;
                try { Emit(s, DateTime.UtcNow, rethrow: false); } catch { }
                _final = true;
            }
            _stop = true;
        }

        internal bool IsFinal { get { lock (_gate) return _final; } }

        void Emit(Snapshot s, DateTime now, bool rethrow)
        {
            var text = Json(s, _startedUtc, now.ToString("o", CultureInfo.InvariantCulture), Pid);
            try
            {
                File.WriteAllText(_tmp, text, new UTF8Encoding(false));
                if (File.Exists(_path)) File.Replace(_tmp, _path, null, true);
                else File.Move(_tmp, _path);
                _last = now;
            }
            catch (Exception ex)
            {
                // A rename that lost a race (the caller deleted the file under us) still leaves a readable report.
                try { File.Copy(_tmp, _path, true); _last = now; }
                catch
                {
                    if (rethrow) throw;
                    if (!_noted) { _noted = true; Console.Error.WriteLine($"  note: the progress file at {_path} could not be written ({ex.Message}); the scan goes on."); }
                }
            }
            finally
            {
                try { if (File.Exists(_tmp)) File.Delete(_tmp); } catch { }
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { _thread?.Join(1000); } catch { }
        }
    }
}
