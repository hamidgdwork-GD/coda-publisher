using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CodaPublisher
{
    internal class DetectedSdk
    {
        public string Name;      // name used when a new row is added on Coda
        public string Version;   // null when not found, or when copies disagree
        public string Note;      // where it was found, or why it was not
        public string[] Aliases;
        public bool OnlyIfOnCoda; // update the row when Coda has it, never add it

        public bool Matches(string rowName)
        {
            string key = Simplify(rowName);
            return key == Simplify(Name) || Aliases.Any(a => Simplify(a) == key);
        }

        private static string Simplify(string text) =>
            new string((text ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    /// <summary>
    /// Finds SDK versions by looking for each SDK's own version file anywhere in the project,
    /// because every game keeps its SDKs in different folders. To support a new SDK, add a Rule.
    /// </summary>
    internal static class SdkDetector
    {
        public const string Max = "Applovin Max";

        private class Rule
        {
            public string Name;
            public string[] Aliases = new string[0];
            public Regex File;      // file name; group 1 is the version when Content is null
            public Regex Content;   // group 1 is the version
            public string Package;  // Package Manager id, used when no file matches
        }

        private const string Number = @"(\d+(?:\.\d+)+[\w.\-]*)";

        private static readonly Rule[] Rules =
        {
            new Rule { Name = "Adjust", Aliases = new[] { "Adjust SDK" },
                File = Rx(@"^AdjustAndroid\.cs$"), Content = Rx(@"sdkPrefix\s*=\s*""unity" + Number), Package = "com.adjust.sdk" },
            new Rule { Name = "GameAnalytics", Aliases = new[] { "GameAnalytics SDK", "GA" },
                File = Rx(@"^Settings\.cs$"), Content = Rx(@"namespace\s+GameAnalyticsSDK[\s\S]*?\bVERSION\s*=\s*""" + Number), Package = "com.gameanalytics.sdk" },
            new Rule { Name = "AppMetrica", Aliases = new[] { "AppMetrica SDK" },
                File = Rx(@"^AppMetrica\.cs$"), Content = Rx(@"\bVERSION\s*=\s*""" + Number), Package = "io.appmetrica.analytics" },
            new Rule { Name = "Firebase", Aliases = new[] { "Firebase SDK" },
                File = Rx(@"^Firebase\w+_version-" + Number + @"_manifest\.txt$"), Package = "com.google.firebase.app" },
            new Rule { Name = "Admob Failover", Aliases = new[] { "Admob", "Google AdMob", "Google Mobile Ads", "GoogleMobileAds", "GMA" },
                File = Rx(@"^GoogleMobileAds_version-" + Number + @"_manifest\.txt$"), Package = "com.google.ads.mobile" },
            new Rule { Name = "ByteBrew", Aliases = new[] { "ByteBrew SDK" },
                File = Rx(@"^ByteBrew\.cs$"), Content = Rx(@"\bSDK_VERSION\s*=\s*""" + Number) },
            new Rule { Name = Max, Aliases = new[] { "Max", "AppLovin", "Max SDK", "AppLovin Max SDK" },
                File = Rx(@"^MaxSdk\.cs$"), Content = Rx(@"\b_version\s*=\s*""" + Number), Package = "com.applovin.mediation.ads" },
        };

        /// <param name="projectRoot">Folder that contains Assets.</param>
        /// <param name="packages">Installed Package Manager packages: id to version.</param>
        public static List<DetectedSdk> Detect(string projectRoot, IDictionary<string, string> packages)
        {
            var found = Rules.ToDictionary(r => r, r => new Dictionary<string, string>()); // version -> file

            foreach (string folder in new[] { "Assets", "Packages", "Library/PackageCache" })
            {
                string root = Path.Combine(projectRoot, folder);
                if (!Directory.Exists(root)) continue;
                foreach (string path in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    bool code = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
                    if (!code && !path.EndsWith("_manifest.txt", StringComparison.OrdinalIgnoreCase)) continue;
                    string file = Path.GetFileName(path);
                    if (file.StartsWith("._")) continue; // macOS leftovers
                    foreach (Rule rule in Rules)
                    {
                        Match name = rule.File.Match(file);
                        if (!name.Success) continue;
                        Match match = rule.Content == null ? name : rule.Content.Match(File.ReadAllText(path));
                        if (match.Success)
                            found[rule][match.Groups[1].Value] = path.Substring(projectRoot.Length).TrimStart('/', '\\').Replace('\\', '/');
                    }
                }
            }

            return Rules.Select(rule => ToResult(rule, found[rule], packages)).ToList();
        }

        /// <summary>The rows about the build itself. They go in the same Coda table as the SDKs.</summary>
        public static List<DetectedSdk> BuildRows(string version, string bundleCode, string bundleCodeNote, DateTime date) => new List<DetectedSdk>
        {
            new DetectedSdk { Name = "Project Version", Aliases = new[] { "App Version", "Game Version" }, Version = version, Note = "Player Settings" },
            new DetectedSdk { Name = "Bundle Code", Aliases = new[] { "Bundle Version Code", "Version Code", "Build Number" }, Version = bundleCode, Note = bundleCodeNote },
            // The date is now a heading at the top of the page. Version 1.1 added it as a row; keep that row correct until someone deletes it.
            new DetectedSdk { OnlyIfOnCoda = true, Name = "Last Updated", Aliases = new[] { "Last Update", "Update Date", "Updated" },
                Version = DateText(date), Note = "Date of the last publish" },
        };

        /// <summary>For example "1 Jan 2027". The month is a word, so nobody mixes up day and month.</summary>
        public static string DateText(DateTime date) => date.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

        private static DetectedSdk ToResult(Rule rule, Dictionary<string, string> versions, IDictionary<string, string> packages)
        {
            var sdk = new DetectedSdk { Name = rule.Name, Aliases = rule.Aliases };
            if (versions.Count == 1)
            {
                sdk.Version = versions.Keys.First();
                sdk.Note = versions.Values.First();
            }
            else if (versions.Count > 1)
            {
                var sb = new StringBuilder("Different versions found, remove the old copy:");
                foreach (var pair in versions) sb.Append("\n").Append(pair.Key).Append("  ").Append(pair.Value);
                sdk.Note = sb.ToString();
            }
            else if (rule.Package != null && packages != null && packages.TryGetValue(rule.Package, out string version))
            {
                sdk.Version = version;
                sdk.Note = "Package Manager: " + rule.Package;
            }
            else sdk.Note = "Not found in this project";
            return sdk;
        }

        private static Regex Rx(string pattern) => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }
}
