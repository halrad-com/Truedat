using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Truedat
{
    /// <summary>
    /// Persistent defaults for command-line flags: truedat.config.json, beside the exe.
    ///
    /// Precedence is one rule — explicit flag &gt; config &gt; built-in default. A config value
    /// is a default and the command line always wins; nothing here can stop a typed command
    /// from doing what it says.
    ///
    /// Keys ARE flag names, so there is no second vocabulary and no mapping table to drift.
    /// The consequence: a negative flag stays negative, so "always skip the HF signals" is
    /// <c>"no-hf-analysis": true</c>.
    ///
    /// Per-machine policy needs nothing extra — each machine has its own install, so it has
    /// its own config.
    ///
    /// Anchored to the exe directory and nowhere else. A discovery ladder that can silently
    /// pick a different file is what IsBareCwdCatalog exists to prevent.
    ///
    /// Fails loud both ways: an unparseable file or an unknown key REFUSES the run and
    /// leaves the file untouched. Running while the operator believes settings are in force
    /// is the silent-wrong failure (mbxmoods-exclude.json's rule), and a typo'd key must not
    /// be indistinguishable from a setting that does nothing (the unrecognized-flag rule).
    ///
    /// Settable is an allowlist and holds knobs only — never a verb, never a target path.
    /// </summary>
    internal static class TruedatConfig
    {
        internal const string FileName = "truedat.config.json";

        internal enum Kind { Bool, Int, Text }

        internal sealed class Setting
        {
            public string Key = "";
            public Kind Kind;
            public int Min;
            public int Max;
            public string Help = "";

            /// <summary>
            /// What this key does when nothing sets it, as the operator would see it.
            ///
            /// The listing enumerated every settable key without ever saying what its default
            /// WAS, so "no settings in force - every flag uses its built-in default" named a
            /// state it then declined to show. A settings screen that cannot answer "what is
            /// it now, and is that the default" is a list of spellings.
            ///
            /// Text, not a typed value, because two of these are not constants: `parallel` is
            /// derived from the core count at runtime and `stage-dir` from %TEMP%. Rendering
            /// them as prose keeps one column honest for all of them rather than showing a
            /// fake literal for the two that vary per machine.
            /// </summary>
            public string Default = "";
        }

        /// <summary>Every settable key. Ranges mirror what the argument parser accepts, so a
        /// value accepted here can never be rejected downstream and left behind as a stray
        /// token (see BuildArgs).</summary>
        internal static readonly Setting[] Settings = new[]
        {
            new Setting { Key = "no-stage",        Kind = Kind.Bool, Default = "false", Help = "never copy sources locally first" },
            new Setting { Key = "no-quick-cache",  Kind = Kind.Bool, Default = "false", Help = "skip the head-64k cache check" },
            new Setting { Key = "no-bitusage",     Kind = Kind.Bool, Default = "false", Help = "skip the bitUsage signal" },
            new Setting { Key = "no-hf-analysis",  Kind = Kind.Bool, Default = "false", Help = "skip the HF signals" },
            // SMFM is parked dark (operator 2026-10-14): off unless `smfm` or --smfm turns it on. `no-smfm` stays as the
            // override that beats `smfm`, and so an existing config carrying it still loads.
            new Setting { Key = "smfm",            Kind = Kind.Bool, Default = "false", Help = "read Sony SMFM tags" },
            new Setting { Key = "no-smfm",         Kind = Kind.Bool, Default = "false", Help = "never read SMFM tags (beats smfm)" },
            new Setting { Key = "file-md5",        Kind = Kind.Bool, Default = "false", Help = "store the whole-file MD5" },
            new Setting { Key = "enableshortfiles",Kind = Kind.Bool, Default = "false", Help = "analyze very short files" },
            new Setting { Key = "allow-sleep",     Kind = Kind.Bool, Default = "false", Help = "let the machine sleep during a scan" },
            new Setting { Key = "refresh-features",Kind = Kind.Bool, Default = "false", Help = "re-analyze entries missing new fields" },
            new Setting { Key = "refresh-smfm",    Kind = Kind.Bool, Default = "false", Help = "re-read SMFM tags on cache hits" },
            new Setting { Key = "refresh-chroma",  Kind = Kind.Bool, Default = "false", Help = "re-analyze tracks without the current chroma marker" },
            new Setting { Key = "audit",           Kind = Kind.Bool, Default = "false", Help = "per-track diagnostics to stderr" },
            new Setting { Key = "parallel",        Kind = Kind.Int,  Min = 1, Max = 1024,    Default = "cores-2", Help = "worker count" },
            new Setting { Key = "cpu-limit",       Kind = Kind.Int,  Min = 1, Max = 100,     Default = "none", Help = "CPU % cap for subprocesses" },
            // Operator 2026-12-11: "i need size per run metrics. and probably cap number of runs as a setting". Every full pass adds a run per
            // track per producer and nothing removed them. 0 = keep all, the default, so nothing is removed until a number is set.
            // Operator 2026-12-13: "im less concerned with count as i am with size"; "200MB was my default gut". The log grows
            // only when files are analysed again, so a library rescanned six times carries six lines a file where one is current.
            new Setting { Key = "log-max-mb",      Kind = Kind.Int,  Min = 0, Max = 1000000, Default = "200", Help = "the store's log may use this many MB (0 = no cap)" },
            new Setting { Key = "keep-runs",       Kind = Kind.Int,  Min = 0, Max = 1000000, Default = "0", Help = "scan runs kept per track in the store (0 = all)" },
            new Setting { Key = "keep-backups",    Kind = Kind.Int,  Min = 0, Max = 10000,   Default = "1", Help = "backups of the catalog and of the store kept (0 = all)" },
            new Setting { Key = "long-track-mins", Kind = Kind.Int,  Min = 1, Max = 10000,   Default = "30", Help = "minutes that count as a long track" },
            new Setting { Key = "max-duration",    Kind = Kind.Int,  Min = 1, Max = 1000000, Default = "48000", Help = "skip tracks longer than this (s)" },
            new Setting { Key = "stage-dir",       Kind = Kind.Text, Default = "%TEMP%\\.truedat-stage", Help = "where staged copies go" },
            // A directory, not a target: it says WHERE store files live (<dir>\<library-id>\truedat.db),
            // never WHICH store a run uses — that is still derived from the catalog the run is pointed at.
            new Setting { Key = "store-dir",       Kind = Kind.Text, Default = "beside catalog", Help = "where store files go" },
            // A directory, not a target (WorkFolder, operator 2026-11-21): where truedat's WORKING files go — error and skip lists, scan
            // summaries, logs, backups, archives. The hub's files and the operator's rules stay beside the catalog whatever this says.
            // Standing policies, not targets (operator, 2026-10-12: "both of those should be config keys that can be set as
            // the default per instance"): WHICH store is still derived from the catalog the run is pointed at; these only say
            // that every scan on this instance also writes it, and folds edges. --no-store / --no-edges override for one run.
            new Setting { Key = "store",           Kind = Kind.Bool, Default = "false", Help = "write the store every scan" },
            new Setting { Key = "edges",           Kind = Kind.Bool, Default = "true", Help = "fold edge rows into the store" },
            // store-v3 T05 (operator, 2026-10-15: "opt in for the arrays. just keep the minimal mvp by default"): with edges on, also keep the
            // edge arrays (series, beats, sub-window summaries, MFCC/spectral vectors) in the store. Off = the default row (scalars + HPCP).
            // Sticky per track: a track that already holds arrays keeps them whatever this says; --edge-arrays-drop is the only discard.
            new Setting { Key = "edge-arrays",     Kind = Kind.Bool, Default = "false", Help = "also keep the edge arrays" },
            // What a store keeps beyond the analysis is asked for (operator 2026-12-10: "the default is just get the mood data. the other
            // things are options"). Off stops the capture; what a store already holds stays. --no-chromaprint / --no-tag-capture override for one run.
            new Setting { Key = "chromaprint",     Kind = Kind.Bool, Default = "false", Help = "keep the Chromaprint fingerprint in the store" },
            new Setting { Key = "tag-capture",     Kind = Kind.Bool, Default = "false", Help = "keep what the files' tags declare in the store" },
            // The one entry that is not purely a knob: it makes a scan run --fixup afterwards
            // (as a child process). It earns its place because "keep the catalog matching what
            // is on disk" is a standing policy, not a per-invocation decision — and it removes
            // nothing a hand-run --fixup would not, with the same guards and the same refusals.
            new Setting { Key = "fixup-after-scan",Kind = Kind.Bool, Default = "false", Help = "run --fixup after a full scan" },
            // Operator 2026-10-23: the end-of-scan summary is what gets saved and compared; saving it by hand was a copy, a notepad
            // and a file name every run. Beside the catalog as mbxmoods-scan-<start date>-<n>.txt (Program.ScanSummaryFileName).
            // Every one is kept: a few KB, and the record that a scan happened (operator 2026-12-13: "i like those as a marker.
            // like a tag. cheap"). They were rotated by keep-backups until then, which at its default left exactly one.
            new Setting { Key = "scan-summary",    Kind = Kind.Bool, Default = "true", Help = "save the scan summary to a file beside the catalog (every one is kept)" },
            // Operator 2026-10-25: "there should be a size split setting" ... "lets use the current split 1.9". The catalog (scan writer and store
            // publication alike) rolls into numbered parts past this size. Max stays under the load ceiling (Program.CatalogLoadMaxBytes).
            // Operator 2026-10-25: a store-only install. With a store in force, false writes the store only — no catalog, sidecar or
            // edges file (files already there are kept once in a .retired zip and removed). Default true: today's behaviour.
            new Setting { Key = "publish",         Kind = Kind.Bool, Default = "true", Help = "write catalog files beside the store" },
            // Operator 2026-12-06: .txt lyrics parked; adding an extension later should not need a build.
            new Setting { Key = "lyrics-files",    Kind = Kind.Text, Default = "lrc", Help = "extensions of a lyrics file beside a track (e.g. lrc,txt)" },
            new Setting { Key = "split-mb",        Kind = Kind.Int,  Min = 16, Max = 1900, Default = "1900", Help = "catalog part size (MB)" },
        };

        private static readonly Dictionary<string, Setting> ByKey =
            Settings.ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);

        internal sealed class LoadResult
        {
            public Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string? FileRead;
            /// <summary>Non-empty means REFUSE TO RUN. Every entry is operator-facing.</summary>
            public List<string> Errors = new List<string>();
        }

        /// <summary>Read truedat.config.json beside the exe. An absent file contributes
        /// nothing and is not an error — an install without one behaves exactly as before.</summary>
        internal static LoadResult Load(string exeDir)
        {
            var result = new LoadResult();
            string path = Path.Combine(exeDir, FileName);
            if (!File.Exists(path)) return result;
            result.FileRead = path;
            ReadInto(path, result);
            return result;
        }

        private static void ReadInto(string path, LoadResult result)
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) { result.Errors.Add($"{path}: cannot read ({ex.Message})"); return; }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (JsonException ex)
            {
                result.Errors.Add($"{path}: not valid JSON ({ex.Message})");
                return;
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    result.Errors.Add($"{path}: top level must be a JSON object");
                    return;
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!ByKey.TryGetValue(prop.Name, out var setting))
                    {
                        var near = Settings.Select(s => s.Key).FirstOrDefault(k =>
                            k.Replace("-", "").Equals(prop.Name.Replace("-", "").Replace("_", ""), StringComparison.OrdinalIgnoreCase));
                        result.Errors.Add(near != null
                            ? $"{path}: unknown setting \"{prop.Name}\" — did you mean \"{near}\"?"
                            : $"{path}: unknown setting \"{prop.Name}\" (see: truedat --config)");
                        continue;
                    }
                    if (!TryReadValue(prop, setting, out var value, out var why))
                    {
                        result.Errors.Add($"{path}: {setting.Key} — {why}");
                        continue;
                    }
                    result.Values[setting.Key] = value;
                }
            }
        }

        /// <summary>Validate at LOAD, not at use. The argument loop consumes a value-flag's
        /// value only when it is valid, so an out-of-range number would be left behind as a
        /// bare token and silently become the positional library path.</summary>
        private static bool TryReadValue(JsonProperty prop, Setting setting, out string value, out string why)
        {
            value = ""; why = "";
            switch (setting.Kind)
            {
                case Kind.Bool:
                    if (prop.Value.ValueKind == JsonValueKind.True) { value = "true"; return true; }
                    if (prop.Value.ValueKind == JsonValueKind.False) { value = "false"; return true; }
                    why = "must be true or false";
                    return false;

                case Kind.Int:
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out int n))
                    { why = $"must be a whole number between {setting.Min} and {setting.Max}"; return false; }
                    if (n < setting.Min || n > setting.Max)
                    { why = $"{n} is out of range ({setting.Min}..{setting.Max})"; return false; }
                    value = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return true;

                default:
                    if (prop.Value.ValueKind != JsonValueKind.String) { why = "must be a string"; return false; }
                    var s = prop.Value.GetString() ?? "";
                    if (s.Trim().Length == 0) { why = "must not be empty"; return false; }
                    if (!TextIsUsable(setting, s, out why)) return false;
                    value = s;
                    return true;
            }
        }

        /// <summary>Render settings as arguments parsed BEFORE the operator's own. That is what
        /// makes precedence true without touching a use site: the parser assigns as it goes, so
        /// an explicit flag simply overwrites what config seeded. A false boolean emits NOTHING —
        /// false means the built-in default, and most of these flags have no opposite form.</summary>
        internal static string[] BuildArgs(IDictionary<string, string> values)
        {
            var args = new List<string>();
            foreach (var setting in Settings)   // stable order, independent of file order
            {
                if (!values.TryGetValue(setting.Key, out var v)) continue;
                if (setting.Kind == Kind.Bool)
                {
                    if (string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)) args.Add("--" + setting.Key);
                    continue;
                }
                args.Add("--" + setting.Key);
                args.Add(v);
            }
            return args.ToArray();
        }

        /// <summary>Writes one file's text. A self-test puts a writer here that stops part way.</summary>
        internal static Action<string, string> WriteText = (file, text) => File.WriteAllText(file, text, new UTF8Encoding(false));

        /// <summary>Write one setting, preserving the rest. Rewrites from a validated map, so a
        /// file that survives a write is always one this loader accepts — a config that saves but
        /// will not load is the worst outcome available here.</summary>
        internal static bool TrySet(string path, string key, string rawValue, out string error)
        {
            error = "";
            if (!ByKey.TryGetValue(key, out var setting))
            {
                error = $"unknown setting \"{key}\" (see: truedat --config)";
                return false;
            }

            var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                var probe = new LoadResult();
                ReadInto(path, probe);
                if (probe.Errors.Count > 0)
                {
                    // Refuse rather than overwrite — rewriting now would discard whatever else
                    // the operator has in there along with the problem.
                    error = probe.Errors[0];
                    return false;
                }
                existing = probe.Values;
            }

            if (!TryParseRaw(setting, rawValue, out var normalized, out var why))
            {
                error = $"{key} — {why}";
                return false;
            }
            existing[setting.Key] = normalized;

            var lines = new List<string>();
            foreach (var s in Settings)
            {
                if (!existing.TryGetValue(s.Key, out var v)) continue;
                lines.Add($"  \"{s.Key}\": {(s.Kind == Kind.Text ? JsonSerializer.Serialize(v) : v.ToLowerInvariant())}");
            }
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine(string.Join("," + Environment.NewLine, lines));
            sb.AppendLine("}");

            // Written beside the file under a temp name, then swapped in, as the catalog is: a write that stops part way
            // leaves the settings unchanged, and never a file cut short that every later run would refuse.
            var tmp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                WriteText(tmp, sb.ToString());
                Program.AtomicReplace(tmp, path);
                return true;
            }
            catch (Exception ex)
            {
                try { File.Delete(tmp); } catch (Exception) { }
                error = $"cannot write {path}: {ex.Message}";
                return false;
            }
        }

        /// <summary>Parse a value as typed on the command line. Shares every rule with the file
        /// reader so the two cannot disagree on what is legal.</summary>
        internal static bool TryParseRaw(Setting setting, string raw, out string normalized, out string why)
        {
            normalized = ""; why = "";
            raw = (raw ?? "").Trim();
            switch (setting.Kind)
            {
                case Kind.Bool:
                    if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1" || raw.Equals("on", StringComparison.OrdinalIgnoreCase))
                    { normalized = "true"; return true; }
                    if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw == "0" || raw.Equals("off", StringComparison.OrdinalIgnoreCase))
                    { normalized = "false"; return true; }
                    why = "must be true/false (on/off accepted)";
                    return false;

                case Kind.Int:
                    if (!int.TryParse(raw, out int n)) { why = $"must be a whole number between {setting.Min} and {setting.Max}"; return false; }
                    if (n < setting.Min || n > setting.Max) { why = $"{n} is out of range ({setting.Min}..{setting.Max})"; return false; }
                    normalized = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return true;

                default:
                    if (raw.Length == 0) { why = "must not be empty"; return false; }
                    if (!TextIsUsable(setting, raw, out why)) return false;
                    normalized = raw;
                    return true;
            }
        }

        /// <summary>Text the run itself would refuse is refused here, before it is saved.</summary>
        static bool TextIsUsable(Setting setting, string value, out string why)
        {
            why = "";
            if (setting.Key != "lyrics-files" || TagMining.TryParseLyricsFiles(value, out _, out var error)) return true;
            why = error!;
            return false;
        }

        internal static Setting? Find(string key)
            => ByKey.TryGetValue(key ?? "", out var s) ? s : null;
    }
}
