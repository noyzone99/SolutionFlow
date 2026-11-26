// Modified for the SolutionFlow fork.
namespace SolutionFlow
{
    using Microsoft.VisualStudio.Threading;
    using SolutionFlow.ToolWindows.Services;
    using SolutionFlow.ToolWindows.ViewModels;
    using System.ComponentModel.Design;

    [Command(PackageIds.ShowSolutionFlowWindowCommand)]
    internal sealed class SolutionFlowWindowCommand : BaseCommand<SolutionFlowWindowCommand>
    {
        protected override Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            return SolutionFlowWindow.ShowAsync();
        }
    }

    [Command(PackageIds.StartStartupSequenceCommand)]
    internal sealed class StartStartupSequenceCommand : BaseCommand<StartStartupSequenceCommand>
    {
        protected override void BeforeQueryStatus(EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var runner = ((SolutionFlowPackage)Package).Runner;
            Command.Text = (runner?.SelectedSequenceProfileOption.DisplayName ?? SequenceProfilesFile.DefaultProfileLabel).Replace("&", "&&");
            // Keep the drop-down available when the current profile is empty and another can be selected.
            Command.Enabled = runner == null ? KnownUIContexts.SolutionExistsContext.IsActive
                : runner.StartAllSelectedProjectsCommand.CanExecute(null)
                    || (runner.CanSelectSequenceProfile && runner.SequenceProfileOptions.Count > 1);
        }

        protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            var runner = await ((SolutionFlowPackage)Package).GetRunnerAsync();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (runner.StartAllSelectedProjectsCommand.CanExecute(null))
                await runner.StartAllSelectedProjectsCommand.ExecuteAsync(null);
            else if (!runner.StartAllSelectedProjectsCommand.IsRunning && runner.HasProjects)
                await SolutionFlowWindow.ShowAsync();
        }
    }

    [Command(PackageIds.StopStartupSequenceCommand)]
    internal sealed class StopStartupSequenceCommand : BaseCommand<StopStartupSequenceCommand>
    {
        protected override void BeforeQueryStatus(EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Command.Enabled = ((SolutionFlowPackage)Package).Runner?.StopAllProjectsCommand.CanExecute(null) == true;
        }

        protected override async Task ExecuteAsync(OleMenuCmdEventArgs e)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var stop = ((SolutionFlowPackage)Package).Runner?.StopAllProjectsCommand;
            if (stop?.CanExecute(null) == true)
                await stop.ExecuteAsync(null);
        }
    }

    internal sealed class StartupProfilesMenuCommand(SolutionFlowPackage package) : OleMenuCommand(
        InvokeProfile, null, QueryProfile, new CommandID(PackageGuids.SolutionFlow, PackageIds.StartupProfileMenuItems))
    {
        private readonly SolutionFlowPackage package = package;

        public override bool DynamicItemMatch(int cmdId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bool matches = GetProfile(cmdId) != null;
            MatchedCommandId = matches ? cmdId : 0;
            return matches;
        }

        private SolutionFlowWindowControlViewModel.SequenceProfileOption GetProfile(int cmdId)
        {
            int index = cmdId - PackageIds.StartupProfileMenuItems;
            var options = package.Runner?.SequenceProfileOptions;
            return options != null && index >= 0 && index < options.Count ? options[index] : null;
        }

        private SolutionFlowWindowControlViewModel.SequenceProfileOption TakeMatchedProfile()
        {
            int id = MatchedCommandId == 0 ? PackageIds.StartupProfileMenuItems : MatchedCommandId;
            MatchedCommandId = 0;
            return GetProfile(id);
        }

        private static void QueryProfile(object sender, EventArgs args)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var command = (StartupProfilesMenuCommand)sender;
            var runner = command.package.Runner;
            var option = command.TakeMatchedProfile();
            command.Visible = option != null;
            command.Enabled = option != null && runner.CanSelectSequenceProfile;
            command.Checked = option != null && ReferenceEquals(option, runner.SelectedSequenceProfileOption);
            command.Text = option?.DisplayName.Replace("&", "&&") ?? string.Empty;
        }

        private static void InvokeProfile(object sender, EventArgs args)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var command = (StartupProfilesMenuCommand)sender;
            var runner = command.package.Runner;
            var option = command.TakeMatchedProfile();
            if (option != null && runner.CanSelectSequenceProfile)
                runner.SelectSequenceProfileAsync(option.Name).Forget();
        }
    }

    [Command(PackageIds.CancelStartupSequenceCommand)]
    internal sealed class CancelStartupSequenceCommand : BaseCommand<CancelStartupSequenceCommand>
    {
        protected override void BeforeQueryStatus(EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Command.Enabled = ((SolutionFlowPackage)Package).Runner?.CancelSequenceCommand.CanExecute(null) == true;
        }

        protected override void Execute(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var cancel = ((SolutionFlowPackage)Package).Runner?.CancelSequenceCommand;
            if (cancel?.CanExecute(null) == true)
                cancel.Execute(null);
        }
    }
}
