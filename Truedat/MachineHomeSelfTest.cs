using System;
using System.IO;
using System.Linq;
using Truedat.Store;

namespace Truedat
{
    /// <summary>
    /// A library carried to another computer becomes that computer's, once.
    ///
    /// A store records the computer that created it. Opened on another computer it used to stay the first one's for
    /// good: a scan wrote to it anyway, but <c>--fixup --remap</c> and <c>--store-import</c> refused without
    /// <c>--machine-adopt</c> every time they were run, and the store went on saying it was created elsewhere with
    /// its library folders recorded under the old computer. Now the first adoption — the flag, or a scan — makes the
    /// store this computer's: it is asked at most once, and the record says where the library lives.
    /// </summary>
    internal static class MachineHomeSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            Console.WriteLine("Store home: a library carried to another computer is adopted once, for good");
            var dir = Path.Combine(Path.GetTempPath(), ".truedat-selftest", "home-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                using (StoreLog.Quiet())
                using (var db = SqliteDb.Open(Path.Combine(dir, "truedat.db"), create: true))
                {
                    SchemaMigrator.Apply(db, "selftest");
                    using var dal = new StoreDal(db);
                    string now = "2026-11-29T10:00:00.0000000Z";
                    string Owner(long root) => db.ExecScalar($"SELECT machine_id FROM library_root WHERE id = {root};") ?? "";

                    // made on OLD: the library's folder, and a mirror of somebody else's
                    var old = MachineIdentity.EnsureMinted(dal, "OLD", now);
                    long music = dal.EnsureRoot(old.Id, @"D:\Music", "primary", now);
                    long mirror = dal.EnsureRoot(old.Id, @"X:\Library", "mirror", now);

                    // carried to NEW
                    var carried = MachineIdentity.EnsureMinted(dal, "NEW", now);
                    // The check on its own, for a command that makes a backup before it writes: it must be able to ask first.
                    string early = "";
                    try { carried.RefuseUnlessHome(dal, adopt: false); } catch (StoreException ex) { early = ex.Message; }
                    assert(early.Contains("--machine-adopt") && dal.MetaGet("created_by_host") == "OLD" && dal.Count("machine") == 1,
                        $"home: the check alone refuses the same way and changes nothing ({(early == "" ? "did not refuse" : "refused")})");
                    string withFlag = "allowed";
                    try { carried.RefuseUnlessHome(dal, adopt: true); } catch (StoreException ex) { withFlag = ex.Message; }
                    assert(withFlag == "allowed" && dal.MetaGet("created_by_host") == "OLD" && dal.Count("machine") == 1,
                        $"home: with the flag the check passes and still changes nothing; adopting is the write's job ({withFlag})");
                    string refusal = "";
                    try { carried.ForWrites(dal, adopt: false, now); } catch (StoreException ex) { refusal = ex.Message; }
                    assert(refusal.Contains("OLD") && refusal.Contains("NEW") && refusal.Contains("--machine-adopt") && refusal.Contains("once"),
                        $"home: before it is adopted, a write that needs the flag refuses, names both computers and says the flag is needed once ({refusal})");
                    assert(dal.MetaGet("created_by_host") == "OLD" && Owner(music) == old.Id && dal.Count("machine") == 1, "home: and that refusal changed nothing");

                    string mine = carried.ForWrites(dal, adopt: true, now);
                    assert(mine != old.Id && dal.Count("machine") == 2, $"home: adopting gives this computer its own id ({dal.Count("machine")} computers recorded)");
                    assert(dal.MetaGet("machine_id") == mine && dal.MetaGet("created_by_host") == "NEW",
                        $"home: the store now records this computer as its home (id {(dal.MetaGet("machine_id") == mine ? "this one" : "the old one")}, host {dal.MetaGet("created_by_host")})");
                    assert(dal.MetaGet("first_created_by_host") == "OLD", $"home: and remembers where it was first made ({dal.MetaGet("first_created_by_host") ?? "nothing"})");
                    assert(Owner(music) == mine, "home: the library's folder is recorded under this computer");
                    assert(Owner(mirror) == old.Id, "home: a mirror folder is one computer's view of another library and stays with the computer that registered it");

                    // every later run on NEW: no flag
                    var later = MachineIdentity.EnsureMinted(dal, "NEW", now);
                    string again = "";
                    try { again = later.ForWrites(dal, adopt: false, now); } catch (StoreException ex) { again = "refused: " + ex.Message; }
                    assert(later.HostMatches && again == mine, $"home: from then on this computer writes without the flag ({again})");
                    assert(dal.Count("machine") == 2, "home: and nothing more is recorded for it");

                    // the old computer opening THIS file is now the visitor
                    var visitor = MachineIdentity.EnsureMinted(dal, "OLD", now);
                    bool visitorRefused = false;
                    try { visitor.ForWrites(dal, adopt: false, now); } catch (StoreException) { visitorRefused = true; }
                    assert(!visitor.HostMatches && visitorRefused, "home: the first computer, opening the store it gave away, is asked like any other");
                    assert(dal.MetaGet("first_created_by_host") == "OLD", "home: where it was first made is never overwritten by a later adoption");
                }

                // A computer that already registered the same folder itself: adopting must not fail on it.
                using (StoreLog.Quiet())
                using (var db = SqliteDb.Open(Path.Combine(dir, "both.db"), create: true))
                {
                    SchemaMigrator.Apply(db, "selftest");
                    using var dal = new StoreDal(db);
                    string now = "2026-11-29T10:00:00.0000000Z";
                    var old = MachineIdentity.EnsureMinted(dal, "OLD", now);
                    long oldRoot = dal.EnsureRoot(old.Id, @"D:\Music", "primary", now);
                    var carried = MachineIdentity.EnsureMinted(dal, "NEW", now);
                    string mine = carried.ForWrites(dal, adopt: true, now);
                    db.Exec($"UPDATE library_root SET machine_id = '{old.Id}' WHERE id = {oldRoot};");                               // as an older build left it
                    db.Exec($"INSERT INTO library_root(machine_id, path, role, created_utc) VALUES ('{mine}', 'D:\\Music', 'primary', '{now}');");
                    dal.MetaSet("machine_id", old.Id); dal.MetaSet("created_by_host", "OLD");
                    string outcome;
                    try { outcome = MachineIdentity.EnsureMinted(dal, "NEW", now).ForWrites(dal, adopt: true, now) == mine ? "adopted" : "wrong id"; }
                    catch (Exception ex) { outcome = ex.GetType().Name + ": " + ex.Message; }
                    assert(outcome == "adopted" && dal.Count("library_root") == 2,
                        $"home: a folder this computer already registered itself is left as it is, not a failure ({outcome}; {dal.Count("library_root")} folder rows)");
                }
            }
            catch (Exception ex) { assert(false, "home: threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
