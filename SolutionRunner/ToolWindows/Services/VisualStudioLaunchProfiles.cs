using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SolutionRunner.ToolWindows.Models;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SolutionRunner.ToolWindows.Services
{
    internal sealed class VisualStudioLaunchProfile(string name, bool isUserProfile, List<StartupProject> projects)
    {
        internal string Name { get; } = name;
        internal string SourceLabel => isUserProfile ? "VS User" : "VS Shared";
        internal List<StartupProject> Projects { get; } = projects;
    }

    internal static class VisualStudioLaunchProfiles
    {
        internal static (List<VisualStudioLaunchProfile> Profiles, List<string> Warnings) Load(string solutionPath)
        {
            var sharedPath = Path.ChangeExtension(solutionPath, ".slnLaunch");
            var solutionFolder = Path.GetDirectoryName(solutionPath);
            var profiles = new List<VisualStudioLaunchProfile>();
            var warnings = new List<string>();
            Read(sharedPath, isUserProfile: false);
            Read(sharedPath + ".user", isUserProfile: true);
            return (profiles, warnings);

            void Read(string path, bool isUserProfile)
            {
                JArray entries;
                try
                {
                    using var file = File.OpenText(path);
                    using var reader = new JsonTextReader(file) { DateParseHandling = DateParseHandling.None };
                    entries = JArray.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"Could not read {Path.GetFileName(path)}: {error.Message}");
                    return;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        profiles.Add(ParseProfile(entry, solutionFolder, isUserProfile));
                    }
                    catch (Exception error) when (error is JsonException or ArgumentException or IOException or NotSupportedException)
                    {
                        warnings.Add($"Skipped a profile from {Path.GetFileName(path)}: {error.Message}");
                    }
                }
            }
        }

        private static VisualStudioLaunchProfile ParseProfile(JToken entry, string solutionFolder, bool isUserProfile)
        {
            var definition = entry as JObject;
            var name = ReadText(definition, "Name")?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
                throw new JsonException("A startup profile must have a valid name.");

            if (definition.GetValue("Projects", StringComparison.OrdinalIgnoreCase) is not JArray rows)
                throw new JsonException($"'{name}' must contain a project list.");

            var projects = new List<StartupProject>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var project = row as JObject;
                // Early versions of Visual Studio used Name for the solution-relative project path.
                var path = ReadText(project, "Path") ?? ReadText(project, "Name");
                if (string.IsNullOrWhiteSpace(path))
                    throw new JsonException($"'{name}' contains a project without a path.");

                var fullPath = Path.GetFullPath(Path.Combine(solutionFolder, path));
                if (!paths.Add(fullPath))
                    throw new JsonException($"'{name}' contains the same project more than once: '{path}'.");

                var action = ReadText(project, "Action");
                var runType = action?.ToUpperInvariant() switch
                {
                    "START" => RunType.Debug,
                    "STARTWITHOUTDEBUGGING" => RunType.Run,
                    "NONE" => RunType.None,
                    _ => throw new JsonException($"'{name}' has an unsupported startup action for '{path}'.")
                };
                var launchProfile = ReadText(project, "DebugTarget");
                projects.Add(new StartupProject
                {
                    ProjectFullPath = fullPath,
                    RunType = runType,
                    LaunchWithDebugger = runType == RunType.Debug,
                    LaunchProfileName = string.IsNullOrWhiteSpace(launchProfile) ? null : launchProfile
                });
            }
            return new VisualStudioLaunchProfile(name, isUserProfile, projects);
        }

        private static string ReadText(JObject item, string property) =>
            item?.GetValue(property, StringComparison.OrdinalIgnoreCase) is JValue { Type: JTokenType.String } value
                ? (string)value : null;
    }
}
