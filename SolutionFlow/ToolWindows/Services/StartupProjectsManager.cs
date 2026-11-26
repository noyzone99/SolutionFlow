// Modified for the SolutionFlow fork.
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell.Settings;
using Newtonsoft.Json;
using SolutionFlow.ToolWindows.Models;
using System.Collections.Generic;
using System.Linq;

namespace SolutionFlow.ToolWindows.Services
{
    public class StartupProjectsManager
    {
        private readonly WritableSettingsStore settingsStore;
        private const string CollectionPath = "SolutionFlow";
        private const string ListPropertyName = "StartupProjects";

        public StartupProjectsManager(IServiceProvider serviceProvider)
        {
            var shellSettingsManager = new ShellSettingsManager(serviceProvider);
            settingsStore = shellSettingsManager.GetWritableSettingsStore(SettingsScope.UserSettings);

            if (!settingsStore.CollectionExists(CollectionPath))
                settingsStore.CreateCollection(CollectionPath);
        }

        public List<StartupProject> LoadStartupProjects(string solutionPath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return ReadSettings().Where(project => IsInSolution(project, solutionPath)).ToList();
        }

        public void SaveStartupProjects(string solutionPath, IEnumerable<StartupProject> projects)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var orderedProjects = projects.ToList();
            var paths = new HashSet<string>(orderedProjects.Select(project => project.ProjectFullPath), StringComparer.OrdinalIgnoreCase);
            foreach (var project in orderedProjects)
                project.SolutionName = solutionPath;

            orderedProjects.AddRange(ReadSettings().Where(project =>
                !IsInSolution(project, solutionPath) || !paths.Contains(project.ProjectFullPath)));
            settingsStore.SetString(CollectionPath, ListPropertyName, JsonConvert.SerializeObject(orderedProjects));
        }

        private List<StartupProject> ReadSettings()
        {
            if (!settingsStore.PropertyExists(CollectionPath, ListPropertyName))
                return [];

            var json = settingsStore.GetString(CollectionPath, ListPropertyName);
            return JsonConvert.DeserializeObject<List<StartupProject>>(json) ?? [];
        }

        private static bool IsInSolution(StartupProject project, string solutionPath) =>
            string.Equals(project.SolutionName, solutionPath, StringComparison.OrdinalIgnoreCase);
    }
}
