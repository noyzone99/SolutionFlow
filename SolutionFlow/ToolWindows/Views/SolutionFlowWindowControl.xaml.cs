// Modified for the SolutionFlow fork.
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using SolutionFlow.ToolWindows.ViewModels;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace SolutionFlow.ToolWindows.Views
{
    public partial class SolutionFlowWindowControl : UserControl
    {
        private bool versionCheckStarted;
        private readonly CancellationToken cancellationToken;
        private IVsWindowSearchHost searchHost;
        private ComboBox profileSelector;

        public SolutionFlowWindowControl(SolutionFlowWindowControlViewModel runner, CancellationToken cancellationToken)
        {
            this.cancellationToken = cancellationToken;
            InitializeComponent();
            DataContext = runner;
            CreateActionsRow(runner);
            var visibility = VisualStudioControls.CreateIconButton(KnownMonikers.Visible, null, "Project visibility filters");
            visibility.Click += (_, _) =>
            {
                var menu = VisibilityFilterHost.ContextMenu;
                menu.PlacementTarget = visibility;
                menu.IsOpen = true;
            };
            VisibilityFilterHost.Content = visibility;
            Loaded += (_, _) => CheckForNewVersionAsync().Forget();
        }

        private void CreateActionsRow(SolutionFlowWindowControlViewModel runner)
        {
            var profile = VisualStudioControls.Create<ComboBox>(VsResourceKeys.ComboBoxStyleKey);
            profile.MinHeight = 24;
            profile.Margin = new Thickness(4, 0, 4, 0);
            profile.DisplayMemberPath = nameof(SolutionFlowWindowControlViewModel.SequenceProfileOption.DisplayName);
            profile.IsSynchronizedWithCurrentItem = false;
            profile.ItemsSource = runner.SequenceProfileOptions;
            profile.SelectedItem = runner.SelectedSequenceProfileOption;
            profileSelector = profile;
            PropertyChangedEventManager.AddHandler(runner, UpdateProfileSelection, nameof(SolutionFlowWindowControlViewModel.SelectedSequenceProfileOption));
            profile.SelectionChanged += (_, args) =>
            {
                if (ReferenceEquals(args.Source, profile) && profile.SelectedItem is SolutionFlowWindowControlViewModel.SequenceProfileOption requested
                    && !ReferenceEquals(requested, runner.SelectedSequenceProfileOption))
                    runner.SelectSequenceProfileAsync(requested.Name).Forget();
            };
            profile.SetBinding(IsEnabledProperty, new Binding(nameof(SolutionFlowWindowControlViewModel.CanSelectSequenceProfile)));
            AutomationProperties.SetName(profile, "Startup profile");

            var deleteIcon = typeof(KnownMonikers).GetProperty("Trash")?.GetValue(null) is ImageMoniker trash ? trash : KnownMonikers.Remove;
            var importSeparator = new Border { Width = 1, Height = 16, Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
            importSeparator.SetResourceReference(Border.BackgroundProperty, VsBrushes.CommandBarMenuSeparatorKey);

            FrameworkElement[] controls =
            [
                VisualStudioControls.CreateIconButton(KnownMonikers.Run, nameof(SolutionFlowWindowControlViewModel.StartAllSelectedProjectsCommand), "Run startup sequence"),
                VisualStudioControls.CreateIconButton(KnownMonikers.Stop, nameof(SolutionFlowWindowControlViewModel.StopAllProjectsCommand), "Stop all running projects"),
                VisualStudioControls.CreateIconButton(KnownMonikers.Cancel, nameof(SolutionFlowWindowControlViewModel.CancelSequenceCommand), "Cancel startup sequence"),
                profile,
                VisualStudioControls.CreateIconButton(KnownMonikers.Save, nameof(SolutionFlowWindowControlViewModel.SaveSequenceCommand), "Save startup profile"),
                VisualStudioControls.CreateIconButton(deleteIcon, nameof(SolutionFlowWindowControlViewModel.DeleteSequenceProfileCommand), "Delete startup profile"),
                importSeparator,
                VisualStudioControls.CreateIconButton(KnownMonikers.VisualStudioDownload, nameof(SolutionFlowWindowControlViewModel.ImportSequenceProfilesCommand), "Import startup profiles from Visual Studio")
            ];
            for (int column = 0; column < controls.Length; column++)
            {
                Grid.SetColumn(controls[column], column);
                ActionsRow.Children.Add(controls[column]);
            }
        }

        private void UpdateProfileSelection(object sender, PropertyChangedEventArgs args)
        {
            if (sender is SolutionFlowWindowControlViewModel runner)
                profileSelector.SelectedItem = runner.SelectedSequenceProfileOption;
        }

        internal bool TryAttachFluentSearch(SolutionFlowWindowControlViewModel runner)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var search = VisualStudioControls.TryCreate<TextBox>("SearchBox");
            if (search == null)
                return false;

            search.GetType().GetProperty("HintText").SetValue(search, "Search");
            search.GetType().GetProperty("ShowSearchButton").SetValue(search, true);
            search.Margin = new Thickness(2, 1, 2, 2);
            search.Text = runner.SearchText;
            AutomationProperties.SetName(search, "Search projects");
            search.TextChanged += (_, _) => runner.SearchText = search.Text;
            SearchBoxHost.Children.Add(search);
            return true;
        }

        internal void AttachSearch(IVsWindowSearchHostFactory factory, IVsWindowSearch search)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            searchHost = factory.CreateWindowSearchHost(SearchBoxHost, null);
            searchHost.SetupSearch(search);
            searchHost.IsVisible = true;
        }

        internal void DetachSearch()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            searchHost?.TerminateSearch();
            searchHost = null;
        }

        private async Task CheckForNewVersionAsync()
        {
            if (versionCheckStarted)
                return;

            versionCheckStarted = true;
            await TaskScheduler.Default;

            try
            {
                var (currentVersion, latestVersion) = await VersionChecker.CheckAsync(cancellationToken);
                if (latestVersion != null)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                    await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"A new version of the extension is available, current version: {currentVersion}, new version: {latestVersion}, Please update to the latest version.");

                    var model = new InfoBarModel([
                            new InfoBarTextSpan($"New version ({latestVersion}) is available. "),
                            new InfoBarButton("Update")], KnownMonikers.Extension, true);

                    InfoBar infoBar = await VS.InfoBar.CreateAsync("a9bf1703-75d0-4106-8288-7c1e9ffb9bef", model);
                    infoBar.ActionItemClicked += (object sender, InfoBarActionItemEventArgs e) =>
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = $"https://marketplace.visualstudio.com/items?itemName={VersionChecker.MarketplaceItem}",
                            UseShellExecute = true
                        });
                    };
                    await infoBar.TryShowInfoBarUIAsync();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                await SolutionFlowWindowControlViewModel.Output.WriteLineAsync($"Error while checking for new version: {error.Message} | StackTrace: {error.StackTrace}");
            }
        }
    }
}
