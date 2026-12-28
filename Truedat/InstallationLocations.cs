using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Truedat
{
    internal sealed record InstallationPaths(string? MusicBee, string? Storage, string? TrueDat, string? Tools,
        string? Data, string? Downloads, string Source, string[] Libraries, string[] Warnings, bool Ambiguous, string? Fpcalc);

    /// <summary>Read-only version 1 installation discovery. Only the caller selects a library.</summary>
    internal static class InstallationLocations
    {
        private sealed record Settings(int Version, Install[] Installs, string? Downloads = null);
        private sealed record Install(string Storage, string Truedat, string Tools, string Data, string[] Libraries,
            string? MusicBee = null, string? Fpcalc = null);

        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false
        };

        private static bool Same(string? left, string? right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

        // Lexical comparison only. In particular, do not expand a short name to its long form,
        // map a drive to a share, or turn a relative path from a JSON file into a current-directory path.
        internal static string Normalize(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            path = path.Replace('/', '\\');
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path[8..];
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path[4..];

            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal)
                || path.StartsWith(@"\??\", StringComparison.Ordinal))
                throw new ArgumentException($"Expected a full folder path, got '{path}'.");

            var root = Path.GetPathRoot(path)!;
            if (root.StartsWith(@"\\", StringComparison.Ordinal) &&
                root.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length != 2)
                throw new ArgumentException($"Expected a server and share in '{path}'.");

            var parts = new List<string>();
            foreach (string part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count == 0) throw new ArgumentException($"Path goes above its root: '{path}'.");
                    parts.RemoveAt(parts.Count - 1);
                    continue;
                }
                if (part.IndexOfAny(InvalidNameChars) >= 0)
                    throw new ArgumentException($"Invalid folder name in '{path}'.");
                parts.Add(part);
            }
            return root.TrimEnd('\\') + "\\" + string.Join('\\', parts);
        }

        internal static InstallationPaths Resolve(string programFolder, string? musicBee, string? storage,
            string appData, string localAppData)
        {
            var warnings = new List<string>();
            var program = Normalize(programFolder);
            var name = Path.GetFileName(program);
            var parent = Parent(program);
            string? roaming = string.IsNullOrWhiteSpace(appData) ? null : Path.Combine(Normalize(appData), "MusicBee");
            var suppliedStorage = storage == null ? null : Normalize(storage);
            string? host = musicBee == null ? null : Normalize(musicBee);

            // Plugins under the roaming profile identify storage, not a MusicBee executable.
            bool plugin = parent != null && Same(name, "Plugins");
            bool hostPlugin = plugin && HasMusicBee(parent);
            bool profilePlugin = plugin && !hostPlugin && Same(parent, roaming);
            if (hostPlugin) host ??= parent;
            string? storageHint = suppliedStorage ?? (profilePlugin ? parent : null);
            var settings = ReadSettings(localAppData, warnings);
            var matches = new List<Install>();
            foreach (var entry in settings.Installs)
            {
                bool matchesFolder = host != null ? Same(host, entry.MusicBee)
                    : storageHint != null ? Same(storageHint, entry.Storage)
                    : Same(program, entry.Truedat) || Same(program, entry.Tools);
                if (!matchesFolder) continue;

                // Tool and data folders may be created on first use. A disconnected
                // library remains visible, too. Only the host and storage must exist.
                var missing = new[] { entry.Storage, entry.MusicBee }
                    .FirstOrDefault(folder => folder != null && !Directory.Exists(folder));
                if (missing != null)
                    warnings.Add($"Skipped a locations.json entry because its folder is unavailable: {missing}");
                else
                    matches.Add(entry);
            }

            if (matches.Count > 1 && suppliedStorage != null)
            {
                var exact = matches.Where(e => Same(e.Storage, suppliedStorage)).ToList();
                if (exact.Count > 0) matches = exact;
            }
            bool ambiguous = matches.Count > 1;
            if (ambiguous)
                warnings.Add("Multiple installations match in locations.json: " +
                    string.Join(" | ", matches.Select(e => $"{e.MusicBee ?? e.Truedat} (storage {e.Storage}, data {e.Data})")));

            var match = matches.Count == 1 ? matches[0] : null;
            if (match != null && suppliedStorage != null && !Same(match.Storage, suppliedStorage))
            {
                // Mixing the caller's profile with another profile's data can target the wrong library.
                warnings.Add($"Ignoring locations.json storage {match.Storage} because the caller specified {suppliedStorage}.");
                match = null;
            }
            string? selected = suppliedStorage ?? match?.Storage;
            if (selected == null)
            {
                if (profilePlugin) selected = parent;
                else if (host != null)
                {
                    var portable = Path.Combine(host, "AppData");
                    selected = Directory.Exists(portable) ? portable : roaming;
                }
                else if (parent != null && (Same(name, "truedat") || Same(name, "tools")) &&
                    (File.Exists(Path.Combine(parent, "MusicBee3Settings.ini")) ||
                     (Same(Path.GetFileName(parent), "AppData") && HasMusicBee(Parent(parent)))))
                    selected = parent;
            }

            host ??= match?.MusicBee;
            if (host == null && match == null && selected != null)
            {
                var above = Parent(selected);
                if (HasMusicBee(above)) host = above;
            }

            string source = suppliedStorage != null ? "arguments" : match != null ? "locations.json"
                : selected != null ? "layout" : "legacy";
            string? Default(string folder) => selected == null ? null : Path.Combine(selected, folder);
            return new InstallationPaths(host, selected, match?.Truedat ?? Default("truedat"),
                match?.Tools ?? Default("tools"), match?.Data ?? Default("waxmatter"), settings.Downloads,
                source, match?.Libraries ?? [], warnings.ToArray(), ambiguous, match?.Fpcalc);
        }

        private static string? Parent(string path) =>
            Path.GetDirectoryName(path) is string parent && parent.Length != 0 ? Normalize(parent) : null;

        private static bool HasMusicBee(string? folder) =>
            folder != null && File.Exists(Path.Combine(folder, "MusicBee.exe"));

        private static Settings ReadSettings(string localAppData, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                warnings.Add("Local application data is unavailable. Cannot look for locations.json.");
                return new Settings(1, []);
            }
            var folder = Path.Combine(Normalize(localAppData), "halrad");
            var path = Path.Combine(folder, "locations.json");
            Settings settings = new(1, []);
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var saved = JsonSerializer.Deserialize<Settings>(stream, Json);
                if (saved == null || saved.Version != 1)
                    throw new JsonException("Expected locations.json version 1.");
                var entries = saved.Installs.Select(e => e == null ? throw new JsonException("Empty installation.") :
                    new Install(Normalize(e.Storage), Normalize(e.Truedat), Normalize(e.Tools), Normalize(e.Data),
                        e.Libraries.Select(Normalize).ToArray(), e.MusicBee == null ? null : Normalize(e.MusicBee),
                        e.Fpcalc == null ? null : Normalize(e.Fpcalc))).ToArray();
                settings = new Settings(1, entries, saved.Downloads == null ? null : Normalize(saved.Downloads));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                warnings.Add($"Cannot read {path}. {ex.Message}");
            }

            if (settings.Downloads != null) return settings;
            var oldPath = Path.Combine(folder, "catalogs.json");
            var downloads = SharedCatalogs.Folder(out var note, oldPath);
            if (downloads == null)
            {
                if (File.Exists(oldPath)) warnings.Add(note);
                return settings;
            }
            try { return settings with { Downloads = Normalize(downloads) }; }
            catch (ArgumentException ex)
            {
                warnings.Add($"Cannot use {oldPath}. {ex.Message}");
                return settings;
            }
        }
    }
}
