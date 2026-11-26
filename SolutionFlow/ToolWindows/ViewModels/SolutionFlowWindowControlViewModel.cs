// Modified for the SolutionFlow fork.
// Ignore Spelling: dte

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell.Interop;
using SolutionFlow.ToolWindows.Models;
using Microsoft.VisualStudio.Threading;
using SolutionFlow.ToolWindows.Services;
using SolutionFlow.ToolWindows.Views;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Xml;
using Project = Community.VisualStudio.Toolkit.Project;

namespace SolutionFlow.ToolWindows.ViewModels
{
    public class SolutionFlowWindowControlViewModel : ObservableObject
    {
        public sealed class SequenceProfileOption(string name, string label) : ObservableObject
        {
            private string displayName = label;
            public string Name { get; } = name;
            public string DisplayName
            {
                get => displayName;
                internal set => SetProperty(ref displayName, value);
            }
        }

        public IAsyncRelayCommand StartAllSelectedProjectsCommand { get; }
        public IRelayCommand CancelSequenceCommand { get; }
        public IAsyncRelayCommand StopAllProjectsCommand { get; }
        public IAsyncRelayCommand SaveSequenceCommand { get; }
        public IAsyncRelayCommand DeleteSequenceProfileCommand { get; }
        public IAsyncRelayCommand ImportSequenceProfilesCommand { get; }
        public ObservableCollection<ProjectItemControlViewModel> Projects { get; } = [];
        public bool HasProjects => Projects != null && Projects.Any();
        private readonly ICollectionView filteredProjectsView;
        public ICollectionView FilteredProjects => filteredProjectsView;
        internal static Community.VisualStudio.Toolkit.OutputWindowPane Output { get; private set; }

        private readonly StartupProjectsManager startupProjects;
        private readonly Dictionary<string, List<StartupProject>> sequenceProfiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationToken cancellationToken;
        private readonly SemaphoreSlim refreshGate = new(1, 1);
        internal SemaphoreSlim LaunchPreparationGate { get; } = new(1, 1);
        private bool solutionClosing;
        private bool updatingStartupSelection;
        private string solutionPath;
        private int solutionRevision;
        private bool profileFileReadable = true;
        private List<StartupProject> workingProjects = [];
        private List<StartupProject> defaultBaseProjects = [];
        private string selectedSequenceProfile;
        private bool changingProfile;
        private readonly ObservableCollection<SequenceProfileOption> sequenceProfileOptions = [new(null, SequenceProfilesFile.DefaultProfileLabel)];

        private List<StartupProject> ActiveBaseProjects => selectedSequenceProfile == null
            ? defaultBaseProjects
            : sequenceProfiles[selectedSequenceProfile];

        private bool HasPendingChanges => !SameConfiguration(ActiveBaseProjects, workingProjects);
        internal bool CanOperateProjects => !solutionClosing && !changingProfile && !StopAllProjectsCommand.IsRunning
            && !SaveSequenceCommand.IsRunning && !DeleteSequenceProfileCommand.IsRunning && !ImportSequenceProfilesCommand.IsRunning;
        private bool IsExecutionActive => StartAllSelectedProjectsCommand.IsRunning || StopAllProjectsCommand.IsRunning
            || Projects.Any(row => !row.ProjectItem.CanEditSettings);

        private bool CanEditProfiles => !solutionClosing && !changingProfile && !IsExecutionActive
            && !SaveSequenceCommand.IsRunning && !DeleteSequenceProfileCommand.IsRunning && !string.IsNullOrEmpty(solutionPath);
        public bool CanSelectSequenceProfile => CanEditProfiles && !ImportSequenceProfilesCommand.IsRunning;
        public IReadOnlyList<SequenceProfileOption> SequenceProfileOptions => sequenceProfileOptions;

        public SequenceProfileOption SelectedSequenceProfileOption => sequenceProfileOptions
            .FirstOrDefault(option => string.Equals(option.Name, selectedSequenceProfile, StringComparison.OrdinalIgnoreCase))
            ?? sequenceProfileOptions[0];

