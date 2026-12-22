using System;

namespace Truedat.Store
{
    /// <summary>The store's own machine id (spec §3, G8): minted on first open and kept IN the store,
    /// with the hostname beside it. Opened on another host it says so instead of silently becoming
    /// that machine — a copied store must not impersonate its source. The first write that adopts it
    /// (<see cref="ForWrites"/>: <c>--machine-adopt</c>, or a scan) makes the store THIS computer's for
    /// good, so a library carried to another computer is asked about at most once (2026-11-29).</summary>
    internal sealed class MachineIdentity
    {
        /// <summary>The machine the store calls home: the one that created it, or the one that last adopted it.</summary>
        internal string Id { get; }
        internal string CreatedByHost { get; }
        internal string CurrentHost { get; }
        internal bool HostMatches => string.Equals(CreatedByHost, CurrentHost, StringComparison.OrdinalIgnoreCase);

        MachineIdentity(string id, string createdByHost, string currentHost) { Id = id; CreatedByHost = createdByHost; CurrentHost = currentHost; }

        internal static MachineIdentity EnsureMinted(StoreDal dal, string currentHost, string nowUtc)
        {
            var id = dal.MetaGet("machine_id");
            if (id == null)
            {
                id = Uuid7.New();
                dal.InsertMachine(id, currentHost, nowUtc);
                dal.MetaSet("machine_id", id);
                dal.MetaSet("created_by_host", currentHost);
                dal.MetaSet("created_utc", nowUtc);
                StoreLog.Info($"machine id minted: {id} on {currentHost}");
                return new MachineIdentity(id, currentHost, currentHost);
            }
            var created = dal.MetaGet("created_by_host") ?? "?";
            var mi = new MachineIdentity(id, created, currentHost);
            // Diagnostic, not a warning: a scan adopts on its own, and the writes that do need --machine-adopt refuse with that advice.
            if (!mi.HostMatches)
                StoreLog.Debug($"this store's home is host {created} and it is open on {currentHost}; reads are fine, a scan or --machine-adopt makes it this computer's");
            return mi;
        }

        /// <summary>The identity as the store holds it, for an open that writes nothing (<see cref="OpenStore.OpenToRead"/>):
        /// no id is minted, and a store that holds none shows "?".</summary>
        internal static MachineIdentity Read(StoreDal dal, string currentHost)
            => new MachineIdentity(dal.MetaGet("machine_id") ?? "?", dal.MetaGet("created_by_host") ?? "?", currentHost);

        /// <summary>The machine id writes must be recorded under. On the store's home host that is the store's
        /// own id. On another host it is a refusal unless <paramref name="adopt"/> (<c>--machine-adopt</c>; a scan
        /// passes it itself), and adopting means finding or MINTING a machine row for the current host — never
        /// writing the current host's roots under the creating machine's id (review #2: that collapsed two
        /// machines' folders of the same name into one root) — and then making the store this host's HOME: the
        /// store's recorded id and host become this computer's, and the library's own (primary) folders are
        /// recorded under it. Before 2026-11-29 the adoption was not remembered: the store went on naming the first
        /// computer, and every later --fixup --remap or --store-import refused again without the flag, although a
        /// plain scan wrote to it regardless. A mirror or endpoint folder is one computer's view and stays with the
        /// computer that registered it. Where the store was first made is kept (<c>first_created_by_host</c>).</summary>
        /// <summary>The refusal of <see cref="ForWrites"/> without its writes: throws when this is not the store's home and
        /// <paramref name="adopt"/> is false, and changes nothing either way. For a command that copies the store before it
        /// writes, so that a refused run leaves no copy behind.</summary>
        internal void RefuseUnlessHome(StoreDal dal, bool adopt)
        {
            if (adopt || IsHome(dal)) return;
            throw StoreException.Refused(
                $"This store's home is '{CreatedByHost}' and it is being written from '{CurrentHost}'. " +
                "If the library lives on this computer now, pass --machine-adopt once (a scan does the same) and the store is this computer's from then on; " +
                "otherwise open the store on its own host. Nothing was changed.");
        }

        /// <summary>Is the store this computer's. The store is the truth, not this object: an earlier call in this process
        /// may already have made it this host's.</summary>
        bool IsHome(StoreDal dal)
            => HostMatches || string.Equals(dal.MetaGet("created_by_host"), CurrentHost, StringComparison.OrdinalIgnoreCase);

        internal string ForWrites(StoreDal dal, bool adopt, string nowUtc)
        {
            if (HostMatches) return Id;
            if (IsHome(dal)) return dal.MetaGet("machine_id") ?? Id;
            RefuseUnlessHome(dal, adopt);
            var id = dal.FindMachineByHost(CurrentHost);
            if (id == null)
            {
                id = Uuid7.New();
                dal.InsertMachine(id, CurrentHost, nowUtc);
            }
            string previousId = dal.MetaGet("machine_id") ?? Id;
            if (dal.MetaGet("first_created_by_host") == null) dal.MetaSet("first_created_by_host", CreatedByHost);
            dal.MetaSet("machine_id", id);
            dal.MetaSet("created_by_host", CurrentHost);
            int folders = dal.HandLibraryRootsTo(previousId, id);
            StoreLog.Info($"adopted: machine id {id}, {folders} library folder(s) recorded under it");
            StoreLog.Notice($"this store belonged to {CreatedByHost} and is now {CurrentHost}'s. Later runs here need no --machine-adopt.");
            return id;
        }
    }
}
