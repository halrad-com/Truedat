using System;
using System.Collections.Generic;

namespace Truedat.Store
{
    /// <summary>Schema v7: what a media is. The place only (operator 2026-12-09: "the detection and logging is separate from the
    /// ability to have a place to define it"): the declared list of types (<c>media_type_name</c>), the type of each media with
    /// where it came from (<c>file_entity.media_type</c>, <c>media_type_source</c>, <c>media_type_utc</c>), and the view readers
    /// use (<c>entity_media_type</c>). A media nobody has typed has no source, and the view shows no type for it: the column's
    /// old default, 'music', was a stand-in, never a finding. Nothing in this class decides a type.</summary>
    internal static class MediaTypes
    {
        /// <summary>The types a media can be. The nine of the universal-library design, and <c>speech</c> for spoken word that is
        /// neither a podcast nor an audiobook (a lecture, an interview, comedy).</summary>
        internal static readonly (string Name, string Note)[] Names =
        {
            ("music", "music"),
            ("podcast", "an episode of a podcast"),
            ("audiobook", "a book read aloud, or a part of one"),
            ("speech", "spoken word that is neither a podcast nor an audiobook"),
            ("stream", "a stream, not a file"),
            ("video", "video"),
            ("image", "an image"),
            ("document", "a document"),
            ("game", "a game"),
            ("file", "any other file"),
        };

        /// <summary>Set by a person. Nothing else replaces it.</summary>
        internal const string SourceOperator = "operator";

        internal static bool IsListed(string type)
        {
            foreach (var n in Names) if (n.Name == type) return true;
            return false;
        }

        /// <summary>Makes media_type_name say what <see cref="Names"/> says. Written only when they differ.</summary>
        internal static void SyncNames(StoreDal dal)
        {
            var want = new List<string>();
            foreach (var n in Names) want.Add(n.Name + "|" + n.Note);
            want.Sort(StringComparer.Ordinal);
            var held = new List<string>();
            using (var st = dal.Db.Prepare("SELECT name, note FROM media_type_name;"))
                while (st.Step()) held.Add(st.GetString(0) + "|" + st.GetString(1));
            held.Sort(StringComparer.Ordinal);
            bool same = want.Count == held.Count;
            for (int i = 0; same && i < want.Count; i++) same = want[i] == held[i];
            if (same) return;
            dal.ExecBound("DELETE FROM media_type_name;");
            foreach (var n in Names) dal.ExecBound("INSERT INTO media_type_name(name, note) VALUES (?, ?);", n.Name, n.Note);
            StoreLog.Info($"media types listed: {Names.Length}");
        }

        static (string? Type, string? Source) Held(StoreDal dal, string entityId)
        {
            using var st = dal.Db.Prepare("SELECT media_type, media_type_source FROM file_entity WHERE id = ?;");
            st.Bind(1, entityId);
            if (!st.Step()) throw StoreException.Refused($"No media {entityId} in the store.");
            return (st.GetString(0), st.IsNull(1) ? null : st.GetString(1));
        }

        /// <summary>Inside the caller's transaction. True when the media's type changed. A type the store does not list is
        /// refused. A type a person set is replaced only by a person; the same type from the same source writes nothing.
        /// A change numbers every copy of the media (<see cref="CopyChange"/>).</summary>
        internal static bool Set(StoreDal dal, string entityId, string type, string source, string nowUtc)
        {
            if (!IsListed(type))
            {
                var names = new List<string>(); foreach (var n in Names) names.Add(n.Name);
                throw StoreException.Refused($"'{type}' is not a media type. The types are: {string.Join(", ", names)}.");
            }
            if (string.IsNullOrEmpty(source)) throw StoreException.Refused("A media type needs to say where it came from.");
            var held = Held(dal, entityId);
            if (held.Source == SourceOperator && source != SourceOperator) return false;
            if (held.Source == source && held.Type == type) return false;
            dal.ExecBound("UPDATE file_entity SET media_type = ?, media_type_source = ?, media_type_utc = ? WHERE id = ?;", type, source, nowUtc, entityId);
            CopyChange.ChangedMedia(dal, entityId);
            StoreLog.Debug($"media type: {entityId} is {type} ({source})");
            return true;
        }

        /// <summary>Inside the caller's transaction: the media is untyped again. True when it had a type.</summary>
        internal static bool Clear(StoreDal dal, string entityId, string nowUtc)
        {
            var held = Held(dal, entityId);
            if (held.Source == null) return false;
            dal.ExecBound("UPDATE file_entity SET media_type = 'music', media_type_source = NULL, media_type_utc = ? WHERE id = ?;", nowUtc, entityId);
            CopyChange.ChangedMedia(dal, entityId);
            StoreLog.Debug($"media type: {entityId} is untyped again");
            return true;
        }
    }
}
