using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Truedat
{
    internal static class RuntimeCompatibilitySelfTest
    {
        // A single-file publication needs only its apphost. An ordinary SDK build also
        // needs the managed entry point, runtime metadata and package assemblies.
        internal static string CopyHost(string directory, string? name = null)
        {
            var exe = ExecutableHost.CurrentExecutablePath;
            var copy = Path.Combine(directory, name ?? Path.GetFileName(exe));
            File.Copy(exe, copy);
            foreach (var file in new[] { "truedat.runtimeconfig.json", "truedat.deps.json", "truedat.dll", "TagLibSharp.dll" })
            {
                var source = Path.Combine(ExecutableHost.BaseDirectory, file);
                if (File.Exists(source)) File.Copy(source, Path.Combine(directory, file));
            }
            return copy;
        }

        internal static void Run(Action<bool, string> assert)
        {
            const string path = @"C:\Música\café.mp3";
            string garbled = Encoding.GetEncoding(437).GetString(Encoding.UTF8.GetBytes(path));
            assert(Program.TryReconstructFromCp437(garbled, out var fixedPath) && fixedPath == path,
                "runtime: CP437 console bytes recover the UTF-8 path");
            assert(!Program.TryReconstructFromCp437("東京", out var original) && original == "東京",
                "runtime: a path outside CP437 is left intact");
            assert(!Program.TryReconstructFromCp437("é", out var invalid) && invalid == "é",
                "runtime: invalid UTF-8 bytes are not silently replaced");
            assert(Encoding.GetEncoding(28591).GetString(new byte[] { 0x41, 0x80, 0xe9, 0xff }) == "A\u0080éÿ",
                "runtime: Latin-1 tag bytes retain their code points");
            assert(typeof(Program).Assembly.GetManifestResourceInfo("Truedat.Store.Schema.v8.sql") != null,
                "runtime: the current store schema is embedded");

            var fractional = TimeSpan.FromTicks(340648333);
            assert(Program.TagDurationMilliseconds(fractional, fromAsf: false) == 34065
                && Program.TagDurationMilliseconds(TimeSpan.FromTicks(340645000), fromAsf: false) == 34065
                && Program.TagDurationMilliseconds(TimeSpan.FromTicks(340644999), fromAsf: false) == 34064,
                "runtime: fractional MP3 durations round to the same fingerprint milliseconds as Framework 4.8");
            assert(Program.TagDurationMilliseconds(fractional, fromAsf: true) == 34064,
                "runtime: ASF durations measured directly in ticks keep their original truncation");

            // The thousandth track with one name gets a suffix made from its title; the same library must give the same names on every run.
            var taken = new System.Collections.Generic.HashSet<string>();
            string last = "";
            for (int i = 0; i < 1000; i++) last = PathSanitizer.BuildTrackPath(@"C:\out", "Artist", "Album", 1, "Same Name", taken);
            assert(Path.GetFileName(last) == "01 Same Name_16c61a59.mp3" && taken.Count == 1000,
                $"runtime: a synthesized name's hash suffix is the same in every process ({Path.GetFileName(last)})");

            bool rejected = false;
            try { ExecutableHost.RequireAppHost(@"C:\dotnet\dotnet.exe"); }
            catch (InvalidOperationException ex) { rejected = ex.Message.Contains("truedat.exe"); }
            assert(rejected, "runtime: self-launch through dotnet.exe directs the user to the apphost");

            var root = Directory.CreateDirectory(Path.Combine(SelfTestTemp.Root, "host-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var install = Directory.CreateDirectory(Path.Combine(root, "Música 日本")).FullName;
                var cwd = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
                var copy = CopyHost(install, "scan music.exe");
                string[] tokens = { "--fixup", path, "--moods", @"C:\two words\m.json" };
                var info = ExecutableHost.CreateStartInfo(tokens, cwd);
                assert(!info.UseShellExecute && info.FileName == Environment.ProcessPath && info.WorkingDirectory == cwd
                    && info.ArgumentList.SequenceEqual(tokens), "runtime: self-launch keeps each argument intact");
                info = ExecutableHost.CreateStartInfo(new[] { "--config", "smfm", "false" }, cwd);
                info.FileName = copy;
                info.CreateNoWindow = true;
                using var child = Process.Start(info);
                assert(child != null && child.WaitForExit(30000) && child.ExitCode == 0
                    && File.Exists(Path.Combine(install, TruedatConfig.FileName)) && !File.Exists(Path.Combine(cwd, TruedatConfig.FileName)),
                    "runtime: renamed apphost writes private config beside itself when started elsewhere");
                var tool = Path.Combine(install, "probe.exe");
                File.WriteAllBytes(tool, Array.Empty<byte>());
                assert(Program.FindToolIn("probe.exe", install, null, cwd) == tool, "runtime: tool lookup honors the install directory");
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
