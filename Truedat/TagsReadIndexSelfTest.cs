using System;
using System.Collections.Generic;
using Truedat.Store;

namespace Truedat
{
    /// <summary>An unchanged cache hit reads a file's tags only where the store lacks them (<see cref="TagsReadIndex.NeedsRead"/>).</summary>
    internal static class TagsReadIndexSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            var read = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var index = new Dictionary<string, DateTime>(PathComparer.Instance) { [@"D:\m\read.flac"] = read, [@"D:\m\unread.flac"] = DateTime.MinValue };
            var files = new Dictionary<string, DateTime>(PathComparer.Instance);
            FileStat Stat(string p) => files.TryGetValue(p, out var t) ? new FileStat { Exists = true, LastWriteTimeUtc = t } : default;

            assert(!TagsReadIndex.NeedsRead(index, @"d:/M/READ.flac", Stat), "tags-read: a copy whose tags were read, with no lyrics file beside it, is not read again (any spelling of its path)");
            assert(TagsReadIndex.NeedsRead(index, @"D:\m\unread.flac", Stat), "tags-read: a copy whose tags were never read is read");
            assert(TagsReadIndex.NeedsRead(index, @"D:\m\new.flac", Stat), "tags-read: a copy the store does not hold is read");
            files[@"D:\m\read.lrc"] = read.AddMinutes(-1);
            assert(!TagsReadIndex.NeedsRead(index, @"D:\m\read.flac", Stat), "tags-read: a lyrics file older than the read is not a reason to read again");
            files[@"D:\m\read.lrc"] = read.AddMinutes(1);
            assert(TagsReadIndex.NeedsRead(index, @"D:\m\read.flac", Stat), "tags-read: a lyrics file written after the read is");
            assert(!TagsReadIndex.NeedsRead(null, @"D:\m\unread.flac", Stat), "tags-read: with no index (the store could not be read) no hit reads tags on its account");
        }
    }
}
