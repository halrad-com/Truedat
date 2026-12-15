using System;
using System.IO;

namespace Truedat
{
    /// <summary>A full disk is the commonest way a scan ends badly on a library volume that has been filling for
    /// months, and it used to end as "an unexpected error" with the runtime's own stack — which reads as a fault in
    /// truedat and says nothing a person can act on. Field report, 2026-12-14.</summary>
    internal static class DiskFullSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            const string lib = @"T:\lib\mbxmoods.json";
            const string store = @"T:\lib\truedat.db";
            const string stage = @"U:\stage";

            // The free-space reading is the one the checkpoint path takes; the layout is tested against a
            // stand-in so the shape does not depend on which volumes this machine happens to have.
            DiskFull._volumeNoteForTest = p =>
                p!.StartsWith(@"\\", StringComparison.Ordinal) ? @"share \\nas\music (free space not readable)"
                : p.StartsWith("U:", StringComparison.OrdinalIgnoreCase) ? @"volume U:\ has 20,480 MB free of 476,934 MB"
                : @"volume T:\ has 212 MB free of 953,868 MB";
            try
            {
                // One volume, named once, with everything of truedat's that sits on it.
                var one = DiskFull.Report(new[] { ("the library's files", (string?)lib), ("the store", (string?)store) }, null);
                assert(one.IndexOf("A disk is full", StringComparison.Ordinal) == 0, $"disk full: the first words say what happened ({one})");
                assert(CountOf(one, @"volume T:\") == 1, $"disk full: a volume is named once, whatever of truedat's sits on it ({one})");
                assert(one.Contains("the library's files and the store"), $"disk full: the volume says what it holds ({one})");
                assert(one.Contains("free of"), $"disk full: free space is named against the volume's size ({one})");
                assert(one.Contains("read at"), $"disk full: the reading is stamped with the moment it was taken ({one})");
                assert(one.Contains("Free space"), $"disk full: it says what to do ({one})");

                // Two volumes: each gets its own line, in the order given, so the one that is full is findable.
                var two = DiskFull.Report(new[] { ("the library's files", (string?)lib), ("staged copies", (string?)stage) }, null);
                assert(two.IndexOf(@"volume T:\", StringComparison.Ordinal) < two.IndexOf(@"volume U:\", StringComparison.Ordinal),
                    $"disk full: volumes keep the order they were given ({two})");
                assert(two.Contains("staged copies"), $"disk full: the stage volume is named as such ({two})");

                // A place truedat does not have is not invented, and a run with none still gets the headline.
                var none = DiskFull.Report(new[] { ("the library's files", (string?)null), ("the store", (string?)null) }, null);
                assert(none.IndexOf("A disk is full", StringComparison.Ordinal) == 0 && !none.Contains("volume"),
                    $"disk full: nothing is claimed about a volume truedat cannot name ({none})");

                // A share's free space is not readable from here — say so rather than guess, and do not stamp a
                // reading that was never taken.
                var unc = DiskFull.Report(new[] { ("the library's files", (string?)@"\\nas\music\mbxmoods.json") }, null);
                assert(unc.Contains("not readable") && !unc.Contains("read at"), $"disk full: a share says its free space cannot be read ({unc})");

                // The record's own form: the same facts, one line, because a program reads it.
                var line = DiskFull.Summary(new[] { ("the library's files", (string?)lib), ("staged copies", (string?)stage) });
                assert(line.IndexOf('\n') < 0 && line.Contains(@"volume T:\") && line.Contains(@"volume U:\") && line.StartsWith("a disk is full", StringComparison.Ordinal),
                    $"disk full: the record's message is one line carrying the same volumes ({line})");

                // Where the detail went, when a log was written.
                var withLog = DiskFull.Report(new[] { ("the library's files", (string?)lib) }, @"T:\lib\truedat.log");
                assert(withLog.Contains("truedat.log"), $"disk full: the report points at the log it wrote ({withLog})");
            }
            finally { DiskFull._volumeNoteForTest = null; }

            // The real reading, on the volume this test is running from: the shipped path, not the stand-in.
            var here = DiskFull.Report(new[] { ("the library's files", (string?)Path.GetFullPath(".")) }, null);
            assert(here.Contains("volume") && here.Contains("free of") && here.Contains("read at"),
                $"disk full: the real volume reading is composed the same way ({here})");

            // The recognizer is the checkpoint path's, so a cause it treats as a full disk cannot read as an
            // unexpected error at the top level.
            assert(DiskFull.Is(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)))
                   && DiskFull.Is(new Store.SqliteException(13, "database or disk is full"))
                   && !DiskFull.Is(new IOException("held", unchecked((int)0x80070020))),
                "disk full: the top-level test is the same one the checkpoint path uses");

            // Operator, 2026-12-15: "i dont want to see 1 for out of disk space got it." A launcher reads the code,
            // so it is a contract: its own number, and not one another refusal already means.
            assert(DiskFull.Exit == 4 && DiskFull.Exit != WriterLock.BusyExit && DiskFull.Exit != 1 && DiskFull.Exit != 2 && DiskFull.Exit != 3,
                $"disk full: it has an exit code of its own ({DiskFull.Exit})");
            assert(DiskFull.MessageId == "failure:disk-full" && DiskFull.MessageId.StartsWith(DiskFull.Family, StringComparison.Ordinal),
                $"disk full: the record's id names the kind under the failure family, so a hub admits the family once ({DiskFull.MessageId})");

            // A store-backed scan meets a full disk at its publication or its flush, where the failure is CAUGHT and
            // used to read as this path's own exit 1 and a paragraph of prose. Measured on a real run, 2026-12-14.
            var full = new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            var catalogRanOut = new Program.FinalWrites { Catalog = Program.FinalWrite.Failed, Store = Program.FinalWrite.Written, CatalogError = full };
            var storeRanOut = new Program.FinalWrites { Store = Program.FinalWrite.Failed, StoreException = new Store.SqliteException(13, "database or disk is full"), StoreError = "x" };
            var heldOpen = new Program.FinalWrites { Catalog = Program.FinalWrite.Failed, Store = Program.FinalWrite.Written, CatalogError = new IOException("held", unchecked((int)0x80070020)) };
            assert(Program.FinalWriteExit(catalogRanOut) == DiskFull.Exit && Program.FinalWriteExit(storeRanOut) == DiskFull.Exit
                   && Program.FinalWriteExit(heldOpen) != DiskFull.Exit,
                "disk full: a final write that ran out of room ends with its own code, whichever half ran out, and a file held open does not");
        }

        static int CountOf(string text, string needle)
        {
            int n = 0;
            for (int i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
            return n;
        }
    }
}
