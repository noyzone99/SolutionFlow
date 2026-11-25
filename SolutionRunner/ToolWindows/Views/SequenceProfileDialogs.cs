using Microsoft.VisualStudio.PlatformUI;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SolutionRunner.ToolWindows.Views
{
    internal enum ProfileSwitchChoice
    {
        Cancel,
        Save,
        MoveChanges,
        Discard
    }

    internal static class SequenceProfileDialogs
    {
        internal static string AskForName(Func<string, string> validateName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = CreateDialog("Save Startup Profile", out var body, out var buttons, isMessage: false);
            var nameBox = VisualStudioControls.Create<TextBox>(VsResourceKeys.ThemedDialogTextBoxStyleKey);
            AutomationProperties.SetName(nameBox, "Profile name");
            var label = new Label { Target = nameBox, Content = "_Profile name", Padding = new Thickness(0, 0, 0, 6) };
            label.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            body.Children.Add(label);
            body.Children.Add(nameBox);
            var validation = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
            validation.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            body.Children.Add(validation);
            string acceptedName = null;

            AddButton(buttons, "Save", () =>
            {
                var name = nameBox.Text.Trim();
                var error = validateName(name);
                if (error == null)
                {
                    acceptedName = name;
                    window.DialogResult = true;
                    return;
                }

                validation.Text = error;
                validation.Visibility = Visibility.Visible;
                nameBox.Focus();
                nameBox.SelectAll();
            }, isDefault: true);
            AddButton(buttons, "Cancel", () => window.DialogResult = false, isCancel: true);
            window.Loaded += (_, _) => nameBox.Focus();
            ShowModal(window);
            return acceptedName;
        }

        internal static ProfileSwitchChoice ConfirmSwitch(string source, string destination, bool canSave)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = CreateDialog("Unsaved Startup Profile", out var body, out var buttons, isMessage: true);
            string description = source == null ? "the current configuration" : $"'{source}'";
            string message = $"What should happen to changes in {description} before switching to '{destination}'?";
            if (!canSave)
                message += " The current configuration cannot be saved yet.";
            body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            var choice = ProfileSwitchChoice.Cancel;

            void Confirm(ProfileSwitchChoice result)
            {
                choice = result;
                window.DialogResult = true;
            }

            var save = AddButton(buttons, source == null ? "Save as New" : "Save", () => Confirm(ProfileSwitchChoice.Save));
            save.IsEnabled = canSave;
            var move = AddButton(buttons, "Move Changes", () => Confirm(ProfileSwitchChoice.MoveChanges), isDefault: true);
            move.ToolTip = "Apply your edits to the destination without saving them.";
            AddButton(buttons, "Discard", () => Confirm(ProfileSwitchChoice.Discard));
            AddButton(buttons, "Cancel", () => window.DialogResult = false, isCancel: true);
            ShowModal(window);
            return choice;
        }

        internal static bool ConfirmDelete(string name, string defaultLabel)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = CreateDialog("Delete Startup Profile", out var body, out var buttons, isMessage: true);
            body.Children.Add(new TextBlock
            {
                Text = $"Delete the saved startup profile '{name}'? The current startup configuration will stay available as {defaultLabel}.",
                TextWrapping = TextWrapping.Wrap
            });

            bool confirmed = false;
            AddButton(buttons, "Delete", () =>
            {
                confirmed = true;
                window.DialogResult = true;
            });
            AddButton(buttons, "Cancel", () => window.DialogResult = false, isDefault: true, isCancel: true);
            ShowModal(window);
            return confirmed;
        }

        private static Window CreateDialog(string title, out StackPanel body, out StackPanel buttons, bool isMessage)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var nativeWindow = VisualStudioControls.TryCreate<Window>(isMessage ? "MessageWindow" : "DialogWindow");
            var window = nativeWindow ?? new DialogWindow();
            window.Title = title;
            window.Width = isMessage ? 560 : 466;
            window.SizeToContent = SizeToContent.Height;
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;

            body = new StackPanel();
            buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            if (nativeWindow != null)
            {
                var type = nativeWindow.GetType();
                type.GetProperty(isMessage ? "MessageContent" : "DialogContent").SetValue(window, body);
                type.GetProperty("FooterContent").SetValue(window, buttons);
                type.GetProperty("ShowFooter").SetValue(window, true);
                type.GetProperty("CanCopy").SetValue(window, false);
            }
            else
            {
                window.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
                window.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
                buttons.Margin = new Thickness(0, 16, 0, 0);
                var content = new StackPanel { Margin = new Thickness(16) };
                content.Children.Add(body);
                content.Children.Add(buttons);
                window.Content = content;
            }

            return window;
        }

        private static Button AddButton(Panel panel, string label, Action click, bool isDefault = false, bool isCancel = false)
        {
            var button = VisualStudioControls.Create<Button>(VsResourceKeys.ThemedDialogButtonStyleKey, "DialogButton");
            button.Content = label;
            button.MinWidth = 84;
            button.Margin = new Thickness(4, 0, 4, 0);
            button.IsDefault = isDefault;
            button.IsCancel = isCancel;
            VisualStudioControls.SetButtonKind(button, "Standard");
            button.GetType().GetProperty("CornerRadius")?.SetValue(button, new CornerRadius(4));
            button.Click += (_, _) => click();
            panel.Children.Add(button);
            return button;
        }

        private static void ShowModal(Window window)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (window is DialogWindow classic)
                classic.ShowModal();
            else
            {
                var type = window.GetType();
                (type.GetMethod("ShowMessage") ?? type.GetMethod("ShowModal")).Invoke(window, null);
            }
        }
    }
}
