using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>What <see cref="EdgeMerge.CopyFrom"/> did with one source store.</summary>
    internal sealed class EdgeMergeReport
    {
        internal string Source = "";
        /// <summary>Tracks whose edges were copied into the target, counted by their <c>edges.status</c> row: every track a fold
        /// touched has one, including a track too short for edge windows.</summary>
        internal long Tracks;
        /// <summary>Tracks the target already held edges for under the same audio and version; the target's rows stand.</summary>
        internal long AlreadyHeld;
        /// <summary>Tracks with no audio hash. Their rows are keyed by the source store's own entity id, which means nothing in another
        /// store, so they stay behind; the edges file leaves them out for the same reason.</summary>
        internal long NoAudioHash;
        /// <summary>Set when the source holds no edge table (a store made before edges existed).</summary>
        internal bool NoEdgeTable;
    }

    /// <summary>Copies a store's edges into another store for <c>--merge-moods</c>. Every edge row, its two time segments and its
    /// whole-track values are keyed by the audio hash, the producer version and the edge kind, so a row from one store means the
    /// same audio in any other and is appended as it is. A row the target already holds under the same key is left as the target has
    /// it: the same audio folded by the same producer version gives the same values. The copied rows point at no log line, because
    /// the line that wrote them is in the source store; the log keeps only the lines this store wrote.</summary>
    internal static class EdgeMerge
    {
        const string Producer = "edges";
        const string HasAudioHash = "content_hash NOT LIKE 'entity:%'";
        const string Status = "field = 'edges.status'";

        static readonly string[] EdgeColumns =
        {
            "content_hash", "content_hash_kind", "producer_version", "kind", "status", "start_ms", "end_ms",
            "key_name", "key_scale", "key_code", "key_strength", "key_agreement", "key_votes", "bpm", "bpm_beats", "bpm_regularity",
            "start_lufs", "end_lufs", "mean_lufs", "fade_ms", "silence_ms", "silence_source", "crest_db", "transition_ms",
            "div_loudness", "div_texture", "div_harmony", "centroid", "dissonance", "hpcp", "arrays", "arrays_dtype", "updated_utc",
        };

        static readonly string[] SegmentColumns = { "content_hash", "content_hash_kind", "set_key", "kind", "ordinal", "start_ms", "end_ms" };

        static readonly string[] ValueColumns =
            { "content_hash", "content_hash_kind", "segment_id", "field", "producer_key", "producer_version", "num", "txt", "vec", "dims", "unit", "dtype" };

        /// <summary>Copies the edges of each source into the target store, all in one transaction, and advances the target's generation
        /// once when anything was copied. A source is opened read-only and never changed.</summary>
        internal static List<EdgeMergeReport> CopyFrom(string targetStore, IEnumerable<string> sourceStores)
        {
            var reports = new List<EdgeMergeReport>();
            using var target = OpenStore.Open(targetStore, create: false, VersionInfo.Display, DateTime.UtcNow.ToString("o"));
            using var tx = target.Db.BeginTransaction();
            long copied = 0;
            foreach (var source in sourceStores)
            {
                var report = new EdgeMergeReport { Source = source };
                reports.Add(report);
                // An older store is read through a copy upgraded to this schema, the same copy the track pass reads: a v3 store keeps its
                // edges packed in value rows, and an older edge table lacks columns this build copies.
                copied += StoreTransfer.ReadAtCurrentSchema(source, current => CopyOne(current, target.Db, target.Dal, report));
            }
            if (copied > 0) target.Dal.AdvanceGeneration();
            tx.Complete();
            return reports;
        }

        /// <summary>Copies one current-schema store's edges into the target inside the caller's transaction. Returns the rows taken.</summary>
        static long CopyOne(string source, SqliteDb targetDb, StoreDal targetDal, EdgeMergeReport report)
        {
            using var src = SqliteDb.OpenReadOnly(source);
            if (src.ExecScalar("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'edge';") != "1")
            {
                report.NoEdgeTable = true;
                StoreLog.Info($"merge: {report.Source} holds no edges");
                return 0;
            }
            using var snap = src.BeginRead();
            string trackRows = $"producer_key = '{Producer}' AND segment_id = 0";
            report.NoAudioHash = long.Parse(src.ExecScalar($"SELECT count(*) FROM value WHERE {trackRows} AND {Status} AND NOT ({HasAudioHash});") ?? "0");
            long withHash = long.Parse(src.ExecScalar($"SELECT count(*) FROM value WHERE {trackRows} AND {Status} AND {HasAudioHash};") ?? "0");

            // The producer row is the target's own when it has one; a target without edges takes the source's version.
            var version = src.ExecScalar($"SELECT version FROM producer WHERE key = '{Producer}';");
            if (version != null)
                targetDal.ExecBound("INSERT OR IGNORE INTO producer(key, version, kind, needs_audio) VALUES (?, ?, 'analysis', 1);", Producer, version);

            long tracks = Append(src, targetDb, "value", ValueColumns, $"{trackRows} AND {Status} AND {HasAudioHash}");
            long rows = tracks
                + Append(src, targetDb, "value", ValueColumns, $"{trackRows} AND NOT ({Status}) AND {HasAudioHash}")
                + Append(src, targetDb, "edge", EdgeColumns, HasAudioHash)
                + Append(src, targetDb, "segment", SegmentColumns, $"set_key LIKE '{Producer}@%' AND {HasAudioHash}");
            snap.Complete();

            report.Tracks = tracks;
            report.AlreadyHeld = withHash - tracks;
            StoreLog.Info($"merge: {report.Source}: edges of {tracks:N0} tracks copied ({rows:N0} rows), {report.AlreadyHeld:N0} already held" +
                          (report.NoAudioHash > 0 ? $", {report.NoAudioHash:N0} left behind (no audio hash)" : ""));
            return rows;
        }

        /// <summary>INSERT OR IGNORE of every <paramref name="table"/> row matching <paramref name="where"/>, column for column, each value
        /// bound with the type the source holds it in. Returns the rows the target took.</summary>
        static long Append(SqliteDb src, SqliteDb target, string table, string[] columns, string where)
        {
            string list = string.Join(", ", columns);
            string marks = string.Join(", ", columns.Select(_ => "?"));
            long taken = 0;
            using var read = src.Prepare($"SELECT {list} FROM {table} WHERE {where};");
            using var write = target.Prepare($"INSERT OR IGNORE INTO {table}({list}) VALUES ({marks});");
            while (read.Step())
            {
                for (int c = 0; c < columns.Length; c++)
                {
                    switch (read.ColumnType(c))
                    {
                        case SqliteNative.SQLITE_INTEGER: write.Bind(c + 1, read.GetInt64(c)); break;
                        case SqliteNative.SQLITE_FLOAT: write.Bind(c + 1, read.GetDouble(c)); break;
                        case SqliteNative.SQLITE_TEXT: write.Bind(c + 1, read.GetString(c)); break;
                        case SqliteNative.SQLITE_BLOB: write.Bind(c + 1, read.GetBlob(c)); break;
                        default: write.BindNull(c + 1); break;
                    }
                }
                write.Step();
                taken += target.Changes;
                write.Reset();
            }
            return taken;
        }
    }
}
