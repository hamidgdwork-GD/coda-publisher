using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodaPublisher
{
    /// <summary>Tools > Coda Publisher. Shows this project's SDK and adapter versions next to Coda's and publishes them.</summary>
    internal class CodaPublisherWindow : EditorWindow
    {
        private const string TokenPage = "https://docs.superhuman.com/account";

        // EditorPrefs is per computer and shared by all projects, so the token and the doc never enter a project or Git.
        private const string TokenKey = "CodaPublisher.Token";
        private const string DocKey = "CodaPublisher.DocId";

        // Kept outside this folder, so copying the tool to another game does not copy the game link.
        private const string LinkFile = "ProjectSettings/CodaPublisher.json";

        [Serializable]
        private class Link
        {
            public string pageId = "";
            public string gamePath = "";
            public string productName = "";
        }

        private Link link = new Link();
        private string tokenInput = "";
        private string docInput = "";
        private bool editSetup;
        private List<DetectedSdk> sdks = new List<DetectedSdk>();
        private List<SdkPage> pages;
        private CodaTable table;
        private List<Adapter> adapters = new List<Adapter>();
        private CodaTable adapterTable;
        private string dateOnCoda; // null when the page has no Last Updated heading
        private string adapterProblem;
        private bool showAdapters = true;
        private string busy;
        private string message;
        private MessageType messageType;
        private Vector2 scroll;

        private static string Token => EditorPrefs.GetString(TokenKey, "");
        private static string DocId => EditorPrefs.GetString(DocKey, "");
        private static bool Ready => Token != "" && DocId != "";
        private bool Linked => link.pageId != "" && link.productName == PlayerSettings.productName;

        [MenuItem("Tools/Coda Publisher")]
        private static void Open() => GetWindow<CodaPublisherWindow>("Coda Publisher").minSize = new Vector2(680, 420);

        private void OnEnable()
        {
            link = File.Exists(LinkFile) ? JsonUtility.FromJson<Link>(File.ReadAllText(LinkFile)) ?? new Link() : new Link();
            EditorApplication.delayCall += Refresh;
        }

        private void OnDisable() => EditorApplication.delayCall -= Refresh;

        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            using (new EditorGUI.DisabledScope(busy != null))
            {
                EditorGUILayout.LabelField("Project", PlayerSettings.productName + "  " + PlayerSettings.bundleVersion);
                if (!Ready || editSetup) DrawSetup();
                else
                {
                    DrawGame();
                    EditorGUILayout.Space();
                    DrawTable();
                    EditorGUILayout.Space();
                    DrawAdapters();
                    EditorGUILayout.Space();
                    DrawButtons();
                }
            }
            if (busy != null) EditorGUILayout.HelpBox(busy, MessageType.None);
            else if (!string.IsNullOrEmpty(message)) EditorGUILayout.HelpBox(message, messageType);
            EditorGUILayout.EndScrollView();
        }

        private void DrawSetup()
        {
            EditorGUILayout.HelpBox("Paste the link of the team's Coda doc and the shared Coda token. They are saved on this computer only, for all projects."
                + (Ready ? " Leave a field empty to keep what is saved." : ""), MessageType.Info);
            docInput = EditorGUILayout.TextField("Coda doc link" + (DocId == "" ? "" : " (saved)"), docInput);
            tokenInput = EditorGUILayout.PasswordField("Coda token" + (Token == "" ? "" : " (saved)"), tokenInput);

            bool hasDoc = !string.IsNullOrWhiteSpace(docInput), hasToken = !string.IsNullOrWhiteSpace(tokenInput);
            string newDoc = hasDoc ? CodaClient.DocIdFromLink(docInput) : null;
            if (hasDoc && newDoc == null)
                EditorGUILayout.HelpBox("This is not a Coda doc link. Open the doc in the browser and copy the whole address.", MessageType.Warning);
            bool canSave = (hasDoc || hasToken) && (hasDoc ? newDoc != null : DocId != "") && (hasToken || Token != "");

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!canSave))
                    if (GUILayout.Button("Save"))
                    {
                        if (hasDoc) EditorPrefs.SetString(DocKey, newDoc);
                        if (hasToken) EditorPrefs.SetString(TokenKey, tokenInput.Trim());
                        pages = null; // they may come from another doc
                        CloseSetup();
                        Refresh();
                    }
                if (editSetup && GUILayout.Button("Cancel")) CloseSetup();
                if (GUILayout.Button("Create a token...")) Application.OpenURL(TokenPage);
            }
        }

        private void CloseSetup()
        {
            docInput = tokenInput = "";
            editSetup = false;
            GUI.FocusControl(null);
        }

        private void DrawGame()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PrefixLabel("Game on Coda");
                if (pages != null)
                {
                    int current = Linked ? pages.FindIndex(p => p.Id == link.pageId) : -1;
                    int picked = EditorGUILayout.Popup(current, pages.Select(p => p.Path).ToArray());
                    if (picked >= 0 && picked != current) SetGame(pages[picked]);
                }
                else
                {
                    EditorGUILayout.LabelField(Linked ? link.gamePath.Replace("/", " > ") : "Not chosen yet");
                    if (GUILayout.Button(Linked ? "Change" : "Choose", GUILayout.Width(70))) Run("Loading games from Coda...", LoadGames);
                }
            }
            if (link.pageId != "" && !Linked)
                EditorGUILayout.HelpBox("This project was linked as \"" + link.productName + "\" and its name has changed. Choose the game again.", MessageType.Warning);
        }

        private void DrawTable()
        {
            if (table != null) EditorGUILayout.LabelField("Last updated on Coda", dateOnCoda ?? "never");
            DrawRow(EditorStyles.boldLabel, "", "SDK", "This project", "On Coda");
            foreach (DetectedSdk sdk in sdks)
            {
                if (table == null && sdk.OnlyIfOnCoda) continue;
                string onCoda = "", state = "";
                if (table != null)
                {
                    List<CodaRow> rows = table.Rows.Where(r => sdk.Matches(r.Name)).ToList();
                    if (rows.Count == 0 && sdk.OnlyIfOnCoda) continue;
                    onCoda = rows.Count == 0 ? "no row" : string.Join(", ", rows.Select(r => OrEmpty(r.Values["Version"])));
                    state = sdk.Version == null ? "left as is" : State(table, Item.From(new[] { sdk }));
                }
                DrawRow(EditorStyles.label, sdk.Note, sdk.Name, sdk.Version ?? "?", onCoda, state);
            }
            foreach (DetectedSdk sdk in sdks.Where(s => s.Version == null && s.Note.StartsWith("Different")))
                EditorGUILayout.HelpBox(sdk.Name + ": " + sdk.Note, MessageType.Warning);
        }

        private void DrawAdapters()
        {
            if (adapterProblem != null) EditorGUILayout.HelpBox(adapterProblem + " The adapters table will be skipped.", MessageType.Warning);
            if (adapters.Count == 0) return;
            showAdapters = EditorGUILayout.Foldout(showAdapters, "AppLovin adapters (" + adapters.Count(a => a.Installed) + " installed)", true);
            if (!showAdapters) return;
            DrawRow(EditorStyles.boldLabel, "", "Network", "Android", "iOS", "Latest Android", "Latest iOS");
            foreach (Adapter adapter in adapters)
            {
                string state = table == null ? "" : adapterTable == null ? "will add" : State(adapterTable, Item.From(new[] { adapter }));
                DrawRow(EditorStyles.label, "", adapter.Network, adapter.Android, adapter.Ios, adapter.LatestAndroid, adapter.LatestIos, state);
            }
        }

        private static string State(CodaTable table, List<Item> item)
        {
            List<Change> changes = CodaClient.Compare(table, item);
            return changes.Count == 0 ? "up to date" : changes[0].RowId == null ? "will add" : "will update";
        }

        private static string OrEmpty(string value) => value == "" ? "empty" : value;

        private static void DrawRow(GUIStyle style, string tooltip, params string[] cells)
        {
            using (new EditorGUILayout.HorizontalScope())
                for (int i = 0; i < cells.Length; i++)
                    GUILayout.Label(new GUIContent(cells[i], tooltip), style, GUILayout.Width(i == 0 ? 130 : 100));
        }

        private void DrawButtons()
        {
            using (new EditorGUI.DisabledScope(!Linked))
                if (GUILayout.Button("Publish to Coda", GUILayout.Height(32)))
                    Run("Publishing to Coda...", Publish);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Refresh")) Refresh();
                if (GUILayout.Button("Change token or doc")) editSetup = true;
            }
        }

        private void Refresh() => Run("Checking versions...", async () =>
        {
            table = adapterTable = null;
            await Detect();
            if (!Ready) return;
            if (Linked) await LoadTables(Client());
            else if (pages == null) await LoadGames();
        });

        private async Task LoadTables(CodaClient client)
        {
            table = await client.GetSdkTable(link.pageId);
            adapterTable = await client.GetAdapterTable(link.pageId);
            dateOnCoda = await client.GetDate(link.pageId);
        }

        private async Task LoadGames()
        {
            List<SdkPage> found = await Client().GetSdkPages();
            if (found.Count == 0) throw new CodaException("No page called \"Sdks\" was found inside LiveOps.");
            pages = found;
        }

        private void SetGame(SdkPage page)
        {
            link = new Link { pageId = page.Id, gamePath = page.Path, productName = PlayerSettings.productName };
            pages = null;
            File.WriteAllText(LinkFile, JsonUtility.ToJson(link, true));
            Refresh();
        }

        private async Task Publish()
        {
            await Detect();
            CodaClient client = Client();
            await LoadTables(client); // read again, someone may have edited the page

            List<Item> sdkItems = Item.From(sdks), adapterItems = Item.From(adapters);
            List<Change> sdkChanges = CodaClient.Compare(table, sdkItems);
            bool createAdapters = adapterTable == null && adapters.Count > 0;
            List<Change> adapterChanges = adapterTable == null ? new List<Change>() : CodaClient.Compare(adapterTable, adapterItems);
            string today = SdkDetector.DateText(DateTime.Now);
            bool newDate = dateOnCoda != today;
            if (sdkChanges.Count + adapterChanges.Count == 0 && !createAdapters && !newDate)
            {
                Show("Coda is already up to date.", MessageType.Info);
                return;
            }

            string list = Describe("SDKs", sdkChanges) + Describe("Adapters", adapterChanges)
                + (createAdapters ? "\n" + CodaClient.AdaptersTitle + ": new table at the end of the page, " + adapters.Count + " networks\n" : "")
                + (newDate ? "\nHeading at the top of the page\nLast Updated: " + today + "\n" : "");
            if (!EditorUtility.DisplayDialog("Publish to Coda", PlayerSettings.productName + "\nto  " + link.gamePath.Replace("/", " > ") + "\n" + list, "Publish", "Cancel")) return;

            await client.Publish(table, sdkChanges, sdkItems);
            if (createAdapters)
            {
                adapterTable = await client.CreateAdapterTable(link.pageId, adapters);
                adapterChanges = CodaClient.Compare(adapterTable, adapterItems); // normally none, the new table is already filled
            }
            if (adapterTable != null) await client.Publish(adapterTable, adapterChanges, adapterItems);
            await client.SetDate(link.pageId, today); // last, so the date is only new when everything else is published
            dateOnCoda = today;
            Show("Published. Coda now shows this project's versions.", MessageType.Info);
        }

        private static string Describe(string title, List<Change> changes)
        {
            const int max = 10; // keeps the dialog on the screen
            if (changes.Count == 0) return "";
            IEnumerable<string> lines = changes.Take(max).Select(c => c.Name + ":  " + string.Join(",  ", c.To.Select(v =>
                (v.Key == "Version" ? "" : v.Key + " ") + (c.RowId == null ? "new" : OrEmpty(c.From[v.Key])) + " > " + v.Value)));
            return "\n" + title + "\n" + string.Join("\n", lines) + (changes.Count > max ? "\nand " + (changes.Count - max) + " more" : "") + "\n";
        }

        private async Task Detect()
        {
            string root = Path.GetDirectoryName(Application.dataPath);
            var packages = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().ToDictionary(p => p.name, p => p.version);
            bool ios = IsIos();
            sdks = SdkDetector.Detect(root, packages);
            sdks.AddRange(SdkDetector.BuildRows(PlayerSettings.bundleVersion,
                ios ? PlayerSettings.iOS.buildNumber : PlayerSettings.Android.bundleVersionCode.ToString(),
                ios ? "iOS build number" : "Android bundle version code", DateTime.Now));

            adapters = new List<Adapter>();
            adapterProblem = null;
            string max = sdks.First(s => s.Name == SdkDetector.Max).Version;
            if (max == null) return; // no MAX in this project, so no adapters
            try { adapters = await AdapterDetector.Load(root, packages, max); }
            catch (CodaException e) { adapterProblem = e.Message; } // the SDK table can still be published
        }

        /// <summary>The game's place on Coda decides; the build target only when Coda does not say.</summary>
        private bool IsIos() =>
            Linked && link.gamePath.Split('/').Any(p => string.Equals(p.Trim(), "iOS", StringComparison.OrdinalIgnoreCase))
            || EditorUserBuildSettings.activeBuildTarget == BuildTarget.iOS;

        private static CodaClient Client() => new CodaClient(Token, DocId);

        private void Show(string text, MessageType type)
        {
            message = text;
            messageType = type;
        }

        private async void Run(string label, Func<Task> action)
        {
            if (busy != null) return;
            busy = label;
            message = null;
            Repaint();
            try { await action(); }
            catch (CodaException e) { Show(e.Message, MessageType.Error); }
            catch (Exception e)
            {
                Debug.LogException(e);
                Show("Something went wrong: " + e.Message, MessageType.Error);
            }
            finally
            {
                busy = null;
                Repaint();
            }
        }
    }
}
