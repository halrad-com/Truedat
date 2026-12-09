using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Truedat
{
    /// <summary>Reads a child process's output stream to its end. The extractor's console text was read with ReadToEndAsync, which
    /// needs a free thread-pool thread both to run and to finish; on a busy machine that thread could be seconds away, so a wait
    /// for the text of a process that had already exited ran into its limit, a worker sat idle for the length of it, and the text
    /// was given up as empty. This reads on a thread of its own, so the text is there as soon as the process has closed the stream.</summary>
    internal sealed class StreamDrain
    {
        readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);
        string _text = "";

        StreamDrain() { }

        /// <summary>Starts reading <paramref name="reader"/> to its end. Never throws; a failed read gives the text read so far.</summary>
        internal static StreamDrain Start(TextReader reader)
        {
            var d = new StreamDrain();
            var t = new Thread(() =>
            {
                try { d._text = reader.ReadToEnd() ?? ""; }
                catch { /* a broken pipe or a disposed stream: no text, and the wait below still ends */ }
                finally { d._done.Set(); }
            }, 128 * 1024)   // a blocking read needs little stack; there are two of these per running extractor
            { IsBackground = true, Name = "stream-drain" };
            t.Start();
            return d;
        }

        /// <summary>True when the stream has been read to its end within <paramref name="milliseconds"/>.</summary>
        internal bool Wait(int milliseconds) => _done.Wait(milliseconds);

        /// <summary>The text read; empty until the read has ended.</summary>
        internal string Result => _done.IsSet ? _text : "";
    }

    internal static class StreamDrainSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            // Every thread-pool thread is held, and more work is queued than the pool will start in the time the test takes: what a
            // scan at full parallelism does to the pool at its worst. A child's text has to arrive all the same.
            var gate = new ManualResetEventSlim(false);
            try
            {
                for (int i = 0; i < 4000; i++) ThreadPool.QueueUserWorkItem(_ => gate.Wait());
                Thread.Sleep(200);   // let the pool take up what it will
                var psi = new ProcessStartInfo("cmd.exe", "/c echo the child's words 1>&2 & echo and its other stream")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                };
                using var proc = Process.Start(psi)!;
                var err = StreamDrain.Start(proc.StandardError);
                var outp = StreamDrain.Start(proc.StandardOutput);
                proc.WaitForExit(10000);
                var sw = Stopwatch.StartNew();
                bool gotErr = err.Wait(2000), gotOut = outp.Wait(2000);
                sw.Stop();
                assert(gotErr && err.Result.Contains("the child's words"),
                    $"stream-drain: a finished child's error text is there with the thread pool fully busy (read: {gotErr}, text: [{err.Result.Trim()}])");
                assert(gotOut && outp.Result.Contains("and its other stream"),
                    $"stream-drain: and its output text (read: {gotOut}, text: [{outp.Result.Trim()}])");
                assert(sw.ElapsedMilliseconds < 1000, $"stream-drain: neither read waited for a pool thread ({sw.ElapsedMilliseconds} ms)");
            }
            finally { gate.Set(); }

            // A reader that fails part-way ends the read; it does not hang the wait or throw.
            var broken = StreamDrain.Start(new ThrowingReader());
            assert(broken.Wait(5000) && broken.Result.Length == 0, "stream-drain: a read that fails ends, with no text, and throws nothing");
        }

        sealed class ThrowingReader : TextReader
        {
            public override int Read(char[] buffer, int index, int count) => throw new IOException("the pipe broke");
            public override string ReadToEnd() => throw new IOException("the pipe broke");
        }
    }
}
