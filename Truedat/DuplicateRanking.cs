using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat
{
    /// <summary>Pure duplicate decisions. Callers supply the file observations and the
    /// folder vote. An optional catalog comparison cannot supply a keeper.</summary>
    internal static class DuplicateRanking
    {
        internal const string Policy = "duplicate-v2";

        internal sealed class Decision
        {
            internal readonly string State;
            internal readonly string Reason;
            internal readonly int? ProvisionalRank;
            internal readonly string? ProvisionalReason;

            internal Decision(string state, string reason, int? rank, string? rankReason)
            {
                State = state;
                Reason = reason;
                ProvisionalRank = rank;
                ProvisionalReason = rankReason;
            }
        }

        internal sealed class Result
        {
            internal readonly string Keeper;
            internal readonly IReadOnlyDictionary<string, Decision> Decisions;

            internal Result(string keeper, IReadOnlyDictionary<string, Decision> decisions)
            {
                Keeper = keeper;
                Decisions = decisions;
            }
        }

        internal static Result Evaluate(IReadOnlyList<string> paths, Func<string, TrackEntry?> lookup,
            IReadOnlyDictionary<string, string> observations, int style, bool provisional)
        {
            string State(string p) => observations.TryGetValue(p, out var state) ? state : QuickVerify.Unknown;
            int BestFirst(string a, string b) => Compare(b, a, lookup, style).Order;
            string Rule(string a, string b) => Compare(a, b, lookup, style).Rule;

            var matches = paths.Where(p => State(p) == QuickVerify.Matched).ToList();
            matches.Sort(BestFirst);
            string keeper = matches.FirstOrDefault() ?? "";
            string Reason(string path)
            {
                if (State(path) != QuickVerify.Matched) return State(path);
                if (path != keeper) return Rule(keeper, path);
                return matches.Count == 1 ? "onlyMatch" : Rule(keeper, matches[1]);
            }

            // Rank a separate list. Neither this order nor any rank can change a real decision.
            var ordered = paths.ToList();
            if (provisional) ordered.Sort(BestFirst);
            var rows = new Dictionary<string, Decision>(StringComparer.Ordinal);
            for (int i = 0; i < ordered.Count; i++)
            {
                string p = ordered[i];
                // Each place is explained against the preceding place, first against second.
                string? why = provisional && ordered.Count > 1 ? Rule(ordered[i == 0 ? 1 : i - 1], p) : null;
                rows.Add(p, new Decision(State(p), Reason(p), provisional ? i + 1 : (int?)null, why));
            }
            return new Result(keeper, rows);
        }

        // Positive means a is preferred. The first unequal field both decides and explains.
        internal static (int Order, string Rule) Compare(string pa, string pb, Func<string, TrackEntry?> lookup, int style)
        {
            var ea = lookup(pa);
            var eb = lookup(pb);
            var a = ea?.FingerprintV1;
            var b = eb?.FingerprintV1;
            bool Lossless(Program.FingerprintV1? fp) => fp != null && (fp.Codec == "ape" || Program.IsLosslessCodecForHiresCheck(fp.Codec));
            int c = Lossless(a).CompareTo(Lossless(b));
            if (c != 0) return (c, "lossless");
            // Check authenticity before the inflated depth or sample rate can win.
            c = Program.IsFakeHires(eb).CompareTo(Program.IsFakeHires(ea));
            if (c != 0) return (c, "fakeHires");
            c = Program.IsPaddedDepth(eb).CompareTo(Program.IsPaddedDepth(ea));
            if (c != 0) return (c, "paddedDepth");
            // A lossy file's quality is its bitrate. Its sample rate says little, and it has no bit depth of its own.
            int bitrate = (a?.Bitrate ?? 0).CompareTo(b?.Bitrate ?? 0);
            if (bitrate != 0 && !Lossless(a)) return (bitrate, "bitrate");
            c = (a?.BitDepth ?? 0).CompareTo(b?.BitDepth ?? 0);
            if (c != 0) return (c, "bitDepth");
            c = (a?.SampleRate ?? 0).CompareTo(b?.SampleRate ?? 0);
            if (c != 0) return (c, "sampleRate");
            if (bitrate != 0) return (bitrate, "bitrate");
            c = (ea?.Features?.HasSmfm == true).CompareTo(eb?.Features?.HasSmfm == true);
            if (c != 0) return (c, "smfm");
            c = (a?.FileSize ?? 0L).CompareTo(b?.FileSize ?? 0L);
            if (c != 0) return (c, "fileSize");
            if (style != 0)
            {
                c = (Math.Sign(Program.NumberedName(pa)) == style).CompareTo(Math.Sign(Program.NumberedName(pb)) == style);
                if (c != 0) return (c, "folderNumbering");
            }
            c = pb.Length.CompareTo(pa.Length);
            if (c != 0) return (c, "pathLength");
            return (string.CompareOrdinal(pb, pa), "pathOrder");
        }
    }
}
