using System;
using System.IO;
using System.Text.Json;

namespace Truedat
{
    /// <summary>The one folder catalog downloads are kept in, shared by every tool that downloads or reads them.
    /// The folder is named in one small note,
    /// <c>%LOCALAPPDATA%\halrad\catalogs.json</c> = <c>{ "catalogFolder": "..." }</c>, written by the tool that downloads
    /// and read by the rest. truedat only reads it: it downloads nothing. A missing or unreadable note names no folder,
    /// and truedat looks where it always has.</summary>
    internal static class SharedCatalogs
    {
        internal const string FolderKey = "catalogFolder";

        /// <summary>The shared note, or null when this process has no local application data folder.</summary>
        internal static string? NotePath
        {
            get
            {
                string app = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return string.IsNullOrEmpty(app) ? null : Path.Combine(app, "halrad", "catalogs.json");
            }
        }

        /// <summary>The shared catalog folder the note names, or null. <paramref name="note"/> says why there is none, or
        /// where the folder came from; it is for the startup line and the log, never an error.</summary>
        internal static string? Folder(out string note, string? notePath = null)
        {
            var path = notePath ?? NotePath;
            if (path == null) { note = "no local application data folder"; return null; }
            if (!File.Exists(path)) { note = $"no shared catalog folder named ({path} not present)"; return null; }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(FolderKey, out var v)
                    && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                {
                    note = $"named in {path}";
                    return v.GetString();
                }
                note = $"{path} names no {FolderKey}";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException
                || ex is InvalidOperationException)   // a string in it that is not text
            {
                note = $"{path} could not be read ({ex.Message})";
            }
            return null;
        }
    }
}
