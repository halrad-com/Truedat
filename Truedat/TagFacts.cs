using System;
using System.Collections.Generic;

namespace Truedat
{
    /// <summary>What a file's own tags declare, under one name per fact whatever the container. The names are MusicBrainz
    /// Picard's tag names, and each container's spelling is Picard's too. A fact is what the file says; nothing here checks it.
    /// Today one fact is read: <c>acoustid_fingerprint</c>, the fingerprint a tagger wrote into the file. It is kept apart from
    /// the fingerprint truedat computes (<see cref="Fpcalc"/>).</summary>
    internal static class TagFacts
    {
        internal const string AcoustidFingerprint = "acoustid_fingerprint";

        internal sealed class Fact
        {
            public string Name = "", Value = "";
            /// <summary>The block and item it was read from, e.g. <c>ID3v2.3 TXXX:Acoustid Fingerprint</c>.</summary>
            public string Source = "";
        }

        /// <summary>One container's spelling of a fact: the item's id, and for an item whose id is shared (ID3's user text frame)
        /// the description that tells it apart. Matched without regard to case. Adding a fact is adding rows here.</summary>
        static readonly (string Id, string? Detail, string Name)[] Spellings =
        {
            ("TXXX", "Acoustid Fingerprint", AcoustidFingerprint),                          // ID3v2
            ("ACOUSTID_FINGERPRINT", null, AcoustidFingerprint),                            // Vorbis comment, APE
            ("----:com.apple.iTunes:Acoustid Fingerprint", null, AcoustidFingerprint),      // MP4
            ("Acoustid/Fingerprint", null, AcoustidFingerprint),                            // ASF
        };

        /// <summary>The facts among a file's tag items, in the order found.</summary>
        internal static List<Fact> FromItems(IEnumerable<FileInspect.Item> items)
        {
            var facts = new List<Fact>();
            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(it.Value)) continue;
                foreach (var s in Spellings)
                {
                    if (!string.Equals(it.Id, s.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (s.Detail != null && !string.Equals(it.Detail, s.Detail, StringComparison.OrdinalIgnoreCase)) continue;
                    facts.Add(new Fact { Name = s.Name, Value = it.Value, Source = it.Block + " " + it.Id + (s.Detail != null ? ":" + it.Detail : "") });
                    break;
                }
            }
            return facts;
        }

        /// <summary>Reads a file's tags. Null when the file could not be read (nothing is known); an empty list when it was read
        /// and declares none.</summary>
        internal static List<Fact>? Read(string path)
        {
            var r = FileInspect.ReadTags(path);
            return r == null ? null : FromItems(r.Items);
        }
    }
}
