using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Truedat
{
    /// <summary>The Chromaprint fingerprint of a file, from <c>fpcalc.exe</c> when it is found (<see cref="Path"/>). Optional: with no
    /// fpcalc nothing is computed and nothing is said. The call is the one MusicBrainz Picard makes
    /// (<c>fpcalc -json -length 120</c>), so the fingerprint is the one an AcoustID lookup would send. truedat sends nothing.</summary>
    internal static class Fpcalc
    {
        /// <summary>Seconds of audio fingerprinted, from the start of the file.</summary>
        internal const int LengthSec = 120;
        internal const string ExeName = "fpcalc.exe";
        const int TimeoutMs = 60000;
        /// <summary>A file shorter than this gets no fingerprint and is not counted as lacking one.</summary>
        internal const int MinSec = 5;
        /// <summary>What fpcalc exits with when it met bad data after it had some of the fingerprint.</summary>
        const int BadDataExit = 3;

        internal sealed class Result
        {
            public string Fingerprint = "";
            /// <summary>The file's length as fpcalc reports it, in seconds: the whole file, not the part fingerprinted.</summary>
            public double DurationSec;
            /// <summary>The tool's version and the length asked for, e.g. <c>1.6.0;len120</c>.</summary>
            public string ProducerVersion = "";
        }

        /// <summary>fpcalc's JSON output to a result; null when it is not that.</summary>
        internal static Result? Parse(string? json, string producerVersion)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using (var doc = JsonDocument.Parse(json!))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return null;
                    if (!root.TryGetProperty("fingerprint", out var fp) || fp.ValueKind != JsonValueKind.String) return null;
                    string text = fp.GetString() ?? "";
                    if (text.Length == 0) return null;
                    double sec = root.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                    return new Result { Fingerprint = text, DurationSec = sec, ProducerVersion = producerVersion };
                }
            }
            catch (JsonException) { return null; }
        }

        /// <summary>Seconds of sound a fingerprint covers, from the count of items in its header. An item is one step of 1365 samples
        /// at 11025 Hz; the first takes 4096 samples and 18 more steps.</summary>
        internal static double CoveredSec(string fingerprint)
        {
            if (fingerprint.Length < 6) return 0;
            try
            {
                var b = Convert.FromBase64String(fingerprint.Substring(0, 6).Replace('-', '+').Replace('_', '/') + "==");
                int items = (b[1] << 16) | (b[2] << 8) | b[3];
                return items == 0 ? 0 : ((items + 18) * 1365.0 + 4096) / 11025;
            }
            catch (FormatException) { return 0; }
        }

        /// <summary>What one run gave: the fingerprint, or null with the reason. fpcalc ends with an error for any bad data, also
        /// when it is junk after the end of the sound and the fingerprint is whole. One that stops at the damage is not kept,
        /// because it would not match the same recording whole.</summary>
        internal static Result? Judge(string? output, int exit, string said, string producerVersion, out string? why)
        {
            why = null;
            said = said.Replace("ERROR: ", "").Trim();
            var r = exit == 0 || exit == BadDataExit ? Parse(output, producerVersion) : null;
            if (r == null)
            {
                why = said.Contains("Empty fingerprint") ? "under 3 seconds of sound could be read" : "could not be read" + (said.Length > 0 ? ": " + said : "");
                return null;
            }
            if (exit == 0) return r;
            double covered = CoveredSec(r.Fingerprint), whole = r.DurationSec > 0 ? Math.Min(r.DurationSec, LengthSec) : LengthSec;
            if (covered >= whole - 2) return r;
            why = "bad data at " + TimeSpan.FromSeconds(covered).ToString(@"m\:ss", CultureInfo.InvariantCulture);
            return null;
        }

        /// <summary>The version number in the first line of <c>fpcalc -version</c>; "unknown" when there is none.</summary>
        internal static string ParseVersion(string? versionOutput)
        {
            var m = Regex.Match(versionOutput ?? "", @"version\s+(\d+(?:\.\d+)*)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : "unknown";
        }

        internal static string ProducerVersionOf(string toolVersion) => toolVersion + ";len" + LengthSec.ToString(CultureInfo.InvariantCulture);

        static readonly Lazy<string?> _path = new Lazy<string?>(Program.FindFpcalc);

        /// <summary>Where fpcalc is, or null: the MusicBee folder truedat is under, then beside truedat, then the folders of PATH (<see cref="Program.FindFpcalc"/>). Looked up once.</summary>
        internal static string? Path => _path.Value;

        static readonly Lazy<string> _producerVersion = new Lazy<string>(() =>
        {
            string? output = Path == null ? null : Exec(Path, "-version", out _, out _);
            return ProducerVersionOf(ParseVersion(output));
        });

        /// <summary>Runs fpcalc on one file. Null, with the reason, when there is no fpcalc or it gave no fingerprint.</summary>
        internal static Result? Run(string file, out string? error)
        {
            error = null;
            var exe = Path;
            if (exe == null) { error = ExeName + " not found"; return null; }
            string? output = Exec(exe, "-json -length " + LengthSec.ToString(CultureInfo.InvariantCulture) + " " + PathHelper.QuoteArg(file), out int exit, out error);
            return output == null ? null : Judge(output, exit, error ?? "", _producerVersion.Value, out error);
        }

        /// <summary>Standard output of one run, with its exit code and what it wrote to standard error; null with the reason when it
        /// could not start or timed out.</summary>
        static string? Exec(string exe, string arguments, out int exit, out string? error)
        {
            error = null; exit = -1;
            try
            {
                var psi = new ProcessStartInfo(exe, arguments)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) { error = "could not start " + ExeName; return null; }
                    Program.PrepareChildProcess(p);
                    var stderr = new StringBuilder();
                    p.ErrorDataReceived += (_, e) => { if (e.Data != null && stderr.Length < 2000) stderr.AppendLine(e.Data); };
                    p.BeginErrorReadLine();
                    var stdout = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(TimeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        error = "timed out after " + (TimeoutMs / 1000) + " s";
                        return null;
                    }
                    p.WaitForExit();
                    string text = stdout.Result;
                    exit = p.ExitCode;
                    if (stderr.Length > 0) error = stderr.ToString().Trim();
                    return text;
                }
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }
    }
}
