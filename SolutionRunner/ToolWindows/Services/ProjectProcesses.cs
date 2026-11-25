using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Xml;

namespace SolutionRunner.ToolWindows.Services
{
    internal sealed class ProjectProcesses
    {
        private static readonly object hostGate = new();
        private static readonly TimeSpan hostQueryTimeout = TimeSpan.FromSeconds(3);
        private static readonly int visualStudioProcessId = GetCurrentProcessId();
        private static Dictionary<int, string[]> hostArguments = [];
        private static DateTime nextHostRefresh;
        private readonly string projectDirectory;
        private readonly string targetPath;
        private readonly HashSet<string> outputNames;

        internal ProjectProcesses(string projectPath, string target, string assemblyName)
        {
            projectDirectory = Path.GetDirectoryName(projectPath);
            if (!string.IsNullOrWhiteSpace(target) && Path.IsPathRooted(target))
                targetPath = Path.GetFullPath(target);

            outputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.GetFileNameWithoutExtension(projectPath)
            };
            if (!string.IsNullOrWhiteSpace(assemblyName))
                outputNames.Add(assemblyName);
            if (targetPath != null)
                outputNames.Add(Path.GetFileNameWithoutExtension(targetPath));
        }

        internal bool HasBuildOutput => targetPath != null && File.Exists(targetPath);

        internal HashSet<int> FindIds(bool refreshHosts = false, CancellationToken cancellationToken = default)
        {
            var matches = new HashSet<int>();
            VisitMatches(process => matches.Add(process.Id), refreshHosts, cancellationToken);
            return matches;
        }

        internal bool MatchesConsoleTitle(string title)
        {
            var value = title.Trim().Trim('"');
            int separator = Math.Max(value.LastIndexOf('\\'), value.LastIndexOf('/'));
            var name = value.Substring(separator + 1);
            return outputNames.Contains(name)
                || ((name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    && outputNames.Contains(name.Substring(0, name.Length - 4)));
        }

        internal void Stop(CancellationToken cancellationToken)
        {
            Exception failure = null;
            VisitMatches(process =>
            {
                try
                {
                    if (process.HasExited)
                        return;

                    cancellationToken.ThrowIfCancellationRequested();
                    process.Kill();
                    if (!process.WaitForExit(5000))
                        throw new TimeoutException($"Process {process.Id} did not exit within five seconds.");
                }
                catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && process.HasExited)
                {
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException)
                {
                    failure ??= error;
                }
            }, refreshHosts: true, cancellationToken);
            if (failure != null)
                throw new InvalidOperationException(failure.Message, failure);
        }

        private void VisitMatches(Action<Process> visit, bool refreshHosts, CancellationToken cancellationToken = default)
        {
            foreach (var name in outputNames.Concat(["dotnet", "iisexpress"]).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (process.Id != visualStudioProcessId && BelongsToProject(process, name, refreshHosts))
                            visit(process);
                    }
                }
            }
        }

        private bool BelongsToProject(Process process, string processName, bool refreshHosts)
        {
            try
            {
                if (processName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    var args = GetHostArguments(process.Id, refreshHosts);
                    int assemblyIndex = args.Length > 1 && args[1] == "exec" ? 2 : 1;
                    return args.Length > assemblyIndex && MatchesOutput(args[assemblyIndex], ".dll");
                }
                if (processName.Equals("iisexpress", StringComparison.OrdinalIgnoreCase))
                    return MatchesIisSite(GetHostArguments(process.Id, refreshHosts));

                return MatchesOutput(process.MainModule?.FileName, ".exe");
            }
            catch (ManagementException) when (!refreshHosts)
            {
                return false;
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception
                or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or XmlException)
            {
                return false;
            }
        }

        private bool MatchesOutput(string path, string extension)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)
                || !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                return false;

            var fullPath = Path.GetFullPath(path);
            if (targetPath != null && string.Equals(fullPath, Path.ChangeExtension(targetPath, extension), StringComparison.OrdinalIgnoreCase))
                return true;

            // The project-local bin directory also covers other configurations/frameworks.
            return outputNames.Contains(Path.GetFileNameWithoutExtension(fullPath))
                && (string.Equals(Path.GetDirectoryName(fullPath), projectDirectory, StringComparison.OrdinalIgnoreCase)
                    || fullPath.StartsWith(Path.Combine(projectDirectory, "bin") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        private bool MatchesIisSite(string[] args)
        {
            var directPath = GetOption(args, "/path:");
            if (directPath != null)
                return IsProjectDirectory(directPath);

            var configPath = GetOption(args, "/config:");
            if (configPath == null)
                configPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "IISExpress", "config", "applicationhost.config");
            if (!Path.IsPathRooted(configPath) || !File.Exists(configPath))
                return false;

            var document = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(configPath))
                document.Load(reader);
            var siteName = GetOption(args, "/site:");
            var siteId = GetOption(args, "/siteid:");
            var site = document.SelectNodes("/configuration/system.applicationHost/sites/site").OfType<XmlElement>()
                .FirstOrDefault(item => (siteName == null || string.Equals(item.GetAttribute("name"), siteName, StringComparison.OrdinalIgnoreCase))
                    && (siteId == null || item.GetAttribute("id") == siteId));
            var directory = (site?.SelectSingleNode("application[@path='/']/virtualDirectory[@path='/']") as XmlElement)?.GetAttribute("physicalPath");
            return IsProjectDirectory(directory);
        }

        private bool IsProjectDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            var expanded = Environment.ExpandEnvironmentVariables(path);
            return Path.IsPathRooted(expanded) && string.Equals(
                Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                projectDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }

        private static string GetOption(IEnumerable<string> args, string prefix) =>
            args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?.Substring(prefix.Length);

        private static string[] GetHostArguments(int processId, bool refresh)
        {
            if (refresh)
            {
                using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {processId}");
                searcher.Options.Timeout = hostQueryTimeout;
                using var results = searcher.Get();
                using var process = results.Cast<ManagementObject>().FirstOrDefault();
                return ParseArguments(process?["CommandLine"] as string);
            }

            lock (hostGate)
            {
                // All project rows can reuse one WMI snapshot. Stop checks the hosts again before terminating them.
                if (DateTime.UtcNow >= nextHostRefresh)
                {
                    using var searcher = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'dotnet.exe' OR Name = 'iisexpress.exe'");
                    searcher.Options.Timeout = hostQueryTimeout;
                    using var results = searcher.Get();
                    var snapshot = new Dictionary<int, string[]>();
                    foreach (ManagementBaseObject process in results)
                    {
                        using (process)
                            snapshot[(int)(uint)process["ProcessId"]] = ParseArguments(process["CommandLine"] as string);
                    }
                    hostArguments = snapshot;
                    nextHostRefresh = DateTime.UtcNow.AddMilliseconds(500);
                }
                return hostArguments.TryGetValue(processId, out var args) ? args : [];
            }
        }

        private static string[] ParseArguments(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
                return [];

            var argv = CommandLineToArgvW(commandLine, out var count);
            if (argv == IntPtr.Zero)
                return [];

            try
            {
                return Enumerable.Range(0, count)
                    .Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size))).ToArray();
            }
            finally
            {
                LocalFree(argv);
            }
        }

        private static int GetCurrentProcessId()
        {
            using var process = Process.GetCurrentProcess();
            return process.Id;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
