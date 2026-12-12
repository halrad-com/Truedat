using System;
using System.IO;
using Truedat.Edges;

namespace Truedat
{
    /// <summary>
    /// hpcpEntropy, hpcpEntropyStdev and hpcpCrest over the part of a track that has sound. A silent frame has an empty chroma, whose
    /// entropy and crest are exactly 0, and the extractor averages those zeros in, so the silence at a track's ends pulled all three
    /// off. The extractor writes the two frame series to a small file beside its output and the averages are taken here. It is done
    /// for output-x64.10 on, whose own averages (the spectral ones, loudness) already leave silence out, so one marker covers both.
    /// </summary>
    internal static class ChromaOverSound
    {
        internal const string Entropy = "tonal.hpcp_entropy", Crest = "tonal.hpcp_crest";

        /// <summary>Null when done; otherwise why it could not be, which fails the track: its other values carry the marker that says
        /// silence was left out, so saving these three as the extractor gave them would be wrong without a sign of it.</summary>
        internal static string? Correct(TrackFeatures f, string? framesPath)
        {
            try
            {
                if (framesPath == null || !File.Exists(framesPath)) return "the extractor wrote no chroma frames";
                using var frames = EspbFile.Open(framesPath);
                if (!frames.TryGetF32(Entropy, out var entropy, out _) || !frames.TryGetF32(Crest, out var crest, out _)) return "the extractor's frames file has no chroma entropy or crest";
                return Apply(f, entropy, crest) ? null : $"the extractor's chroma frames do not match ({entropy.Length} and {crest.Length})";
            }
            catch (Exception ex) { return "the extractor's chroma frames could not be read: " + ex.Message; }
        }

        /// <summary>False when the two series are not frame for frame, or empty. A track with no silent frame, or with no sound at all,
        /// keeps the extractor's values.</summary>
        internal static bool Apply(TrackFeatures f, float[] entropy, float[] crest)
        {
            int all = entropy.Length;
            if (all == 0 || crest.Length != all) return false;
            int n = 0; double e = 0, c = 0, spread = 0;
            bool Sound(int i) => entropy[i] != 0 || crest[i] != 0;
            for (int i = 0; i < all; i++) if (Sound(i)) { n++; e += entropy[i]; c += crest[i]; }
            if (n == 0 || n == all) return true;
            e /= n; c /= n;
            for (int i = 0; i < all; i++) if (Sound(i)) spread += (entropy[i] - e) * (entropy[i] - e);
            f.HpcpEntropy = Math.Round(e, FieldPrecision.Dp("hpcpEntropy"));
            f.HpcpEntropyStdev = Math.Round(Math.Sqrt(spread / n), FieldPrecision.Dp("hpcpEntropyStdev"));
            f.HpcpCrest = Math.Round(c, FieldPrecision.Dp("hpcpCrest"));
            return true;
        }
    }
}
