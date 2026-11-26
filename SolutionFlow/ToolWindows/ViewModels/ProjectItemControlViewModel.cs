// Modified for the SolutionFlow fork.
using CommunityToolkit.Mvvm.Input;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SolutionFlow.ToolWindows.Models;
using SolutionFlow.ToolWindows.Services;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SolutionFlow.ToolWindows.ViewModels
{
    public class ProjectItemControlViewModel : System.IAsyncDisposable
    {
        public IAsyncRelayCommand StartProjectCommand { get; }
        public IAsyncRelayCommand RestartProjectCommand { get; }
        public IAsyncRelayCommand AttachProjectCommand { get; }
        public IAsyncRelayCommand DetachProjectCommand { get; }
        public IAsyncRelayCommand StopProjectCommand { get; }
        public IAsyncRelayCommand FocusProjectWindowCommand { get; }
        public IAsyncRelayCommand TryActivateProjectCommand { get; }
        public IRelayCommand MoveProjectUpCommand { get; }
        public IRelayCommand MoveProjectDownCommand { get; }
        public IRelayCommand ToggleProjectVisibilityCommand { get; }
        private Task pollProcessesTask;
        private CancellationTokenSource processStatusCheckCancellationTokenSource;
        private readonly SolutionFlowWindowControlViewModel runner;
        private volatile ProjectProcesses projectProcesses;
        private volatile bool awaitingLaunchDetection;
        private bool disposed;
        public const int normalCheckProcessStatusDelay = 10000;
        public const int fastCheckProcessStatusDelay = 250;
        private const int launchMonitorTimeoutMilliseconds = 5000;
        internal static readonly TimeSpan stopTimeout = TimeSpan.FromSeconds(8);
        // The ProjectDebugger rule uses this command for the .NET launch-profile menu.
        private static readonly Guid launchProfileCommandGroup = new("568ABDF7-D522-474D-9EED-34B5E5095BA5");
        private const uint launchProfileCommandId = 0x100;
        private Community.VisualStudio.Toolkit.OutputWindowPane output = null;
        private NamedPipeClientStream pipeClient = null;
        private readonly string[] logWarnKeywords = ["|warn", "| warn", "|warning", "| warning"];
        private readonly string[] logErrorKeywords = ["|error", "| error", "|fatal", "| fatal"];

        private ProjectModel projectItem;
        public ProjectModel ProjectItem
        {
            get => projectItem;
            set
            {
                projectItem = value;
                if (value.IsLaunchable)
                {
                    projectProcesses = new ProjectProcesses(value.SolutionProject.FullPath, null, null);
                    ReStartCheckProcessStatus(normalCheckProcessStatusDelay);
                }

                ProjectItem.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(projectItem.IsRunning) ||
                        args.PropertyName == nameof(projectItem.IsDebugging) ||
                        args.PropertyName == nameof(projectItem.IsStartingOrStopping))
                    {
                        if (!CanStopProject)
                            FocusProjectWindowCommand.Cancel();
                        NotifyExecutionCommands();
                    }
                };
            }
        }

        internal ProjectItemControlViewModel(SolutionFlowWindowControlViewModel runner)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.runner = runner;
            StartProjectCommand = new AsyncRelayCommand(token => StartProjectAsync(restart: false, token), () => CanStartProject);
            RestartProjectCommand = new AsyncRelayCommand(token => StartProjectAsync(restart: true, token), () => CanOperate && CanStopProject);
            AttachProjectCommand = new AsyncRelayCommand(token => ChangeDebuggerAsync(attach: true, token), () => CanOperate && CanStopProject && !ProjectItem.IsDebugging);
            DetachProjectCommand = new AsyncRelayCommand(token => ChangeDebuggerAsync(attach: false, token), () => CanOperate && CanStopProject && ProjectItem.IsDebugging);
            StopProjectCommand = new AsyncRelayCommand(StopProjectAsync, () => CanOperate && CanStopProject);
            FocusProjectWindowCommand = new AsyncRelayCommand(FocusProjectWindowAsync, () => CanOperate && CanStopProject);
            TryActivateProjectCommand = new AsyncRelayCommand(TryActivateProjectAsync);
            MoveProjectUpCommand = runner.CreateMoveCommand(this, -1);
            MoveProjectDownCommand = runner.CreateMoveCommand(this, 1);
            ToggleProjectVisibilityCommand = new RelayCommand(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!disposed && runner.CanSelectSequenceProfile)
                    ProjectItem.IsHidden = !ProjectItem.IsHidden;
            }, () => !disposed && runner.CanSelectSequenceProfile);
        }

        private bool CanOperate => !disposed && runner.CanOperateProjects;

        internal void NotifyExecutionCommands()
        {
            StartProjectCommand.NotifyCanExecuteChanged();
            RestartProjectCommand.NotifyCanExecuteChanged();
            AttachProjectCommand.NotifyCanExecuteChanged();
            DetachProjectCommand.NotifyCanExecuteChanged();
            StopProjectCommand.NotifyCanExecuteChanged();
            FocusProjectWindowCommand.NotifyCanExecuteChanged();
        }

        private async Task StartProjectAsync(bool restart, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanOperate || (restart ? !CanStopProject : !CanStartProject))
                return;

            var debug = ProjectItem.LaunchWithDebugger;
            var profile = ProjectItem.SelectedProfile?.Name;
            ProjectItem.IsStartingOrStopping = true;
            bool launched = false;
            try
            {
                if (restart)
                    await StopProcessesAsync(cancellationToken);
                else if (!await BuildForLaunchAsync(cancellationToken))
                    return;

                if (!CanOperate)
                    return;

                await LaunchAsync(debug, profile, cancellationToken);
                launched = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                var runnerOutput = SolutionFlowWindowControlViewModel.Output;
                await runnerOutput.WriteLineAsync($"Could not {(restart ? "restart" : "start")} {ProjectItem.ProjectName}: {error.Message}");
                await runnerOutput.ActivateAsync();
            }
            finally
            {
                if (!launched)
                    ProjectItem.IsStartingOrStopping = false;
            }
        }

        internal async Task<bool> BuildForLaunchAsync(CancellationToken cancellationToken)
        {
            await runner.LaunchPreparationGate.WaitAsync(cancellationToken);
            try
            {
                var dte = await VS.GetRequiredServiceAsync<DTE, DTE2>();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                ProjectItem.HaveBuildError = false;
                ProjectItem.NumberOfErrors = 0;
                ProjectItem.NumberOfWarnings = 0;

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode)
                {
                    await RefreshProcessIdentityAsync(await GetActiveProjectConfigurationAsync(cancellationToken));
                    if (await Task.Run(() => projectProcesses.HasBuildOutput, cancellationToken))
                    {
                        await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Using the existing build for {ProjectItem.ProjectName} while debugging is active.");
                        return true;
                    }
                }

                await SolutionFlowWindowControlViewModel.WaitForBuildStateAsync(dte, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                bool success = await ProjectItem.SolutionProject.BuildAsync(BuildAction.Build);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ProjectItem.HaveBuildError = !success;
                return success;
            }
            finally
            {
                runner.LaunchPreparationGate.Release();
            }
        }

        private async Task<IVsProjectCfg> GetActiveProjectConfigurationAsync(CancellationToken cancellationToken)
        {
            var buildManager = await VS.GetRequiredServiceAsync<SVsSolutionBuildManager, IVsSolutionBuildManager>();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            ProjectItem.SolutionProject.GetItemInfo(out var hierarchy, out _, out _);
            var projectConfiguration = new IVsProjectCfg[1];
            ErrorHandler.ThrowOnFailure(buildManager.FindActiveProjectCfg(IntPtr.Zero, IntPtr.Zero, hierarchy, projectConfiguration));
            return projectConfiguration[0];
        }

        private static T GetConfigurationInterface<T>(IVsProjectCfg configuration) where T : class
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (configuration is T direct)
                return direct;

            if (configuration is IVsProjectCfg2 provider)
            {
                var interfaceId = typeof(T).GUID;
                if (ErrorHandler.Succeeded(provider.get_CfgType(ref interfaceId, out var pointer)) && pointer != IntPtr.Zero)
                {
                    try
                    {
                        return Marshal.GetObjectForIUnknown(pointer) as T;
                    }
                    finally
                    {
                        Marshal.Release(pointer);
                    }
                }
            }

            return null;
        }

        private async Task RefreshProcessIdentityAsync(IVsProjectCfg configuration)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            try
            {
                var project = ProjectItem.SolutionProject;
                var target = await project.GetAttributeAsync("TargetPath");
                var assemblyName = await project.GetAttributeAsync("AssemblyName");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (string.IsNullOrWhiteSpace(target) && configuration is IVsProjectCfg2 outputs
                    && ErrorHandler.Succeeded(outputs.OpenOutputGroup("Built", out var group)) && group is IVsOutputGroup2 built
                    && ErrorHandler.Succeeded(built.get_KeyOutputObject(out var keyOutput)) && keyOutput != null
                    && ErrorHandler.Succeeded(keyOutput.get_DeploySourceURL(out var source))
                    && Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile)
                    target = uri.LocalPath;

                projectProcesses = new ProjectProcesses(project.FullPath, target, assemblyName);
            }
            catch (Exception error) when (error is COMException or IOException or ArgumentException or NotSupportedException)
            {
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Could not resolve the build output for {ProjectItem.ProjectName}: {error.Message}");
            }
        }

        internal async Task RefreshLaunchProfilesAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!ProjectItem.IsLaunchable)
                return;

            LaunchProfile[] profiles = [];
            try
            {
                var project = ProjectItem.SolutionProject;
                var projectPath = project.FullPath;
                var folder = await project.GetAttributeAsync("AppDesignerFolder");
                if (string.IsNullOrWhiteSpace(folder))
                {
                    folder = string.Equals(Path.GetExtension(projectPath), ".vbproj", StringComparison.OrdinalIgnoreCase)
                        ? "My Project" : "Properties";
                }

                await TaskScheduler.Default;
                cancellationToken.ThrowIfCancellationRequested();
                var projectDirectory = Path.GetDirectoryName(projectPath);
                var path = Path.Combine(projectDirectory, folder, "launchSettings.json");
                if (!File.Exists(path))
                    path = Path.Combine(projectDirectory, "launchSettings.json");

                if (File.Exists(path) && JObject.Parse(File.ReadAllText(path)).GetValue("profiles", StringComparison.OrdinalIgnoreCase) is JObject settings)
                {
                    profiles = settings.Properties().Where(profile => profile.Value is JObject && !string.IsNullOrWhiteSpace(profile.Name))
                        .Select(profile => new LaunchProfile(profile.Name)).ToArray();
                }
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or COMException)
            {
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Could not read launch profiles for {ProjectItem.ProjectName}: {error.Message}");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            ProjectItem.SetLaunchProfiles(profiles);

            try
            {
                await RefreshProcessIdentityAsync(await GetActiveProjectConfigurationAsync(cancellationToken));
            }
            catch (COMException error)
            {
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Could not resolve the active configuration for {ProjectItem.ProjectName}: {error.Message}");
            }
        }

        private static string FindProfileCaption(Array targets, string name)
        {
            var captions = targets?.OfType<string>();
            // CPS may escape ampersands for the Visual Studio menu.
            return captions?.FirstOrDefault(caption => caption == name.Replace("&", "&&"))
                ?? captions?.FirstOrDefault(caption => caption == name);
        }

        private static async Task SelectLaunchProfileAsync(IVsProjectCfg configuration, IVsDebuggableProjectCfg debugger, string name, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var selector = debugger as IVsProjectCfgDebugTargetSelection ?? GetConfigurationInterface<IVsProjectCfgDebugTargetSelection>(configuration);
            if (selector == null)
                throw new InvalidOperationException($"Visual Studio cannot select launch profile '{name}' for this project.");

            var elapsed = Stopwatch.StartNew();
            var timeout = TimeSpan.FromSeconds(5);
            string caption;
            while ((caption = FindProfileCaption(selector.GetDebugTargetListOfType(launchProfileCommandGroup, launchProfileCommandId), name)) == null
                && elapsed.Elapsed < timeout)
                await Task.Delay(100, cancellationToken);

            if (caption == null)
                throw new InvalidOperationException($"Visual Studio did not expose launch profile '{name}' for this project.");

            cancellationToken.ThrowIfCancellationRequested();
            selector.SetCurrentDebugTarget(launchProfileCommandGroup, launchProfileCommandId, caption);
            do
            {
                selector.GetCurrentDebugTarget(out var group, out var id, out var current);
                if (group == launchProfileCommandGroup && id == launchProfileCommandId && (current == caption || current == name))
                    return;

                await Task.Delay(100, cancellationToken);
            } while (elapsed.Elapsed < timeout);

            throw new InvalidOperationException($"Visual Studio did not activate launch profile '{name}'.");
        }

        internal async Task LaunchAsync(bool debug, string profile, CancellationToken cancellationToken)
        {
            await runner.LaunchPreparationGate.WaitAsync(cancellationToken);
            try
            {
                await LaunchInVisualStudioAsync(debug, profile, cancellationToken);
            }
            finally
            {
                runner.LaunchPreparationGate.Release();
            }
        }

        private async Task LaunchInVisualStudioAsync(bool debug, string profile, CancellationToken cancellationToken)
        {
            var activeConfiguration = await GetActiveProjectConfigurationAsync(cancellationToken);
            await RefreshProcessIdentityAsync(activeConfiguration);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var configuration = GetConfigurationInterface<IVsDebuggableProjectCfg>(activeConfiguration);
            if (configuration == null)
                throw new InvalidOperationException("The active project configuration does not support launching.");

            if (profile != null)
                await SelectLaunchProfileAsync(activeConfiguration, configuration, profile, cancellationToken);

            // Launch the project's own target into the debugger without restarting the Visual Studio session.
            uint flags = (uint)__VSDBGLAUNCHFLAGS.DBGLAUNCH_Selected;
            flags |= debug ? (uint)__VSDBGLAUNCHFLAGS5.DBGLAUNCH_BreakOneProcess : (uint)__VSDBGLAUNCHFLAGS.DBGLAUNCH_NoDebug;

            int result;
            int canLaunch;
            var elapsed = Stopwatch.StartNew();
            // Some project systems prepare launch settings asynchronously on the first query.
            do
            {
                result = configuration.QueryDebugLaunch(flags, out canLaunch);
                if (result != VSConstants.E_PENDING)
                    break;

                if (elapsed.Elapsed >= TimeSpan.FromSeconds(10))
                    throw new TimeoutException("Visual Studio did not finish preparing the project's launch settings.");

                await Task.Delay(100, cancellationToken);
            } while (true);

            ErrorHandler.ThrowOnFailure(result);
            if (canLaunch == 0)
                throw new InvalidOperationException("Visual Studio cannot launch the active project configuration in this mode.");

            cancellationToken.ThrowIfCancellationRequested();
            ErrorHandler.ThrowOnFailure(configuration.DebugLaunch(flags));
            awaitingLaunchDetection = true;
            ProjectItem.IsDebugging = debug;
            ReStartCheckProcessStatus(fastCheckProcessStatusDelay);
            FinishLaunchDetectionAsync(processStatusCheckCancellationTokenSource.Token).Forget();
            TryConnectToLoggerNamedPipeAsync(cancellationToken).Forget();
        }

        internal async Task<bool> WaitForProcessStartAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var elapsed = Stopwatch.StartNew();
            while (!ProjectItem.IsRunning && awaitingLaunchDetection
                && elapsed.ElapsedMilliseconds < launchMonitorTimeoutMilliseconds)
                await Task.Delay(fastCheckProcessStatusDelay, cancellationToken);

            return ProjectItem.IsRunning;
        }

        private async Task FinishLaunchDetectionAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(launchMonitorTimeoutMilliseconds, cancellationToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (awaitingLaunchDetection)
                {
                    awaitingLaunchDetection = false;
                    ProjectItem.IsStartingOrStopping = false;
                    if (!ProjectItem.IsRunning)
                        ProjectItem.IsDebugging = false;
                    ReStartCheckProcessStatus(normalCheckProcessStatusDelay);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        public bool CanStartProject => CanOperate && ProjectItem?.IsLaunchable == true && ProjectItem.CanEditSettings;
        public bool CanStopProject => !disposed && ProjectItem?.IsRunning == true && !ProjectItem.IsStartingOrStopping;

        private async Task FocusProjectWindowAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanOperate || !CanStopProject)
                return;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await ProjectWindowFocus.ActivateAsync(projectProcesses, timeout.Token).WithCancellation(timeout.Token);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                var reason = error is OperationCanceledException ? "Window lookup timed out." : error.Message;
                var message = $"Could not focus {ProjectItem.ProjectName}: {reason}";
                await VS.StatusBar.ShowMessageAsync(message);
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync(message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private async Task ChangeDebuggerAsync(bool attach, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanOperate || !CanStopProject || attach == ProjectItem.IsDebugging)
                return;

            ProjectItem.IsStartingOrStopping = true;
            try
            {
                var ids = await Task.Run(() => projectProcesses.FindIds(refreshHosts: true), cancellationToken);
                var dte = await VS.GetRequiredServiceAsync<DTE, DTE2>();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (disposed || !CanOperate)
                    return;

                var targets = GetMatchingLocalDebuggerProcesses(dte.Debugger, ids, debugged: !attach);
                if (targets.Length == 0)
                    throw new InvalidOperationException("Visual Studio did not find the project's process.");

                if (attach)
                    targets[0].Attach();
                else
                {
                    foreach (var target in targets)
                        target.Detach(false);
                }
                ProjectItem.IsDebugging = attach;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Could not {(attach ? "attach" : "detach")} the debugger for {ProjectItem.ProjectName}: {error.Message}");
            }
            finally
            {
                ProjectItem.IsStartingOrStopping = false;
            }
        }

        internal async Task StopProjectAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanStopProject)
                return;

            ProjectItem.IsStartingOrStopping = true;
            try
            {
                await StopProcessesAsync(cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Could not stop {ProjectItem.ProjectName}: {error.Message}");
            }
            finally
            {
                ProjectItem.IsStartingOrStopping = false;
            }
        }

        private async Task StopProcessesAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            TryDisposeProcessStatusCheckTaskAndCancellationToken();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(stopTimeout);
            try
            {
                var locator = projectProcesses;
                var token = timeout.Token;
                // Visual Studio observes process exit without a debugger command that could stall during a session change.
                await Task.Run(() => locator.Stop(token), token).WithCancellation(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ProjectItem.IsRunning = false;
                ProjectItem.IsDebugging = false;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Process shutdown could not be confirmed within {stopTimeout.TotalSeconds:0} seconds.");
            }
            finally
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!disposed)
                    ReStartCheckProcessStatus(normalCheckProcessStatusDelay);
            }
        }

        public async Task TryActivateProjectAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var dte = await VS.GetRequiredServiceAsync<DTE, DTE2>();
                var solutionExplorer = dte.Windows.Item(EnvDTE.Constants.vsWindowKindSolutionExplorer).Object as UIHierarchy;
                var projectNode = await FindProjectNodeAsync(solutionExplorer.UIHierarchyItems,
                    ProjectItem.SolutionProject.Name, cancellationToken);
                projectNode?.Select(vsUISelectionType.vsUISelectionTypeSelect);
            }
            catch (Exception)
            {
            }
        }

        private async Task<UIHierarchyItem> FindProjectNodeAsync(UIHierarchyItems items, string projectName,
            CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            foreach (UIHierarchyItem item in items)
            {
                if (item.Name.Equals(projectName, StringComparison.OrdinalIgnoreCase) && item.Object is EnvDTE.Project)
                    return item;

                var child = await FindProjectNodeAsync(item.UIHierarchyItems, projectName, cancellationToken);
                if (child != null)
                    return child;
            }
            return null;
        }

        private async Task StartCheckProcessStatusAsync(int checkEveryMillisecondsDelay, CancellationToken cancellationToken)
        {
            try
            {
                //await output.WriteLineAsync("start monitoring project");

                while (!cancellationToken.IsCancellationRequested)
                {
                    await TaskScheduler.Default;

                    var ids = projectProcesses.FindIds();
                    bool isRunning = ids.Count > 0;
                    if (isRunning || ProjectItem.IsRunning)
                    {
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        var started = isRunning && !ProjectItem.IsRunning;
                        if (!isRunning)
                            ProjectItem.IsDebugging = false;

                        ProjectItem.IsRunning = isRunning;
                        if (isRunning && awaitingLaunchDetection)
                        {
                            awaitingLaunchDetection = false;
                            ProjectItem.IsStartingOrStopping = false;
                        }
                        if (started)
                            TryConnectToLoggerNamedPipeAsync(cancellationToken).Forget();
                        if (isRunning)
                            await UpdateDebuggerStateAsync(ids, cancellationToken);
                    }

                    int nextCheck = isRunning ? 1000 : checkEveryMillisecondsDelay;
                    if (!isRunning && checkEveryMillisecondsDelay == fastCheckProcessStatusDelay && !awaitingLaunchDetection)
                        checkEveryMillisecondsDelay = normalCheckProcessStatusDelay;
                    await Task.Delay(nextCheck, cancellationToken);
                }
            }
            catch (ObjectDisposedException) { }
            catch (TaskCanceledException) { }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                //await output.WriteLineAsync($"error: {error.Message}, stack trace: {error.StackTrace}");
            }
        }

        private async Task UpdateDebuggerStateAsync(HashSet<int> ids, CancellationToken cancellationToken)
        {
            try
            {
                var dte = await VS.GetServiceAsync<DTE, DTE2>();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (dte != null)
                {
                    var debugger = dte.Debugger;
                    ProjectItem.IsDebugging = debugger.CurrentMode != dbgDebugMode.dbgDesignMode
                        && GetMatchingDebuggerProcesses(debugger.DebuggedProcesses, ids).Length > 0
                        && GetMatchingLocalDebuggerProcesses(debugger, ids, debugged: true).Length > 0;
                }
            }
            catch (COMException)
            {
                // The debugged process collection may change while Visual Studio is switching modes.
            }
        }

        private static EnvDTE.Process[] GetMatchingDebuggerProcesses(Processes processes, HashSet<int> ids)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return processes.Cast<EnvDTE.Process>().Where(IsMatch).ToArray();

            bool IsMatch(EnvDTE.Process process)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return ids.Contains(process.ProcessID);
            }
        }

        private static Process2[] GetMatchingLocalDebuggerProcesses(EnvDTE.Debugger debugger, HashSet<int> ids, bool debugged)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return GetMatchingDebuggerProcesses(debugger.LocalProcesses, ids).OfType<Process2>().Where(IsMatch).ToArray();

            bool IsMatch(Process2 process)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return process.IsBeingDebugged == debugged;
            }
        }

        private async Task TryConnectToLoggerNamedPipeAsync(CancellationToken cancellationToken)
        {
            if (pipeClient == null)
            {
                try
                {
                    pipeClient = new NamedPipeClientStream(".", $"SolutionFlow-{ProjectItem.ProjectName}", PipeDirection.In);
                    await TaskScheduler.Default;
                    //await output.WriteLineAsync(
                    //    $"connecting to logger \"SolutionFlow-{ProjectItem.ProjectName}\"... (will close after 60s of initial inactivity)");
                    await pipeClient.ConnectAsync(60000, cancellationToken);
                    //await output.WriteLineAsync($"logger \"SolutionFlow-{ProjectItem.ProjectName}\" connected.");

                    var reader = new StreamReader(pipeClient);
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        var lineLower = line.ToLower();
                        var isNewOutput = output == null;
                        output ??= await VS.Windows.CreateOutputWindowPaneAsync($"SolutionFlow - {ProjectItem.ProjectName}", true);

                        if (isNewOutput)
                        {
                            await output.ActivateAsync();
                        }

                        if (Array.Exists(logErrorKeywords, lineLower.Contains))
                        {
                            await output.ActivateAsync();
                            ProjectItem.NumberOfErrors++;
                        }
                        else if (Array.Exists(logWarnKeywords, lineLower.Contains))
                        {
                            ProjectItem.NumberOfWarnings++;
                        }

                        await output.WriteLineAsync(line);
                    }

                    reader.Dispose();
                    pipeClient.Dispose();
                    pipeClient = null;

                }
                catch (Exception error)
                {
                    if (pipeClient != null)
                    {
                        pipeClient.Dispose();
                        pipeClient = null;
                    }

                    if (output != null)
                    {
                        await output.WriteLineAsync($"error: {error.Message}, stack trace: {error.StackTrace}");
                    }
                }

                if (output != null && pipeClient != null && pipeClient.IsConnected)
                {
                    await output.WriteLineAsync($"logger SolutionFlow-{ProjectItem.ProjectName} closed.");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeAsync(true);
            GC.SuppressFinalize(this);
        }

        protected virtual async Task DisposeAsync(bool disposing)
        {
            disposed = true;
            StartProjectCommand.Cancel();
            RestartProjectCommand.Cancel();
            FocusProjectWindowCommand.Cancel();
            TryDisposeProcessStatusCheckTaskAndCancellationToken();

            if (pipeClient != null)
            {
                pipeClient.Dispose();
                pipeClient = null;
            }

            if (output != null)
            {
                await output.HideAsync();
                output = null;
            }
        }

        private void TryDisposeProcessStatusCheckTaskAndCancellationToken()
        {
            try
            {
                if (processStatusCheckCancellationTokenSource != null &&
                    !processStatusCheckCancellationTokenSource.IsCancellationRequested)
                {
                    processStatusCheckCancellationTokenSource.Cancel();
                }

                // Ensure the task has completed before attempting to dispose
                if (pollProcessesTask != null && (pollProcessesTask.IsCompleted || pollProcessesTask.IsCanceled ||
                    pollProcessesTask.IsFaulted))
                {
                    pollProcessesTask.Dispose();
                }
                pollProcessesTask = null;

                if (processStatusCheckCancellationTokenSource != null)
                {
                    processStatusCheckCancellationTokenSource.Dispose();
                    processStatusCheckCancellationTokenSource = null;
                }
            }
            catch (Exception)
            {


            }
        }

        public void ReStartCheckProcessStatus(int delayMS)
        {
            TryDisposeProcessStatusCheckTaskAndCancellationToken();
            processStatusCheckCancellationTokenSource = new();
            pollProcessesTask = StartCheckProcessStatusAsync(delayMS, processStatusCheckCancellationTokenSource.Token);
        }
    }
}
