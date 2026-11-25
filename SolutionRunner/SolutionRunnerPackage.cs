global using Community.VisualStudio.Toolkit;
global using Microsoft.VisualStudio.Shell;
global using System;
global using Task = System.Threading.Tasks.Task;
using Microsoft.VisualStudio.Threading;
using SolutionRunner.ToolWindows.ViewModels;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SolutionRunner
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration(Vsix.Name, Vsix.Description, Vsix.Version)]
    [ProvideToolWindow(typeof(SolutionRunnerWindow.Pane), Style = VsDockStyle.Tabbed, Window = WindowGuids.SolutionExplorer)]
    [ProvideMenuResource("Menus.ctmenu", 7)]
    [Guid(PackageGuids.SolutionRunnerString)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Minor Code Smell", "S101:Types should be named in PascalCase", Justification = "<Pending>")]
    public sealed class SolutionRunnerPackage : ToolkitPackage
    {
        private AsyncLazy<SolutionRunnerWindowControlViewModel> runner;

        internal SolutionRunnerWindowControlViewModel Runner { get; private set; }

        internal Task<SolutionRunnerWindowControlViewModel> GetRunnerAsync() => runner.GetValueAsync();

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            runner = new AsyncLazy<SolutionRunnerWindowControlViewModel>(
                async () => Runner = await SolutionRunnerWindowControlViewModel.CreateAsync(this, DisposalToken),
                JoinableTaskFactory);

            await this.RegisterCommandsAsync();
            this.RegisterToolWindows();
        }
    }
}