        private static string GetNamedProfileLabel(string name) =>
            string.Equals(name, SequenceProfilesFile.DefaultProfileLabel, StringComparison.OrdinalIgnoreCase) ? $"{name} (saved)" : name;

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

        private bool showNonLaunchableProjects;
        public bool ShowNonLaunchableProjects
        {
            get => showNonLaunchableProjects;
            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (SetProperty(ref showNonLaunchableProjects, value))
                    RefreshFilter();
            }
        }

        private bool showTestProjects;
        public bool ShowTestProjects
        {
            get => showTestProjects;
            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (SetProperty(ref showTestProjects, value))
                    RefreshFilter();
            }
        }

        private bool showHiddenProjects;
        public bool ShowHiddenProjects
        {
            get => showHiddenProjects;
            set
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (SetProperty(ref showHiddenProjects, value))
                    RefreshFilter();
            }
        }

        internal static async Task<SolutionFlowWindowControlViewModel> CreateAsync(
            ToolkitPackage package, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Output = await VS.Windows.CreateOutputWindowPaneAsync("SolutionFlow", true);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var viewModel = new SolutionFlowWindowControlViewModel(package, cancellationToken);
            await viewModel.RefreshProjectsAsync();
            return viewModel;
        }

        private SolutionFlowWindowControlViewModel(ToolkitPackage package, CancellationToken cancellationToken)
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
            SaveSequenceCommand = new AsyncRelayCommand(SaveSequenceAsync,
                () => !changingProfile && !DeleteSequenceProfileCommand.IsRunning && CanSaveSequence());
            DeleteSequenceProfileCommand = new AsyncRelayCommand(DeleteSequenceProfileAsync, CanDeleteSequenceProfile);
            ImportSequenceProfilesCommand = new AsyncRelayCommand(ImportSequenceProfilesAsync, () => CanSelectSequenceProfile && profileFileReadable);
            SaveSequenceCommand.PropertyChanged += OnProfileCommandChanged;
            DeleteSequenceProfileCommand.PropertyChanged += OnProfileCommandChanged;
            ImportSequenceProfilesCommand.PropertyChanged += OnProfileCommandChanged;

            void OnProfileCommandChanged(object sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                    NotifyProfileTransition();
            }

            Projects.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(HasProjects));
                NotifyProjectCommands();
                NotifyProfileAvailability();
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
                UpdateProfileCommands();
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
                var projectKinds = new Dictionary<string, (bool Launchable, bool TestOrBenchmark)>(StringComparer.OrdinalIgnoreCase);
                foreach (var project in loaded.Where(project => !sameSolution || !Projects.Any(row =>
                    string.Equals(row.ProjectItem.SolutionProject.FullPath, project.FullPath, StringComparison.OrdinalIgnoreCase))))
                    projectKinds[project.FullPath] = (await IsLaunchableAsync(project), await IsTestOrBenchmarkAsync(project));

                Dictionary<string, List<StartupProject>> stored = null;
                string readError = null;
                if (!sameSolution && !string.IsNullOrEmpty(path))
                {
                    try
                    {
                        stored = await Task.Run(() => SequenceProfilesFile.Load(path), cancellationToken);
                    }
                    catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                    {
                        readError = error.Message;
                    }
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (revision != solutionRevision || (path != null && solutionClosing))
                    return;

                if (!sameSolution)
                {
                    sequenceProfiles.Clear();
                    selectedSequenceProfile = null;
                    OnPropertyChanged(nameof(SelectedSequenceProfileOption));
                    profileFileReadable = readError == null;
                    workingProjects = string.IsNullOrEmpty(path) ? [] : startupProjects.LoadStartupProjects(path);
                    defaultBaseProjects = workingProjects;
                    while (sequenceProfileOptions.Count > 1)
                        sequenceProfileOptions.RemoveAt(sequenceProfileOptions.Count - 1);
                    if (stored != null)
                    {
                        foreach (var profile in stored.OrderBy(profile => profile.Key, StringComparer.CurrentCultureIgnoreCase))
                        {
                            sequenceProfiles.Add(profile.Key, profile.Value);
                            sequenceProfileOptions.Add(new(profile.Key, GetNamedProfileLabel(profile.Key)));
                        }
                    }
                }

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
                        var kind = projectKinds[project.FullPath];
                        var model = new ProjectModel
                        {
                            SolutionProject = project,
                            ProjectName = GetProjectName(project),
                            Icon = GetProjectIcon(project),
                            IsLaunchable = kind.Launchable,
                            IsTestOrBenchmark = kind.TestOrBenchmark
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
                RefreshFilter();
                UpdateProfileCommands();
                if (readError != null)
                    await Output.WriteLineAsync($"Could not load solutionflow.json: {readError}");
                foreach (var row in removed)
                    await row.DisposeAsync();

                await Task.WhenAll(Projects.Select(row => row.RefreshLaunchProfilesAsync(cancellationToken)));
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await Output.WriteLineAsync($"Error loading SolutionFlow projects: {error.Message}");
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
            if (updatingStartupSelection)
                return;

            if (args.PropertyName is nameof(ProjectModel.IncludeInStartup) or nameof(ProjectModel.LaunchWithDebugger)
                or nameof(ProjectModel.DelayText) or nameof(ProjectModel.LaunchProfileName) or nameof(ProjectModel.IsHidden))
                RecordProfileEdit();

            if (args.PropertyName is nameof(ProjectModel.IsRunning) or nameof(ProjectModel.IsStartingOrStopping))
                NotifyExecutionAvailability();
            else if (args.PropertyName == nameof(ProjectModel.IncludeInStartup))
                NotifyProjectCommands();
            else if (args.PropertyName == nameof(ProjectModel.IsHidden))
            {
                RefreshFilter();
                NotifyProjectCommands();
            }
        }

        private void NotifyExecutionAvailability()
        {
            NotifyProjectCommands();
            NotifyMoveCommands();
            NotifyProfileAvailability();
        }

        private void NotifyProfileTransition()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var row in Projects)
                row.NotifyExecutionCommands();
            NotifyProjectCommands();
            UpdateProfileCommands();
        }

        private void NotifyProjectCommands()
        {
            StartAllSelectedProjectsCommand.NotifyCanExecuteChanged();
            StopAllProjectsCommand.NotifyCanExecuteChanged();
        }

        internal async Task SelectSequenceProfileAsync(string name)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var revision = solutionRevision;
            await System.Windows.Threading.Dispatcher.Yield();
            if (revision != solutionRevision || !CanSelectSequenceProfile || string.Equals(name, selectedSequenceProfile, StringComparison.OrdinalIgnoreCase)
                || (name != null && !sequenceProfiles.ContainsKey(name)))
            {
                OnPropertyChanged(nameof(SelectedSequenceProfileOption));
                return;
            }

            changingProfile = true;
            NotifyProfileTransition();
            try
            {
                var choice = ProfileSwitchChoice.Discard;
                if (HasPendingChanges)
                {
                    var destinationLabel = name == null ? SequenceProfilesFile.DefaultProfileLabel : GetNamedProfileLabel(name);
                    choice = SequenceProfileDialogs.ConfirmSwitch(selectedSequenceProfile, destinationLabel, CanSaveSequence());
                    if (choice == ProfileSwitchChoice.Cancel || revision != solutionRevision)
                        return;

                    if (choice == ProfileSwitchChoice.Save)
                    {
                        if (!await SaveProfileAsync())
                            return;
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                        if (revision != solutionRevision || HasPendingChanges)
                            return;
                    }
                }

                if (revision == solutionRevision && !IsExecutionActive)
                {
                    var targetBase = name == null ? ActiveBaseProjects : sequenceProfiles[name];
                    var targetProjects = targetBase;
                    if (choice == ProfileSwitchChoice.MoveChanges)
                        targetProjects = name == null ? workingProjects : TransferProfileEdits(ActiveBaseProjects, workingProjects, targetBase);

                    ApplySequenceProfile(name, targetBase, targetProjects);
                }
            }
            finally
            {
                changingProfile = false;
                NotifyProfileTransition();
            }
        }

        private void ApplySequenceProfile(string name, List<StartupProject> baseline, List<StartupProject> projects)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            selectedSequenceProfile = name;
            defaultBaseProjects = name == null ? baseline : [];
            workingProjects = projects;
            var settings = projects.Select((project, index) => (project, index))
                .ToDictionary(item => item.project.ProjectFullPath, StringComparer.OrdinalIgnoreCase);
            updatingStartupSelection = true;
            try
            {
                var ordered = Projects.OrderBy(row => settings.TryGetValue(row.ProjectItem.SolutionProject.FullPath, out var item)
                    ? item.index : int.MaxValue).ToArray();
                for (int position = 0; position < ordered.Length; position++)
                {
                    var row = ordered[position];
                    var currentPosition = Projects.IndexOf(row);
                    if (currentPosition != position)
                        Projects.Move(currentPosition, position);
                    settings.TryGetValue(row.ProjectItem.SolutionProject.FullPath, out var item);
                    row.ProjectItem.ApplyStartupSettings(item.project);
                }
            }
            finally
            {
                updatingStartupSelection = false;
            }

            RefreshFilter();
            NotifyProjectCommands();
            UpdateProfileCommands();
        }

        private void IncludeNewProjectsInConfiguration()
        {
            var paths = Projects.Select(row => row.ProjectItem.SolutionProject.FullPath).ToArray();
            workingProjects = AppendMissingProjects(workingProjects, paths);
            if (selectedSequenceProfile == null)
                defaultBaseProjects = AppendMissingProjects(defaultBaseProjects, paths);
            foreach (var name in sequenceProfiles.Keys.ToArray())
                sequenceProfiles[name] = AppendMissingProjects(sequenceProfiles[name], paths);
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

            UpdateProfileCommands();
        }

        private void UpdateProfileCommands()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            NotifyProfileAvailability();
            var selected = SelectedSequenceProfileOption;
            bool showAsterisk = selected.Name != null && HasPendingChanges;
            foreach (var option in sequenceProfileOptions.Skip(1))
            {
                var name = GetNamedProfileLabel(option.Name);
                option.DisplayName = showAsterisk && ReferenceEquals(option, selected) ? name + "*" : name;
            }
            OnPropertyChanged(nameof(SelectedSequenceProfileOption));
        }

        private void NotifyProfileAvailability()
        {
            SaveSequenceCommand.NotifyCanExecuteChanged();
            DeleteSequenceProfileCommand.NotifyCanExecuteChanged();
            ImportSequenceProfilesCommand.NotifyCanExecuteChanged();
            foreach (var row in Projects)
                row.ToggleProjectVisibilityCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanSelectSequenceProfile));
        }

        private bool CanSaveSequence() =>
            !solutionClosing && !IsExecutionActive && !ImportSequenceProfilesCommand.IsRunning && profileFileReadable && !string.IsNullOrEmpty(solutionPath)
            && (selectedSequenceProfile != null ? HasPendingChanges :
                workingProjects.Any(project => project.IsHidden) ||
                Projects.Any(row => row.ProjectItem.IsLaunchable && row.ProjectItem.IncludeInStartup))
            && workingProjects.All(project => project.DelayText == null);

        private Task SaveSequenceAsync() => SaveProfileAsync();

        private bool CanDeleteSequenceProfile() =>
            CanSelectSequenceProfile && profileFileReadable && selectedSequenceProfile != null;

        private async Task ImportSequenceProfilesAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanEditProfiles || !profileFileReadable)
                return;

            var path = solutionPath;
            int revision = solutionRevision;
            try
            {
                var (profiles, warnings) = await Task.Run(() => VisualStudioLaunchProfiles.Load(path), cancellationToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (revision != solutionRevision || IsExecutionActive)
                    return;

                if (profiles.Count == 0)
                {
                    foreach (var warning in warnings)
                        await Output.WriteLineAsync(warning);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                    if (revision == solutionRevision)
                    {
                        string message = warnings.Count == 0 ? "No Visual Studio startup profiles were found for this solution."
                            : "No Visual Studio startup profiles could be read. See the SolutionFlow output for details.";
                        SequenceProfileDialogs.ShowImportMessage(message);
                    }
                    return;
                }

                var selected = SequenceProfileDialogs.ChooseProfilesToImport(profiles);
                if (selected.Count == 0 || revision != solutionRevision || IsExecutionActive)
                    return;

                MatchImportedLaunchTargets(selected, warnings);
                var added = await Task.Run(() => SequenceProfilesFile.Import(path, selected), cancellationToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (revision != solutionRevision)
                    return;

                foreach (var profile in added)
                {
                    sequenceProfiles[profile.Key] = profile.Value;
                    if (!sequenceProfileOptions.Any(option => string.Equals(option.Name, profile.Key, StringComparison.OrdinalIgnoreCase)))
                        InsertSequenceProfileOption(profile.Key);
                }
                IncludeNewProjectsInConfiguration();
                UpdateProfileCommands();

                foreach (var warning in warnings)
                    await Output.WriteLineAsync(warning);
                if (added.Count == 0)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                    if (revision == solutionRevision)
                        SequenceProfileDialogs.ShowImportMessage("The selected profiles are already in solutionflow.json.");
                }
                else
                    await Output.WriteLineAsync($"Imported {added.Count} Visual Studio startup profile(s): {string.Join(", ", added.Keys)}.");
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await Output.WriteLineAsync($"Could not import Visual Studio startup profiles: {error.Message}");
                await Output.ActivateAsync();
            }
        }

        private void MatchImportedLaunchTargets(IReadOnlyList<VisualStudioLaunchProfile> selected, List<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var projects = Projects.ToDictionary(row => row.ProjectItem.SolutionProject.FullPath, row => row.ProjectItem, StringComparer.OrdinalIgnoreCase);
            foreach (var profile in selected)
            {
                foreach (var project in profile.Projects.Where(project => project.RunType != RunType.None))
                {
                    if (!projects.TryGetValue(project.ProjectFullPath, out var loaded) || !loaded.IsLaunchable)
                    {
                        warnings.Add($"'{profile.Name}': '{Path.GetFileName(project.ProjectFullPath)}' is currently unavailable for launch.");
                        continue;
                    }

                    var target = project.LaunchProfileName;
                    if (target == null)
                        continue;

                    var match = loaded.LaunchProfiles.FirstOrDefault(option => option.Name == target)
                        ?? loaded.LaunchProfiles.FirstOrDefault(option => option.Name.Replace("&", "&&") == target);
                    if (match != null)
                        project.LaunchProfileName = match.Name;
                    else
                        warnings.Add($"'{profile.Name}': the debug target '{target}' for {loaded.ProjectName} has no matching launchSettings.json profile. SolutionFlow will use its usual launch selection for that project.");
                }
            }
        }

        private async Task DeleteSequenceProfileAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanDeleteSequenceProfile())
                return;

            var option = SelectedSequenceProfileOption;
            var name = option.Name;
            var path = solutionPath;
            var revision = solutionRevision;
            if (!SequenceProfileDialogs.ConfirmDelete(GetNamedProfileLabel(name), SequenceProfilesFile.DefaultProfileLabel)
                || revision != solutionRevision || !ReferenceEquals(option, SelectedSequenceProfileOption))
                return;

            try
            {
                await Task.Run(() => SequenceProfilesFile.Delete(path, name), cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await Output.WriteLineAsync($"Could not delete startup profile '{name}': {error.Message}");
                await Output.ActivateAsync();
                return;
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (revision == solutionRevision)
            {
                defaultBaseProjects = ActiveBaseProjects;
                selectedSequenceProfile = null;
                OnPropertyChanged(nameof(SelectedSequenceProfileOption));
                sequenceProfiles.Remove(name);
                sequenceProfileOptions.Remove(option);
                UpdateProfileCommands();
            }
            await Output.WriteLineAsync($"Deleted startup profile '{name}' from solutionflow.json.");
        }

        private async Task<bool> SaveProfileAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!CanSaveSequence())
                return false;

            var name = selectedSequenceProfile;
            var path = solutionPath;
            var revision = solutionRevision;
            bool isNew = name == null;
            if (isNew)
            {
                name = SequenceProfileDialogs.AskForName(ValidateNewProfileName);
                if (name == null || revision != solutionRevision || !CanSaveSequence())
                    return false;
            }

            var snapshot = workingProjects;
            try
            {
                await Task.Run(() => SequenceProfilesFile.Save(path, name, isNew, snapshot), cancellationToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                if (revision == solutionRevision)
                {
                    sequenceProfiles[name] = snapshot;
                    if (isNew)
                        InsertSequenceProfileOption(name);
                    selectedSequenceProfile = name;
                    defaultBaseProjects = [];
                    IncludeNewProjectsInConfiguration();
                    UpdateProfileCommands();
                }
                await Output.WriteLineAsync($"Saved startup profile '{name}' to solutionflow.json.");
                return true;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await Output.WriteLineAsync($"Could not save startup profile '{name}': {error.Message}");
                await Output.ActivateAsync();
                return false;
            }
        }

        private void InsertSequenceProfileOption(string name)
        {
            var index = 1 + sequenceProfileOptions.Skip(1)
                .Count(option => StringComparer.CurrentCultureIgnoreCase.Compare(option.Name, name) < 0);
            sequenceProfileOptions.Insert(index, new(name, GetNamedProfileLabel(name)));
        }

        private string ValidateNewProfileName(string name)
        {
            if (!SequenceProfilesFile.IsValidName(name) || string.Equals(name, SequenceProfilesFile.DefaultProfileLabel, StringComparison.OrdinalIgnoreCase))
                return $"Enter a name other than {SequenceProfilesFile.DefaultProfileLabel}, without a trailing asterisk.";

            return sequenceProfiles.ContainsKey(name) ? "A startup profile already uses this name." : null;
        }

        private static bool SameConfiguration(IReadOnlyList<StartupProject> left, IReadOnlyList<StartupProject> right) =>
            left.Count == right.Count && !left.Where((project, index) => !SameSettings(project, right[index])).Any();

        private static bool SameSettings(StartupProject left, StartupProject right) =>
            string.Equals(left.ProjectFullPath, right.ProjectFullPath, StringComparison.OrdinalIgnoreCase)
            && left.RunType == right.RunType
            && left.IsHidden == right.IsHidden
            && DebugEnabled(left) == DebugEnabled(right)
            && left.DelayMilliseconds == right.DelayMilliseconds && left.DelayText == right.DelayText
            && left.LaunchProfileName == right.LaunchProfileName;

        private static List<StartupProject> TransferProfileEdits(List<StartupProject> baseline,
            List<StartupProject> edited, List<StartupProject> destination)
        {
            var comparer = StringComparer.OrdinalIgnoreCase;
            var originals = baseline.ToDictionary(project => project.ProjectFullPath, comparer);
            var changes = edited.Where(project => !originals.TryGetValue(project.ProjectFullPath, out var original)
                    || !SameSettings(original, project))
                .ToDictionary(project => project.ProjectFullPath, comparer);
            var result = AppendMissingProjects(destination, changes.Keys.ToArray())
                .Select(project =>
                {
                    if (!changes.TryGetValue(project.ProjectFullPath, out var changed))
                        return project;

                    originals.TryGetValue(project.ProjectFullPath, out var original);
                    return TransferProjectEdits(original, changed, project);
                }).ToList();

            var editedOrder = edited.Select(project => project.ProjectFullPath).ToArray();
            if (baseline.Select(project => project.ProjectFullPath).SequenceEqual(editedOrder, comparer))
                return result;

            var projects = result.ToDictionary(project => project.ProjectFullPath, comparer);
            var sharedPaths = new HashSet<string>(editedOrder.Where(projects.ContainsKey), comparer);
            var reordered = new Queue<StartupProject>(editedOrder.Where(sharedPaths.Contains).Select(path => projects[path]));
            return result.Select(project => sharedPaths.Contains(project.ProjectFullPath) ? reordered.Dequeue() : project).ToList();
        }

        private static StartupProject TransferProjectEdits(StartupProject original, StartupProject edited, StartupProject destination)
        {
            if (original == null)
                return edited;

            bool originalStart = original.RunType != RunType.None;
            bool editedStart = edited.RunType != RunType.None;
            bool start = originalStart != editedStart ? editedStart : destination.RunType != RunType.None;
            bool hidden = original.IsHidden != edited.IsHidden ? edited.IsHidden : destination.IsHidden;
            bool debug = DebugEnabled(original) != DebugEnabled(edited) ? DebugEnabled(edited) : DebugEnabled(destination);
            bool delayChanged = original.DelayMilliseconds != edited.DelayMilliseconds || original.DelayText != edited.DelayText;
            var mode = debug ? RunType.Debug : RunType.Run;
            return new StartupProject
            {
                ProjectFullPath = destination.ProjectFullPath,
                RunType = start && !hidden ? mode : RunType.None,
                IsHidden = hidden,
                LaunchWithDebugger = debug,
                DelayMilliseconds = delayChanged ? edited.DelayMilliseconds : destination.DelayMilliseconds,
                DelayText = delayChanged ? edited.DelayText : destination.DelayText,
                LaunchProfileName = original.LaunchProfileName != edited.LaunchProfileName ? edited.LaunchProfileName : destination.LaunchProfileName
            };
        }

        private static bool DebugEnabled(StartupProject project) => project.LaunchWithDebugger ?? (project.RunType == RunType.Debug);

        private static async Task ReportInvalidDelayAsync(ProjectModel project)
        {
            await Output.WriteLineAsync($"Enter a whole number in Delay (ms) for {project.ProjectName}, for example 5000 or 0.");
            await Output.ActivateAsync();
        }

        private int GetMoveTarget(ProjectItemControlViewModel project, int direction)
        {
            if (IsExecutionActive || !string.IsNullOrWhiteSpace(SearchText))
                return -1;

            int index = Projects.IndexOf(project);
            if (index >= 0)
            {
                for (int target = index + direction; target >= 0 && target < Projects.Count; target += direction)
                {
                    if (FilterProjects(Projects[target]))
                        return target;
                }
            }
            return -1;
        }

        internal IRelayCommand CreateMoveCommand(ProjectItemControlViewModel project, int direction) =>
            new RelayCommand(
                () =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    MoveProject(project, direction);
                },
                () => GetMoveTarget(project, direction) >= 0);

        private void MoveProject(ProjectItemControlViewModel project, int direction)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int target = GetMoveTarget(project, direction);
            if (target < 0)
                return;

            Projects.Move(Projects.IndexOf(project), target);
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

            var project = row.ProjectItem;
            return (ShowNonLaunchableProjects || project.IsLaunchable)
                && (ShowTestProjects || !project.IsTestOrBenchmark)
                && (ShowHiddenProjects || !project.IsHidden)
                && project.ProjectName.IndexOf(SearchText.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;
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
            !row.ProjectItem.IsHidden && row.ProjectItem.IncludeInStartup && row.CanStartProject;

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
                await Task.WhenAll(operations).WithTimeout(ProjectItemControlViewModel.stopTimeout).WithCancellation(cancellationToken);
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

        private static async Task<bool> IsTestOrBenchmarkAsync(Project project)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (project.IsCapabilityMatch("TestContainer")
                || string.Equals(await project.GetAttributeAsync("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(await project.GetAttributeAsync("IsTestingPlatformApplication"), "true", StringComparison.OrdinalIgnoreCase))
                return true;

            var path = project.FullPath;
            var fileName = Path.GetFileNameWithoutExtension(path);
            var suffix = fileName.Substring(fileName.LastIndexOf('.') + 1);
            string[] nameSuffixes = ["Test", "Tests", "UnitTests", "IntegrationTests", "Benchmark", "Benchmarks"];
            if (nameSuffixes.Contains(suffix, StringComparer.OrdinalIgnoreCase))
                return true;

            await TaskScheduler.Default;
            try
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit });
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "PackageReference")
                        continue;

                    var package = reader.GetAttribute("Include");
                    if (string.Equals(package, "BenchmarkDotNet", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(package, "Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
            {
                // Some project types are not backed by a readable MSBuild file.
            }
            return false;
        }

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
