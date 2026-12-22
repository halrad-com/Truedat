using System;
using System.Runtime.InteropServices;

namespace Truedat.Store
{
    internal sealed class SqliteException : Exception
    {
        public int ResultCode { get; }
        public SqliteException(int rc, string message) : base(message) { ResultCode = rc; }
    }

    /// <summary>One connection. Opens with WAL, a 5 s busy timeout and foreign keys ON (the recovery
    /// review's first "do not repeat"). Everything is UTF-8 in and out, so a non-ASCII store path or
    /// value never needs translating.</summary>
    internal sealed class SqliteDb : IDisposable
    {
        IntPtr _db;
        readonly string _path;

        /// <summary>This process's open connections per store file. A close that leaves another of them open says nothing about
        /// the -wal: that connection checkpoints when it closes.</summary>
        static readonly System.Collections.Generic.Dictionary<string, int> s_open =
            new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static string Key(string path) { try { return System.IO.Path.GetFullPath(path); } catch { return path; } }

        /// <summary>Set for a <see cref="OpenReadOnly"/> connection. A read-only connection cannot checkpoint — the
        /// attempt is a write — so <see cref="Dispose"/> must not try, and must not report the failure as a reader
        /// holding the store: there is nothing of ours to flush.</summary>
        bool _readOnly;

        SqliteDb(IntPtr db, string path)
        {
            _db = db; _path = path;
            lock (s_open) s_open[Key(path)] = (s_open.TryGetValue(Key(path), out var n) ? n : 0) + 1;
        }

        /// <summary>Page size for a store created by this build. SQLite's default is 4096; a track_feature row
        /// is ~2 KB with its 149-column header, so two never fit a 4 KB leaf and every row took a page of its
        /// own (measured 2026-10-11: 368.9 MB for 131.7 MB of feature payload, 1.34x the JSON). At 16 KB
        /// about seven rows share a page and the same store is 261.8 MB, 0.95x the JSON. 32 KB gains 2 more
        /// points while doubling the bytes moved per point read and per small write — not worth it.</summary>
        internal const int DefaultPageSize = 16384;

