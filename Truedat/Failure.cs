using System;

namespace Truedat
{
    /// <summary>What a run says when it fails. Until 2026-12-15 nearly everything ended with exit 1 and the cause
    /// only in a paragraph inside the run record: the operator watched four runs end "exited with code 1" and had to
    /// ask each time what it meant ("1 is dumb", "i dont want to do this 1 at a time"). So every kind of failure has
    /// its own code, its own id under one prefix, and one plain sentence — the same sentence on the first line of
    /// stderr and in the record, where a hub reads it.</summary>
    internal static class Failure
    {
        /// <summary>One prefix for every failure id, so a reader admits the family once instead of being told about
        /// each kind as it is added (restfulbee, 2026-12-15).</summary>
        internal const string Family = "failure:";

        /// <summary>The exit code of a refusal.</summary>
        internal const int RefusedExit = 2;

        internal enum Kind
        {
            /// <summary>Nothing else fits: a bug in truedat. The only thing left that exits 1.</summary>
            Crash,
            /// <summary>Asked for something it will not do, before doing any of it.</summary>
            Refused,
            /// <summary>The music or the library could not be reached, so the run is incomplete rather than wrong.</summary>
            SourceUnreachable,
            /// <summary>No room left on a disk it must write to.</summary>
            OutOfSpace,
            /// <summary>A file it must write is held open or not allowed — another writer included.</summary>
            CannotWrite,
            /// <summary>The store could not be read or used, and the run could not go on without it.</summary>
            StoreUnusable,
            /// <summary>The run finished and some tracks did not analyse.</summary>
            TracksFailed,
        }

        /// <summary>The code a launcher reads. 5 keeps the meaning it already shipped with — another truedat holding
        /// the library — as one case of "cannot write"; 7 is the store, which the proposed table had no row for and
        /// cannot be 1 now that 1 means a bug.</summary>
        internal static int ExitFor(Kind kind)
        {
            switch (kind)
            {
                case Kind.Refused: return RefusedExit;
                case Kind.SourceUnreachable: return 3;
                case Kind.OutOfSpace: return DiskFull.Exit;         // 4
                case Kind.CannotWrite: return WriterLock.BusyExit;  // 5
                case Kind.TracksFailed: return 6;
                case Kind.StoreUnusable: return 7;
                default: return 1;
            }
        }

        /// <summary>The kind an exit code stands for; null for 0, for 1 and for a code that is not a failure's.</summary>
        internal static Kind? KindForExit(int exit)
        {
            foreach (Kind k in Enum.GetValues(typeof(Kind)))
                if (k != Kind.Crash && ExitFor(k) == exit) return k;
            return null;
        }

        /// <summary>The id in the record's messages: the family, then the kind.</summary>
        internal static string IdFor(Kind kind)
        {
            switch (kind)
            {
                case Kind.Refused: return Family + "refused";
                case Kind.SourceUnreachable: return Family + "source-unreachable";
                case Kind.OutOfSpace: return DiskFull.MessageId;    // failure:disk-full
                case Kind.CannotWrite: return Family + "cannot-write";
                case Kind.TracksFailed: return Family + "tracks-failed";
                case Kind.StoreUnusable: return Family + "store-unusable";
                default: return Family + "crash";
            }
        }

        /// <summary>Which kind a thrown cause is, or null when it says nothing: out of room and "held open or not
        /// allowed" are the two a write can meet, and both are decided from the error itself, never from its prose.</summary>
        internal static Kind? KindOf(Exception? ex)
        {
            if (ex == null) return null;
            if (DiskFull.Is(ex)) return Kind.OutOfSpace;
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is UnauthorizedAccessException) return Kind.CannotWrite;
                // SQLITE_BUSY, SQLITE_LOCKED and SQLITE_READONLY: another program has the store, or its folder cannot be written.
                if (e is Store.SqliteException s && ((s.ResultCode & 0xFF) == 5 || (s.ResultCode & 0xFF) == 6 || (s.ResultCode & 0xFF) == 8)) return Kind.CannotWrite;
                int win32 = e.HResult & 0xFFFF;
                if ((e.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
                    && (win32 == 5 || win32 == 19 || win32 == 32 || win32 == 33 || win32 == 1224))
                    return Kind.CannotWrite;   // denied, write-protected, sharing violation, lock violation, in use
            }
            return null;
        }

        /// <summary>Report a failure: the sentence first on stderr, the same sentence in the record under the kind's
        /// id, and the kind's exit code — but never over a code already set, which belongs to something that failed
        /// earlier in the same run.</summary>
        internal static void Report(Kind kind, string sentence, string? action = null)
        {
            Console.Error.WriteLine(sentence);
            Note(kind, sentence, action);
            if (Environment.ExitCode == 0) Environment.ExitCode = ExitFor(kind);
        }

        /// <summary>The record's half alone, for a path that has already said it on the console in its own shape
        /// (a scan summary's FAILED line) or whose code was decided elsewhere in the same breath.</summary>
        internal static void Note(Kind kind, string sentence, string? action = null)
            => global::Truedat.Store.StoreResult.NoteMessage(IdFor(kind), sentence, action);
    }
}
