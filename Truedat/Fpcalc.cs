using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Truedat
{
    /// <summary>The Chromaprint fingerprint of a file, from <c>fpcalc.exe</c> when it is found beside truedat. Optional: with no
    /// fpcalc nothing is computed and nothing is said. The call is the one MusicBrainz Picard makes
    /// (<c>fpcalc -json -length 120</c>), so the fingerprint is the one an AcoustID lookup would send. truedat sends nothing.</summary>
    internal static class Fpcalc
    {
        /// <summary>Seconds of audio fingerprinted, from the start of the file.</summary>
        internal const int LengthSec = 120;
        internal const string ExeName = "fpcalc.exe";
        const int TimeoutMs = 60000;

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

        /// <summary>The version number in the first line of <c>fpcalc -version</c>; "unknown" when there is none.</summary>
        internal static string ParseVersion(string? versionOutput)
        {
            var m = Regex.Match(versionOutput ?? "", @"version\s+(\d+(?:\.\d+)*)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : "unknown";
        }

        internal static string ProducerVersionOf(string toolVersion) => toolVersion + ";len" + LengthSec.ToString(CultureInfo.InvariantCulture);

        static readonly Lazy<string?> _path = new Lazy<string?>(() =>
        {
            foreach (var dir in new[] { AppDomain.CurrentDomain.BaseDirectory, Environment.CurrentDirectory })
            {
                try { var p = System.IO.Path.Combine(dir, ExeName); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        });

        /// <summary>Where fpcalc is, or null: beside truedat, then the current folder. Looked up once.</summary>
        internal static string? Path => _path.Value;

        static readonly Lazy<string> _producerVersion = new Lazy<string>(() =>
        {
            string? output = Path == null ? null : Exec(Path, "-version", out _);
            return ProducerVersionOf(ParseVersion(output));
        });

        /// <summary>Runs fpcalc on one file. Null, with the reason, when there is no fpcalc or it gave no fingerprint.</summary>
        internal static Result? Run(string file, out string? error)
        {
            error = null;
            var exe = Path;
            if (exe == null) { error = ExeName + " not found"; return null; }
            string? output = Exec(exe, "-json -length " + LengthSec.ToString(CultureInfo.InvariantCulture) + " " + PathHelper.QuoteArg(file), out error);
            if (output == null) return null;
            var r = Parse(output, _producerVersion.Value);
            if (r == null) error = error ?? "no fingerprint in the output";
            return r;
        }

        /// <summary>Standard output of one run; null with the reason when it could not start, timed out or exited non-zero.</summary>
        static string? Exec(string exe, string arguments, out string? error)
        {
            error = null;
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
                    if (p.ExitCode != 0) { error = "exit " + p.ExitCode + (stderr.Length > 0 ? ": " + stderr.ToString().Trim() : ""); return null; }
                    return text;
                }
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }
    }
}
