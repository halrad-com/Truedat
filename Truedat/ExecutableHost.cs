using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Truedat
{
    // Bundled assemblies have no on-disk Location. Resources follow the install
    // directory, while child processes must use the actual (possibly renamed) EXE.
    internal static class ExecutableHost
    {
        internal static string BaseDirectory => AppContext.BaseDirectory;
        internal static string CurrentExecutablePath => RequireAppHost(Environment.ProcessPath);

        internal static string RequireAppHost(string? path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)
                || string.Equals(Path.GetFileName(path), "dotnet.exe", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path))
                throw new InvalidOperationException("This operation starts a child process. Run truedat.exe directly.");
            return path;
        }

        internal static ProcessStartInfo CreateStartInfo(IReadOnlyList<string> arguments, string workingDirectory)
        {
            var start = new ProcessStartInfo(CurrentExecutablePath)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            return start;
        }
    }
}
