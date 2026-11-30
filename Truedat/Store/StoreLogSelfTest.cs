using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>
    /// What the store's log puts on the console.
    ///
    /// By default: an error, and a one-time event the reader would otherwise not know happened (the store was brought to
    /// a newer schema and a backup made; the store became this computer's; duplicate folders were merged). Nothing else.
    /// Progress notes, per-track outcomes and handled conditions are written only under <c>--audit</c>. They used to
    /// print — a first scan with a store put more than twenty lines on the console, a refresh one per track, some
    /// labeled WARN for things that were neither wrong nor anything the reader could act on.
    /// </summary>
    internal static class StoreLogSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store log: the console gets errors and one-time events; the rest is for --audit");
            var sink = StoreLog.Sink; var threshold = StoreLog.Threshold;
            var lines = new List<string>();
            try
            {
                StoreLog.Sink = lines.Add;
                StoreLog.SetVerbose(false);
                StoreLog.Trace("t"); StoreLog.Debug("d"); StoreLog.Info("i"); StoreLog.Warn("w");
                assert(lines.Count == 0, $"store-log: by default a trace, debug, info or warn line is not printed ({lines.Count} printed: {string.Join(" | ", lines)})");

                StoreLog.Notice("the store was updated"); StoreLog.Error("could not write");
                assert(lines.SequenceEqual(new[] { "[store] the store was updated", "[store] ERROR could not write" }),
                    $"store-log: an event and an error are printed, the event without a level word ({string.Join(" | ", lines)})");

                lines.Clear();
                StoreLog.SetVerbose(true);
                StoreLog.Trace("t"); StoreLog.Debug("d"); StoreLog.Info("i"); StoreLog.Warn("w"); StoreLog.Notice("n"); StoreLog.Error("e");
                assert(lines.Count == 6, $"store-log: under --audit every line is written ({lines.Count} of 6)");

                lines.Clear();
                StoreLog.SetVerbose(false);
                using (StoreLog.Quiet()) { StoreLog.Info("i"); StoreLog.Notice("n"); }
                assert(lines.SequenceEqual(new[] { "[store] n" }), $"store-log: a quiet scope still lets an event through ({string.Join(" | ", lines)})");
            }
            catch (Exception ex) { assert(false, "store-log: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { StoreLog.Sink = sink; StoreLog.Threshold = threshold; }
        }
    }
}
