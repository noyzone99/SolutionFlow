using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace SolutionRunner.ToolWindows.Views
{
    internal static class VisualStudioControls
    {
        private static readonly Lazy<Assembly> fluentStyles = new(FindFluentStyles);

        internal static Type GetFluentType(string name) =>
            fluentStyles.Value?.GetType($"Microsoft.VisualStudio.Shell.Controls.{name}");

        internal static T TryCreate<T>(string name) where T : Control
        {
            // The Fluent types resolve the host's templates using their own DefaultStyleKey.
            var fluentType = GetFluentType(name);
            return fluentType != null && typeof(T).IsAssignableFrom(fluentType) ? (T)Activator.CreateInstance(fluentType) : null;
        }

        internal static T Create<T>(object classicStyle, string fluentName = null) where T : Control, new()
        {
            var fluentControl = TryCreate<T>(fluentName ?? typeof(T).Name);
            if (fluentControl != null)
                return fluentControl;

            var classicControl = new T();
            classicControl.SetResourceReference(FrameworkElement.StyleProperty, classicStyle);
            return classicControl;
        }

        internal static void SetButtonKind(Button button, string kind)
        {
            var property = button.GetType().GetProperty("Kind");
            if (property?.PropertyType.IsEnum == true)
                property.SetValue(button, Enum.Parse(property.PropertyType, kind));
        }

        internal static Button CreateIconButton(ImageMoniker icon, string command, string name)
        {
            var button = Create<Button>(VsResourceKeys.ButtonStyleKey);
            SetButtonKind(button, "Subtle");
            button.Width = 22;
            button.Height = 21;
            button.MinWidth = 0;
            button.MinHeight = 0;
            button.Padding = new Thickness(0);
            var image = new CrispImage { Moniker = icon };
            button.Content = image;
            button.IsEnabledChanged += (_, args) =>
            {
                bool enabled = (bool)args.NewValue;
                image.Grayscale = !enabled;
                image.Opacity = enabled ? 1 : 0.5;
            };
            button.ToolTip = name;
            if (command != null)
                button.SetBinding(Button.CommandProperty, new Binding(command));
            AutomationProperties.SetName(button, name);
            return button;
        }

        private static Assembly FindFluentStyles()
        {
            var shellVersion = typeof(VsResourceKeys).Assembly.GetName().Version;
            if (shellVersion.Major < 18)
                return null;

            try
            {
                return Assembly.Load($"Microsoft.VisualStudio.Shell.Styles, Version={shellVersion}, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (FileLoadException)
            {
                return null;
            }
        }
    }
}
