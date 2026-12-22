using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat.Store
{
    /// <summary>Data access for the identity core (machine, roots, entities, facets, locations), the
    /// provenance tables (run, check_result, work_item, conflict) and feature rows. Every method is one
    /// statement, prepared once per connection and reused; transactions belong to the caller.
    /// Every statement is RESET as soon as its result has been read: a statement left on a row holds a
    /// WAL read mark, and that is exactly what made the first real import's checkpoint fail with
    /// "database table is locked".</summary>
    internal sealed class StoreDal : IDisposable
    {
        internal SqliteDb Db { get; }
        readonly Dictionary<string, SqliteStmt> _stmts = new Dictionary<string, SqliteStmt>(StringComparer.Ordinal);

        internal StoreDal(SqliteDb db) { Db = db; }

        /// <summary>A cached prepared statement, reset and ready to bind.</summary>
        internal SqliteStmt Stmt(string sql)
        {
            if (!_stmts.TryGetValue(sql, out var st)) { st = Db.Prepare(sql); _stmts[sql] = st; }
            else st.Reset();
            return st;
        }

        /// <summary>Resets every cached statement. Call before a checkpoint or VACUUM.</summary>
        internal void ResetAll() { foreach (var st in _stmts.Values) st.Reset(); }

        // ---- helpers: bind, run, read, RESET.
        static void BindAll(SqliteStmt st, object?[] binds)
        {
            for (int i = 0; i < binds.Length; i++)
            {
                var v = binds[i]; int p = i + 1;
                switch (v)
                {
                    case null: st.BindNull(p); break;
                    case long l: st.Bind(p, l); break;
                    case int n: st.Bind(p, (long)n); break;
                    case double d: st.Bind(p, d); break;
                    case string s: st.Bind(p, s); break;
                    case byte[] b: st.Bind(p, b); break;
                    default: throw new ArgumentException($"unsupported bind type {v.GetType().Name}");
                }
            }
        }

        /// <summary>Runs a statement that yields no rows (or whose rows are not wanted).</summary>
        void Exec(string sql, params object?[] binds)
        {
            var st = Stmt(sql);
            BindAll(st, binds);
            try { while (st.Step()) { } } finally { st.Reset(); }
        }

        /// <summary>First row read through <paramref name="onRow"/>, or <paramref name="none"/>.</summary>
        T Row<T>(string sql, Func<SqliteStmt, T> onRow, T none, params object?[] binds)
        {
            var st = Stmt(sql);
            BindAll(st, binds);
            try { return st.Step() ? onRow(st) : none; } finally { st.Reset(); }
        }

        /// <summary>Parameterised statement for callers outside the DAL (the edge table, the verdict projection) — same cache, same binding.</summary>
        internal void ExecBound(string sql, params object?[] binds) => Exec(sql, binds);
        /// <summary>Set once this open store's tag_fact_name has been brought in line with the build's names (TagFactStore.SyncNames).</summary>
        internal bool TagNamesSynced;
        /// <summary>First column of the first row as a long (0 when no row or NULL).</summary>
        internal long ScalarLong(string sql, params object?[] binds) => Row(sql, s => s.IsNull(0) ? 0L : s.GetInt64(0), 0L, binds);

        // ---------------------------------------------------------------- store_meta
        internal string? MetaGet(string key) => Row("SELECT value FROM store_meta WHERE key = ?;", s => s.GetString(0), null, key);

        internal void MetaSet(string key, string value)
            => Exec("INSERT INTO store_meta(key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value;", key, value);

        /// <summary>store-v3 T07: the consumer-visible publication generation, a <c>store_meta</c> row. 0 until the first
        /// mutation advances it. Every successful consumer-visible mutation — scan flush, maintenance verb, merge, restore,
        /// import — calls <see cref="AdvanceGeneration"/> inside its transaction; the exports carry the value in their headers
        /// (<c>CatalogOrigin</c>), which is how a hub tells a current triple from one left behind (M8).</summary>
        internal const string GenerationKey = "generation";
        internal long Generation()
            => long.TryParse(MetaGet(GenerationKey), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 0;
        internal long AdvanceGeneration()
        {
            var g = Generation() + 1;
            MetaSet(GenerationKey, g.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return g;
        }

        // ---------------------------------------------------------------- machine, roots
        internal void InsertMachine(string id, string hostname, string nowUtc)
            => Exec("INSERT INTO machine(id, hostname, created_utc) VALUES (?, ?, ?);", id, hostname, nowUtc);

        /// <summary>Records the library's own (primary) folders of <paramref name="fromMachine"/> under <paramref name="toMachine"/>
        /// — the store has a new home (<see cref="MachineIdentity.ForWrites"/>). A folder the new machine already registered at
        /// the same path keeps its row and the old row stays where it is (the schema allows one row per machine and path; the
        /// same path under two machines is the duplicate the open-time fold already handles). Mirror and endpoint folders are one
        /// machine's view and are not handed over. Returns the number of folders handed over.</summary>
        internal int HandLibraryRootsTo(string fromMachine, string toMachine)
        {
            if (string.Equals(fromMachine, toMachine, StringComparison.Ordinal)) return 0;
            // Every copy under a folder handed over now shows the new machine (present_copy's machine_id and hostname), so each is
            // a change for a reader: numbered here, in the caller's transaction, not left for a later write to the copy.
            var handed = new List<long>();
            using (var st = Db.Prepare("SELECT id FROM library_root WHERE role = 'primary' AND machine_id = ? " +
                       "AND NOT EXISTS (SELECT 1 FROM library_root other WHERE other.machine_id = ? AND other.path = library_root.path) ORDER BY id;"))
            {
                st.Bind(1, fromMachine); st.Bind(2, toMachine);
                while (st.Step()) handed.Add(st.GetInt64(0));
            }
            foreach (var rootId in handed)
            {
                Exec("UPDATE library_root SET machine_id = ? WHERE id = ?;", toMachine, rootId);
                CopyChange.ChangedUnderRoot(this, rootId);
            }
            return handed.Count;
        }

        internal string? FindMachineByHost(string hostname)
            => Row("SELECT id FROM machine WHERE hostname = ? COLLATE NOCASE ORDER BY created_utc LIMIT 1;", s => s.GetString(0), null, hostname);

        /// <summary>A primary root is a PATH of the library, not a machine's: the same path registered again from another machine (a
        /// copied store imported on the adopting host, codex 2026-10-23 F1) reuses the row, so a path is never two locations that
        /// publication dedupes and maintenance edits half of. A mirror root is one machine's view and stays per (machine, path).</summary>
        internal long EnsureRoot(string machineId, string path, string role, string nowUtc)
        {
            // The same path in another spelling is the same root, so the request is matched against this machine's roots in
            // canonical form and under EVERY role — the role policy below then reads a held row that is really there. Matched in
            // C#, not SQL: '=' is byte-exact and SQLite's lower() is ASCII-only (labs 2026-10-24 finding 1 — the earlier SQL form
            // also sat in a non-verbatim literal, where '\' is an escaped quote, so it normalised nothing). An exact-string lookup
            // over one role is what let `x:\MIRROR`, `X:/mirror` and `X:\mirror\` walk past a held MIRROR row and insert a second
            // row for one path, leaving the store with the same path as both a mirror and a primary.
            var want = CanonicalPath.Root(path);
            if (role == "primary")
            {
                // A primary root is a path of the LIBRARY, whichever machine registered it (codex 2026-10-23 F1): the same path in any
                // spelling — separators, trailing separator, case — is the same root, oldest row first. Asked BEFORE any promotion below:
                // promoting this machine's mirror beside another machine's primary made two primaries at one path, and the fold that
                // followed deleted one machine's copy rows with no backup (review 2026-10-25 R1).
                foreach (var r in LibraryRoots())
                    if (string.Equals(CanonicalPath.Root(r.Path), want, StringComparison.OrdinalIgnoreCase)) return r.Id;
            }
            // A primary request over a row THIS machine holds at the same path under another role, and no primary at that path anywhere:
            // the scan has proven the path is the library here, and a mirror is one machine's view of ANOTHER machine's library — so the
            // row becomes primary (review 2026-10-24 #4: the refusal from 8884c86 stopped every scan over such a store, and no verb could
            // change the role).
            if (role == "primary")
                foreach (var r in RootsForMachine(machineId))
                    if (!string.Equals(r.Role, "primary", StringComparison.OrdinalIgnoreCase) && string.Equals(CanonicalPath.Root(r.Path), want, StringComparison.OrdinalIgnoreCase))
                    {
                        Exec("UPDATE library_root SET role = 'primary' WHERE id = ?;", r.Id);
                        CopyChange.ChangedUnderRoot(this, r.Id);   // every copy under it now shows root_role primary in present_copy
                        StoreLog.Info($"root {r.Path} was registered on this machine as a {r.Role}; it is the library's own path here, so it is now primary");
                        return r.Id;
                    }
            long? existing = FindRootForRole(machineId, path, role);
            if (existing.HasValue) return existing.Value;
            Exec("INSERT INTO library_root(machine_id, path, role, created_utc) VALUES (?, ?, ?, ?);", machineId, path, role, nowUtc);
            StoreLog.Info($"root registered: {path} ({role})");
            return Db.LastInsertRowId;
        }

        // Registration and a whole-root move use the same path/role rule. A move checks the root's owner, which need not
        // be the current writer after a store is copied to another machine. This lookup never creates a root.
        long? FindRootForRole(string machineId, string path, string role)
        {
            var want = CanonicalPath.Root(path);
            foreach (var root in RootsForMachine(machineId))
            {
                if (!string.Equals(CanonicalPath.Root(root.Path), want, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(root.Role, role, StringComparison.OrdinalIgnoreCase))
                    throw StoreException.Refused($"Root {path} is already registered on this machine as a {root.Role} root; it cannot also be a {role} root. Register the {role} under a different path, or import that catalog as a {root.Role}.");
                return root.Id;
            }
            return null;
        }

        /// <summary>Every root this machine registered, whatever its role — the set <see cref="EnsureRoot"/> matches a request
        /// against, because a path already held under one role must not be registered again under another. Roots are a handful of
        /// rows and <see cref="EnsureRoot"/> runs once per root, never per track.</summary>
        internal List<(long Id, string Path, string Role)> RootsForMachine(string machineId)
        {
            var list = new List<(long, string, string)>();
            var st = Stmt("SELECT id, path, role FROM library_root WHERE machine_id = ? ORDER BY id;");
            BindAll(st, new object?[] { machineId });
            try { while (st.Step()) list.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "")); }
            finally { st.Reset(); }
            return list;
        }

        internal List<(long Id, string Path, string Role)> ListRoots()
        {
            var list = new List<(long, string, string)>();
            var st = Stmt("SELECT id, path, role FROM library_root ORDER BY id;");
            try { while (st.Step()) list.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "")); }
            finally { st.Reset(); }
            return list;
        }

        /// <summary>
        /// The library's roots. A library is one catalog and one store, and its entries live wherever the operator put the
        /// files — any number of folders on any number of drives; MusicBee and the hub serve them all. A root is only how the
        /// store records a path; it never decides what is published. So the library is every PRIMARY root, whichever machine
        /// registered it (mirror roots are another machine's view of the same audio). Picking ONE root here is what published 154
        /// of MTest's 3,439 tracks and then refused; picking "this machine's roots" is what cut a store copied to another box to
        /// the one root that box registered (2026-10-23). The same path under two machines collapses where the entries are read
        /// into a dictionary keyed by path.
        /// </summary>
        internal List<(long Id, string Path, string Role)> LibraryRoots()
        {
            var list = new List<(long, string, string)>();
            var st = Stmt("SELECT id, path, role FROM library_root WHERE role = 'primary' ORDER BY id;");
            try { while (st.Step()) list.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "")); }
            finally { st.Reset(); }
            return list;
        }

        /// <summary>
        /// The roots a write of <paramref name="role"/> may land under (codex rescan 2026-10-23 R1). A primary write — a scan, a
        /// catalog import, a store-backed verb's result — belongs to the library, so its roots are <see cref="LibraryRoots"/>: the
        /// same set publication reads. Routing it over EVERY root let the longest-prefix pick land on an older MIRROR root over the
        /// same path, so --strip-smfm cleared the mirror's scores and --prune-entry retired the mirror's location while the published
        /// primary kept both, exit 0. A mirror or endpoint write sees only that role's roots on the writing machine (a mirror root is
        /// one machine's view; <see cref="EnsureRoot"/> keeps them per machine).
        /// </summary>
        internal List<(long Id, string Path, string Role)> RootsForWrites(string machineId, string role)
        {
            if (role == "primary") return LibraryRoots();
            var list = new List<(long, string, string)>();
            var st = Stmt("SELECT id, path, role FROM library_root WHERE role = ? AND machine_id = ? ORDER BY id;");
            BindAll(st, new object?[] { role, machineId });
            try { while (st.Step()) list.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "")); }
            finally { st.Reset(); }
            return list;
        }

        /// <summary>Every present entry under any of <paramref name="rootIds"/> (the library: <see cref="LibraryRoots"/>).</summary>
        internal IEnumerable<(string DisplayPath, TrackEntry Entry)> ReadEntries(IEnumerable<long> rootIds)
        {
            foreach (var id in rootIds)
                foreach (var e in ReadEntries(id)) yield return e;
        }

        /// <summary><see cref="NonPrimaryCopyPaths(long)"/> over several roots.</summary>
        internal HashSet<string> NonPrimaryCopyPaths(IEnumerable<long> rootIds)
        {
            var set = new HashSet<string>(PathComparer.Instance);
            foreach (var id in rootIds) set.UnionWith(NonPrimaryCopyPaths(id));
            return set;
        }

        /// <summary>
        /// A primary root inside another primary root — or at the SAME path as an older one, registered from another machine before
        /// <see cref="EnsureRoot"/> reused rows across machines (codex 2026-10-23 F1) — is redundant: every path under it is already
        /// under the other, so it is folded into it: its locations move under the surviving root (root-relative paths recomputed with
        /// the same <see cref="CanonicalPath.Split"/> the insert uses) and the inner row is dropped. A fresh scan used to mint a
        /// sub-folder as a root at its first checkpoint and the real parent later (MTest, 2026-10-18), and a catalog import then
        /// wrote every entry under the old root a second time under the new one. A library may have any number of DISJOINT
        /// roots (folders on several drives); those are left alone and all published (<see cref="LibraryRoots"/>). A path recorded under BOTH roots
        /// (an explicit --library-root import over a store that already held the deeper root) keeps the location whose copy is
        /// newer; the other's run and check history move onto it, and its copy, verdict and location row go. Runs in the
        /// caller's transaction; returns the folds, empty when there were none.
        /// </summary>
        internal List<RootFold> FoldNestedRoots()
        {
            var primaries = new List<(long Id, string Machine, string Path)>();
            var st = Stmt("SELECT id, machine_id, path FROM library_root WHERE role = 'primary' ORDER BY id;");
            try { while (st.Step()) primaries.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "")); }
            finally { st.Reset(); }
            var folds = new List<RootFold>();
            var gone = new HashSet<long>();
            foreach (var inner in primaries)
            {
                // The OUTERMOST container, so A > B > C folds B and C straight into A (an outermost root is never itself inner).
                // Two rows at the same path: the older survives. A row already folded away this pass is no candidate.
                (long Id, string Machine, string Path)? outer = null;
                foreach (var p in primaries)
                    if (p.Id != inner.Id && !gone.Contains(p.Id) && Redundant(p.Path, p.Id, inner.Path, inner.Id)
                        && (outer == null || CanonicalPath.Contains(p.Path, outer.Value.Path)))
                        outer = p;
                if (outer == null) continue;
                gone.Add(inner.Id);
                folds.Add(FoldRootInto(inner.Id, inner.Path, outer.Value.Id, outer.Value.Path, "is inside"));
            }
            // The same path registered twice by ONE machine in two spellings — under two roles, or under one — is one root held as
            // two rows (EnsureRoot matched byte-exact and swept only primaries until 8884c86, so `x:\MIRROR` beside a held `X:\mirror`
            // mirror row inserted a primary beside it). The survivor is the PRIMARY row when the group holds one, else the oldest:
            // a primary root is the library's, and nothing that was published may stop being published because a repair picked the
            // mirror. No row changes role — this chooses which existing row stays, not a promotion (R1b/D3 is the operator's).
            foreach (var group in AliasGroups())
            {
                var survivor = group.FirstOrDefault(r => r.Role == "primary");
                if (survivor.Path == null) survivor = group[0];
                foreach (var r in group)
                    if (r.Id != survivor.Id && !gone.Contains(r.Id))
                    {
                        gone.Add(r.Id);
                        folds.Add(FoldRootInto(r.Id, r.Path, survivor.Id, survivor.Path, $"({r.Role}) is the same path as", survivor.Role));
                    }
            }
            return folds;
        }

        /// <summary>This machine's roots that spell one path more than once, grouped — every role, oldest row first within a group.
        /// Only groups of two or more are returned, and a mirror root on ANOTHER machine is never in one: that is that machine's view.</summary>
        internal List<List<(long Id, string Path, string Role)>> AliasGroups()
        {
            var rows = new List<(long Id, string Machine, string Path, string Role)>();
            var st = Stmt("SELECT id, machine_id, path, role FROM library_root ORDER BY id;");
            try { while (st.Step()) rows.Add((st.GetInt64(0), st.GetString(1) ?? "", st.GetString(2) ?? "", st.GetString(3) ?? "")); }
            finally { st.Reset(); }
            var groups = new Dictionary<string, List<(long, string, string)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                var key = r.Machine + "\n" + CanonicalPath.Root(r.Path);
                if (!groups.TryGetValue(key, out var g)) groups[key] = g = new List<(long, string, string)>();
                g.Add((r.Id, r.Path, r.Role));
            }
            return groups.Values.Where(g => g.Count > 1).ToList();
        }

        /// <summary>Fold root <paramref name="innerId"/> into <paramref name="outerId"/>: its locations move under the survivor (root-relative
        /// paths recomputed with the same <see cref="CanonicalPath.Split"/> the insert uses); a path recorded under BOTH keeps the location
        /// whose copy is newer, leaving every copy field unchanged. The dropped location's run and check history move onto the survivor,
        /// and its copy, verdict and location rows go. Then the inner root row is deleted.</summary>
        RootFold FoldRootInto(long innerId, string innerPath, long outerId, string outerPath, string reason, string? outerRole = null)
        {
            var fold = new RootFold { InnerId = innerId, Inner = innerPath, OuterId = outerId, Outer = outerPath, Reason = reason, OuterRole = outerRole };
            var locs = new List<(long Id, string Display)>();
            using (var ls = Db.Prepare("SELECT id, display_path FROM track_location WHERE root_id = ? ORDER BY id;"))
            {
                ls.Bind(1, innerId);
                while (ls.Step()) locs.Add((ls.GetInt64(0), ls.GetString(1)!));
            }
            foreach (var (locId, display) in locs)
            {
                CanonicalPath.Split(outerPath, display, out var rel, out var canon);
                var dup = FindLocation(outerId, canon, out _);
                long keep = locId;
                if (dup.HasValue)
                {
                    keep = NewerCopy(locId, dup.Value);
                    long drop = keep == locId ? dup.Value : locId;
                    FoldLocationInto(keep, drop);
                    fold.Merged++;
                }
                // Only now (the duplicate, if any, is gone) can the inner location take its place under the outer root.
                if (keep == locId)
                {
                    Exec("UPDATE track_location SET root_id = ?, rel_path = ?, canonical_path = ? WHERE id = ?;", outerId, rel, canon, locId);
                    CopyChange.Changed(this, locId);   // C1: its root moved, which present_copy shows
                    fold.Moved++;
                }
            }
            Exec("DELETE FROM library_root WHERE id = ?;", innerId);
            return fold;
        }

        /// <summary>Whether <paramref name="innerPath"/>'s root is redundant beside <paramref name="outerPath"/>'s: inside it, or the same
        /// path registered later (the lower id is the older row). Which machine registered either plays no part.</summary>
        static bool Redundant(string outerPath, long outerId, string innerPath, long innerId)
            => CanonicalPath.Contains(outerPath, innerPath)
               || (outerId < innerId && string.Equals(outerPath.Replace('/', '\\').TrimEnd('\\'), innerPath.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether any primary root is redundant beside another (nested, or the same path twice) — the read-only question
        /// asked before <see cref="FoldNestedRoots"/> takes a write transaction, so a healthy store's open stays a read.</summary>
        internal bool HasNestedRoots()
        {
            var primaries = new List<(long Id, string Path)>();
            var st = Stmt("SELECT id, path FROM library_root WHERE role = 'primary' ORDER BY id;");
            try { while (st.Step()) primaries.Add((st.GetInt64(0), st.GetString(1) ?? "")); }
            finally { st.Reset(); }
            foreach (var a in primaries)
                foreach (var b in primaries)
                    if (a.Id != b.Id && Redundant(a.Path, a.Id, b.Path, b.Id)) return true;
            return AliasGroups().Count > 0;
        }

        /// <summary>Of two locations for one path, the one whose copy was written last (ISO-8601 'o' sorts as text). A location
        /// with no copy row loses; a tie keeps <paramref name="b"/> (the containing root's).</summary>
        long NewerCopy(long a, long b)
        {
            string? ua = Row("SELECT updated_utc FROM track_copy WHERE location_id = ?;", s => s.GetString(0), null, a);
            string? ub = Row("SELECT updated_utc FROM track_copy WHERE location_id = ?;", s => s.GetString(0), null, b);
            if (ua == null) return b;
            if (ub == null) return a;
            return string.CompareOrdinal(ua, ub) > 0 ? a : b;
        }

        // ---------------------------------------------------------------- entities and facets
        internal string CreateEntity(string nowUtc)
        {
            var id = Uuid7.New();
            Exec("INSERT INTO file_entity(id, media_type, state, created_utc) VALUES (?, 'music', 'active', ?);", id, nowUtc);
            return id;
        }

        /// <summary>The entity a hash names. A hash an entity no longer has as its primary counts only as an alias, which is when the
        /// primary is of another kind (the same audio hashed another way). Beside a primary of the same kind it is what the file held
        /// before its audio was replaced, and a file that holds it now is another recording.</summary>
        internal string? FindEntityByFacet(string kind, string value)
            => Row("SELECT f.entity_id FROM identity_facet f WHERE f.kind = ? AND f.value = ? AND (f.is_primary = 1 OR NOT EXISTS " +
                   "(SELECT 1 FROM identity_facet p WHERE p.entity_id = f.entity_id AND p.is_primary = 1 AND p.kind = f.kind)) " +
                   "ORDER BY f.is_primary DESC, f.id LIMIT 1;", s => s.GetString(0), null, kind, value);

        /// <summary>Whether the entity describes a file that is there, other than the one at this path.</summary>
        internal bool HasOtherPresentCopy(string entityId, long rootId, string canonicalPath)
            => Row("SELECT 1 FROM track_location WHERE entity_id = ? AND state = 'present' AND NOT (root_id = ? AND canonical_path = ?) LIMIT 1;",
                   _ => true, false, entityId, rootId, canonicalPath);

        internal void UpsertFacet(string entityId, string kind, string value, bool isPrimary, double confidence, string source, string nowUtc)
            => Exec("INSERT INTO identity_facet(entity_id, kind, value, is_primary, confidence, source, first_seen_utc, last_seen_utc) VALUES (?, ?, ?, ?, ?, ?, ?, ?) " +
                    "ON CONFLICT(entity_id, kind, value) DO UPDATE SET is_primary = excluded.is_primary, last_seen_utc = excluded.last_seen_utc;",
                    entityId, kind, value, isPrimary ? 1L : 0L, confidence, source, nowUtc, nowUtc);

        /// <summary>Refreshes last_seen only — a re-sighting must not change which facet is primary.</summary>
        internal void TouchFacet(string entityId, string kind, string value, string nowUtc)
            => Exec("UPDATE identity_facet SET last_seen_utc = ? WHERE entity_id = ? AND kind = ? AND value = ?;", nowUtc, entityId, kind, value);

        /// <summary>Clears is_primary on every facet of the entity whose kind starts with the prefix.</summary>
        internal void DemoteFacets(string entityId, string kindPrefix)
            => Exec("UPDATE identity_facet SET is_primary = 0 WHERE entity_id = ? AND substr(kind, 1, ?) = ?;", entityId, (long)kindPrefix.Length, kindPrefix);

        internal int CountFacets(string entityId)
            => (int)Row("SELECT count(*) FROM identity_facet WHERE entity_id = ?;", s => s.GetInt64(0), 0L, entityId);

        internal bool HasFacet(string entityId, string kind, string value, out bool isPrimary)
        {
            var r = Row("SELECT is_primary FROM identity_facet WHERE entity_id = ? AND kind = ? AND value = ?;", s => (long?)s.GetInt64(0), null, entityId, kind, value);
            isPrimary = r.HasValue && r.Value != 0;
            return r.HasValue;
        }

        internal bool HasFacetOfKind(string entityId, string kind)
            => Row("SELECT 1 FROM identity_facet WHERE entity_id = ? AND kind = ? LIMIT 1;", _ => true, false, entityId, kind);

        /// <summary>The kind of the entity's primary content-hash facet, or null when it has none.</summary>
        internal string? PrimaryContentHashKind(string entityId)
            => Row("SELECT kind FROM identity_facet WHERE entity_id = ? AND is_primary = 1 AND substr(kind, 1, 13) = 'content_hash:' LIMIT 1;", s => s.GetString(0), null, entityId);

        // ---------------------------------------------------------------- locations
        internal long? FindLocation(long rootId, string canonicalPath, out string? entityId)
        {
            var r = Row("SELECT id, entity_id FROM track_location WHERE root_id = ? AND canonical_path = ?;",
                s => ((long?)s.GetInt64(0), s.GetString(1)), ((long?)null, (string?)null), rootId, canonicalPath);
            entityId = r.Item2;
            return r.Item1;
        }

        /// <summary>A location of the canonical path under ANY root — the mirror case: a declared mirror
        /// root maps the same relative path to the same entity.</summary>
        internal long? FindLocationAnyRoot(string canonicalPath, out string? entityId)
        {
            var r = Row("SELECT id, entity_id FROM track_location WHERE canonical_path = ? ORDER BY id LIMIT 1;",
                s => ((long?)s.GetInt64(0), s.GetString(1)), ((long?)null, (string?)null), canonicalPath);
            entityId = r.Item2;
            return r.Item1;
        }

        internal long UpsertLocation(string entityId, long rootId, string relPath, string canonicalPath, string displayPath, string? lastModifiedUtc, string nowUtc)
        {
            // An arrival with no mtime (a ledger row) never erases a known mtime or respells a display path
            // (review #1: a skipped.csv row naming a cataloged path nulled lastModified and broke the gate).
            Exec("INSERT INTO track_location(entity_id, root_id, rel_path, canonical_path, display_path, last_modified_utc, last_seen_utc, state) " +
                 "VALUES (?, ?, ?, ?, ?, ?, ?, 'present') " +
                 "ON CONFLICT(root_id, canonical_path) DO UPDATE SET entity_id = excluded.entity_id, rel_path = excluded.rel_path, " +
                 "display_path = CASE WHEN excluded.last_modified_utc IS NULL THEN display_path ELSE excluded.display_path END, " +
                 "last_modified_utc = coalesce(excluded.last_modified_utc, last_modified_utc), last_seen_utc = excluded.last_seen_utc, state = 'present';",
                 entityId, rootId, relPath, canonicalPath, displayPath, lastModifiedUtc, nowUtc);
            return FindLocation(rootId, canonicalPath, out _) ?? throw new StoreException($"location vanished after upsert: {displayPath}");
        }

        /// <summary>T06 (--fixup --remap whose old prefix IS the root): move the root row and every location's display path under it, in
        /// the caller's transaction. Locations keep their ids, entities, copies and history — a re-key, not a delete-and-add. Returns the
        /// number of locations whose display path changed.</summary>
        internal int MoveRoot(long rootId, string newRootPath)
        {
            newRootPath = CanonicalPath.Root(newRootPath);
            var owner = Row("SELECT machine_id FROM library_root WHERE id = ?;", s => s.GetString(0), null, rootId)
                ?? throw new StoreException($"Root {rootId} no longer exists.");
            FindRootForRole(owner, newRootPath, "primary");
            var oldRootPath = Row("SELECT path FROM library_root WHERE id = ?;", s => s.GetString(0), null, rootId);
            Exec("UPDATE library_root SET path = ? WHERE id = ?;", newRootPath, rootId);
            // C1: every copy under the root now shows the new root path (and display path), so each is a change; the same spelling is none.
            if (!string.Equals(oldRootPath, newRootPath, StringComparison.Ordinal)) CopyChange.ChangedUnderRoot(this, rootId);
            // rel_path already records the suffix. Raw display-prefix slicing loses separators on trailing-root spellings,
            // and SQLite lower() cannot match Unicode casing. Neither spelling should decide whether a location moves.
            // Only the rows whose display path actually changes count (review 2026-10-24 #7): a remap to the spelling the root already has is
            // a no-op, and must not report moves or advance the generation.
            // rel_path is normalized. A file whose name the disk spells another way keeps that spelling: the moved path must open it.
            var spelled = new List<(long Id, string Path)>();
            using (var st = Db.Prepare("SELECT id, rel_path, display_path FROM track_location WHERE root_id = ? AND substr(display_path, -length(rel_path)) IS NOT replace(rel_path, '/', '\\');"))
            {
                st.Bind(1, rootId);
                while (st.Step())
                {
                    string rel = st.GetString(1)!, display = st.GetString(2)!, tail = rel.Replace('/', '\\');
                    if (oldRootPath != null && CanonicalPath.Contains(oldRootPath, display))
                    {
                        var own = CanonicalPath.Under(oldRootPath, display);
                        if (string.Equals(own.Normalize(System.Text.NormalizationForm.FormC), tail, StringComparison.Ordinal)) tail = own;
                    }
                    spelled.Add((st.GetInt64(0), newRootPath + "\\" + tail));
                }
            }
            Exec("UPDATE track_location SET display_path = ? || '\\' || replace(rel_path, '/', '\\') WHERE root_id = ? AND substr(display_path, -length(rel_path)) IS replace(rel_path, '/', '\\') AND display_path IS NOT (? || '\\' || replace(rel_path, '/', '\\'));", newRootPath, rootId, newRootPath);
            int moved = Db.Changes;
            foreach (var (id, path) in spelled)
            {
                Exec("UPDATE track_location SET display_path = ? WHERE id = ? AND display_path IS NOT ?;", path, id, path);
                moved += Db.Changes;
            }
            return moved;
        }

        /// <summary>An explicit prefix remap, using the original-path winner recorded by the catalog verb. The caller owns one
        /// transaction for the roots, collisions, path edits, and generation. No content or copy values are rewritten.</summary>
        internal int RemapLocations(IReadOnlyDictionary<string, string> sources, IEnumerable<string> originalPaths,
            string oldPrefix, string newPrefix, string machineId, string nowUtc)
        {
            var roots = LibraryRoots();
            var locations = new Dictionary<string, long>(PathComparer.Instance);
            using (var st = Db.Prepare("SELECT l.display_path, l.id FROM track_location l JOIN library_root r ON r.id = l.root_id WHERE r.role = 'primary' AND l.state = 'present';"))
                while (st.Step()) locations[st.GetString(0)!] = st.GetInt64(1);
            // Review 2026-10-24 #6: a path the verb kept that the store does not hold as a present primary location is a refusal naming the
            // path, never a KeyNotFoundException. Both dictionaries use truedat's path comparer — the one every catalog key space uses.
            long Loc(string path) => locations.TryGetValue(path, out var id) ? id : throw new StoreException($"remap: {path} has no present primary location in the store");
            var winners = sources.Select(kv => (Path: kv.Key, Original: kv.Value, Id: Loc(kv.Value))).ToList();
            var kept = new HashSet<string>(sources.Values, PathComparer.Instance);
            int collisions = 0;
            foreach (var old in originalPaths.Where(p => !kept.Contains(p)))
            {
                string destination = Program.RemapKey(old, oldPrefix, newPrefix) ?? old;   // the rule the catalog verb used for its keys
                if (!sources.TryGetValue(destination, out var winnerPath)) throw new StoreException($"remap: {old} maps onto {destination}, for which the catalog verb kept no winner");
                long keep = Loc(winnerPath), drop = Loc(old);
                FoldLocationInto(keep, drop);
                collisions++;
            }

            string oldRoot = CanonicalPath.Root(oldPrefix), newRoot = CanonicalPath.Root(newPrefix);
            foreach (var root in roots.Where(r => string.Equals(CanonicalPath.Root(r.Path), oldRoot, StringComparison.OrdinalIgnoreCase)))
            {
                // An existing destination root already owns that path. Otherwise the whole-root move keeps its root ID too.
                if (!roots.Any(r => r.Id != root.Id && string.Equals(CanonicalPath.Root(r.Path), newRoot, StringComparison.OrdinalIgnoreCase)))
                    MoveRoot(root.Id, newRoot);
            }
            roots = LibraryRoots();
            // A moved root may now sit inside an existing primary. Route to the outermost root that FoldNestedRoots will
            // retain, so its retired destination collisions are handled before a cleanup can choose a different copy.
            long? RootFor(string path) => roots.Where(r => CanonicalPath.Contains(r.Path, path))
                .OrderBy(r => CanonicalPath.Root(r.Path).Length).ThenBy(r => r.Id).Select(r => (long?)r.Id).FirstOrDefault();
            var changed = winners.Where(w => !string.Equals(w.Path, w.Original, StringComparison.Ordinal)).ToList();
            foreach (var root in CanonicalPath.InferRoots(changed.Where(w => RootFor(w.Path) == null).Select(w => w.Path)))
                EnsureRoot(machineId, root, "primary", nowUtc);
            roots = LibraryRoots();

            // A prefix may move a path onto another source's old key. Free the changed keys first; these invalid file-path keys
            // exist only inside this transaction, so every failure restores the originals and no reader sees a partial move.
            foreach (var w in changed)
                Exec("UPDATE track_location SET canonical_path = ? WHERE id = ?;", ":remap:" + w.Id, w.Id);
            foreach (var w in changed)
            {
                long rootId = RootFor(w.Path) ?? throw new StoreException($"No library root for remapped path: {w.Path}");
                string path = roots.First(r => r.Id == rootId).Path;
                CanonicalPath.Split(path, w.Path, out var relative, out var canonical);
                // A retired destination is not in the catalog's collision list, but still owns its unique location key.
                var duplicate = FindLocation(rootId, canonical, out _);
                if (duplicate.HasValue && duplicate.Value != w.Id) { FoldLocationInto(w.Id, duplicate.Value); collisions++; }
                Exec("UPDATE track_location SET root_id = ?, rel_path = ?, canonical_path = ?, display_path = ? WHERE id = ?;",
                    rootId, relative, canonical, CanonicalPath.Root(path) + "\\" + CanonicalPath.Under(path, w.Path), w.Id);
                CopyChange.Changed(this, w.Id);   // C1: its path moved
            }
            var folds = FoldNestedRoots();
            if (collisions > 0 || folds.Any(f => f.Merged > 0)) VerdictStore.DeriveAll(this, nowUtc);
            foreach (var fold in folds) StoreLog.Info("root " + fold);
            StoreLog.Info($"prefix remap: {changed.Count} locations moved, {collisions} collisions; retained copies and history preserved");
            return changed.Count + collisions;
        }

        void FoldLocationInto(long keep, long drop)
        {
            Exec("UPDATE run SET location_id = ? WHERE location_id = ?;", keep, drop);
            Exec("UPDATE check_result SET location_id = ? WHERE location_id = ?;", keep, drop);
            Exec("DELETE FROM verdict WHERE location_id = ?;", drop);
            Exec("DELETE FROM track_copy WHERE location_id = ?;", drop);
            DurationStore.Forget(this, drop);
            TagFactStore.Forget(this, drop);
            TagItemStore.Forget(this, drop);
            TagFoundStore.Forget(this, drop);
            SmfmStore.Forget(this, drop);
            Exec("DELETE FROM track_location WHERE id = ?;", drop);
            CopyChange.Changed(this, keep);   // C1: the survivor now stands for both; the dropped row is gone (not a deletion feed)
        }

        /// <summary>T18 / T06 D1: retire a location (the file moved away or the entry was removed) — its media, description, copy row
        /// and history stay; the export and the hub read present locations only. Returns true when it was present.</summary>
        internal bool RetireLocation(long locationId, string nowUtc)
        {
            bool present = Row("SELECT state FROM track_location WHERE id = ?;", s => s.GetString(0), null, locationId) == "present";
            if (present)
            {
                Exec("UPDATE track_location SET state = 'retired', last_seen_utc = ? WHERE id = ?;", nowUtc, locationId);
                CopyChange.Changed(this, locationId);   // S7-2: leaving the disk is a change; the copy row stays, with state in track_location
            }
            return present;
        }

        /// <summary>Whether a location's file name is the same name as this path's in another Unicode spelling (composed or
        /// decomposed), ignoring case.</summary>
        internal bool LocationIsSpelledOtherwise(long locationId, string path)
        {
            var held = Row("SELECT display_path FROM track_location WHERE id = ?;", s => s.GetString(0), null, locationId);
            if (held == null) return false;
            bool Same(string a, string b) => string.Equals(a.Replace('/', '\\'), b.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
            return !Same(held, path) && Same(held.Normalize(System.Text.NormalizationForm.FormC), path.Normalize(System.Text.NormalizationForm.FormC));
        }

        internal string? LocationLastModified(long locationId)
            => Row("SELECT last_modified_utc FROM track_location WHERE id = ?;", s => s.GetString(0), null, locationId);

        /// <summary>T07: the columns of a location an export or a store reader can see (entity, display path, mtime, state) — read
        /// before and after an upsert to tell a visible change from a last-seen stamp. Four separate values, compared column by
        /// column (TDA 082: a joined string could collide on a path containing the separator).</summary>
        internal (string Entity, string Display, string? Modified, string State)? LocationVisible(long locationId)
            => Row("SELECT entity_id, display_path, last_modified_utc, state FROM track_location WHERE id = ?;",
                   s => ((string Entity, string Display, string? Modified, string State)?)(s.GetString(0)!, s.GetString(1)!, s.IsNull(2) ? null : s.GetString(2), s.GetString(3)!),   // NOT NULL columns but the mtime
                   null, locationId);

        /// <summary>Display paths under a root whose location is NOT its media's primary (lowest-id) copy: the copies
        /// that export their media's single description rather than the values they were imported with.</summary>
        internal HashSet<string> NonPrimaryCopyPaths(long rootId)
        {
            var set = new HashSet<string>(PathComparer.Instance);
            using var st = Db.Prepare(
                "SELECT l.display_path FROM track_copy p JOIN track_location l ON l.id = p.location_id " +
                "WHERE l.root_id = ? AND l.id <> (SELECT min(l2.id) FROM track_copy p2 JOIN track_location l2 ON l2.id = p2.location_id WHERE l2.entity_id = l.entity_id);");
            st.Bind(1, rootId);
            while (st.Step()) set.Add(st.GetString(0)!);
            return set;
        }

        /// <summary>The content key of the media a location belongs to (v2: on track_content, reached through the location's entity).</summary>
        internal string? FeatureContentKey(long locationId)
            => Row("SELECT c.content_key FROM track_location l JOIN track_content c ON c.entity_id = l.entity_id WHERE l.id = ?;", s => s.GetString(0), null, locationId);

        /// <summary>Audio props of an existing copy of the entity at some OTHER location, for the
        /// sha-collision check (v2: file facts live on track_copy).</summary>
        internal (long DurationMs, string Codec, string Display)? FeatureProps(string entityId, long exceptRootId, string exceptCanonical)
            => Row("SELECT p.fingerprint_v1_durationMs, p.fingerprint_v1_codec, l.display_path FROM track_copy p JOIN track_location l ON l.id = p.location_id " +
                   "WHERE l.entity_id = ? AND NOT (l.root_id = ? AND l.canonical_path = ?) AND p.fingerprint_v1_durationMs IS NOT NULL LIMIT 1;",
                   s => ((long, string, string)?)(s.GetInt64(0), s.GetString(1) ?? "", s.GetString(2) ?? ""), null, entityId, exceptRootId, exceptCanonical);

        // ---------------------------------------------------------------- features (v2: description per media + facts per copy)
        /// <summary>Writes one entry as the media's description (track_content, keyed by entity) plus the copy's own
        /// facts (track_copy, keyed by location). contentKeyKind is the facet kind of contentKey (FacetKinds.*),
        /// or "entity" when the entry has no hash and contentKey is 'entity:&lt;uuid&gt;'.</summary>
        internal void UpsertFeature(long locationId, string entityId, string contentKey, string contentKeyKind, long? runId, TrackEntry entry, string nowUtc)
        {
            var row = TrackEntryMapper.ToRow(entry);
            UpsertContent(entityId, contentKey, contentKeyKind, runId, row, nowUtc);
            UpsertCopy(locationId, runId, row, nowUtc);
        }

        internal void UpsertContent(string entityId, string contentKey, string contentKeyKind, long? runId, object?[] row, string nowUtc)
        {
            // Every description is written here, so no row leaves with a flatness that differs from its Bark value, and an open
            // has nothing to convert once OpenStore.FlatnessConvertedKey is set.
            row = TrackEntryMapper.WithFlatnessFromBark(row);
            var sc = Stmt(TrackEntryMapper.UpsertContentSql);
            sc.Bind(1, entityId).Bind(2, contentKey).Bind(3, contentKeyKind);
            if (runId.HasValue) sc.Bind(4, runId.Value); else sc.BindNull(4);
            sc.Bind(5, nowUtc);
            TrackEntryMapper.BindContent(sc, TrackEntryMapper.UpsertContentFirstParam, row);
            try { while (sc.Step()) { } } finally { sc.Reset(); }
        }

        internal void UpsertCopy(long locationId, long? runId, object?[] row, string nowUtc)
        {
            var sp = Stmt(TrackEntryMapper.UpsertCopySql);
            sp.Bind(1, locationId);
            if (runId.HasValue) sp.Bind(2, runId.Value); else sp.BindNull(2);
            sp.Bind(3, nowUtc);
            TrackEntryMapper.BindCopy(sp, TrackEntryMapper.UpsertCopyFirstParam, row);
            try { while (sp.Step()) { } } finally { sp.Reset(); }
        }

        internal sealed class ContentRow
        {
            public object?[] Values = Array.Empty<object?>();
            public string ContentKey = "";
            public string ContentKeyKind = "";
            public long? RunId; public string? ProducerKey; public string? ProducerVersion;
        }

        /// <summary>The stored description of a media with its content key and the producer that wrote it, or null when none (S2 C2).</summary>
        internal ContentRow? ReadContent(string entityId)
            => Row(ReadContentSql,
                   s => (ContentRow?)new ContentRow { RunId = s.IsNull(0) ? (long?)null : s.GetInt64(0), ProducerKey = s.GetString(1), ProducerVersion = s.GetString(2), ContentKey = s.GetString(3) ?? "", ContentKeyKind = s.GetString(4) ?? "", Values = TrackEntryMapper.ReadContentValues(s, 5) },
                   null, entityId);

        /// <summary>The stored copy facts of a location (copy-column order), or null when none (S2 C2).</summary>
        internal object?[]? ReadCopyValues(long locationId)
            => Row(ReadCopySql, s => (object?[]?)TrackEntryMapper.ReadCopyValues(s, 0), null, locationId);

        // Built once: both run once per file, and their column lists are fixed for the build (TrackEntryMapper's column table).
        static readonly string ReadContentSql = "SELECT c.run_id, r.producer_key, r.producer_version, c.content_key, c.content_key_kind, " + TrackEntryMapper.ContentColumnList("c") +
            " FROM track_content c LEFT JOIN run r ON r.id = c.run_id WHERE c.entity_id = ?;";
        static readonly string ReadCopySql = "SELECT " + TrackEntryMapper.CopyColumnList("p") + " FROM track_copy p WHERE p.location_id = ?;";

        /// <summary>A content value that differs beyond noise under the same producer: recorded, never written over (S2 C2).</summary>
        /// <summary>Idempotent: the same open drift (entity, field, both values) is recorded once, however many times the same
        /// catalog is re-imported — the 32 known drifts on the real store must not grow by 128 rows per pass.</summary>
        /// <para><paramref name="state"/> is <c>open</c> for an import's kept-stored drift and <c>resolved</c> for a fresh
        /// re-measurement that replaced the description (T01): the old/new pair is history there, not a question.</para>
        internal bool InsertDriftConflict(string entityId, string field, string? valueA, string? valueB, long? runA, long? runB, string detail, string nowUtc, string state = "open")
        {
            Exec("INSERT INTO conflict(entity_a, kind, field, value_a, value_b, run_a, run_b, detail, state, created_utc) " +
                 "SELECT ?, 'value-drift', ?, ?, ?, ?, ?, ?, ?, ? " +
                 "WHERE NOT EXISTS (SELECT 1 FROM conflict WHERE entity_a = ? AND kind = 'value-drift' AND state = ? AND field = ? AND value_a IS ? AND value_b IS ?);",
                 entityId, field, valueA, valueB, runA, runB, detail, state, nowUtc, entityId, state, field, valueA, valueB);
            return Db.Changes > 0;
        }

        /// <summary>Closes the OPEN value-drift rows for one field of a media once a fresh measurement has replaced the description
        /// (T01, review finding 5): the question "which value is right?" is answered by the remeasure, so the open row would be
        /// stale. Returns how many were closed.</summary>
        internal int CloseOpenDrift(string entityId, string field)
        {
            Exec("UPDATE conflict SET state = 'resolved' WHERE entity_a = ? AND kind = 'value-drift' AND state = 'open' AND field = ?;", entityId, field);
            return Db.Changes;
        }

        /// <summary>T19: every entry of one media (each of its copies), with the location id and display path — the verdict projection's
        /// input, rebuilt through the mapper from the rows AS STORED. Its own statement (callers write while iterating).</summary>
        internal List<(long LocationId, string DisplayPath, TrackEntry Entry)> ReadEntriesForEntity(string entityId)
            => ReadLocationEntries(" WHERE l.entity_id = ?", entityId);

        /// <summary>T19: one copy's entry, rebuilt the same way (none when the copy has no stored description).</summary>
        internal List<(long LocationId, string DisplayPath, TrackEntry Entry)> ReadEntriesForLocation(long locationId)
            => ReadLocationEntries(" WHERE l.id = ?", locationId);

        /// <summary>T19: every entry in the store with its location id (the re-derive pass).</summary>
        internal List<(long LocationId, string DisplayPath, TrackEntry Entry)> ReadAllLocationEntries() => ReadLocationEntries("", null);

        List<(long, string, TrackEntry)> ReadLocationEntries(string where, object? bind)
        {
            var list = new List<(long, string, TrackEntry)>();
            // Cached: the per-entity form runs once per stored file; the whole-store form runs once, so either way one prepare.
            var st = Stmt(
                "SELECT l.id, l.display_path, l.last_modified_utc, " + TrackEntryMapper.SelectList +
                " FROM track_copy p JOIN track_location l ON l.id = p.location_id JOIN track_content c ON c.entity_id = l.entity_id" + where + " ORDER BY l.id;");
            if (bind is long id) st.Bind(1, id); else if (bind is string text) st.Bind(1, text);
            try
            {
            while (st.Step())
            {
                var lm = st.GetString(2);
                var lastModified = lm == null ? default
                    : DateTime.ParseExact(lm, "o", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
                var display = st.GetString(1)!;
                list.Add((st.GetInt64(0), display, WithPath(TrackEntryMapper.FromRow(st, 3, lastModified), display)));
            }
            }
            finally { st.Reset(); }
            return list;
        }

        /// <summary>Location ids of one media (including copies with no stored description).</summary>
        internal List<long> LocationIdsOf(string entityId)
        {
            var list = new List<long>();
            using var st = Db.Prepare("SELECT id FROM track_location WHERE entity_id = ? ORDER BY id;");
            st.Bind(1, entityId);
            while (st.Step()) list.Add(st.GetInt64(0));
            return list;
        }

        /// <summary>Every entry under a root, with the display path the catalog keys it by: the copy's facts joined
        /// to its media's description. Its own statement (not the cache) because callers iterate it while
        /// running other statements.</summary>
        internal IEnumerable<(string DisplayPath, TrackEntry Entry)> ReadEntries(long rootId)
        {
            using var st = Db.Prepare(EntrySelect + "l.root_id = ? AND l.state = 'present' ORDER BY l.id;");
            st.Bind(1, rootId);
            while (st.Step()) yield return EntryRow(st);
        }

        static readonly string EntrySelect = "SELECT l.display_path, l.last_modified_utc, " + TrackEntryMapper.SelectList +
            " FROM track_copy p JOIN track_location l ON l.id = p.location_id JOIN track_content c ON c.entity_id = l.entity_id WHERE ";

        static (string DisplayPath, TrackEntry Entry) EntryRow(SqliteStmt st)
        {
            var display = st.GetString(0)!;
            var lm = st.GetString(1);
            var lastModified = lm == null ? default
                : DateTime.ParseExact(lm, "o", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
            return (display, WithPath(TrackEntryMapper.FromRow(st, 2, lastModified), display));
        }

        /// <summary>The entry of one path, by the index on (root, path). Null when the store has none there.</summary>
        internal (string DisplayPath, TrackEntry Entry)? ReadEntryAt(long rootId, string canonicalPath)
        {
            using var st = Db.Prepare(EntrySelect + "l.root_id = ? AND l.canonical_path = ? AND l.state = 'present';");
            st.Bind(1, rootId); st.Bind(2, canonicalPath);
            return st.Step() ? EntryRow(st) : ((string, TrackEntry)?)null;
        }

        /// <summary>The paths the store has retired at or after a time (a retirement stamps last_seen_utc).</summary>
        internal List<string> PathsRetiredSince(string utc)
        {
            var list = new List<string>();
            using var st = Db.Prepare("SELECT display_path FROM track_location WHERE state = 'retired' AND last_seen_utc >= ?;");
            st.Bind(1, utc);
            while (st.Step()) if (st.GetString(0) is string p) list.Add(p);
            return list;
        }

        /// <summary>The library's entries whose audio has this hash, by the index on it.</summary>
        internal List<(string DisplayPath, TrackEntry Entry)> ReadEntriesByAudio(string sha)
        {
            var list = new List<(string, TrackEntry)>();
            using var st = Db.Prepare(EntrySelect + "c.content_key = ? AND c.content_key_kind <> 'entity' AND l.state = 'present' " +
                "AND l.root_id IN (SELECT id FROM library_root WHERE role = 'primary') ORDER BY l.id;");
            st.Bind(1, sha.ToLowerInvariant());
            while (st.Step()) list.Add(EntryRow(st));
            return list;
        }

        /// <summary>A store-read entry carries its path the way a catalog-parsed one does: the catalog parser sets FilePath from the
        /// entry's key, the store never did, so a scan the store fed listed the tracks it did not visit with a blank path and
        /// anything keyed on it misread them. The writer never emits FilePath — no catalog byte moves.</summary>
        static TrackEntry WithPath(TrackEntry e, string display)
        {
            if (e.Features != null) e.Features.FilePath = display;
            return e;
        }

        // ---------------------------------------------------------------- runs, checks, work items
        internal long InsertRun(string producerKey, string producerVersion, string? entityId, string? contentHash, string? contentHashKind, long? locationId,
            string startedUtc, long? durationMs, string? host, string? toolVersion, string outcome, string? failedComponents, string? reason, string? errorText, string? source)
        {
            Exec("INSERT INTO run(producer_key, producer_version, entity_id, content_hash, content_hash_kind, location_id, started_utc, duration_ms, host, tool_version, outcome, failed_components, reason, error_text, source) " +
                 "VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);",
                 producerKey, producerVersion, entityId, contentHash, contentHashKind, locationId, startedUtc, durationMs, host, toolVersion, outcome, failedComponents, reason, errorText, source);
            return Db.LastInsertRowId;
        }

        internal void UpdateRunOutcome(long runId, string outcome, long? durationMs, string? errorText)
            => Exec("UPDATE run SET outcome = ?, duration_ms = ?, error_text = ?, reason = NULL WHERE id = ?;", outcome, durationMs, errorText, runId);

        internal bool RunExists(string producerKey, string? entityId, string outcome, string? source, string startedUtc)
            => Row("SELECT 1 FROM run WHERE producer_key = ? AND entity_id IS ? AND outcome = ? AND source IS ? AND started_utc = ? LIMIT 1;", _ => true, false,
                   producerKey, entityId, outcome, source, startedUtc);

        /// <summary>Dedupe by content, not by file mtime: the errors CSV is rewritten on every scan (review #5).</summary>
        internal bool RunExistsContent(string producerKey, string? entityId, string outcome, string? source, string? errorText, string? failedComponents)
            => Row("SELECT 1 FROM run WHERE producer_key = ? AND entity_id IS ? AND outcome = ? AND source IS ? AND error_text IS ? AND failed_components IS ? LIMIT 1;", _ => true, false,
                   producerKey, entityId, outcome, source, errorText, failedComponents);

        /// <summary>Dedupe a file-shaped run (a verify receipt) on its path and content hash, carried in tool_version.</summary>
        internal bool RunExistsBySourceVersion(string producerKey, string? source, string? toolVersion)
            => Row("SELECT 1 FROM run WHERE producer_key = ? AND source IS ? AND tool_version IS ? LIMIT 1;", _ => true, false, producerKey, source, toolVersion);

        internal void InsertCheck(long? locationId, string? contentHash, string kind, string result, string? detail, string checkedUtc, string? source)
            => Exec("INSERT INTO check_result(location_id, content_hash, kind, result, detail, checked_utc, source) VALUES (?, ?, ?, ?, ?, ?, ?);",
                    locationId, contentHash, kind, result, detail, checkedUtc, source);

        internal bool CheckExists(long? locationId, string result, string? source)
            => Row("SELECT 1 FROM check_result WHERE location_id IS ? AND result = ? AND source IS ? LIMIT 1;", _ => true, false, locationId, result, source);

        internal void UpsertWorkItem(string entityId, string producerKey, string targetVersion, string state, int attempts, string? reviewState, string? reviewNote)
            => Exec("INSERT INTO work_item(entity_id, producer_key, target_version, state, attempts, review_state, review_note) VALUES (?, ?, ?, ?, ?, ?, ?) " +
                    "ON CONFLICT(entity_id, producer_key) DO UPDATE SET target_version = excluded.target_version, state = excluded.state, " +
                    "attempts = max(attempts, excluded.attempts), review_state = excluded.review_state, review_note = excluded.review_note;",
                    entityId, producerKey, targetVersion, state, (long)attempts, reviewState, reviewNote);

        /// <summary>A description replaced by a newer (or unorderable) producer: the trace of the pair, already resolved (review #5).</summary>
        internal void InsertReplacedConflict(string entityId, string oldProducer, string newProducer, long? runA, long? runB, string detail, string nowUtc)
            => Exec("INSERT INTO conflict(entity_a, kind, value_a, value_b, run_a, run_b, detail, state, created_utc) VALUES (?, 'content-replaced', ?, ?, ?, ?, ?, 'resolved', ?);",
                    entityId, oldProducer, newProducer, runA, runB, detail, nowUtc);

        /// <summary>Open conflicts per kind (review #6: the surface review focus 2 names).</summary>
        internal Dictionary<string, long> OpenConflictsByKind()
        {
            var d = new Dictionary<string, long>(StringComparer.Ordinal);
            using var st = Db.Prepare("SELECT kind, count(*) FROM conflict WHERE state = 'open' GROUP BY kind ORDER BY kind;");
            while (st.Step()) d[st.GetString(0) ?? ""] = st.GetInt64(1);
            return d;
        }

        // ---------------------------------------------------------------- artifacts (S2 C-A)
        /// <summary>Records a content-addressed artifact file; the same (content, kind, format) is recorded once.</summary>
        internal bool InsertArtifact(string contentHash, string contentHashKind, long? runId, string kind, string formatVersion, string relPath, long bytes, string sha256, string nowUtc)
        {
            Exec("INSERT OR IGNORE INTO artifact(content_hash, content_hash_kind, run_id, kind, format_version, path, bytes, sha256, created_utc) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);",
                 contentHash, contentHashKind, runId, kind, formatVersion, relPath, bytes, sha256, nowUtc);
            return Db.Changes > 0;
        }

        // ---------------------------------------------------------------- conflicts, counts
        internal void InsertConflict(string entityA, string? entityB, string kind, string detail, string nowUtc)
            => Exec("INSERT INTO conflict(entity_a, entity_b, kind, detail, state, created_utc) VALUES (?, ?, ?, ?, 'open', ?);", entityA, entityB, kind, detail, nowUtc);

        /// <summary>Row count of a schema table. Internal callers only — the name is interpolated.</summary>
        internal long Count(string table) => Row($"SELECT count(*) FROM \"{table}\";", s => s.GetInt64(0), 0L);

        // ---------------------------------------------------------------- segments and values (S2 C4, the edges producer)
        internal void EnsureProducer(string key, string version, string kind, bool needsAudio)
            => Exec("INSERT INTO producer(key, version, kind, needs_audio) VALUES (?, ?, ?, ?) ON CONFLICT(key) DO UPDATE SET version = excluded.version;", key, version, kind, needsAudio ? 1L : 0L);
        internal string? ProducerVersion(string key) => Row("SELECT version FROM producer WHERE key = ?;", s => s.GetString(0), null, key);
        /// <summary>The producer version of the newest run row for a producer — for essentia, the extractor build that made the descriptions.</summary>
        internal string? LatestRunVersion(string producerKey) => Row("SELECT producer_version FROM run WHERE producer_key = ? ORDER BY id DESC LIMIT 1;", s => s.GetString(0), null, producerKey);

        internal long UpsertSegment(string contentHash, string contentHashKind, string setKey, string kind, int ordinal, int startMs, int endMs)
        {
            Exec("INSERT INTO segment(content_hash, content_hash_kind, set_key, kind, ordinal, start_ms, end_ms) VALUES (?, ?, ?, ?, ?, ?, ?) " +
                 "ON CONFLICT(content_hash, set_key, kind, ordinal) DO UPDATE SET start_ms = excluded.start_ms, end_ms = excluded.end_ms;",
                 contentHash, contentHashKind, setKey, kind, (long)ordinal, (long)startMs, (long)endMs);
            return Row("SELECT id FROM segment WHERE content_hash = ? AND set_key = ? AND kind = ? AND ordinal = ?;", s => s.GetInt64(0), 0L, contentHash, setKey, kind, (long)ordinal);
        }

        internal IEnumerable<(long Id, string Kind, int Ordinal, int StartMs, int EndMs)> ReadSegments(string contentHash, string setKey)
        {
            using var st = Db.Prepare("SELECT id, kind, ordinal, start_ms, end_ms FROM segment WHERE content_hash = ? AND set_key = ? ORDER BY kind, ordinal;");
            st.Bind(1, contentHash); st.Bind(2, setKey);
            while (st.Step()) yield return (st.GetInt64(0), st.GetString(1)!, (int)st.GetInt64(2), (int)st.GetInt64(3), (int)st.GetInt64(4));
        }

        internal void UpsertValue(string contentHash, string contentHashKind, long segmentId, string field, string producerKey, string producerVersion, long? runId,
            double? num, string? txt, byte[]? vec, long? dims, string? unit, string? dtype = null)
            => Exec("INSERT INTO value(content_hash, content_hash_kind, segment_id, field, producer_key, producer_version, run_id, num, txt, vec, dims, unit, dtype) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?) " +
                    "ON CONFLICT(content_hash, segment_id, field, producer_key, producer_version) DO UPDATE SET run_id = excluded.run_id, num = excluded.num, txt = excluded.txt, vec = excluded.vec, dims = excluded.dims, unit = excluded.unit, dtype = excluded.dtype;",
                    contentHash, contentHashKind, segmentId, field, producerKey, producerVersion, runId, num, txt, vec, dims, unit, dtype);

        internal sealed class StoredValue { public double? Num; public string? Txt; public byte[]? Vec; public long? Dims; public string? Unit; }

        internal Dictionary<string, StoredValue> ReadValues(string contentHash, long segmentId, string producerKey, string producerVersion)
        {
            var d = new Dictionary<string, StoredValue>(StringComparer.Ordinal);
            var st = Stmt("SELECT field, num, txt, vec, dims, unit FROM value WHERE content_hash = ? AND segment_id = ? AND producer_key = ? AND producer_version = ?;");   // cached: once per track at publication
            st.Bind(1, contentHash); st.Bind(2, segmentId); st.Bind(3, producerKey); st.Bind(4, producerVersion);
            try
            {
                while (st.Step())
                    d[st.GetString(0)!] = new StoredValue { Num = st.IsNull(1) ? (double?)null : st.GetDouble(1), Txt = st.GetString(2), Vec = st.GetBlob(3), Dims = st.IsNull(4) ? (long?)null : st.GetInt64(4), Unit = st.GetString(5) };
            }
            finally { st.Reset(); }
            return d;
        }

        /// <summary>The refresh gate's list (operator 2026-10-12: the edge backfill is the scan, not a second pipeline): sha-keyed content
        /// with a description and no edge row at <paramref name="version"/>. A failed fold at that version is a recorded failure and is
        /// left out unless <paramref name="includeFailed"/> (--retry-errors), the scan's errors-ledger rule: nothing is retried
        /// implicitly, so a file whose fold fails is not re-analysed on every --refresh. Entity-keyed content has no sha for a
        /// catalog entry to match, so it is never listed.</summary>
        /// <summary>The query behind <see cref="ContentKeysLackingEdges"/>; a field so the self-test can EXPLAIN exactly this SQL.</summary>
        internal const string LackingEdgesSql = "SELECT c.content_key FROM track_content c WHERE c.content_key_kind <> 'entity' " +
            "AND NOT EXISTS (SELECT 1 FROM value v WHERE v.content_hash = c.content_key AND v.producer_key = ?1 AND v.producer_version = ?2 AND v.segment_id = 0 AND v.field = 'edges.status') " +
            "AND (?3 = 1 OR NOT EXISTS (SELECT 1 FROM run r WHERE r.entity_id = c.entity_id AND r.producer_key = ?1 AND r.producer_version = ?2 AND +r.outcome = 'failed' AND coalesce(r.failed_components, '') <> 'spill-lost'));";   // a lost spill never parks a track (TDA N1)
        // `+r.outcome`: the unary plus keeps the planner off ix_run_outcome, so the failed-run test goes through ix_run_entity — the
        // track's few runs — instead of every failed run in the store for every candidate track (TDA 040; pinned by EdgeSelfTest).

        internal HashSet<string> ContentKeysLackingEdges(string producerKey, string version, bool includeFailed)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var st = Db.Prepare(LackingEdgesSql);
            st.Bind(1, producerKey); st.Bind(2, version); st.Bind(3, includeFailed ? 1L : 0L);
            while (st.Step()) { var k = st.GetString(0); if (!string.IsNullOrEmpty(k)) set.Add(k!); }
            return set;
        }

        /// <summary>The tracks whose edges an older extractor made, when the one this run uses makes them from different frames: from
        /// build 10 on the loudness counts low bass in full, and an edge's loudness is folded from it. They are asked for again by
        /// --refresh, as a track with no edges is. An older extractor asks for none. A track whose fold failed since is left out
        /// unless <paramref name="includeFailed"/>, the rule of <see cref="ContentKeysLackingEdges"/>; so is one too short for edges.</summary>
        internal HashSet<string> ContentKeysWithOlderEdges(string producerKey, string version, string? installedBuild, bool includeFailed)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Program.ExtractorBuildNumber(installedBuild) < FullBassFrom) return set;
            using var st = Db.Prepare(OlderEdgesSql);
            st.Bind(1, producerKey); st.Bind(2, version); st.Bind(3, includeFailed ? 1L : 0L);
            while (st.Step()) if (Program.ExtractorBuildNumber(st.GetString(1)) < FullBassFrom) set.Add(st.GetString(0)!);
            return set;
        }

        /// <summary>The extractor build whose loudness counts low bass in full.</summary>
        const int FullBassFrom = 10;
        const string OlderEdgesSql =
                "SELECT c.content_key, x.txt FROM track_content c " +
                "JOIN value s ON s.content_hash = c.content_key AND s.producer_key = ?1 AND s.producer_version = ?2 AND s.segment_id = 0 AND s.field = 'edges.status' AND s.txt = 'ok' " +
                "LEFT JOIN value x ON x.content_hash = c.content_key AND x.producer_key = ?1 AND x.producer_version = ?2 AND x.segment_id = 0 AND x.field = 'edges.extractor' " +
                "WHERE c.content_key_kind <> 'entity' " +
                "AND (?3 = 1 OR NOT EXISTS (SELECT 1 FROM run r WHERE r.entity_id = c.entity_id AND r.producer_key = ?1 AND r.producer_version = ?2 AND +r.outcome = 'failed' " +
                "AND coalesce(r.failed_components, '') <> 'spill-lost' AND r.id > coalesce(s.run_id, 0)));";

        /// <summary><see cref="ContentKeysLackingEdges"/> and <see cref="ContentKeysWithOlderEdges"/> for one track's audio, by the index on
        /// it: --analyze-file asks about its own file and reads no other track's row.</summary>
        internal bool EdgesStaleFor(string sha, string producerKey, string version, string? installedBuild, bool includeFailed)
        {
            using (var st = Db.Prepare(EdgesStaleForSql[0]))
            {
                st.Bind(1, producerKey); st.Bind(2, version); st.Bind(3, includeFailed ? 1L : 0L); st.Bind(4, sha.ToLowerInvariant());
                if (st.Step()) return true;
            }
            if (Program.ExtractorBuildNumber(installedBuild) < FullBassFrom) return false;
            using (var st = Db.Prepare(EdgesStaleForSql[1]))
            {
                st.Bind(1, producerKey); st.Bind(2, version); st.Bind(3, includeFailed ? 1L : 0L); st.Bind(4, sha.ToLowerInvariant());
                return st.Step() && Program.ExtractorBuildNumber(st.GetString(1)) < FullBassFrom;
            }
        }

        /// <summary>The two lists' own queries, held to one track's audio.</summary>
        internal static readonly string[] EdgesStaleForSql =
            { LackingEdgesSql.TrimEnd(';') + " AND c.content_key = ?4;", OlderEdgesSql.TrimEnd(';') + " AND c.content_key = ?4;" };

        /// <summary>Every hashed content key the store holds (the lacking-edges query's own <c>content_key_kind &lt;&gt; 'entity'</c> filter):
        /// a catalog entry whose sha is not in this set is invisible to <see cref="ContentKeysLackingEdges"/>, so --refresh cannot
        /// re-analyse it for edges (keeper 083 / TDA 062, N1 — the scan says so).</summary>
        internal HashSet<string> ContentKeysHeld()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var st = Db.Prepare("SELECT content_key FROM track_content WHERE content_key_kind <> 'entity';");
            while (st.Step()) { var k = st.GetString(0); if (!string.IsNullOrEmpty(k)) set.Add(k!); }
            return set;
        }

        /// <summary>The extractor build most of this version's edge rows record (review M4) — the companion header's source.</summary>
        internal string? EdgesExtractorBuild(string producerVersion)
            => Row("SELECT txt FROM value WHERE producer_key = 'edges' AND producer_version = ? AND segment_id = 0 AND field = 'edges.extractor' GROUP BY txt ORDER BY count(*) DESC LIMIT 1;", s => s.GetString(0), null, producerVersion);

        /// <summary>Every content key holding an edge row (the whole-track status word) at this producer version, in key order.</summary>
        /// <summary>hub:H02: whether the store holds an edge result of ANY version (an 'edges.status' whole-track row) — the stamp's gate.</summary>
        internal bool HasAnyEdgeResults()
            => ScalarLong("SELECT EXISTS (SELECT 1 FROM value WHERE producer_key = 'edges' AND segment_id = 0 AND field = 'edges.status');") == 1;

        /// <summary>Whether any content has edge results at <paramref name="producerVersion"/> (unlike <see cref="HasAnyEdgeResults"/>, which takes
        /// any version): the publication's question, without listing every key to count them.</summary>
        internal bool HasEdgeResults(string producerVersion)
            => ScalarLong("SELECT EXISTS (SELECT 1 FROM value WHERE producer_key = 'edges' AND producer_version = ? AND segment_id = 0 AND field = 'edges.status');", producerVersion) == 1;

        internal List<string> ContentKeysWithEdges(string producerVersion)
        {
            var list = new List<string>();
            using var st = Db.Prepare("SELECT content_hash FROM value WHERE producer_key = 'edges' AND producer_version = ? AND segment_id = 0 AND field = 'edges.status' ORDER BY content_hash;");
            st.Bind(1, producerVersion);
            while (st.Step()) list.Add(st.GetString(0)!);
            return list;
        }

        internal long CountRuns(string producerKey, string outcome) => Row("SELECT count(*) FROM run WHERE producer_key = ? AND outcome = ?;", s => s.GetInt64(0), 0L, producerKey, outcome);
        internal string? RunErrorText(string producerKey, string outcome) => Row("SELECT error_text FROM run WHERE producer_key = ? AND outcome = ? ORDER BY id DESC LIMIT 1;", s => s.GetString(0), null, producerKey, outcome);
        internal long? RunDurationMs(string producerKey, string outcome) => Row("SELECT duration_ms FROM run WHERE producer_key = ? AND outcome = ? ORDER BY id DESC LIMIT 1;", s => s.IsNull(0) ? (long?)null : s.GetInt64(0), null, producerKey, outcome);

        internal long CountSegments(string contentHash, string setKey) => Row("SELECT count(*) FROM segment WHERE content_hash = ? AND set_key = ?;", s => s.GetInt64(0), 0L, contentHash, setKey);
        internal long CountValues(string contentHash, string producerKey, string producerVersion)
            => Row("SELECT count(*) FROM value WHERE content_hash = ? AND producer_key = ? AND producer_version = ?;", s => s.GetInt64(0), 0L, contentHash, producerKey, producerVersion);
        internal long SumVecBytes(string contentHash, string producerKey, string producerVersion)
            => Row("SELECT coalesce(sum(length(vec)), 0) FROM value WHERE content_hash = ? AND producer_key = ? AND producer_version = ?;", s => s.GetInt64(0), 0L, contentHash, producerKey, producerVersion);

        public void Dispose()
        {
            foreach (var st in _stmts.Values) st.Dispose();
            _stmts.Clear();
        }
    }

    /// <summary>One nested primary root folded into the root that contains it (<see cref="StoreDal.FoldNestedRoots"/>).</summary>
    internal sealed class RootFold
    {
        internal long InnerId;
        internal string Inner = "";
        internal long OuterId;
        internal string Outer = "";
        /// <summary>Locations moved under the outer root.</summary>
        internal int Moved;
        /// <summary>Paths that were recorded under BOTH roots and are now one location.</summary>
        internal int Merged;
        /// <summary>Why the inner root was redundant: "is inside" (nested), or "(role) is the same path as" (one machine, two spellings).</summary>
        internal string Reason = "is inside";
        /// <summary>The survivor's role when the fold was an alias fold, so the log says which row stayed.</summary>
        internal string? OuterRole;
        public override string ToString()
            => $"{Inner} {Reason} {Outer}{(OuterRole == null ? "" : $" ({OuterRole})")}: folded into it ({Moved:N0} locations moved, {Merged:N0} merged)";
    }
}
