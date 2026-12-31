using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace CodaPublisher
{
    internal class Adapter
    {
        public const string NotInstalled = "Not Installed";

        public string Network, Android, Ios, LatestAndroid, LatestIos;

        public bool Installed => Android != NotInstalled;
    }

    /// <summary>
    /// Lists the AppLovin MAX adapters with the same names and versions as MAX's Integration Manager:
    /// the network list and latest versions come from AppLovin, the current versions from the project.
    /// </summary>
    internal static class AdapterDetector
    {
        // The address Integration Manager itself uses. Only the MAX version is sent.
        private const string Endpoint = "https://unity.applovin.com/max/1.0/integration_manager_info?plugin_version=";

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        public static async Task<List<Adapter>> Load(string projectRoot, IDictionary<string, string> packages, string maxVersion)
        {
            string json;
            try { json = await Http.GetStringAsync(Endpoint + Uri.EscapeDataString(maxVersion)); }
            catch (HttpRequestException) { throw new CodaException("Could not load the adapter list from AppLovin."); }
            catch (TaskCanceledException) { throw new CodaException("AppLovin did not answer in time."); }
            return Detect(projectRoot, packages, json);
        }

        public static List<Adapter> Detect(string projectRoot, IDictionary<string, string> packages, string integrationManagerJson)
        {
            List<string> files = FindDependencyFiles(projectRoot);
            return Json.List(Json.Parse(integrationManagerJson), "MediatedNetworks").Select(network =>
            {
                object latest = Json.Get(network, "LatestVersions");
                var adapter = new Adapter
                {
                    Network = Json.Str(network, "DisplayName").Trim(),
                    LatestAndroid = OrNone(Json.Str(latest, "Android")),
                    LatestIos = OrNone(Json.Str(latest, "Ios")),
                };
                ReadCurrentVersions(adapter, files.Where(file => BelongsTo(file, network, packages)));
                return adapter;
            }).Where(a => a.Network != "").ToList();
        }

        private static List<string> FindDependencyFiles(string projectRoot)
        {
            var files = new List<string>();
            foreach (string folder in new[] { "Assets", "Packages", "Library/PackageCache" })
            {
                string root = Path.Combine(projectRoot, folder);
                if (Directory.Exists(root))
                    files.AddRange(Directory.EnumerateFiles(root, "Dependencies.xml", SearchOption.AllDirectories).Select(f => f.Replace('\\', '/')));
            }
            return files;
        }

        private static bool BelongsTo(string file, object network, IDictionary<string, string> packages)
        {
            string assetPath = Json.Str(network, "DependenciesFilePath");
            if (assetPath != "" && file.EndsWith("/" + assetPath, StringComparison.OrdinalIgnoreCase)) return true;

            // Package Manager installs have one package for Android and one for iOS.
            return Json.List(network, "Packages").Select(p => Json.Str(p, "Name"))
                .Any(name => name != "" && packages.ContainsKey(name) && (file.Contains("/" + name + "@") || file.Contains("/" + name + "/")));
        }

        private static void ReadCurrentVersions(Adapter adapter, IEnumerable<string> files)
        {
            string android = null, ios = null;
            foreach (string file in files)
            {
                XElement root;
                try { root = XDocument.Load(file).Root; }
                catch (XmlException) { continue; }
                android = root.Descendants("androidPackage").Select(e => (string)e.Attribute("spec"))
                    .Where(spec => spec != null && spec.StartsWith("com.applovin")).Select(spec => spec.Split(':').Last().Trim('[', ']')).FirstOrDefault() ?? android;
                ios = root.Descendants("iosPod").Where(e => ((string)e.Attribute("name") ?? "").StartsWith("AppLovin"))
                    .Select(e => ((string)e.Attribute("version") ?? "").Trim('[', ']')).FirstOrDefault(v => v != "") ?? ios;
            }
            bool installed = android != null || ios != null;
            adapter.Android = installed ? OrNone(android) : Adapter.NotInstalled;
            adapter.Ios = installed ? OrNone(ios) : Adapter.NotInstalled;
        }

        // Some networks exist on one platform only.
        private static string OrNone(string version) => string.IsNullOrEmpty(version) ? "-" : version;
    }
}
