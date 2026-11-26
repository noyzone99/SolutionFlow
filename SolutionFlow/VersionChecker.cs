// Modified for the SolutionFlow fork.
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SolutionFlow
{
    internal static class VersionChecker
    {
        private const string MarketplaceUrl = "https://marketplace.visualstudio.com/_apis/public/gallery/extensionquery?api-version=7.2-preview.1";
        internal const string MarketplaceItem = Vsix.Author + "." + Vsix.Name;
        private static readonly HttpClient httpClient = new();

        internal static async Task<(Version Installed, Version Available)> CheckAsync(CancellationToken cancellationToken)
        {
            var manifest = new XmlDocument();
            using (var stream = typeof(VersionChecker).Assembly.GetManifestResourceStream("SolutionFlow.VsixManifest"))
                manifest.Load(stream);

            var namespaces = new XmlNamespaceManager(manifest.NameTable);
            namespaces.AddNamespace("vsix", manifest.DocumentElement.NamespaceURI);
            var installed = Version.Parse(manifest.SelectSingleNode("/vsix:PackageManifest/vsix:Metadata/vsix:Identity/@Version", namespaces).Value);

            var request = new
            {
                filters = new[]
                {
                    new { criteria = new[] { new { filterType = 7, value = MarketplaceItem } } }
                },
                assetTypes = Array.Empty<string>(),
                flags = 1 | 32 | 512 // IncludeVersions, ExcludeNonValidated, IncludeLatestVersionOnly
            };

            using var content = new StringContent(JsonConvert.SerializeObject(request), Encoding.UTF8, "application/json");
            using var response = await httpClient.PostAsync(MarketplaceUrl, content, cancellationToken);
            response.EnsureSuccessStatusCode();

            var json = JObject.Parse(await response.Content.ReadAsStringAsync());
            var version = json.SelectToken("results[0].extensions[0].versions[0].version")?.Value<string>();
            return (installed, Version.TryParse(version, out var latest) && IsNewer(installed, latest) ? latest : null);
        }

        internal static bool IsNewer(Version installed, Version latest) =>
            WithRevision(latest) > WithRevision(installed);

        private static Version WithRevision(Version version) =>
            new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }
}
