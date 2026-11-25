// Ignore Spelling: dte

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell.Interop;
using SolutionRunner.ToolWindows.Models;
using Microsoft.VisualStudio.Threading;
using SolutionRunner.ToolWindows.Services;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using Project = Community.VisualStudio.Toolkit.Project;

namespace SolutionRunner.ToolWindows.ViewModels
{
    public class SolutionRunnerWindowControlViewModel : ObservableObject
    {
        public IAsyncRelayCommand StartAllSelectedProjectsCommand { get; }
        public IRelayCommand CancelSequenceCommand { get; }
        public IAsyncRelayCommand StopAllProjectsCommand { get; }
        public ObservableCollection<ProjectItemControlViewModel> Projects { get; } = [];
        public bool HasProjects => Projects != null && Projects.Any();
        private readonly ICollectionView filteredProjectsView;
        public ICollectionView FilteredProjects => filteredProjectsView;
        internal static Community.VisualStudio.Toolkit.OutputWindowPane Output { get; private set; }

        private readonly StartupProjectsManager startupProjects;
        private readonly CancellationToken cancellationToken;
        private readonly SemaphoreSlim refreshGate = new(1, 1);
        internal SemaphoreSlim LaunchPreparationGate { get; } = new(1, 1);
        private bool solutionClosing;
        private string solutionPath;
        private int solutionRevision;
        private List<StartupProject> workingProjects = [];
        internal bool CanOperateProjects => !solutionClosing && !StopAllProjectsCommand.IsRunning;
        private bool IsExecutionActive => StartAllSelectedProjectsCommand.IsRunning || StopAllProjectsCommand.IsRunning
            || Projects.Any(row => !row.ProjectItem.CanEditSettings);

        private string searchText = "";
        internal string SearchText
        {
            get => searchText;
            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (SetProperty(ref searchText, value ?? string.Empty))
                    RefreshFilter();
            }
        }

        internal static async Task<SolutionRunnerWindowControlViewModel> CreateAsync(
            ToolkitPackage package, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Output = await VS.Windows.CreateOutputWindowPaneAsync("SolutionRunner", true);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var viewModel = new SolutionRunnerWindowControlViewModel(package, cancellationToken);
            await viewModel.RefreshProjectsAsync();
            return viewModel;
        }

