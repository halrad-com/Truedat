using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Where a computed Chromaprint fingerprint is kept: the store's open <c>value</c> table, under the audio's content key,
    /// producer <c>fpcalc</c>. No schema of its own. One fingerprint per audio: a write at one tool version removes the rows of any
    /// other. Not in the catalog.
    /// <para>One row: <c>vec</c> is the data fpcalc's text encodes (base64url, a third larger than what it says),
    /// <c>num</c> the file's length in seconds, <c>dtype</c> 'chromaprint'. Text that would not come back exactly is kept as text in
    /// <c>txt</c>. An earlier build wrote the text, and the length in a row of its own; <see cref="PackStored"/> turns those into
    /// this, and a reader takes either (<see cref="Text"/>).</para></summary>
    internal static class ChromaprintStore
    {
        internal const string ProducerKey = "fpcalc";
        internal const string FingerprintField = "chromaprint.fingerprint", DurationField = "chromaprint.durationSec";   // the second: written by earlier builds only
        internal const string DType = "chromaprint";
        const string PackedKey = "chromaprint.packed";

        /// <summary>The data the fingerprint's text encodes; null when encoding it again would not give the same text.</summary>
        internal static byte[]? Pack(string? text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            try
            {
                var b = Convert.FromBase64String(text!.Replace('-', '+').Replace('_', '/').PadRight((text.Length + 3) / 4 * 4, '='));
                return string.Equals(Encode(b), text, StringComparison.Ordinal) ? b : null;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>The fingerprint as fpcalc prints it and an AcoustID lookup sends it, from either way it is kept.</summary>
        internal static string? Text(string? txt, byte[]? vec) => txt ?? (vec == null ? null : Encode(vec));

        static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        /// <summary>Once per store, in one transaction: the rows earlier builds wrote become one row each. Returns how many fingerprints
        /// changed. Nothing is lost: text that does not pack stays, and gets its length beside it.</summary>
        internal static long PackStored(StoreDal dal)
        {
            if (dal.MetaGet(PackedKey) != null) return 0;
            var rows = new List<(string Hash, string Version)>();
            using (var st = dal.Db.Prepare($"SELECT content_hash, producer_version FROM value WHERE producer_key = '{ProducerKey}' AND segment_id = 0 AND field = '{FingerprintField}' AND (txt IS NOT NULL OR num IS NULL);"))
                while (st.Step()) rows.Add((st.GetString(0)!, st.GetString(1)!));
            const string one = " WHERE content_hash = ? AND segment_id = 0 AND field = ? AND producer_key = ? AND producer_version = ?;";
            using var tx = dal.Db.BeginTransaction();
            foreach (var (hash, version) in rows)
            {
                var held = dal.ReadValues(hash, 0, ProducerKey, version);
                if (!held.TryGetValue(FingerprintField, out var fp)) continue;
                double? sec = fp.Num ?? (held.TryGetValue(DurationField, out var d) ? d.Num : null);
                var packed = Pack(fp.Txt);
                dal.ExecBound("UPDATE value SET num = ?, unit = 's', txt = ?, vec = ?, dtype = ?" + one,
                    sec, packed != null ? null : fp.Txt, packed ?? fp.Vec, packed != null || fp.Vec != null ? DType : null, hash, FingerprintField, ProducerKey, version);
                dal.ExecBound("DELETE FROM value" + one, hash, DurationField, ProducerKey, version);
            }
            dal.MetaSet(PackedKey, "1");
            tx.Complete();
            return rows.Count;
        }

        internal static void Write(StoreDal dal, string contentKey, string contentKeyKind, long? runId, Fpcalc.Result r)
        {
            dal.EnsureProducer(ProducerKey, r.ProducerVersion, "analysis", needsAudio: true);
            dal.ExecBound("DELETE FROM value WHERE content_hash = ? AND producer_key = ? AND (producer_version <> ? OR field = ?);", contentKey, ProducerKey, r.ProducerVersion, DurationField);
            var packed = Pack(r.Fingerprint);
            dal.UpsertValue(contentKey, contentKeyKind, 0, FingerprintField, ProducerKey, r.ProducerVersion, runId, r.DurationSec, packed == null ? r.Fingerprint : null, packed, null, "s", packed == null ? null : DType);
        }

        /// <summary>Paths of present files whose audio has no fingerprint in the store. A file every known length puts under
        /// <see cref="Fpcalc.MinSec"/> is not one of them.</summary>
        internal static HashSet<string> Lacking(string storePath)
        {
            var set = new HashSet<string>(PathComparer.Instance);
            using (var os = OpenStore.Open(storePath, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
            using (var st = os.Db.Prepare(
                "SELECT l.display_path FROM track_location l JOIN track_content c ON c.entity_id = l.entity_id WHERE l.state = 'present' " +
                "AND NOT EXISTS (SELECT 1 FROM value v WHERE v.content_hash = c.content_key AND v.producer_key = '" + ProducerKey + "' " +
                "AND v.segment_id = 0 AND v.field = '" + FingerprintField + "') " +
                "AND coalesce((SELECT max(d.ms) FROM duration d WHERE d.location_id = l.id AND d.ms > 0), " + Fpcalc.MinSec * 1000 + ") >= " + Fpcalc.MinSec * 1000 + ";"))
                while (st.Step()) { var p = st.GetString(0); if (p != null) set.Add(p); }
            return set;
        }

        /// <summary>Writes fingerprints computed outside a scan (the backfill), by path, in one transaction under one run row. A path
        /// the store does not hold is skipped. Returns how many were written.</summary>
        internal static int WriteByPath(string storePath, IEnumerable<KeyValuePair<string, Fpcalc.Result>> byPath, string source)
        {
            string now = DateTime.UtcNow.ToString("o");
            int written = 0;
            using (var os = OpenStore.Open(storePath, false, VersionInfo.Display, now))
            {
                var keys = new Dictionary<string, (string Key, string Kind)>(PathComparer.Instance);
                using (var st = os.Db.Prepare("SELECT l.display_path, c.content_key, c.content_key_kind FROM track_location l JOIN track_content c ON c.entity_id = l.entity_id WHERE l.state = 'present';"))
                    while (st.Step()) { var p = st.GetString(0); var k = st.GetString(1); if (p != null && k != null) keys[p] = (k, st.GetString(2) ?? ""); }
                using (var tx = os.Db.BeginTransaction())
                {
                    long run = 0;
                    foreach (var kv in byPath)
                    {
                        if (kv.Key == null || kv.Value == null || !keys.TryGetValue(kv.Key, out var key)) continue;
                        if (run == 0)
                        {
                            os.Dal.EnsureProducer(ProducerKey, kv.Value.ProducerVersion, "analysis", needsAudio: true);
                            run = os.Dal.InsertRun(ProducerKey, kv.Value.ProducerVersion, null, null, null, null, now, null, Environment.MachineName, VersionInfo.Display, "ok", null, null, null, source);
                        }
                        Write(os.Dal, key.Key, key.Kind, run, kv.Value);
                        written++;
                    }
                    tx.Complete();
                }
            }
            return written;
        }
    }
}
