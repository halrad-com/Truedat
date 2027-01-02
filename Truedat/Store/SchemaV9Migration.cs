using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Truedat.Store
{
    /// <summary>Data step of the v8 → v9 migration, run by <see cref="SchemaMigrator"/> right after v9.sql inside the same
    /// transaction (the migrator has already backed the store up). v8's SMFM block table is set aside, the script makes the
    /// ordinary one, and the rows are copied in key order. They must hash the same as before, or the step throws and the whole
    /// migration rolls back. The freed room goes back to the disk with the next compaction, which a library scan ends with.</summary>
    internal static class SchemaV9Migration
    {
        /// <summary>Test seam: throw after the rows were copied, to prove the transaction rolls back whole.</summary>
        internal static bool FailAfterCopyForTest;

        const string Old = "smfm_block_v8";

        internal static void RunDataStep(SqliteDb db, int version)
        {
            if (version != 9) return;
            var sql = db.ExecScalar("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'smfm_block';") ?? "";
            if (sql.IndexOf("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) < 0) return;   // already in the v9 shape

            var (rows, before) = Blocks(db, "smfm_block");
            // A plain rename: the other form reads every view in the store and stops at one that does not resolve, and a store an
            // early build of schema 7 made has such a view until the open replaces it. The smfm view is made again by the script.
            db.Exec("PRAGMA legacy_alter_table=ON;");
            try { db.Exec($"DROP VIEW IF EXISTS smfm; ALTER TABLE smfm_block RENAME TO {Old};"); }
            finally { db.Exec("PRAGMA legacy_alter_table=OFF;"); }
            db.Exec(SchemaMigrator.LoadScript(9));
            db.Exec($"INSERT INTO smfm_block(location_id, seq, tag, head, data) SELECT location_id, seq, tag, head, data FROM {Old} ORDER BY location_id, seq;");
            if (FailAfterCopyForTest) throw new StoreException("v9 migration: test seam fired after the rows were copied");

            var (rowsAfter, after) = Blocks(db, "smfm_block");
            if (rowsAfter != rows || after != before)
                throw new StoreException($"v9 migration: the store held {rows:N0} SMFM blocks and {rowsAfter:N0} were copied, or one did not read back the same; nothing was changed.");
            db.Exec($"DROP TABLE {Old};");
            StoreLog.Info($"v9 data step: {rows:N0} SMFM blocks moved to an ordinary table; each reads back the same");
        }

        /// <summary>How many blocks a table holds, and a SHA-256 over every value of every one in key order, each with its length.</summary>
        static (long Rows, string Hash) Blocks(SqliteDb db, string table)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var number = new byte[8];
            void Number(long n) { BinaryPrimitives.WriteInt64LittleEndian(number, n); sha.AppendData(number); }
            void Bytes(byte[] b) { Number(b.Length); sha.AppendData(b); }
            long rows = 0;
            using var st = db.Prepare($"SELECT location_id, seq, tag, head, data FROM {table} ORDER BY location_id, seq;");
            while (st.Step())
            {
                rows++;
                Number(st.GetInt64(0)); Number(st.GetInt64(1));
                Bytes(Encoding.UTF8.GetBytes(st.GetString(2) ?? ""));
                Bytes(st.GetBlob(3) ?? Array.Empty<byte>()); Bytes(st.GetBlob(4) ?? Array.Empty<byte>());
            }
            return (rows, Convert.ToHexStringLower(sha.GetHashAndReset()));
        }
    }
}
