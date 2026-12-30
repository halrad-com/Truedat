using System.Text.Json;
using System.Text.Json.Serialization;

namespace Diffycat;

internal record Issue([property: JsonRequired] string Scope, [property: JsonRequired] string Reason);
internal record CaptureInfo([property: JsonRequired] string Method, [property: JsonRequired] string HarnessVersion,
    [property: JsonRequired] string TruedatSha256, [property: JsonRequired] string[] AudioExtensions);

internal record Library(
    [property: JsonRequired] string Id, [property: JsonRequired] string Machine,
    [property: JsonRequired] string Root, [property: JsonRequired] DateTime CapturedUtc,
    [property: JsonRequired] string Coverage, [property: JsonRequired] int Count,
    [property: JsonRequired] Issue[] Issues, [property: JsonRequired] CaptureInfo Capture);

internal record Observation(
    [property: JsonRequired] string Path, [property: JsonRequired] string State,
    [property: JsonRequired] long? SizeBytes, [property: JsonRequired] DateTime? ModifiedUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Source = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

internal record Snapshot(
    [property: JsonRequired] string Kind, [property: JsonRequired] int Version,
    [property: JsonRequired] Library Library, [property: JsonRequired] Observation[] Rows);

internal record Row(string Id, string Library, string Path, string State, long? SizeBytes, DateTime? ModifiedUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);
internal record AudioGroup(string Source, string Sha256, string[] Members);
internal record PathGroup(string[] Members);
internal record Conflict(string Reason, string[] Members);
internal record ReportLibrary : Library
{
    public string InventorySha256 { get; }
    public bool AbsenceProvable { get; }

    public ReportLibrary(Snapshot input, string digest) : base(input.Library)
    {
        InventorySha256 = digest;
        AbsenceProvable = Coverage == "complete" && !input.Rows.Any(r => r.State == "unknown");
    }
}
internal record Report(string Kind, int Version, ReportLibrary[] Libraries, Row[] Rows,
    PathGroup[] PathGroups, AudioGroup[] AudioGroups, Conflict[] Conflicts);

internal static class Format
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string Json<T>(T document) => JsonSerializer.Serialize(document, Options).ReplaceLineEndings("\n");
    public static Snapshot Parse(byte[] bytes) => Parse(new System.Text.UTF8Encoding(false, true).GetString(bytes));

    public static string OrdinaryPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)
            || full.StartsWith(@"\??\", StringComparison.Ordinal) || full.AsSpan(2).Contains(':'))
            throw new InvalidDataException("Use an ordinary path without device syntax or alternate streams.");
        return full;
    }

    public static void Write<T>(string path, T document)
    {
        path = OrdinaryPath(path);
        var bytes = System.Text.Encoding.UTF8.GetBytes(Json(document));
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
    }

    public static Snapshot Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            CheckNames(doc.RootElement);
            var inventory = doc.Deserialize<Snapshot>(Options) ?? throw new InvalidDataException("Null inventory.");
            Validate(inventory);
            return inventory;
        }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid inventory JSON at {ex.Path ?? "root"}.", ex); }
    }

    public static void CheckNames(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckNames(item);
        if (value.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (!names.Add(field.Name)) throw new InvalidDataException("Duplicate JSON property.");
            CheckNames(field.Value);
        }
    }

    // Truedat's folder scan allowlist without .mpa. Part of the inventory format: a saved inventory must hold exactly
    // this list, so a change here refuses every inventory made before it.
    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".m4b", ".aac", ".flac", ".ogg", ".oga", ".opus",
        ".wma", ".wav", ".aiff", ".aif", ".ape", ".mpc", ".wv"
    };

    public static bool IsAudio(string path) => Audio.Contains(Path.GetExtension(path));
    public static string[] Extensions => Audio.Order(StringComparer.Ordinal).ToArray();
    private static readonly HashSet<string> Companions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".pdf", ".txt", ".md", ".log", ".ini",
        ".nfo", ".cue", ".lrc", ".m3u", ".m3u8", ".pls", ".sfv", ".md5", ".xml", ".json", ".db"
    };
    public static bool IsCompanion(string path) => Companions.Contains(Path.GetExtension(path));
    public static string Digest(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    public static bool IsDigest(string? sha) => sha is { Length: 64 } && sha.All(char.IsAsciiHexDigit);
    public static bool Compatible(string path, string? source, string? sha) =>
        IsAudio(path) && IsDigest(sha)
        && source == (path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ? "flac-frames" : "invariant");

    private static bool Label(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    private static bool Relative(string path) => Label(path) && !path.Contains(':')
        && path.Split('/', '\\').All(part => part is not ("" or "." or ".."));
    private static bool Utc(DateTime? value) => value is { Kind: DateTimeKind.Utc } && value != DateTime.MinValue;

    public static void Validate(Snapshot input)
    {
        var lib = input.Library;
        if (input.Kind != "diffycat.inventory" || input.Version != 1 || lib is null ||
            !Label(lib.Id) || !Label(lib.Root) || !Label(lib.Machine) || !Utc(lib.CapturedUtc) ||
            input.Rows is null || lib.Count != input.Rows.Length || lib.Issues is null ||
            lib.Capture is not { Method: "fresh-stream", AudioExtensions: not null } ||
            !Label(lib.Capture.HarnessVersion) || !IsDigest(lib.Capture.TruedatSha256) ||
            !lib.Capture.AudioExtensions.Order(StringComparer.Ordinal).SequenceEqual(Extensions) ||
            lib.Coverage is not ("complete" or "partial" or "unavailable") ||
            (lib.Coverage == "complete") != (lib.Issues.Length == 0) ||
            (lib.Coverage == "unavailable" && lib.Count != 0) ||
            lib.Issues.Any(i => i is null || (i.Scope != "." && !Relative(i.Scope)) || !Label(i.Reason)))
            throw new InvalidDataException("Invalid inventory header, coverage, issues or file count.");

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in input.Rows)
        {
            if (item is null || !Relative(item.Path) || !paths.Add(item.Path) ||
                item.SizeBytes < 0 || (item.ModifiedUtc != null && !Utc(item.ModifiedUtc)) ||
                (item.State != "unknown" && (item.Reason != null || item.ModifiedUtc == null)) ||
                (item.State != "verified" && (item.Source != null || item.Sha256 != null)))
                throw new InvalidDataException("Invalid or duplicate observation.");
            bool valid = item.State switch
            {
                "verified" => item.SizeBytes > 0 && Compatible(item.Path, item.Source, item.Sha256),
                "zeroLength" => item.SizeBytes == 0,
                "companion" => item.SizeBytes > 0 && IsCompanion(item.Path),
                "unknown" => Label(item.Reason),
                _ => false
            };
            if (!valid) throw new InvalidDataException("Invalid observation state or stream evidence.");
        }
    }
}
