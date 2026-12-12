using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Truedat
{
    /// <summary>Pause, continue and stop from outside the console (`--control &lt;path&gt;`). The caller writes one word into
    /// the file; the scan reads it between tracks and acts. The same drain Ctrl+C gives: new tracks stop starting, the
    /// in-flight ones finish and save, nothing is killed mid-analysis — a stop that cancels an extractor records those
    /// tracks as failures, and later scans then skip them until --retry-errors.
    /// The file is not needed after it has been read (the hub may write stop and leave at once, restfulbee 2026-12-12):
    /// the word is acted on once and the file removed. A word older than this process is an earlier run's: it is the baseline and
    /// is never acted on — only a change is — so a stale "stop" cannot end the next scan before it starts; the baseline is the text AND
    /// its time, so the caller writing the same word again is a fresh ask rather than an echo.</summary>
    internal sealed class ScanControl : IDisposable
    {
        internal enum Command { None, Pause, Continue, Stop }

        internal static Command Parse(string? text)
        {
            if (text == null) return Command.None;
            var w = text.Trim();
            if (w.Length == 0) return Command.None;
            if (w.Equals("pause", StringComparison.OrdinalIgnoreCase)) return Command.Pause;
            if (w.Equals("continue", StringComparison.OrdinalIgnoreCase)) return Command.Continue;
            if (w.Equals("stop", StringComparison.OrdinalIgnoreCase)) return Command.Stop;
            return Command.None;
        }

        readonly string _path;
        readonly Action<Command> _act;
        readonly double _period;
        readonly object _gate = new object();
        Thread? _thread;
        volatile bool _stop;
        string? _staleText;
        DateTime _staleAt;
        string? _notedWord;

        ScanControl(string path, Action<Command> act, double periodSeconds)
        {
            _path = path; _act = act; _period = periodSeconds > 0 ? periodSeconds : 1.0;
        }

        /// <param name="startedUtc">When this run began; its process start when not given.</param>
        internal static ScanControl? Start(string path, Action<Command> act, double periodSeconds = 1.0, DateTime? startedUtc = null)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    throw new DirectoryNotFoundException("the folder " + dir + " does not exist");
                var c = new ScanControl(full, act, periodSeconds);
                c.TakeBaseline(startedUtc ?? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());
                c._thread = new Thread(c.Loop) { IsBackground = true, Name = "truedat-control" };
                c._thread.Start();
                return c;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  note: the control file at {path} cannot be watched ({ex.Message}); the scan runs without pause or stop from outside.");
                return null;
            }
        }

        void TakeBaseline(DateTime startedUtc)
        {
            try
            {
                if (!File.Exists(_path)) return;
                _staleAt = File.GetLastWriteTimeUtc(_path);
                // Written since this run began, while its catalog was still loading: meant for this scan, not left by another
                // (restfulbee 2026-12-12: the program that started it can close, and ask for a stop, in that time).
                if (_staleAt >= startedUtc) return;
                _staleText = ReadAll();
            }
            catch { _staleText = null; }
        }

        string? ReadAll()
        {
            // The caller may be writing it this instant: share everything and let the next poll have it.
            using var f = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(f, Encoding.UTF8, true);
            return r.ReadToEnd();
        }

        /// <summary>Reads the file once and returns the command when it differs from what was there at the start, None
        /// otherwise. Acting on a word removes the file. Internal so the self-test drives the poll rather than the clock.</summary>
        internal Command Poll()
        {
            lock (_gate)
            {
                string? text;
                DateTime at;
                try
                {
                    if (!File.Exists(_path)) return Command.None;
                    at = File.GetLastWriteTimeUtc(_path);
                    text = ReadAll();
                }
                catch (IOException) { return Command.None; }
                catch (UnauthorizedAccessException) { return Command.None; }

                if (_staleText != null && string.Equals(text, _staleText, StringComparison.Ordinal) && at == _staleAt)
                    return Command.None;   // what the file said when this scan started: another run's word, left behind
                _staleText = null;

                var cmd = Parse(text);
                if (cmd == Command.None)
                {
                    var word = (text ?? "").Trim();
                    if (word.Length > 0 && !string.Equals(word, _notedWord, StringComparison.OrdinalIgnoreCase))
                    {
                        _notedWord = word;
                        Console.Error.WriteLine($"  note: the control file said \"{word}\"; the words are pause, continue and stop.");
                    }
                    Remove();
                    return Command.None;
                }
                Remove();
                return cmd;
            }
        }

        void Remove()
        {
            try { File.Delete(_path); } catch { }
        }

        void Loop()
        {
            while (!_stop)
            {
                Thread.Sleep((int)Math.Max(100, _period * 1000));
                if (_stop) return;
                Command cmd;
                try { cmd = Poll(); } catch { cmd = Command.None; }
                if (cmd == Command.None) continue;
                try { _act(cmd); } catch (Exception ex) { Console.Error.WriteLine($"  note: {cmd.ToString().ToLowerInvariant()} could not be carried out ({ex.Message})."); }
                if (cmd == Command.Stop) return;   // nothing after a stop: the scan is ending
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { _thread?.Join(1000); } catch { }
        }
    }

    /// <summary>The scan's one door: a worker is let in and counted in the same step, so a pause or a stop that has shut the
    /// door and reads nobody inside knows nobody is about to start. Waiting and counting as two steps left a gap: a worker past
    /// the wait and not yet counted was cancelled mid-analysis and its track recorded as a failure (review 2026-12-12,
    /// TD-CONTROL-1). Whoever comes in must leave, also when it finds the scan is over.</summary>
    internal sealed class ScanAdmission
    {
        readonly object _door = new object();
        bool _shut;
        int _inside;

        internal int Inside { get { lock (_door) return _inside; } }

        /// <summary>Waits while the door is shut, then comes in and is counted, in one step.</summary>
        internal void Enter()
        {
            lock (_door)
            {
                while (_shut) Monitor.Wait(_door);
                _inside++;
            }
        }

        internal void Leave() { lock (_door) _inside--; }
        internal void Shut() { lock (_door) _shut = true; }
        internal void Open() { lock (_door) { _shut = false; Monitor.PulseAll(_door); } }
    }

    /// <summary>What a word does to a running scan, apart from the scan itself so it can be driven in a test: park the
    /// feed, drain what is in flight, report, and only then cancel. The order is the whole point — a cancel while an
    /// extractor is running kills it, and that track is then recorded as a failure that later scans skip.</summary>
    internal static class ScanGate
    {
        internal sealed class Hooks
        {
            /// <summary>Stop new tracks starting (the in-flight ones finish).</summary>
            internal Action Park = () => { };
            /// <summary>Let tracks start again — also used after a cancel, so parked workers see it.</summary>
            internal Action Resume = () => { };
            /// <summary>End the scan: no more tracks, the loop falls through to its final writes.</summary>
            internal Action Cancel = () => { };
            /// <summary>How many tracks are mid-analysis.</summary>
            internal Func<int> InFlight = () => 0;
            internal Action<ScanProgress.State> Report = _ => { };
            /// <summary>One wait between drain polls.</summary>
            internal Action Wait = () => { };
        }

        internal static void Apply(ScanControl.Command cmd, Hooks h, ref bool paused, ref bool stopped)
        {
            if (stopped) return;
            switch (cmd)
            {
                case ScanControl.Command.Pause:
                    if (paused) return;
                    paused = true;
                    h.Park();
                    h.Report(ScanProgress.State.Pausing);
                    Drain(h);
                    h.Report(ScanProgress.State.Paused);
                    return;

                case ScanControl.Command.Continue:
                    if (!paused) return;
                    paused = false;
                    h.Resume();
                    h.Report(ScanProgress.State.Running);
                    return;

                case ScanControl.Command.Stop:
                    stopped = true;
                    h.Park();
                    h.Report(ScanProgress.State.Stopping);
                    Drain(h);          // nothing is cancelled until the in-flight analyses have finished and saved
                    h.Cancel();
                    h.Resume();        // and the parked workers are released so they see the cancel
                    paused = false;
                    return;
            }
        }

        static void Drain(Hooks h)
        {
            while (h.InFlight() > 0) h.Wait();
        }
    }
}
