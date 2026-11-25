using Microsoft.VisualStudio.Threading;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace SolutionRunner.ToolWindows.Services
{
    internal static class ProjectWindowFocus
    {
        private const int restoreWindow = 9;

        internal static async Task ActivateAsync(ProjectProcesses project, CancellationToken cancellationToken)
        {
            await TaskScheduler.Default;
            var processIds = project.FindIds(cancellationToken: cancellationToken).ToArray();
            foreach (var processId in processIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var window = FindMainWindow(processId);
                if (window != IntPtr.Zero)
                {
                    BringToFront(window, cancellationToken);
                    return;
                }
            }

            var titles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var processId in processIds)
            {
                var console = await ReadConsoleAsync(processId, cancellationToken).ConfigureAwait(false);
                if (IsWindowVisible(console.Window))
                {
                    BringToFront(console.Window, cancellationToken);
                    return;
                }

                // A pseudoconsole has no visible HWND. Use only a project-specific title from that console.
                titles.UnionWith(console.Titles.Where(project.MatchesConsoleTitle));
            }

            if (titles.Count != 0)
            {
                var terminal = FindTerminalTab(titles, cancellationToken);
                if (terminal.Window != IntPtr.Zero)
                {
                    BringToFront(terminal.Window, cancellationToken, terminal.Tab);
                    return;
                }
            }

            throw new InvalidOperationException("No identifiable window or terminal tab was found.");
        }

        private static IntPtr FindMainWindow(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                var window = process.MainWindowHandle;
                GetWindowThreadProcessId(window, out uint windowProcessId);
                return windowProcessId == (uint)processId && IsWindowVisible(window) ? window : IntPtr.Zero;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                return IntPtr.Zero;
            }
        }

        private static async Task<(IntPtr Window, string[] Titles)> ReadConsoleAsync(int processId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tool = Path.Combine(Path.GetDirectoryName(typeof(ProjectWindowFocus).Assembly.Location), "tools", "SolutionRunner.ConsoleProbe.exe");
            using var probe = Process.Start(new ProcessStartInfo
            {
                FileName = tool,
                Arguments = processId.ToString(CultureInfo.InvariantCulture),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            });
            try
            {
                var result = await probe.StandardOutput.ReadToEndAsync().WithCancellation(cancellationToken).ConfigureAwait(false);
                var fields = result.Split('\n');
                if (fields.Length < 3 || !long.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long window))
                    return (IntPtr.Zero, []);

                var title = Encoding.UTF8.GetString(Convert.FromBase64String(fields[1]));
                var originalTitle = Encoding.UTF8.GetString(Convert.FromBase64String(fields[2]));
                return (new IntPtr(window), [title, originalTitle]);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try { probe.Kill(); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                throw;
            }
        }

        private static (IntPtr Window, SelectionItemPattern Tab) FindTerminalTab(HashSet<string> titles, CancellationToken cancellationToken)
        {
            var terminalPids = new HashSet<uint>();
            foreach (var process in Process.GetProcessesByName("WindowsTerminal"))
            {
                using (process)
                    terminalPids.Add((uint)process.Id);
            }

            var windows = new List<IntPtr>();
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out uint processId);
                if (terminalPids.Contains(processId) && IsWindowVisible(window))
                    windows.Add(window);
                return !cancellationToken.IsCancellationRequested;
            }, IntPtr.Zero);

            (IntPtr Window, SelectionItemPattern Tab) match = default;
            var tabItems = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
            foreach (var window in windows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (AutomationElement tab in AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, tabItems))
                    {
                        if (!titles.Contains(tab.Current.Name) || !tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
                            continue;

                        if (match.Window != IntPtr.Zero)
                            throw new InvalidOperationException("Several Windows Terminal tabs match this project.");
                        match = (window, (SelectionItemPattern)selection);
                    }
                }
                catch (ElementNotAvailableException)
                {
                    // The Terminal window or one of its tabs closed during the lookup.
                }
            }
            return match;
        }

        private static void BringToFront(IntPtr window, CancellationToken cancellationToken, SelectionItemPattern tab = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsWindowVisible(window))
                throw new InvalidOperationException("The window is no longer available.");

            var foreground = GetForegroundWindow();
            GetWindowThreadProcessId(foreground, out uint foregroundProcessId);
            using var visualStudio = Process.GetCurrentProcess();
            if (foreground != window && foregroundProcessId != (uint)visualStudio.Id)
                throw new InvalidOperationException("Visual Studio no longer has focus.");

            tab?.Select();
            cancellationToken.ThrowIfCancellationRequested();
            if (IsIconic(window))
                ShowWindowWithoutWaiting(window, restoreWindow);
            if (GetForegroundWindow() != window && !SetForegroundWindow(window))
                throw new InvalidOperationException("Windows could not activate the window.");
        }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll", EntryPoint = "ShowWindowAsync")]
        private static extern bool ShowWindowWithoutWaiting(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}
