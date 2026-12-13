using System;

namespace Truedat.Store
{
    internal enum StoreLogLevel { Trace = 0, Debug = 1, Info = 2, Warn = 3, Notice = 4, Error = 5 }

    /// <summary>Leveled logging for the store, to stderr (truedat's stdout is a data channel in
    /// <c>--json-output</c> mode).
    ///
    /// <b>What reaches the console by default is an error, or a notice: a one-time event the reader would otherwise not
    /// know happened.</b> Everything else — progress notes, per-track outcomes, conditions truedat handled itself — is
    /// written only under <c>--audit</c> (<see cref="SetVerbose"/>). Before 2026-11-29 info and warn lines printed too: a
    /// first scan with a store put more than twenty lines on the console, a refresh one per track, and some carried the
    /// word WARN for things that were neither wrong nor anything the reader could act on. So, when adding a line: if the
    /// reader must do something, it is an error and says what; if something happened to their store once, it is a notice
    /// in plain words; otherwise it is info, debug or warn, and only the audit log holds it. The counts of what happened
    /// to the tracks belong in the scan's summary, never in a line per track.
    ///
    /// The sink is swappable so the self-test can capture lines.</summary>
    internal static class StoreLog
    {
        internal static StoreLogLevel Threshold = StoreLogLevel.Notice;
        internal static Action<string> Sink = s => Console.Error.WriteLine(s);
        /// <summary>Where a written line goes besides the console: the run's audit log file, when the run has one. The
        /// console sink is stderr and truedat.log is made from stdout, so without this the store's lines never reached
        /// the file.</summary>
        internal static Action<string>? LogFile = global::Truedat.Program.LogNote;

        internal static void SetVerbose(bool audit) => Threshold = audit ? StoreLogLevel.Trace : StoreLogLevel.Notice;

        /// <summary>Scope for code that must not print info lines even when the threshold was lowered to Info by hand (a
        /// self-test). At the default threshold it changes nothing, and under <c>--audit</c> it suppresses nothing: the
        /// operator asked for detail.</summary>
        internal static IDisposable Quiet()
        {
            var scope = new Restore(Threshold);
            if (Threshold == StoreLogLevel.Info) Threshold = StoreLogLevel.Warn;
            return scope;
        }

        /// <summary>Scope for work on a copy that is about to be installed or thrown away: what opening it did (a schema update, the
        /// backup of it) is not news about the reader's store, and the notice named a backup file deleted a moment later. Under
        /// <c>--audit</c> it suppresses nothing.</summary>
        internal static IDisposable WorkingCopy()
        {
            var scope = new Restore(Threshold);
            if (Threshold == StoreLogLevel.Notice) Threshold = StoreLogLevel.Error;
            return scope;
        }

        sealed class Restore : IDisposable
        {
            readonly StoreLogLevel _saved;
            public Restore(StoreLogLevel saved) { _saved = saved; }
            public void Dispose() => Threshold = _saved;
        }

        internal static void Trace(string message) => Write(StoreLogLevel.Trace, message);
        internal static void Debug(string message) => Write(StoreLogLevel.Debug, message);
        internal static void Info(string message) => Write(StoreLogLevel.Info, message);
        internal static void Warn(string message) => Write(StoreLogLevel.Warn, message);
        /// <summary>A one-time event, printed by default, in plain words and without a level word.</summary>
        internal static void Notice(string message) => Write(StoreLogLevel.Notice, message);
        internal static void Error(string message) => Write(StoreLogLevel.Error, message);

        static void Write(StoreLogLevel level, string message)
        {
            if (level < Threshold) return;
            string line = level == StoreLogLevel.Notice ? $"[store] {message}" : $"[store] {Tag(level)} {message}";
            Sink(line);
            try { LogFile?.Invoke(line); } catch { }   // the log file is a convenience: it never fails the store's work

        }

        static string Tag(StoreLogLevel level) => level switch
        {
            StoreLogLevel.Trace => "TRACE",
            StoreLogLevel.Debug => "DEBUG",
            StoreLogLevel.Info => "INFO",
            StoreLogLevel.Warn => "WARN",
            _ => "ERROR",
        };
    }
}
