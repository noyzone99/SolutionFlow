using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SolutionFlow.ToolWindows.Models;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SolutionFlow.ToolWindows.Services
{
    internal static class SequenceProfilesFile
    {
        private const string FileName = "solutionflow.json";
        private const string PreviewFileName = "launchbaton.json";
        private const string LegacyFileName = "solutionrunner.json";
        internal const string DefaultProfileLabel = "<default>";

        internal static Dictionary<string, List<StartupProject>> Load(string solutionPath)
        {
            var folder = Path.GetDirectoryName(solutionPath);
            return Parse(ReadDocument(folder), folder);
        }

        internal static void Save(string solutionPath, string name, bool isNew, IReadOnlyList<StartupProject> projects)
        {
            UpdateProfiles(solutionPath, (profiles, folder) =>
            {
                var existing = FindProfile(profiles, name);
                if (isNew && existing != null)
                    throw new IOException($"A profile named '{name}' already exists.");
                if (!isNew && existing == null)
                    throw new IOException($"Profile '{name}' was removed from {FileName}.");

                profiles[existing?.Name ?? name] = SerializeProjects(folder, projects);
                return true;
            });
        }

        internal static Dictionary<string, List<StartupProject>> Import(string solutionPath, IReadOnlyList<VisualStudioLaunchProfile> selected)
        {
            var added = new Dictionary<string, List<StartupProject>>(StringComparer.OrdinalIgnoreCase);
            UpdateProfiles(solutionPath, (profiles, folder) =>
            {
                foreach (var profile in selected)
                {
                    var rows = SerializeProjects(folder, profile.Projects);
                    var qualifiedName = $"{profile.Name} ({profile.SourceLabel})";
                    var name = IsValidName(profile.Name) && !string.Equals(profile.Name, DefaultProfileLabel, StringComparison.OrdinalIgnoreCase)
                        ? profile.Name : qualifiedName;
                    var existing = FindProfile(profiles, name);
                    int copy = 1;
                    while (existing != null && !JToken.DeepEquals(existing.Value, rows))
                    {
                        name = copy == 1 && name != qualifiedName ? qualifiedName : $"{qualifiedName} {copy}";
                        existing = FindProfile(profiles, name);
                        copy++;
                    }

                    if (existing == null)
                    {
                        profiles[name] = rows;
                        added.Add(name, profile.Projects);
                    }
                }
                return added.Count > 0;
            });
            return added;
        }

        private static JArray SerializeProjects(string folder, IEnumerable<StartupProject> projects) =>
            JArray.FromObject(projects.Select(project => new StoredProject
            {
                Path = GetPortablePath(folder, project.ProjectFullPath),
                Start = !project.IsHidden && project.RunType != RunType.None,
                Debug = project.LaunchWithDebugger ?? (project.RunType == RunType.Debug),
                WaitBeforeMs = project.DelayMilliseconds,
                LaunchProfile = project.LaunchProfileName,
                Hidden = project.IsHidden
            }));

        internal static void Delete(string solutionPath, string name)
        {
            UpdateProfiles(solutionPath, (profiles, _) =>
            {
                var profile = FindProfile(profiles, name);
                if (profile == null)
                    return false;

                profile.Remove();
                return true;
            });
        }

        private static JProperty FindProfile(JObject profiles, string name) =>
            profiles.Properties().FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

        private static void UpdateProfiles(string solutionPath, Func<JObject, string, bool> update)
        {
            var folder = Path.GetDirectoryName(solutionPath);
            var path = Path.Combine(folder, FileName);
            using var gate = new Mutex(false, @"Local\SolutionFlow.ProfileSave");
            try
            {
                if (!gate.WaitOne(TimeSpan.FromSeconds(5)))
                    throw new IOException("Another Visual Studio instance is updating startup profiles.");
            }
            catch (AbandonedMutexException)
            {
                // The previous writer exited. Only a complete file can have been published.
            }

            var temporary = Path.Combine(folder, $".solutionflow.{Guid.NewGuid():N}.tmp");
            try
            {
                var document = ReadDocument(folder);
                Parse(document, folder);
                if (!update((JObject)document["profiles"], folder))
                    return;

                File.WriteAllText(temporary, document.ToString(Formatting.Indented) + Environment.NewLine);
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                gate.ReleaseMutex();
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private static JObject ReadDocument(string folder)
        {
            foreach (var fileName in new[] { FileName, PreviewFileName, LegacyFileName })
            {
                try
                {
                    return JObject.Parse(File.ReadAllText(Path.Combine(folder, fileName)), new JsonLoadSettings
                    {
                        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                    });
                }
                catch (FileNotFoundException)
                {
                    // Try the previous fork's profile file when the current one is absent.
                }
            }
            return new JObject { ["profiles"] = new JObject() };
        }

        private static Dictionary<string, List<StartupProject>> Parse(JObject document, string folder)
        {
            if (document["profiles"] is not JObject profiles)
                throw new JsonException($"'{FileName}' must contain a 'profiles' object.");

            var result = new Dictionary<string, List<StartupProject>>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in profiles.Properties())
            {
                if (!IsValidName(profile.Name) || result.ContainsKey(profile.Name) || profile.Value is not JArray rows)
                    throw new JsonException($"Invalid startup profile '{profile.Name}' in {FileName}.");

                var projects = new List<StartupProject>();
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    var step = row.ToObject<StoredProject>();
                    if (step == null || string.IsNullOrWhiteSpace(step.Path) || step.WaitBeforeMs < 0)
                        throw new JsonException($"Invalid project in startup profile '{profile.Name}'.");

                    var path = Path.GetFullPath(Path.Combine(folder, step.Path));
                    if (!paths.Add(path))
                        throw new JsonException($"Duplicate project path '{step.Path}' in profile '{profile.Name}'.");

                    var runMode = step.Debug ? RunType.Debug : RunType.Run;
                    projects.Add(new StartupProject
                    {
                        ProjectFullPath = path,
                        RunType = step.Start && !step.Hidden ? runMode : RunType.None,
                        LaunchWithDebugger = step.Debug,
                        DelayMilliseconds = step.WaitBeforeMs,
                        LaunchProfileName = step.LaunchProfile,
                        IsHidden = step.Hidden
                    });
                }
                result.Add(profile.Name, projects);
            }
            return result;
        }

        internal static bool IsValidName(string name) =>
            !string.IsNullOrWhiteSpace(name) && name == name.Trim() && !name.EndsWith("*", StringComparison.Ordinal)
            && !name.Any(char.IsControl);

        private static string GetPortablePath(string folder, string path)
        {
            var root = new Uri(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
            var relative = root.MakeRelativeUri(new Uri(path));
            return relative.IsAbsoluteUri ? path : Uri.UnescapeDataString(relative.ToString());
        }

        private sealed class StoredProject
        {
            [JsonProperty("path", Required = Required.Always)]
            public string Path { get; set; }

            [JsonProperty("start")]
            public bool Start { get; set; }

            [JsonProperty("debug")]
            public bool Debug { get; set; }

            [JsonProperty("waitBeforeMs")]
            public int WaitBeforeMs { get; set; }

            [JsonProperty("launchProfile", NullValueHandling = NullValueHandling.Ignore)]
            public string LaunchProfile { get; set; }

            [JsonProperty("hidden", DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool Hidden { get; set; }
        }
    }
}
