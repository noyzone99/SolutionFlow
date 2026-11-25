namespace SolutionRunner
{
    [Command(PackageIds.ShowSolutionRunnerWindowCommand)]
    internal sealed class SolutionRunnerWindowCommand : BaseCommand<SolutionRunnerWindowCommand>
    {
        protected override Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            return SolutionRunnerWindow.ShowAsync();
        }
    }

    [Command(PackageIds.StartStartupSequenceCommand)]
    internal sealed class StartStartupSequenceCommand : BaseCommand<StartStartupSequenceCommand>
    {
        protected override void BeforeQueryStatus(EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var runner = ((SolutionRunnerPackage)Package).Runner;
            Command.Enabled = runner?.StartAllSelectedProjectsCommand.CanExecute(null) ?? KnownUIContexts.SolutionExistsContext.IsActive;
        }

        protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            var runner = await ((SolutionRunnerPackage)Package).GetRunnerAsync();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (runner.StartAllSelectedProjectsCommand.CanExecute(null))
                await runner.StartAllSelectedProjectsCommand.ExecuteAsync(null);
            else if (!runner.StartAllSelectedProjectsCommand.IsRunning && runner.HasProjects)
                await SolutionRunnerWindow.ShowAsync();
        }
    }

    [Command(PackageIds.CancelStartupSequenceCommand)]
    internal sealed class CancelStartupSequenceCommand : BaseCommand<CancelStartupSequenceCommand>
    {
        protected override void BeforeQueryStatus(EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Command.Enabled = ((SolutionRunnerPackage)Package).Runner?.CancelSequenceCommand.CanExecute(null) == true;
        }

        protected override void Execute(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var cancel = ((SolutionRunnerPackage)Package).Runner?.CancelSequenceCommand;
            if (cancel?.CanExecute(null) == true)
                cancel.Execute(null);
        }
    }
}
