using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SolutionRunner.ToolWindows.Models
{
    public class ProjectModel : ObservableObject
    {
        private string projectName;
        public string ProjectName
        {
            get => projectName;
            set => SetProperty(ref projectName, value);
        }

        public Project SolutionProject { get; set; }
        public ImageMoniker Icon { get; set; }
        public bool IsLaunchable { get; set; }
        public bool IsTestOrBenchmark { get; set; }
        public bool IsStopped => !IsRunning;
        public bool CanEditSettings => IsStopped && !IsStartingOrStopping;
        public bool ShowAttach => IsRunning && !IsDebugging;
        public bool ShowDetach => IsRunning && IsDebugging;

        private IReadOnlyList<LaunchProfile> launchProfiles = [];
        public IReadOnlyList<LaunchProfile> LaunchProfiles => launchProfiles;
        public bool HasLaunchProfiles => launchProfiles.Count > 0;

        private LaunchProfile selectedProfile;
        public LaunchProfile SelectedProfile
        {
            get => selectedProfile;
            set
            {
                if (value != null && SetProperty(ref selectedProfile, value))
                    LaunchProfileName = value.Name;
            }
        }

        private string launchProfileName;
        internal string LaunchProfileName
        {
            get => launchProfileName;
            set => SetProperty(ref launchProfileName, value);
        }

        internal void SetLaunchProfiles(IReadOnlyList<LaunchProfile> profiles)
        {
            if (LaunchProfiles.Select(profile => profile.Name).SequenceEqual(profiles.Select(profile => profile.Name)))
                return;

            var selection = profiles.FirstOrDefault(profile => profile.Name == LaunchProfileName)
                ?? profiles.FirstOrDefault();
            launchProfiles = profiles;
            OnPropertyChanged(nameof(LaunchProfiles));
            SetProperty(ref selectedProfile, selection, nameof(SelectedProfile));
            OnPropertyChanged(nameof(HasLaunchProfiles));
        }

        private bool includeInStartup;
        public bool IncludeInStartup
        {
            get => includeInStartup;
            set => SetProperty(ref includeInStartup, value && !IsHidden);
        }

        private bool isHidden;
        public bool IsHidden
        {
            get => isHidden;
            internal set
            {
                if (isHidden == value)
                    return;

                if (value)
                    IncludeInStartup = false;
                SetProperty(ref isHidden, value);
                OnPropertyChanged(nameof(CanIncludeInSequence));
                OnPropertyChanged(nameof(VisibilityIcon));
                OnPropertyChanged(nameof(VisibilityAction));
            }
        }

        public bool CanIncludeInSequence => !IsHidden;
        public ImageMoniker VisibilityIcon => IsHidden ? KnownMonikers.StatusHidden : KnownMonikers.Visible;
        public string VisibilityAction => IsHidden ? "Show project in this profile" : "Hide project in this profile";

        private bool launchWithDebugger;
        public bool LaunchWithDebugger
        {
            get => launchWithDebugger;
            set => SetProperty(ref launchWithDebugger, value);
        }

        private int delayMilliseconds;
        public int DelayMilliseconds
        {
            get => delayMilliseconds;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), "Enter a delay of zero or more milliseconds.");

                SetProperty(ref delayMilliseconds, value);
            }
        }

        private string delayText;
        public string DelayText
        {
            get => delayText ?? DelayMilliseconds.ToString(CultureInfo.InvariantCulture);
            set
            {
                if (SetProperty(ref delayText, value ?? string.Empty) && TryReadDelay(out int milliseconds))
                    DelayMilliseconds = milliseconds;
            }
        }

        internal bool TryReadDelay(out int milliseconds) =>
            int.TryParse(DelayText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds);

        internal void ApplyStartupSettings(StartupProject settings)
        {
            var previousDelay = DelayText;
            IsHidden = settings?.IsHidden == true;
            IncludeInStartup = settings != null && settings.RunType != RunType.None;
            LaunchWithDebugger = settings?.LaunchWithDebugger ?? (settings?.RunType == RunType.Debug);
            DelayMilliseconds = Math.Max(0, settings?.DelayMilliseconds ?? 0);
            delayText = settings?.DelayText;
            if (previousDelay != DelayText)
                OnPropertyChanged(nameof(DelayText));
            LaunchProfileName = settings?.LaunchProfileName;
            var selection = LaunchProfiles.FirstOrDefault(profile => profile.Name == LaunchProfileName)
                ?? LaunchProfiles.FirstOrDefault();
            SetProperty(ref selectedProfile, selection, nameof(SelectedProfile));
        }

        private bool isStartingOrStopping;
        public bool IsStartingOrStopping
        {
            get => isStartingOrStopping;
            set
            {
                if (SetProperty(ref isStartingOrStopping, value))
                    OnPropertyChanged(nameof(CanEditSettings));
            }
        }

        private bool isRunning;
        public bool IsRunning
        {
            get => isRunning;
            set
            {
                if (SetProperty(ref isRunning, value))
                {
                    OnPropertyChanged(nameof(IsStopped));
                    OnPropertyChanged(nameof(CanEditSettings));
                    OnPropertyChanged(nameof(ShowAttach));
                    OnPropertyChanged(nameof(ShowDetach));
                }
            }
        }

        private bool isDebugging;
        public bool IsDebugging
        {
            get => isDebugging;
            set
            {
                if (SetProperty(ref isDebugging, value))
                {
                    OnPropertyChanged(nameof(ShowAttach));
                    OnPropertyChanged(nameof(ShowDetach));
                }
            }
        }

        private bool haveBuildError;
        public bool HaveBuildError
        {
            get => haveBuildError;
            set => SetProperty(ref haveBuildError, value);
        }

        private int numberOfWarnings;
        public int NumberOfWarnings
        {
            get => numberOfWarnings;
            set => SetProperty(ref numberOfWarnings, value);
        }

        private int numberOfErrors;
        public int NumberOfErrors
        {
            get => numberOfErrors;
            set => SetProperty(ref numberOfErrors, value);
        }
        public OutputWindowPane Output { get; set; }

        public StartupProject ToStartupProject()
        {
            var mode = LaunchWithDebugger ? RunType.Debug : RunType.Run;
            bool validDelay = TryReadDelay(out int delay);
            return new StartupProject
            {
                ProjectFullPath = SolutionProject.FullPath,
                RunType = IncludeInStartup ? mode : RunType.None,
                LaunchWithDebugger = LaunchWithDebugger,
                LaunchProfileName = LaunchProfileName,
                IsHidden = IsHidden,
                DelayMilliseconds = validDelay ? delay : DelayMilliseconds,
                DelayText = validDelay ? null : DelayText
            };
        }
    }

    public sealed class LaunchProfile(string name)
    {
        public string Name { get; } = name;
        public string DisplayName => Name ?? "VS active";
        public string Description => Name ?? "Use the active launch profile in Visual Studio";
    }
}
