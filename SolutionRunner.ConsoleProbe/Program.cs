using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SolutionRunner.ConsoleProbe
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            if (args.Length != 1 || !uint.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint processId)
                || processId == 0 || processId == uint.MaxValue)
                return;

            // Attaching is process-wide. Perform it here so Visual Studio keeps its own console state.
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            if (!AttachConsole(processId))
                return;

            var title = new StringBuilder(32768);
            var originalTitle = new StringBuilder(32768);
            IntPtr window;
            try
            {
                window = GetConsoleWindow();
                GetConsoleTitle(title, title.Capacity);
                GetConsoleOriginalTitle(originalTitle, originalTitle.Capacity);
            }
            finally
            {
                FreeConsole();
            }

            output.WriteLine(window.ToInt64().ToString(CultureInfo.InvariantCulture));
            output.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(title.ToString())));
            output.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(originalTitle.ToString())));
        }

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(uint processId);

        [DllImport("kernel32.dll")]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetConsoleTitle(StringBuilder title, int size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetConsoleOriginalTitle(StringBuilder title, int size);
    }
}