        internal static SqliteDb Open(string path, bool create, int? pageSize = null, bool exclusiveLocking = false)
        {
            int flags = SqliteNative.SQLITE_OPEN_READWRITE | (create ? SqliteNative.SQLITE_OPEN_CREATE : 0);
            int rc = SqliteNative.sqlite3_open_v2(SqliteNative.Z(path), out var handle, flags, IntPtr.Zero);
            if (rc != SqliteNative.SQLITE_OK)
            {
                var msg = handle != IntPtr.Zero ? SqliteNative.Utf8(SqliteNative.sqlite3_errmsg(handle)) : null;
                if (handle != IntPtr.Zero) SqliteNative.sqlite3_close_v2(handle);
                throw new SqliteException(rc, $"cannot open {path}: {msg ?? ("sqlite rc " + rc)}");
            }
            var db = new SqliteDb(handle, path);
            try
            {
                SqliteNative.sqlite3_busy_timeout(handle, 5000);
                // Page size is only settable while the file is empty and before WAL is on; an existing
                // store keeps whatever it was built with (re-tune it with --store-vacuum --page-size).
                bool empty = db.ExecScalar("PRAGMA page_count;") == "0";
                if (empty) db.Exec($"PRAGMA page_size={pageSize ?? DefaultPageSize};");
                // A network store (explicit --store on a share) cannot use WAL's shared-memory file;
                // exclusive locking keeps WAL working for the one process truedat is by design.
                if (exclusiveLocking) db.Exec("PRAGMA locking_mode=EXCLUSIVE;");
                // The pragma does not throw when a filesystem refuses WAL; it answers with the mode in force. Say so.
                var mode = db.ExecScalar("PRAGMA journal_mode=WAL;");
                if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                    StoreLog.Warn($"{path}: WAL journal mode was refused; running with journal_mode={mode} (slower, still safe)");
                db.Exec("PRAGMA foreign_keys=ON;");
                StoreLog.Debug($"opened {path} (create={create}, wal, fk on" + (empty ? $", new file at page_size {pageSize ?? DefaultPageSize}" : "") + ")");
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        /// <summary>A connection that cannot change the database, for read-only reports (<c>--store-summary</c>).
        /// Opened SQLITE_OPEN_READONLY with <c>query_only</c> on, so a bug in a report cannot alter a user's library:
        /// the guarantee is the connection's, not the caller's discipline. None of <see cref="Open"/>'s setup pragmas
        /// run — page size, WAL and foreign keys are all properties of a file being written.
        ///
        /// <para>What that does NOT mean is "touches nothing on disk". Opening a database whose header says WAL makes
        /// SQLite create the usual <c>-shm</c> (and an empty <c>-wal</c>) beside it if they are absent, because the WAL
        /// index is how a reader finds the committed pages; every reader does this, the hub included, and the empty
        /// <c>-wal</c> is harmless. The database file itself is byte-identical across such a run — measured.</para>
        ///
        /// <para>Where the directory is not writable and no <c>-shm</c> exists, the read fails outright (SQLite answers
        /// SQLITE_READONLY_CANTINIT, because recovering a WAL would be a write). That is reported as itself rather than
        /// retried read-write — the caller tells the user to run it when nothing holds the store.</para></summary>
        /// <param name="queryOnly">On by default. Off only to take a <c>VACUUM INTO</c> copy of a file that is not ours to change:
        /// <c>query_only</c> refuses that statement, while the read-only open still lets it write the new file and never the source
        /// (measured 2026-12-07). The guarantee that the source is not written is the open flag, not the pragma.</param>
        /// <param name="leaveNoSideFiles">For a reader that has to leave the folder as it found it (a verb that only reports, a
        /// file a person keeps): the <c>-shm</c> and empty <c>-wal</c> SQLite makes for this reader are removed when it closes,
        /// if neither was there when it opened (<see cref="RemoveOwnSideFiles"/>).</param>
        internal static SqliteDb OpenReadOnly(string path, bool queryOnly = true, bool leaveNoSideFiles = false)
        {
            bool hadWal = leaveNoSideFiles && System.IO.File.Exists(path + "-wal"), hadShm = leaveNoSideFiles && System.IO.File.Exists(path + "-shm");
            int rc = SqliteNative.sqlite3_open_v2(SqliteNative.Z(path), out var handle, SqliteNative.SQLITE_OPEN_READONLY, IntPtr.Zero);
            if (rc != SqliteNative.SQLITE_OK)
            {
                var msg = handle != IntPtr.Zero ? SqliteNative.Utf8(SqliteNative.sqlite3_errmsg(handle)) : null;
                if (handle != IntPtr.Zero) SqliteNative.sqlite3_close_v2(handle);
                throw new SqliteException(rc, $"cannot open {path} read-only: {msg ?? ("sqlite rc " + rc)}");
            }
            var db = new SqliteDb(handle, path) { _readOnly = true, _ownShm = leaveNoSideFiles && !hadShm, _ownWal = leaveNoSideFiles && !hadWal };
            try
            {
                SqliteNative.sqlite3_busy_timeout(handle, 5000);
                if (queryOnly) db.Exec("PRAGMA query_only=ON;");
                StoreLog.Debug($"opened {path} read-only" + (queryOnly ? " (query_only)" : ""));
                return db;
            }
            catch { db.Dispose(); throw; }
        }

        internal string Path => _path;

        /// <summary>A table or column name as SQL text: in double quotes, with each double quote inside it doubled. Every name
        /// read from a store (<c>sqlite_master</c>, a PRAGMA) goes into SQL through here: a store made on another computer can
        /// hold any name, and <see cref="Exec"/> runs every statement in the text it is given.</summary>
        internal static string QuoteName(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

        internal void Exec(string sql)
        {
            int rc = SqliteNative.sqlite3_exec(_db, SqliteNative.Z(sql), IntPtr.Zero, IntPtr.Zero, out var err);
            if (rc != SqliteNative.SQLITE_OK)
            {
                var msg = SqliteNative.Utf8(err) ?? ErrMsg();
                if (err != IntPtr.Zero) SqliteNative.sqlite3_free(err);
                throw new SqliteException(rc, $"{msg} [{Trim(sql)}]");
            }
        }

        /// <summary>First column of the first row as text, or null when the statement yields no row.
        /// For PRAGMAs and counts.</summary>
        internal string? ExecScalar(string sql)
        {
            using (var st = Prepare(sql))
                return st.Step() ? st.GetString(0) : null;
        }

        internal SqliteStmt Prepare(string sql)
        {
            int rc = SqliteNative.sqlite3_prepare_v2(_db, SqliteNative.Z(sql), -1, out var stmt, IntPtr.Zero);
            if (rc != SqliteNative.SQLITE_OK) throw new SqliteException(rc, $"{ErrMsg()} [{Trim(sql)}]");
            return new SqliteStmt(this, stmt);
        }

        internal SqliteTransaction BeginTransaction()
        {
            Exec("BEGIN IMMEDIATE;");
            return new SqliteTransaction(this);
        }

        /// <summary>A READ snapshot (deferred BEGIN): every read until <see cref="SqliteTransaction.Complete"/> sees
        /// one consistent state of the store — under WAL a concurrent writer's commit becomes invisible to it. No
        /// write lock is taken, so a running scan's flush is not blocked. Used by the export (store-v3 T07, keeper
        /// review of c89d48a P1): generation, entries and edge rows must come from ONE snapshot or a commit between
        /// the reads mislabels the published set.</summary>
        internal SqliteTransaction BeginRead()
        {
            Exec("BEGIN;");
            return new SqliteTransaction(this);
        }

        /// <summary>What the closing checkpoint achieved: true = the .db holds every committed change and the -wal is empty, false =
        /// a reader held an older snapshot past the busy wait, so committed pages are still only in the -wal; null = not closed yet.</summary>
        internal bool? CheckpointedOnClose { get; private set; }

        /// <summary>Test seam: the busy wait the closing checkpoint spends on a reader (5 s in production).</summary>
        internal void SetBusyTimeout(int ms) => SqliteNative.sqlite3_busy_timeout(_db, ms);

        internal int Changes => SqliteNative.sqlite3_changes(_db);
        internal long LastInsertRowId => SqliteNative.sqlite3_last_insert_rowid(_db);

        internal string ErrMsg() => SqliteNative.Utf8(SqliteNative.sqlite3_errmsg(_db)) ?? "unknown sqlite error";

        static string Trim(string sql) => sql.Length <= 80 ? sql : sql.Substring(0, 77) + "...";

        /// <summary>Whether the <c>-shm</c> / <c>-wal</c> beside the file were absent when this reader opened, so any there at its
        /// close are the ones SQLite made for it. False for a reader that may leave side files.</summary>
        bool _ownShm, _ownWal;

        /// <summary>Removes the <c>-shm</c> and the empty <c>-wal</c> SQLite made for this reader, so the folder is as it was. A
        /// <c>-wal</c> that holds pages is left with its <c>-shm</c>: it is another connection's work. A file another connection
        /// has open is not deleted either: SQLite opens its files without delete sharing, so the delete fails and is passed over.</summary>
        void RemoveOwnSideFiles()
        {
            if (!_ownShm) return;
            string wal = _path + "-wal", shm = _path + "-shm";
            try
            {
                if (System.IO.File.Exists(wal) && new System.IO.FileInfo(wal).Length > 0) return;
                if (System.IO.File.Exists(shm)) System.IO.File.Delete(shm);
                if (_ownWal && System.IO.File.Exists(wal) && new System.IO.FileInfo(wal).Length == 0) System.IO.File.Delete(wal);
            }
            catch (Exception ex) { StoreLog.Debug($"the side files of {_path} are left in place: {ex.Message}"); }
        }

        public void Dispose()
        {
            if (_db == IntPtr.Zero) return;
            // Leave the .db self-contained: a store travels to mirror boxes as a file by the same sync
            // that carries the catalog, so no -wal may be left holding pages (S2 C0).
            // The checkpoint waits (the busy timeout) for a reader on an older snapshot, then gives up and SAYS so in its result row
            // (busy, wal frames, frames copied) — it does not throw. The hub reads the store through a read-only connection, which can
            // never checkpoint, so what this close leaves in the -wal stays until truedat's next run: say so when it is not empty.
            int others;
            lock (s_open)
            {
                others = s_open.TryGetValue(Key(_path), out var n) ? n - 1 : 0;
                if (others > 0) s_open[Key(_path)] = others; else s_open.Remove(Key(_path));
            }
            bool complete = false, reader = false;
            if (_readOnly)
            {
                // Nothing of ours to flush, and the checkpoint itself would be a write this connection cannot make.
                int rcRo = SqliteNative.sqlite3_close_v2(_db);
                if (rcRo != SqliteNative.SQLITE_OK) StoreLog.Warn($"close of {_path} returned rc {rcRo} (unfinalized statements?)");
                _db = IntPtr.Zero;
                if (rcRo == SqliteNative.SQLITE_OK) RemoveOwnSideFiles();
                return;
            }
            // Planner statistics: without them a join across large tables (an attached reference database included) is planned
            // on guesses. optimize analyzes only what the planner flagged; the limit bounds each table to a sample, so a close
            // stays quick on any size of store. Not fatal: a store without statistics still answers, only slower.
            try { Exec("PRAGMA analysis_limit=400; PRAGMA optimize;"); }
            catch (SqliteException ex) { StoreLog.Debug($"optimize on close skipped: {ex.Message}"); }
            try
            {
                using var st = Prepare("PRAGMA wal_checkpoint(TRUNCATE);");
                complete = !st.Step() || (st.GetInt64(0) == 0 && (st.GetInt64(1) <= 0 || st.GetInt64(2) >= st.GetInt64(1)));
                reader = !complete;
            }
            catch (SqliteException ex)
            {
                reader = ex.ResultCode == 5 || ex.ResultCode == 6;   // SQLITE_BUSY / SQLITE_LOCKED: another connection; anything else is not a reader
                if (!reader) StoreLog.Debug($"checkpoint on close failed: {ex.Message}");
            }
            CheckpointedOnClose = complete;
            if (reader && others == 0)
                StoreLog.Warn($"another program was reading the store as truedat closed it, so its latest changes are still in {_path}-wal. " +
                              "The store is complete as it stands; to copy it, copy that -wal with it (the next truedat run folds it in).");
            int rc = SqliteNative.sqlite3_close_v2(_db);
            if (rc != SqliteNative.SQLITE_OK) StoreLog.Warn($"close of {_path} returned rc {rc} (unfinalized statements?)");
            _db = IntPtr.Zero;
        }
    }

    /// <summary>A prepared statement. Bind indexes are 1-based (SQLite's), column indexes 0-based
    /// (SQLite's). Binds are TRANSIENT copies, so the caller's buffers are free the moment Bind returns.</summary>
    internal sealed class SqliteStmt : IDisposable
    {
        readonly SqliteDb _db;
        IntPtr _stmt;

        internal SqliteStmt(SqliteDb db, IntPtr stmt) { _db = db; _stmt = stmt; }

        internal SqliteStmt Bind(int index, long value) { Check(SqliteNative.sqlite3_bind_int64(_stmt, index, value)); return this; }
        internal SqliteStmt Bind(int index, double value) { Check(SqliteNative.sqlite3_bind_double(_stmt, index, value)); return this; }
        internal SqliteStmt Bind(int index, string? value)
        {
            if (value == null) return BindNull(index);
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            Check(SqliteNative.sqlite3_bind_text(_stmt, index, bytes, bytes.Length, SqliteNative.SQLITE_TRANSIENT));
            return this;
        }
        internal SqliteStmt Bind(int index, byte[]? value)
        {
            if (value == null) return BindNull(index);
            Check(SqliteNative.sqlite3_bind_blob(_stmt, index, value, value.Length, SqliteNative.SQLITE_TRANSIENT));
            return this;
        }
        internal SqliteStmt BindNull(int index) { Check(SqliteNative.sqlite3_bind_null(_stmt, index)); return this; }

        /// <summary>True when a row is available, false when the statement is done.</summary>
        internal bool Step()
        {
            int rc = SqliteNative.sqlite3_step(_stmt);
            if (rc == SqliteNative.SQLITE_ROW) return true;
            if (rc == SqliteNative.SQLITE_DONE) return false;
            throw new SqliteException(rc, _db.ErrMsg());
        }

        internal void Reset()
        {
            SqliteNative.sqlite3_reset(_stmt);
            SqliteNative.sqlite3_clear_bindings(_stmt);
        }

        internal bool IsNull(int col) => SqliteNative.sqlite3_column_type(_stmt, col) == SqliteNative.SQLITE_NULL;
        /// <summary>The storage class of this row's value in a column: one of SqliteNative's SQLITE_INTEGER .. SQLITE_NULL.</summary>
        internal int ColumnType(int col) => SqliteNative.sqlite3_column_type(_stmt, col);
        internal long GetInt64(int col) => SqliteNative.sqlite3_column_int64(_stmt, col);
        internal double GetDouble(int col) => SqliteNative.sqlite3_column_double(_stmt, col);
        /// <summary>null for SQL NULL. Read by SQLite's byte count in one copy (as MBXU's SqliteStatement does), not byte by byte to
        /// the first NUL: faster on every text column, and a value holding U+0000 comes back whole, as it was bound.</summary>
        internal string? GetString(int col)
        {
            if (IsNull(col)) return null;
            IntPtr p = SqliteNative.sqlite3_column_text(_stmt, col);
            int n = SqliteNative.sqlite3_column_bytes(_stmt, col);   // after column_text: the byte length of the text form
            if (p == IntPtr.Zero || n <= 0) return "";
            var buf = new byte[n];
            Marshal.Copy(p, buf, 0, n);
            return System.Text.Encoding.UTF8.GetString(buf);
        }
        internal byte[]? GetBlob(int col)
        {
            if (IsNull(col)) return null;
            int n = SqliteNative.sqlite3_column_bytes(_stmt, col);
            var buf = new byte[n];
            if (n > 0) Marshal.Copy(SqliteNative.sqlite3_column_blob(_stmt, col), buf, 0, n);
            return buf;
        }

        void Check(int rc) { if (rc != SqliteNative.SQLITE_OK) throw new SqliteException(rc, _db.ErrMsg()); }

        public void Dispose()
        {
            if (_stmt == IntPtr.Zero) return;
            SqliteNative.sqlite3_finalize(_stmt);
            _stmt = IntPtr.Zero;
        }
    }

    /// <summary>BEGIN IMMEDIATE … COMMIT on <see cref="Complete"/>, ROLLBACK on dispose without it.</summary>
    internal sealed class SqliteTransaction : IDisposable
    {
        readonly SqliteDb _db;
        bool _done;

        internal SqliteTransaction(SqliteDb db) { _db = db; }

        internal void Complete()
        {
            if (_done) return;
            _db.Exec("COMMIT;");
            _done = true;
        }

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            try { _db.Exec("ROLLBACK;"); }
            catch (SqliteException ex) { StoreLog.Warn($"rollback failed: {ex.Message}"); }
        }
    }
}
