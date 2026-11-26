// Modified for the SolutionFlow fork.
namespace SolutionFlow.ToolWindows.Models
{
    public class StartupProject
    {
        public string SolutionName { get; set; }
        public string ProjectFullPath { get; set; }
        public RunType RunType { get; set; }
        public bool? LaunchWithDebugger { get; set; }
        public string LaunchProfileName { get; set; }
        public int DelayMilliseconds { get; set; }
        public bool IsHidden { get; set; }
        internal string DelayText { get; set; }
    }
}
