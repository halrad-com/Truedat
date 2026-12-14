using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Truedat
{
    /// <summary>The tag name map: which fields truedat keeps from a file's tags, and which tag items mean each one.
    ///
    /// <para>A field has a fixed <see cref="Field.Key"/>, which is what a fact is stored under and what a caller binds to, and a
    /// <see cref="Field.Preferred"/> name, which is only what is shown. A key never changes once a field exists; the preferred name
    /// is the operator's to change. The map a store holds is in its tables <c>tag_fact_name</c> and <c>tag_fact_spelling</c>, so it
    /// travels with the store. It starts from the reference, <c>truedat-tag-names.json</c>: MusicBrainz Picard's published tag
    /// mapping, embedded in the exe and shipped beside it.</para>
    ///
    /// <para>Names never come from what a library happens to hold (operator, 2026-12-08): a field added later takes its spellings
    /// from the tagger's own published documentation.</para></summary>
    internal sealed class TagMap
    {
        internal const string ReferenceFileName = "truedat-tag-names.json";
        internal static readonly string[] Types = { "text", "id", "code", "date", "int" };
        internal static readonly string[] Levels = { "track", "album" };

        internal sealed class Field
        {
            public string Key = "", Preferred = "", Type = "text", Level = "track";
            public bool Multi, Enabled = true;
        }

        /// <summary>One spelling: a tag item's id, and for an item an ID3v2 frame tells apart by its detail (a TXXX description, a
        /// UFID owner) that detail. A null <see cref="Detail"/> matches any.</summary>
        internal sealed class Spelling
        {
            public string Item = "", Key = "";
            public string? Detail;
        }

        internal readonly List<Field> Fields;
        internal readonly List<Spelling> Spellings;
        readonly Dictionary<string, Field> _byKey;

        internal TagMap(List<Field> fields, List<Spelling> spellings)
        {
            Fields = fields; Spellings = spellings;
            _byKey = new Dictionary<string, Field>(StringComparer.Ordinal);
            foreach (var f in fields) _byKey[f.Key] = f;
        }

        internal Field? FieldFor(string key) => _byKey.TryGetValue(key, out var f) ? f : null;

        /// <summary>The name an item is kept under when no spelling names it: its id, or for an ID3v2 frame with a detail, id:detail.</summary>
        internal static string OwnName(string block, string itemId, string? detail)
            => block.StartsWith("ID3v2", StringComparison.Ordinal) && !string.IsNullOrEmpty(detail) ? itemId + ":" + detail : itemId;

        /// <summary>The key a tag item is kept under, or null when no spelling names it. The rule, unchanged from the compiled table:
        /// matched without regard to case; a spelling with a detail needs that detail; a spelling with none never matches a frame
        /// whose detail names the field, which is the same question <see cref="TagFacts.DetailNamesTheField"/> answers for the
        /// compiled table, asked here through that one definition; the first matching spelling wins.</summary>
        internal string? KeyFor(string block, string itemId, string? detail)
        {
            string own = OwnName(block, itemId, detail);
            foreach (var s in Spellings)
            {
                if (!string.Equals(itemId, s.Item, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.Detail != null && !string.Equals(detail ?? "", s.Detail, StringComparison.OrdinalIgnoreCase)) continue;
                if (s.Detail == null && own != itemId && TagFacts.DetailNamesTheField(itemId)) continue;
                return s.Key;
            }
            return null;
        }

        // ---------------------------------------------------------------- the reference

        static TagMap? _reference;
        static readonly object _lock = new object();

        /// <summary>The reference map, from the copy embedded in the exe (the committed file itself, so it cannot drift).</summary>
        internal static TagMap Reference
        {
            get
            {
                lock (_lock)
                {
                    if (_reference != null) return _reference;
                    var map = Parse(ReferenceJson(), out var errors);
                    if (map == null) throw new InvalidOperationException("the embedded " + ReferenceFileName + " is invalid: " + string.Join("; ", errors));
                    return _reference = map;
                }
            }
        }

        internal static string ReferenceJson()
        {
            using var s = typeof(TagMap).Assembly.GetManifestResourceStream("Truedat." + ReferenceFileName)
                          ?? throw new InvalidOperationException("the build carries no embedded " + ReferenceFileName);
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        // ---------------------------------------------------------------- reading a map

        /// <summary>A whole map from JSON, for a reload: null with every problem listed when any row is wrong, because a reload
        /// replaces the map and a half-loaded one would drop fields.</summary>
        internal static TagMap? Parse(string json, out List<string> errors)
        {
            errors = new List<string>();
            var fields = new List<Field>();
            var spellings = new List<Spelling>();
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
            catch (JsonException ex) { errors.Add("not valid JSON: " + ex.Message); return null; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("fields", out var fs) || fs.ValueKind != JsonValueKind.Array)
                { errors.Add("no \"fields\" array"); return null; }
                if (!root.TryGetProperty("spellings", out var ss) || ss.ValueKind != JsonValueKind.Array)
                { errors.Add("no \"spellings\" array"); return null; }
                int i = 0;
                foreach (var e in fs.EnumerateArray())
                {
                    i++;
                    if (e.ValueKind != JsonValueKind.Object) { errors.Add($"field {i}: not an object ({e.ValueKind})"); continue; }
                    var kinds = new List<string>();
                    var f = new Field
                    {
                        Key = Str(e, "key", kinds) ?? "", Type = Str(e, "type", kinds) ?? "", Level = Str(e, "level", kinds) ?? "",
                        Multi = Bool(e, "multi", kinds) ?? false, Enabled = Bool(e, "enabled", kinds) ?? true,
                    };
                    var preferred = Str(e, "preferred", kinds);
                    f.Preferred = string.IsNullOrWhiteSpace(preferred) ? f.Key : preferred!;
                    var bad = kinds.Count > 0 ? string.Join("; ", kinds) : CheckField(f);
                    if (bad != null) errors.Add($"field {i} ({(f.Key.Length > 0 ? f.Key : "no key")}): {bad}");
                    else if (fields.Any(x => x.Key == f.Key)) errors.Add($"field {i} ({f.Key}): the key is listed twice");
                    else fields.Add(f);
                }
                var keys = new HashSet<string>(fields.Select(f => f.Key), StringComparer.Ordinal);
                i = 0;
                foreach (var e in ss.EnumerateArray())
                {
                    i++;
                    if (e.ValueKind != JsonValueKind.Object) { errors.Add($"spelling {i}: not an object ({e.ValueKind})"); continue; }
                    var kinds = new List<string>();
                    var s = new Spelling { Item = Str(e, "item", kinds) ?? "", Detail = Str(e, "detail", kinds), Key = Str(e, "key", kinds) ?? "" };
                    var bad = kinds.Count > 0 ? string.Join("; ", kinds) : CheckSpelling(s, keys);
                    if (bad != null) errors.Add($"spelling {i} ({s.Item}{(s.Detail != null ? ":" + s.Detail : "")}): {bad}");
                    else spellings.Add(s);
                }
            }
            return errors.Count == 0 ? new TagMap(fields, spellings) : null;
        }

        /// <summary>A map from rows a store holds, which an operator may have edited by hand: a bad row is skipped and listed, and
        /// the rest is used, because a scan never stops on one.</summary>
        internal static TagMap FromRows(IEnumerable<Field> rows, IEnumerable<Spelling> spellingRows, List<string> skipped)
        {
            var fields = new List<Field>();
            foreach (var f in rows)
            {
                if (string.IsNullOrWhiteSpace(f.Preferred)) f.Preferred = f.Key;
                var bad = CheckField(f);
                if (bad != null) skipped.Add($"tag_fact_name '{f.Key}': {bad}"); else fields.Add(f);
            }
            var keys = new HashSet<string>(fields.Select(f => f.Key), StringComparer.Ordinal);
            var spellings = new List<Spelling>();
            foreach (var s in spellingRows)
            {
                var bad = CheckSpelling(s, keys);
                if (bad != null) skipped.Add($"tag_fact_spelling '{s.Item}{(s.Detail != null ? ":" + s.Detail : "")}': {bad}"); else spellings.Add(s);
            }
            return new TagMap(fields, spellings);
        }

        /// <summary>The reference keys a map lacks. A reload may turn a reference field off but never remove it: callers bind to
        /// the keys, and a key that disappears reads as a source that never declared it.</summary>
        internal List<string> MissingReferenceKeys()
            => Reference.Fields.Where(r => FieldFor(r.Key) == null).Select(r => r.Key).ToList();

        static string? CheckField(Field f)
        {
            if (string.IsNullOrWhiteSpace(f.Key)) return "no key";
            if (!Types.Contains(f.Type)) return $"type '{f.Type}' is not one of {string.Join(", ", Types)}";
            if (!Levels.Contains(f.Level)) return $"level '{f.Level}' is not one of {string.Join(", ", Levels)}";
            return null;
        }

        static string? CheckSpelling(Spelling s, HashSet<string> keys)
        {
            if (string.IsNullOrWhiteSpace(s.Item)) return "no item";
            if (!keys.Contains(s.Key)) return $"key '{s.Key}' is not a field";
            return null;
        }

        // Absent and null both mean "not given" (the default applies); a value of any other kind is an error, never a default:
        // read as absent, "enabled": "false" would switch a field ON (code review 2026-12-08, TD-4).
        static string? Str(JsonElement e, string name, List<string> kinds)
        {
            if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind == JsonValueKind.String) return v.GetString();
            kinds.Add($"\"{name}\" must be a string, not {v.ValueKind}");
            return null;
        }

        static bool? Bool(JsonElement e, string name, List<string> kinds)
        {
            if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            kinds.Add($"\"{name}\" must be true or false, not {v.ValueKind}");
            return null;
        }
    }
}
