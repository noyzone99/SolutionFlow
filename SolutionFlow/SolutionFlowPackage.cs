// Modified for the SolutionFlow fork.
global using Community.VisualStudio.Toolkit;
global using Microsoft.VisualStudio.Shell;
global using System;
global using Task = System.Threading.Tasks.Task;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using SolutionFlow.ToolWindows.ViewModels;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SolutionFlow
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration(Vsix.Name, Vsix.Description, Vsix.Version)]
    [ProvideToolWindow(typeof(SolutionFlowWindow.Pane), Style = VsDockStyle.Tabbed, Window = WindowGuids.SolutionExplorer)]
    [ProvideMenuResource("Menus.ctmenu", 9)]
    [ProvideAutoLoad(UIContextGuids80.SolutionExists, PackageAutoLoadFlags.BackgroundLoad)]
    [Guid(PackageGuids.SolutionFlowString)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S101:Types should be named in PascalCase", Justification = "<Pending>")]
    public sealed class SolutionFlowPackage : ToolkitPackage
    {
        private AsyncLazy<SolutionFlowWindowControlViewModel> runner;

        internal SolutionFlowWindowControlViewModel Runner { get; private set; }

        internal Task<SolutionFlowWindowControlViewModel> GetRunnerAsync() => runner.GetValueAsync();

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            runner = new AsyncLazy<SolutionFlowWindowControlViewModel>(CreateRunnerAsync, JoinableTaskFactory);

            await this.RegisterCommandsAsync();
            var menu = await GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            menu?.AddCommand(new StartupProfilesMenuCommand(this));
            this.RegisterToolWindows();

            GetRunnerAsync().Forget();
        }

        private async Task<SolutionFlowWindowControlViewModel> CreateRunnerAsync()
        {
            var model = await SolutionFlowWindowControlViewModel.CreateAsync(this, DisposalToken);
            var service = await GetServiceAsync(typeof(SVsUIShell));
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            var shell = service as IVsUIShell;
            Runner = model;

            model.StartAllSelectedProjectsCommand.CanExecuteChanged += RefreshToolbar;
            model.StopAllProjectsCommand.CanExecuteChanged += RefreshToolbar;
            model.CancelSequenceCommand.CanExecuteChanged += RefreshToolbar;
            model.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == nameof(SolutionFlowWindowControlViewModel.SelectedSequenceProfileOption))
                    RefreshToolbar(sender, args);
            };
            RefreshToolbar(this, EventArgs.Empty);
            return model;

            void RefreshToolbar(object sender, EventArgs args)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                shell?.UpdateCommandUI(0);
            }
        }
    }
}
