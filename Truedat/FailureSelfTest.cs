using System;
using System.Collections.Generic;
using System.IO;

namespace Truedat
{
    /// <summary>The failure contract: one code and one id per kind, and no two kinds sharing either. The operator's
    /// words, 2026-12-15: "1 is dumb", "i dont want to do this 1 at a time".</summary>
    internal static class FailureSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var kinds = (Failure.Kind[])Enum.GetValues(typeof(Failure.Kind));

            // Every kind but the crash has a code of its own, and 1 is left to mean a bug in truedat.
            var seen = new Dictionary<int, Failure.Kind>();
            bool distinct = true, oneIsCrashOnly = true;
            foreach (var k in kinds)
            {
                int code = Failure.ExitFor(k);
                if (seen.ContainsKey(code)) distinct = false; else seen[code] = k;
                if (code == 1 && k != Failure.Kind.Crash) oneIsCrashOnly = false;
                if (code == 0) distinct = false;   // a failure never reports success
            }
            assert(distinct, "failure: each kind has a code of its own, and none of them is 0");
            assert(oneIsCrashOnly, "failure: 1 is left for a bug in truedat and nothing else");
            assert(Failure.ExitFor(Failure.Kind.Crash) == 1, "failure: a bug in truedat is 1");
            assert(Failure.ExitFor(Failure.Kind.Refused) == 2, "failure: refused before doing anything is 2");
            assert(Failure.ExitFor(Failure.Kind.SourceUnreachable) == 3, "failure: the music could not be reached is 3");
            assert(Failure.ExitFor(Failure.Kind.OutOfSpace) == 4, "failure: out of room is 4");
            assert(Failure.ExitFor(Failure.Kind.CannotWrite) == WriterLock.BusyExit,
                "failure: cannot write keeps the code another-truedat-is-writing already shipped with");
            assert(Failure.ExitFor(Failure.Kind.TracksFailed) == 6, "failure: the run finished with tracks that did not analyse is 6");
            assert(Failure.ExitFor(Failure.Kind.StoreUnusable) == 7, "failure: a store that cannot be used is 7");

            // Every id is under the one family and names its kind, and no two share an id.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool family = true;
            foreach (var k in kinds)
            {
                var id = Failure.IdFor(k);
                if (!id.StartsWith(Failure.Family, StringComparison.Ordinal) || id.Length == Failure.Family.Length) family = false;
                if (!ids.Add(id)) family = false;
            }
            assert(family && ids.Count == kinds.Length, "failure: every kind has its own id under the one failure: prefix");
            assert(Failure.IdFor(Failure.Kind.OutOfSpace) == DiskFull.MessageId, "failure: out of room keeps the id it was given first");

            // A cause is read from the error, never from its words.
            assert(Failure.KindOf(new IOException("no room", unchecked((int)0x80070070))) == Failure.Kind.OutOfSpace
                   && Failure.KindOf(new Store.SqliteException(13, "database or disk is full")) == Failure.Kind.OutOfSpace,
                "failure: out of room is recognised wherever it was thrown");
            assert(Failure.KindOf(new UnauthorizedAccessException("denied")) == Failure.Kind.CannotWrite
                   && Failure.KindOf(new IOException("held", unchecked((int)0x80070020))) == Failure.Kind.CannotWrite
                   && Failure.KindOf(new IOException("in use", unchecked((int)0x800704C8))) == Failure.Kind.CannotWrite,
                "failure: denied, held open and in use all read as cannot write");
            assert(Failure.KindOf(new InvalidOperationException("nothing to go on")) == null && Failure.KindOf(null) == null,
                "failure: a cause that says nothing is not guessed at");

            // The two paths that used to end a long run with a bare 1.
            assert(Program.ExitAfterFailedTracks(0, sourceLost: false) == Failure.ExitFor(Failure.Kind.TracksFailed),
                "failure: tracks that did not analyse no longer end the run as a bug in truedat");
            assert(Program.ExitAfterFailedTracks(3, sourceLost: true) == 3,
                "failure: a run whose source went away keeps the code that says so");
            var ranOut = new Program.FinalWrites { Catalog = Program.FinalWrite.Failed, Store = Program.FinalWrite.Written, CatalogError = new IOException("no room", unchecked((int)0x80070070)) };
            var held = new Program.FinalWrites { Catalog = Program.FinalWrite.Failed, Store = Program.FinalWrite.Written, CatalogError = new IOException("held", unchecked((int)0x80070020)) };
            var silent = new Program.FinalWrites { Catalog = Program.FinalWrite.Failed, Store = Program.FinalWrite.Written };
            assert(Program.FinalWriteExit(ranOut) == 4 && Program.FinalWriteExit(held) == WriterLock.BusyExit
                   && Program.FinalWriteExit(silent) == Failure.ExitFor(Failure.Kind.CannotWrite),
                "failure: a final write says why it could not write — and a cause it cannot read is still a write that failed, not a bug");

            // A run that could not save must not claim the rest was saved, whatever its tracks did: a full disk with
            // one failed track used to end 6 beside "Everything else was saved" (MBXGO review, 2026-12-14). The save
            // is asked first now, by the one function that knows both halves.
            assert(Program.TracksFailedSentence(1, saveFailed: false).Contains("Everything else was saved")
                   && !Program.TracksFailedSentence(1, saveFailed: true).Contains("Everything else was saved")
                   && Program.TracksFailedSentence(1, saveFailed: true).Contains("could not save"),
                "failure: only a run that saved says the rest was saved");
            assert(Program.TracksFailedSentence(1, false).Contains("1 track did not") && Program.TracksFailedSentence(2, false).Contains("2 tracks did not"),
                "failure: one track reads as one track");
            assert(Program.SaveFailed(ranOut, null) && Program.SaveFailed(silent, null)
                   && !Program.SaveFailed(new Program.FinalWrites { Catalog = Program.FinalWrite.Written, Store = Program.FinalWrite.Written }, null),
                "failure: a failed write is a failed save, and a written one is not");
        }
    }
}