        private SolutionRunnerWindowControlViewModel(ToolkitPackage package, CancellationToken cancellationToken)
        {
            startupProjects = new StartupProjectsManager(package);
            this.cancellationToken = cancellationToken;
            filteredProjectsView = CollectionViewSource.GetDefaultView(Projects);
            filteredProjectsView.Filter = FilterProjects;

            StartAllSelectedProjectsCommand = new AsyncRelayCommand(StartAllSelectedProjectsAsync, () => CanStartSelectedProjects);
            CancelSequenceCommand = new RelayCommand(StartAllSelectedProjectsCommand.Cancel,
                () => CanOperateProjects && StartAllSelectedProjectsCommand.CanBeCanceled);
            StartAllSelectedProjectsCommand.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(IAsyncRelayCommand.CanBeCanceled))
                    CancelSequenceCommand.NotifyCanExecuteChanged();
                if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                    NotifyExecutionAvailability();
            };
            StopAllProjectsCommand = new AsyncRelayCommand(StopAllProjectsAsync, () => CanStopAllProjects);
            StopAllProjectsCommand.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(IAsyncRelayCommand.IsRunning))
                    return;

                foreach (var row in Projects)
                    row.NotifyExecutionCommands();
                CancelSequenceCommand.NotifyCanExecuteChanged();
                NotifyExecutionAvailability();
            };
            Projects.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(HasProjects));
                NotifyProjectCommands();
            };

            var solutionEvents = VS.Events.SolutionEvents;
            solutionEvents.OnAfterOpenSolution += _ =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                solutionClosing = false;
                RefreshProjectsAsync().Forget();
            };
            solutionEvents.OnBeforeCloseSolution += () =>
            {
                solutionClosing = true;
                solutionRevision++;
                StartAllSelectedProjectsCommand.Cancel();
                CancelSequenceCommand.NotifyCanExecuteChanged();
                NotifyProjectCommands();
            };
            solutionEvents.OnAfterCloseSolution += () => RefreshProjectsAsync().Forget();
            solutionEvents.OnAfterOpenProject += _ => RefreshProjectsAsync().Forget();
            solutionEvents.OnAfterLoadProject += _ => RefreshProjectsAsync().Forget();
            solutionEvents.OnAfterRenameProject += _ => RefreshProjectsAsync().Forget();
            solutionEvents.OnBeforeCloseProject += _ => RefreshProjectsAsync(afterProjectClose: true).Forget();
            solutionEvents.OnBeforeUnloadProject += _ => RefreshProjectsAsync(afterProjectClose: true).Forget();
            VS.Events.DocumentEvents.Saved += path =>
            {
                if (string.Equals(Path.GetFileName(path), "launchSettings.json", StringComparison.OrdinalIgnoreCase))
                    RefreshProjectsAsync().Forget();
            };
        }

        private async Task RefreshProjectsAsync(bool afterProjectClose = false)
        {
            if (afterProjectClose)
                await Task.Delay(1000, cancellationToken);

            await refreshGate.WaitAsync(cancellationToken);
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var revision = solutionRevision;
                var path = solutionClosing ? null : (await VS.Solutions.GetCurrentSolutionAsync())?.FullPath;
                var loaded = string.IsNullOrEmpty(path) ? [] : (await VS.Solutions.GetAllProjectsAsync())
                    .Where(project => !string.IsNullOrWhiteSpace(project.FullPath)).ToList();
                bool sameSolution = string.Equals(solutionPath, path, StringComparison.OrdinalIgnoreCase);
                var launchable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var project in loaded.Where(project => !sameSolution || !Projects.Any(row =>
                    string.Equals(row.ProjectItem.SolutionProject.FullPath, project.FullPath, StringComparison.OrdinalIgnoreCase))))
                    launchable[project.FullPath] = await IsLaunchableAsync(project);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (revision != solutionRevision || (path != null && solutionClosing))
                    return;

                if (!sameSolution)
                    workingProjects = string.IsNullOrEmpty(path) ? [] : startupProjects.LoadStartupProjects(path);

                var saved = workingProjects;
                var savedByPath = saved.Select((project, index) => (project, index))
                    .ToDictionary(item => item.project.ProjectFullPath, StringComparer.OrdinalIgnoreCase);
                var loadedPaths = new HashSet<string>(loaded.Select(project => project.FullPath), StringComparer.OrdinalIgnoreCase);
                solutionPath = path;

                var removed = Projects.Where(row => !sameSolution || !loadedPaths.Contains(row.ProjectItem.SolutionProject.FullPath)).ToList();
                if (removed.Any(row => row.ProjectItem.IsStartingOrStopping))
                    StartAllSelectedProjectsCommand.Cancel();

                foreach (var row in removed)
                {
                    row.ProjectItem.PropertyChanged -= OnProjectChanged;
                    Projects.Remove(row);
                }

                var ordered = loaded.OrderBy(project => savedByPath.TryGetValue(project.FullPath, out var item) ? item.index : int.MaxValue)
                    .ThenBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase);
                int position = 0;
                foreach (var project in ordered)
                {
                    var existing = Projects.FirstOrDefault(row => string.Equals(row.ProjectItem.SolutionProject.FullPath,
                        project.FullPath, StringComparison.OrdinalIgnoreCase));
                    if (existing == null)
                    {
                        var settings = savedByPath.TryGetValue(project.FullPath, out var item) ? item.project : null;
                        var model = new ProjectModel
                        {
                            SolutionProject = project,
                            ProjectName = GetProjectName(project),
                            Icon = GetProjectIcon(project),
                            IsLaunchable = launchable[project.FullPath]
                        };
                        model.ApplyStartupSettings(settings);
                        model.PropertyChanged += OnProjectChanged;
                        Projects.Insert(position, new ProjectItemControlViewModel(this) { ProjectItem = model });
                    }
                    else
                    {
                        existing.ProjectItem.SolutionProject = project;
                        existing.ProjectItem.ProjectName = GetProjectName(project);
                        int currentPosition = Projects.IndexOf(existing);
                        if (currentPosition != position)
                            Projects.Move(currentPosition, position);
                    }

                    position++;
                }

                IncludeNewProjectsInConfiguration();
                NotifyMoveCommands();
                foreach (var row in removed)
                    await row.DisposeAsync();

                await Task.WhenAll(Projects.Select(row => row.RefreshLaunchProfilesAsync(cancellationToken)));
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await Output.WriteLineAsync($"Error loading SolutionRunner projects: {error.Message}");
            }
            finally
            {
                refreshGate.Release();
            }
        }

        private static string GetProjectName(Project project) =>
            project.Name.Contains(Path.DirectorySeparatorChar) ? Path.GetFileNameWithoutExtension(project.FullPath) : project.Name;

        private static ImageMoniker GetProjectIcon(Project project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            project.GetItemInfo(out var hierarchy, out var itemId, out _);
            if (hierarchy != null
                && ErrorHandler.Succeeded(hierarchy.GetGuidProperty(itemId, (int)__VSHPROPID8.VSHPROPID_IconMonikerGuid, out var guid))
                && guid != Guid.Empty
                && ErrorHandler.Succeeded(hierarchy.GetProperty(itemId, (int)__VSHPROPID8.VSHPROPID_IconMonikerId, out var iconId))
                && iconId is int id && id > 0)
                return new ImageMoniker { Guid = guid, Id = id };

            return Path.GetExtension(project.FullPath).ToLowerInvariant() switch
            {
                ".csproj" => KnownMonikers.CSProjectNode,
                ".vbproj" => KnownMonikers.VBProjectNode,
                ".fsproj" => KnownMonikers.FSProjectNode,
                ".vcxproj" => KnownMonikers.CPPProjectNode,
                _ => KnownMonikers.Application
            };
        }

        private void OnProjectChanged(object sender, PropertyChangedEventArgs args)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (args.PropertyName is nameof(ProjectModel.IncludeInStartup) or nameof(ProjectModel.LaunchWithDebugger)
                or nameof(ProjectModel.DelayText) or nameof(ProjectModel.LaunchProfileName))
                RecordProfileEdit();

            if (args.PropertyName is nameof(ProjectModel.IsRunning) or nameof(ProjectModel.IsStartingOrStopping))
                NotifyExecutionAvailability();
            else if (args.PropertyName == nameof(ProjectModel.IncludeInStartup))
                NotifyProjectCommands();
        }

        private void NotifyExecutionAvailability()
        {
            NotifyProjectCommands();
            NotifyMoveCommands();
        }

        private void NotifyProjectCommands()
        {
            StartAllSelectedProjectsCommand.NotifyCanExecuteChanged();
            StopAllProjectsCommand.NotifyCanExecuteChanged();
        }

        private void IncludeNewProjectsInConfiguration()
        {
            var paths = Projects.Select(row => row.ProjectItem.SolutionProject.FullPath).ToArray();
            workingProjects = AppendMissingProjects(workingProjects, paths);
        }

        private static List<StartupProject> AppendMissingProjects(List<StartupProject> projects, string[] paths)
        {
            var known = new HashSet<string>(projects.Select(project => project.ProjectFullPath), StringComparer.OrdinalIgnoreCase);
            var additions = paths.Where(known.Add)
                .Select(path => new StartupProject { ProjectFullPath = path, LaunchWithDebugger = false }).ToArray();
            return additions.Length == 0 ? projects : projects.Concat(additions).ToList();
        }

        private void RecordProfileEdit()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (solutionClosing || string.IsNullOrEmpty(solutionPath))
                return;

            var visible = new Queue<StartupProject>(Projects.Select(row => row.ProjectItem.ToStartupProject()));
            var paths = new HashSet<string>(visible.Select(project => project.ProjectFullPath), StringComparer.OrdinalIgnoreCase);
            // Unloaded projects keep their slots when the visible rows are reordered.
            var working = workingProjects.Select(project => paths.Contains(project.ProjectFullPath) && visible.Count > 0
                ? visible.Dequeue() : project).ToList();
            working.AddRange(visible);
            workingProjects = working;

        }

        private static async Task ReportInvalidDelayAsync(ProjectModel project)
        {
            await Output.WriteLineAsync($"Enter a whole number in Delay (ms) for {project.ProjectName}, for example 5000 or 0.");
            await Output.ActivateAsync();
        }

        private bool CanMoveProject(ProjectItemControlViewModel project, int direction)
        {
            int index = Projects.IndexOf(project);
            return !IsExecutionActive && string.IsNullOrWhiteSpace(SearchText)
                && index >= 0 && index + direction >= 0 && index + direction < Projects.Count;
        }

        internal IRelayCommand CreateMoveCommand(ProjectItemControlViewModel project, int direction) =>
            new RelayCommand(
                () =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    MoveProject(project, direction);
                },
                () => CanMoveProject(project, direction));

        private void MoveProject(ProjectItemControlViewModel project, int direction)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!CanMoveProject(project, direction))
                return;

            int index = Projects.IndexOf(project);
            Projects.Move(index, index + direction);
            RecordProfileEdit();
            NotifyMoveCommands();
        }

        private void NotifyMoveCommands()
        {
            foreach (var row in Projects)
            {
                row.MoveProjectUpCommand.NotifyCanExecuteChanged();
                row.MoveProjectDownCommand.NotifyCanExecuteChanged();
            }
        }

        private void RefreshFilter()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            filteredProjectsView.Refresh();
            NotifyMoveCommands();
        }

        private bool FilterProjects(object item)
        {
            if (item is not ProjectItemControlViewModel row)
                return false;

            return row.ProjectItem.ProjectName.IndexOf(SearchText.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        private async Task StartAllSelectedProjectsAsync(CancellationToken commandToken)
        {
            using var linkedToken = CancellationTokenSource.CreateLinkedTokenSource(commandToken, cancellationToken);
            var token = linkedToken.Token;
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!CanOperateProjects)
                return;

            var steps = new List<(ProjectItemControlViewModel Row, bool Debug, int WaitBefore, string Profile)>();
            foreach (var row in Projects.Where(CanStartInSequence))
            {
                var project = row.ProjectItem;
                if (!project.TryReadDelay(out int delay))
                {
                    await ReportInvalidDelayAsync(project);
                    return;
                }

                steps.Add((row, project.LaunchWithDebugger, delay, project.SelectedProfile?.Name));
            }

            var pending = new HashSet<ProjectItemControlViewModel>(steps.Select(step => step.Row));
            ProjectItemControlViewModel current = null;
            ProjectItemControlViewModel previous = null;

            try
            {
                foreach (var row in pending)
                    row.ProjectItem.IsStartingOrStopping = true;

                // Build before any debugger session can make outputs unavailable to the build.
                await Output.WriteLineAsync($"Preparing builds for {steps.Count} startup project(s).");
                foreach (var step in steps)
                {
                    current = step.Row;
                    if (!await current.BuildForLaunchAsync(token))
                        throw new InvalidOperationException("The build failed. See the Build output for details.");
                }

                foreach (var step in steps)
                {
                    current = step.Row;
                    token.ThrowIfCancellationRequested();
                    if (current.ProjectItem.IsRunning)
                        continue;

                    var projectName = current.ProjectItem.ProjectName;
                    if (step.WaitBefore > 0)
                    {
                        if (previous != null && !await previous.WaitForProcessStartAsync(token))
                            await Output.WriteLineAsync($"Process detection timed out for {previous.ProjectItem.ProjectName}.");

                        await Output.WriteLineAsync($"[{DateTime.Now:HH:mm:ss.fff}] Waiting {step.WaitBefore} ms before {projectName}.");
                        await Task.Delay(step.WaitBefore, token);
                        if (current.ProjectItem.IsRunning)
                            continue;
                    }

                    var profileText = step.Profile == null ? "" : $" Profile: {step.Profile}.";
                    await Output.WriteLineAsync($"[{DateTime.Now:HH:mm:ss.fff}] Launching {projectName} ({(step.Debug ? "Debug" : "Run")}). Wait before: {step.WaitBefore} ms.{profileText}");
                    await current.LaunchAsync(step.Debug, step.Profile, token);
                    pending.Remove(current);
                    previous = current;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await Output.WriteLineAsync("Startup sequence canceled.");
            }
            catch (Exception error)
            {
                await Output.WriteLineAsync($"Startup sequence stopped at {current?.ProjectItem.ProjectName}: {error.Message}");
                await Output.ActivateAsync();
            }
            finally
            {
                foreach (var row in pending)
                    row.ProjectItem.IsStartingOrStopping = false;
            }

        }

        private static bool CanStartInSequence(ProjectItemControlViewModel row) =>
            row.ProjectItem.IncludeInStartup && row.CanStartProject;

        public bool CanStartSelectedProjects => CanOperateProjects && Projects.Any(CanStartInSequence);

        private async Task StopAllProjectsAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var revision = solutionRevision;
            await System.Windows.Threading.Dispatcher.Yield();
            if (solutionClosing || revision != solutionRevision)
                return;

            var rows = Projects.Where(row => row.ProjectItem.IsLaunchable).ToArray();
            StartAllSelectedProjectsCommand.Cancel();
            foreach (var row in rows)
            {
                row.StartProjectCommand.Cancel();
                row.RestartProjectCommand.Cancel();
            }

            var operations = rows.SelectMany(row => new[] { row.StartProjectCommand.ExecutionTask, row.RestartProjectCommand.ExecutionTask,
                row.StopProjectCommand.ExecutionTask, row.AttachProjectCommand.ExecutionTask, row.DetachProjectCommand.ExecutionTask })
                .Append(StartAllSelectedProjectsCommand.ExecutionTask).Where(task => task != null && !task.IsCompleted).ToArray();
            try
            {
                await Task.WhenAll(operations);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                if (error is not OperationCanceledException)
                    await Output.WriteLineAsync($"An operation ended while stopping the solution: {error.Message}");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            await Task.WhenAll(rows.Where(Projects.Contains).Select(row => row.WaitForProcessStartAsync(cancellationToken)));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!solutionClosing && revision == solutionRevision)
                await Task.WhenAll(rows.Where(Projects.Contains).Select(row => row.StopProjectAsync(cancellationToken)));
        }
        public bool CanStopAllProjects => !solutionClosing && (StartAllSelectedProjectsCommand.IsRunning
            || Projects.Any(row => row.ProjectItem.IsRunning || row.ProjectItem.IsStartingOrStopping));

        private static async Task<bool> IsLaunchableAsync(Project project)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (project.IsCapabilityMatch("IsExecutable"))
                return true;

            var outputType = await project.GetAttributeAsync("OutputType");
            if (string.Equals(outputType, "Exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(outputType, "WinExe", StringComparison.OrdinalIgnoreCase))
                return true;

            string[] executableProjectFiles =
            [
                "program.cs",
                "program.vb",
                "global.asax",
                "web.config",
                "app_start/routeconfig.cs",
                "form1.cs",
                "form1.vb",
                "app.xaml",
                "mainwindow.xaml",
                "service1.svc",
                "mainactivity.cs",
                "appdelegate.cs",
                "mainpage.xaml",
                "source.extension.vsixmanifest"
            ];
            return project.Children.Any(file => executableProjectFiles.Any(name =>
                file.Text?.EndsWith(name, StringComparison.OrdinalIgnoreCase) == true));
        }

        public static async Task WaitForBuildStateAsync(DTE2 dte, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            while (dte.Solution.SolutionBuild.BuildState == vsBuildState.vsBuildStateInProgress)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }
}
