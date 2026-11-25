using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using SolutionRunner.ToolWindows.ViewModels;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SolutionRunner.ToolWindows.Views
{
    public partial class SolutionRunnerWindowControl : UserControl
    {
        private bool versionCheckStarted;
        private readonly CancellationToken cancellationToken;
        private IVsWindowSearchHost searchHost;

        public SolutionRunnerWindowControl(SolutionRunnerWindowControlViewModel runner, CancellationToken cancellationToken)
        {
            this.cancellationToken = cancellationToken;
            InitializeComponent();
            DataContext = runner;
            CreateActionsRow();
            Loaded += (_, _) => CheckForNewVersionAsync().Forget();
        }

        private void CreateActionsRow()
        {
            FrameworkElement[] controls =
            [
                VisualStudioControls.CreateIconButton(KnownMonikers.Run, nameof(SolutionRunnerWindowControlViewModel.StartAllSelectedProjectsCommand), "Run startup sequence"),
                VisualStudioControls.CreateIconButton(KnownMonikers.Stop, nameof(SolutionRunnerWindowControlViewModel.StopAllProjectsCommand), "Stop all running projects"),
                VisualStudioControls.CreateIconButton(KnownMonikers.Cancel, nameof(SolutionRunnerWindowControlViewModel.CancelSequenceCommand), "Cancel startup sequence")
            ];
            for (int column = 0; column < controls.Length; column++)
            {
                Grid.SetColumn(controls[column], column);
                ActionsRow.Children.Add(controls[column]);
            }
        }

        internal bool TryAttachFluentSearch(SolutionRunnerWindowControlViewModel runner)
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
            SearchRow.Children.Add(search);
            return true;
        }

        internal void AttachSearch(IVsWindowSearchHostFactory factory, IVsWindowSearch search)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            searchHost = factory.CreateWindowSearchHost(SearchRow, null);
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
                    await SolutionRunnerWindowControlViewModel.Output.WriteLineAsync($"A new version of the extension is available, current version: {currentVersion}, new version: {latestVersion}, Please update to the latest version.");

                    var model = new InfoBarModel([
                            new InfoBarTextSpan($"New version ({latestVersion}) is available. "),
                            new InfoBarButton("Update")], KnownMonikers.Extension, true);

                    InfoBar infoBar = await VS.InfoBar.CreateAsync("01c0a0fa-2ec0-4cb2-9b9c-8d8b9d0454f9", model);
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
                await SolutionRunnerWindowControlViewModel.Output.WriteLineAsync($"Error while checking for new version: {error.Message} | StackTrace: {error.StackTrace}");
            }
        }
    }
}
