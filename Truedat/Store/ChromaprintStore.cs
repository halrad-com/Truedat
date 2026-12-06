using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Where a computed Chromaprint fingerprint is kept: the store's open <c>value</c> table, under the audio's content key,
    /// producer <c>fpcalc</c>. No schema of its own. One fingerprint per audio: a write at one tool version removes the rows of any
    /// other. Not in the catalog.</summary>
    internal static class ChromaprintStore
    {
        internal const string ProducerKey = "fpcalc";
        internal const string FingerprintField = "chromaprint.fingerprint", DurationField = "chromaprint.durationSec";

        internal static void Write(StoreDal dal, string contentKey, string contentKeyKind, long? runId, Fpcalc.Result r)
        {
            dal.EnsureProducer(ProducerKey, r.ProducerVersion, "analysis", needsAudio: true);
            dal.ExecBound("DELETE FROM value WHERE content_hash = ? AND producer_key = ? AND producer_version <> ?;", contentKey, ProducerKey, r.ProducerVersion);
            dal.UpsertValue(contentKey, contentKeyKind, 0, FingerprintField, ProducerKey, r.ProducerVersion, runId, null, r.Fingerprint, null, null, null);
            dal.UpsertValue(contentKey, contentKeyKind, 0, DurationField, ProducerKey, r.ProducerVersion, runId, r.DurationSec, null, null, null, "s");
        }

        /// <summary>Paths of present files whose audio has no fingerprint in the store.</summary>
        internal static HashSet<string> Lacking(string storePath)
        {
            var set = new HashSet<string>(PathComparer.Instance);
            using (var os = OpenStore.Open(storePath, false, VersionInfo.Display, DateTime.UtcNow.ToString("o")))
            using (var st = os.Db.Prepare(
                "SELECT l.display_path FROM track_location l JOIN track_content c ON c.entity_id = l.entity_id WHERE l.state = 'present' " +
                "AND NOT EXISTS (SELECT 1 FROM value v WHERE v.content_hash = c.content_key AND v.producer_key = '" + ProducerKey + "' " +
                "AND v.segment_id = 0 AND v.field = '" + FingerprintField + "');"))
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
