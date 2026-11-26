// Modified for the SolutionFlow fork.
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Threading;
using SolutionFlow.ToolWindows.Models;
using SolutionFlow.ToolWindows.ViewModels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace SolutionFlow.ToolWindows.Views
{
    public partial class ProjectItemControl : UserControl
    {
        private static bool controlsReported;

        public ProjectItemControl()
        {
            InitializeComponent();

            var moveUp = VisualStudioControls.CreateIconButton(KnownMonikers.MoveUp, nameof(ProjectItemControlViewModel.MoveProjectUpCommand),
                "Move project up");
            MoveUpHost.Content = moveUp;
            MoveDownHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.MoveDown, nameof(ProjectItemControlViewModel.MoveProjectDownCommand),
                "Move project down");
            StartHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.Run, nameof(ProjectItemControlViewModel.StartProjectCommand), "Start project");
            RestartHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.Restart, nameof(ProjectItemControlViewModel.RestartProjectCommand), "Restart project");
            FocusHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.BringToFront, nameof(ProjectItemControlViewModel.FocusProjectWindowCommand), "Focus project window or terminal");
            StopHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.Stop, nameof(ProjectItemControlViewModel.StopProjectCommand), "Stop project");
            AttachHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.AddConnection, nameof(ProjectItemControlViewModel.AttachProjectCommand), "Attach debugger");
            DetachHost.Content = VisualStudioControls.CreateIconButton(KnownMonikers.Disconnect, nameof(ProjectItemControlViewModel.DetachProjectCommand), "Detach debugger");
            var visibility = VisualStudioControls.CreateIconButton(KnownMonikers.CloakOrHide,
                nameof(ProjectItemControlViewModel.ToggleProjectVisibilityCommand), "Hide project in this profile");
            var image = (CrispImage)visibility.Content;
            image.SetBinding(CrispImage.MonikerProperty, new Binding(ProjectProperty(nameof(ProjectModel.VisibilityIcon))));
            var visibilityAction = new Binding(ProjectProperty(nameof(ProjectModel.VisibilityAction)));
            visibility.SetBinding(ToolTipProperty, visibilityAction);
            visibility.SetBinding(AutomationProperties.NameProperty, visibilityAction);
            VisibilityHost.Content = visibility;

            var include = CreateCheckBox("In sequence", nameof(ProjectModel.IncludeInStartup), "Include this project in the startup sequence");
            include.SetBinding(IsEnabledProperty, new Binding(ProjectProperty(nameof(ProjectModel.CanIncludeInSequence))));
            IncludeHost.Content = include;
            DebugHost.Content = CreateCheckBox("Attach debugger", nameof(ProjectModel.LaunchWithDebugger), "Launch this project with the debugger attached");

            var delay = VisualStudioControls.Create<TextBox>(VsResourceKeys.TextBoxStyleKey);
            delay.MinHeight = 20;
            delay.VerticalContentAlignment = VerticalAlignment.Center;
            delay.Padding = new Thickness(5, 0, 25, 0);
            delay.SetBinding(TextBox.TextProperty, new Binding(ProjectProperty(nameof(ProjectModel.DelayText)))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            AutomationProperties.SetName(delay, "Delay before launch in milliseconds");
            DelayHost.Content = delay;

            var profile = VisualStudioControls.Create<ComboBox>(VsResourceKeys.ComboBoxStyleKey);
            profile.MinHeight = 20;
            profile.DisplayMemberPath = nameof(LaunchProfile.Name);
            profile.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(ProjectProperty(nameof(ProjectModel.LaunchProfiles))));
            profile.SetBinding(ComboBox.SelectedItemProperty, new Binding(ProjectProperty(nameof(ProjectModel.SelectedProfile)))
            {
                Mode = BindingMode.TwoWay
            });
            profile.SetBinding(ToolTipProperty, new Binding(ProjectProperty($"{nameof(ProjectModel.SelectedProfile)}.{nameof(LaunchProfile.Name)}")));
            AutomationProperties.SetName(profile, "Launch profile");
            ProfileHost.Content = profile;

            ReportControlTypes(delay, include, profile, moveUp);
        }

        private static void ReportControlTypes(TextBox delay, CheckBox include, ComboBox profile, Button moveUp)
        {
            if (controlsReported || SolutionFlowWindowControlViewModel.Output is not { } output)
                return;

            controlsReported = true;
            output.WriteLineAsync($"Project row UI: {delay.GetType().FullName}, {include.GetType().FullName}, {profile.GetType().FullName}, {moveUp.GetType().FullName}.").Forget();
        }

        private static CheckBox CreateCheckBox(string label, string property, string tooltip)
        {
            var checkBox = VisualStudioControls.Create<CheckBox>(VsResourceKeys.CheckBoxStyleKey);
            checkBox.Content = label;
            checkBox.ToolTip = tooltip;
            checkBox.SetBinding(CheckBox.IsCheckedProperty, new Binding(ProjectProperty(property)) { Mode = BindingMode.TwoWay });
            return checkBox;
        }

        private static string ProjectProperty(string property) => $"{nameof(ProjectItemControlViewModel.ProjectItem)}.{property}";

    }
}
