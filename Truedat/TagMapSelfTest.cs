using System;
using System.Collections.Generic;
using System.Linq;

namespace Truedat
{
    /// <summary>The tag name map's JSON reader (<see cref="TagMap.Parse"/>): a reload replaces the whole map, so a value of the wrong
    /// kind or a row that is not an object must refuse the map with the row named, never be read as a default.</summary>
    internal static class TagMapSelfTest
    {
        internal static void Run(Action<bool, string> assert)
        {
            const string ok = @"{""fields"":[{""key"":""isrc"",""type"":""code"",""level"":""track""}],""spellings"":[{""item"":""TSRC"",""key"":""isrc""}]}";
            var map = TagMap.Parse(ok, out var errs);
            assert(map != null && errs.Count == 0 && map.Fields[0].Enabled && !map.Fields[0].Multi && map.Fields[0].Preferred == "isrc"
                   && map.Spellings[0].Detail == null,
                $"tag-map: omitted enabled / multi / preferred / detail take their defaults ({string.Join("; ", errs)})");

            var nulls = TagMap.Parse(@"{""fields"":[{""key"":""isrc"",""type"":""code"",""level"":""track"",""preferred"":null}],""spellings"":[{""item"":""TSRC"",""detail"":null,""key"":""isrc""}]}", out errs);
            assert(nulls != null && errs.Count == 0 && nulls.Fields[0].Preferred == "isrc" && nulls.Spellings[0].Detail == null,
                $"tag-map: an explicit null preferred name or detail means none ({string.Join("; ", errs)})");

            // Code review 2026-12-08 TD-4: a wrong JSON kind was read as absent, so "enabled":"false" switched the field ON.
            foreach (var (field, json) in new[]
            {
                ("enabled", @"{""fields"":[{""key"":""isrc"",""type"":""code"",""level"":""track"",""enabled"":""false""}],""spellings"":[]}"),
                ("multi", @"{""fields"":[{""key"":""isrc"",""type"":""code"",""level"":""track"",""multi"":""true""}],""spellings"":[]}"),
                ("preferred", @"{""fields"":[{""key"":""isrc"",""type"":""code"",""level"":""track"",""preferred"":7}],""spellings"":[]}"),
                ("detail", @"{""fields"":[{""key"":""isrc"",""type"":""code"",""level"":""track""}],""spellings"":[{""item"":""TXXX"",""detail"":5,""key"":""isrc""}]}"),
            })
            {
                var m = TagMap.Parse(json, out errs);
                assert(m == null && errs.Any(e => e.Contains("\"" + field + "\"")),
                    $"tag-map: a wrong kind for {field} refuses the map and names it ({string.Join("; ", errs)})");
            }

            // TD-5: a row that is not an object threw out of the parser instead of being reported with the others.
            List<string> rowErrs = new List<string>();
            TagMap? rows = null; string? threw = null;
            try { rows = TagMap.Parse(@"{""fields"":[null,{""key"":""isrc"",""type"":""code"",""level"":""track""},3],""spellings"":[""TSRC"",{""item"":""TSRC"",""key"":""nope""}]}", out rowErrs); }
            catch (Exception ex) { threw = ex.GetType().Name; }
            assert(threw == null && rows == null && rowErrs.Count == 4
                   && rowErrs.Any(e => e.StartsWith("field 1")) && rowErrs.Any(e => e.StartsWith("field 3"))
                   && rowErrs.Any(e => e.StartsWith("spelling 1")) && rowErrs.Any(e => e.StartsWith("spelling 2")),
                $"tag-map: rows that are not objects are each reported, with the other bad rows (threw {threw ?? "nothing"}; {string.Join("; ", rowErrs)})");
        }
    }
}
