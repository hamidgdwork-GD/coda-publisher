using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CodaPublisher
{
    /// <summary>A problem with a message that is ready to show to the user.</summary>
    internal class CodaException : Exception
    {
        public CodaException(string message) : base(message) { }
    }

    internal class SdkPage
    {
        public string Id;
        public string Path; // for example "LiveOps/iOS/My Game"
    }

    /// <summary>One line the Coda table should show: values by column name.</summary>
    internal class Item
    {
        public string Name;
        public Func<string, bool> Matches;
        public Dictionary<string, string> Values;
        public bool OnlyIfOnCoda;

        public static List<Item> From(IEnumerable<DetectedSdk> sdks) =>
            sdks.Where(sdk => sdk.Version != null) // unknown version: leave Coda as it is
                .Select(sdk => new Item { Name = sdk.Name, Matches = sdk.Matches, OnlyIfOnCoda = sdk.OnlyIfOnCoda, Values = new Dictionary<string, string> { { "Version", sdk.Version } } }).ToList();

        public static List<Item> From(IEnumerable<Adapter> adapters) =>
            adapters.Select(a => new Item
            {
                Name = a.Network,
                Matches = name => string.Equals(name, a.Network, StringComparison.OrdinalIgnoreCase),
                // Android and iOS are separate so each version fits on one line; the API cannot set column widths.
                Values = new Dictionary<string, string> { { "Android", a.Android }, { "iOS", a.Ios }, { "Latest Android", a.LatestAndroid }, { "Latest iOS", a.LatestIos } },
            }).ToList();
    }

    internal class CodaRow
    {
        public string Id, Name;
        public Dictionary<string, string> Values;
    }

    internal class CodaTable
    {
        public string Id, PageId;
        public string NameColumn;                   // column id
        public Dictionary<string, string> Columns;  // value columns: name to id
        public List<CodaRow> Rows;
    }

    internal class Change
    {
        public string RowId; // null means a new row
        public string Name;
        public Dictionary<string, string> From, To;
    }

    /// <summary>
    /// Everything the tool does on Coda. It can only write to a page called "Sdks" inside LiveOps: set version cells or
    /// add rows in the SDK and adapters tables, add the adapters table at the end of the page, or write its own
    /// "Last Updated" heading at the top.
    /// CheckWrite stops every other write before it is sent, so keep it strict.
    /// </summary>
    internal class CodaClient
    {
        public const string DefaultBaseUrl = "https://docs.superhuman.com/apis/v1";

        public const string AdaptersTitle = "AppLovin Adapters";

        /// <summary>Some games call the Version column differently. The first name that exists is used.</summary>
        private static readonly string[] VersionColumns = { "Version", "Updated Version", "Current Version", "Latest Version" };
        private static readonly string[] AdapterColumns = { "Android", "iOS", "Latest Android", "Latest iOS" };

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private readonly string token;
        private readonly string baseUrl;
        private readonly string docUrl;
        private readonly List<CodaTable> writable = new List<CodaTable>(); // the only tables CheckWrite allows; filled after their checks
        private readonly HashSet<string> dateLines = new HashSet<string>(); // the only lines CheckWrite allows replacing; set by FindDateLine
        private string checkedPageId; // the only page CheckWrite allows adding to; set by CheckPage

        /// <summary>First wait when Coda says "too many requests"; doubles on every retry.</summary>
        public int RetryDelayMs = 2000;
        public int PollDelayMs = 1500;

        public CodaClient(string token, string docId, string baseUrl = DefaultBaseUrl)
        {
            this.token = token.Trim();
            this.baseUrl = baseUrl;
            docUrl = "/docs/" + Uri.EscapeDataString(docId);
        }

        /// <summary>The doc ID in a link such as https://docs.superhuman.com/d/My-Doc_dAbCdEfGhIj/Some-Page_su123, or null.</summary>
        public static string DocIdFromLink(string link)
        {
            var match = Regex.Match(link.Trim(),
                @"^https://(?:docs\.superhuman\.com|coda\.io)/d/(?:[^/?#]*_)?d([A-Za-z0-9_-]{10})(?:[/?#]|$)");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>Every page called "Sdks", with the path of the game it belongs to.</summary>
        public async Task<List<SdkPage>> GetSdkPages()
        {
            List<object> pages = await GetAll(docUrl + "/pages?limit=100");
            var byId = pages.ToDictionary(p => Json.Str(p, "id"));
            var result = new List<SdkPage>();
            foreach (object page in pages)
            {
                if (!IsNamed(page, "Sdks")) continue;
                var names = new List<string>();
                object parent = Json.Get(page, "parent");
                while (parent != null && names.Count < 20)
                {
                    names.Insert(0, Json.Str(parent, "name").Trim().Replace('/', '-'));
                    parent = byId.TryGetValue(Json.Str(parent, "id"), out object full) ? Json.Get(full, "parent") : null;
                }
                if (names.Count == 0 || !string.Equals(names[0], "LiveOps", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new SdkPage { Id = Json.Str(page, "id"), Path = string.Join("/", names) });
            }
            return result.OrderBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task<CodaTable> GetSdkTable(string pageId)
        {
            var seen = new List<string>();
            CodaTable table = await FindTable(pageId, "Name", new Dictionary<string, string[]> { { "Version", VersionColumns } }, seen);
            if (table != null) return table;
            throw new CodaException(seen.Count == 0
                ? "This game's Sdks page has no SDK table. On Coda, add a table with the columns Name and Version, then click Refresh."
                : "The tool cannot tell which column of this game's SDK table to update. Its columns are: " + string.Join("; ", seen)
                    + ".\nOn Coda, rename the column for the current version to \"Version\", then click Refresh.");
        }

        /// <summary>The adapters table, or null when the page does not have one yet.</summary>
        public Task<CodaTable> GetAdapterTable(string pageId) =>
            FindTable(pageId, "Network", AdapterColumns.ToDictionary(c => c, c => new[] { c }));

        /// <summary>The one table on the page that has these columns, or null.</summary>
        /// <param name="valueColumns">Value name to the column names accepted for it, best first.</param>
        /// <param name="seen">Gets the columns of each table that has the name column but not the value columns.</param>
        private async Task<CodaTable> FindTable(string pageId, string nameColumn, Dictionary<string, string[]> valueColumns, List<string> seen = null)
        {
            await CheckPage(pageId);
            var candidates = new List<CodaTable>();
            foreach (object table in await GetAll(docUrl + "/tables?limit=100&tableTypes=table"))
            {
                // A view is skipped because its rows can belong to a table on another page.
                if (Json.Str(table, "tableType") != "table" || Json.Str(Json.Get(table, "parent"), "id") != pageId) continue;
                string id = Json.Str(table, "id");
                List<object> columns = await GetAll(TableUrl(id) + "/columns?limit=100");
                string name = ColumnId(columns, nameColumn);
                if (name == null) continue;
                Dictionary<string, string> values = valueColumns.ToDictionary(v => v.Key, v => v.Value.Select(c => ColumnId(columns, c)).FirstOrDefault(c => c != null));
                if (values.Values.Contains(null))
                {
                    seen?.Add(string.Join(", ", columns.Select(c => Json.Str(c, "name").Trim())));
                    continue;
                }
                candidates.Add(new CodaTable { Id = id, PageId = pageId, NameColumn = name, Columns = values });
            }
            if (candidates.Count == 0) return null;
            if (candidates.Count > 1)
                throw new CodaException("This game's Sdks page has " + candidates.Count + " tables with " + nameColumn + " and " + string.Join(" and ", valueColumns.Keys)
                    + " columns, so it is not clear which one to update. Keep only one.");
            await LoadRows(candidates[0]);
            writable.RemoveAll(t => t.Id == candidates[0].Id);
            writable.Add(candidates[0]);
            return candidates[0];
        }

        /// <summary>Stops unless the page is called "Sdks" and is inside LiveOps.</summary>
        private async Task CheckPage(string pageId)
        {
            checkedPageId = null;
            dateLines.Clear();
            object page = await Send(HttpMethod.Get, PageUrl(pageId));
            bool named = IsNamed(page, "Sdks");
            object parent = Json.Get(page, "parent");
            for (int depth = 0; parent != null && depth < 20; depth++)
            {
                page = await Send(HttpMethod.Get, PageUrl(Json.Str(parent, "id")));
                parent = Json.Get(page, "parent");
            }
            if (!named || !IsNamed(page, "LiveOps"))
                throw new CodaException("Stopped: the chosen page is not an \"Sdks\" page inside LiveOps. Nothing was changed. Choose the game again.");
            checkedPageId = pageId;
        }

        private async Task LoadRows(CodaTable table)
        {
            List<object> rows = await GetAll(TableUrl(table.Id) + "/rows?limit=200&valueFormat=simple");
            table.Rows = rows.Select(row =>
            {
                object values = Json.Get(row, "values");
                return new CodaRow
                {
                    Id = Json.Str(row, "id"),
                    Name = Json.Str(values, table.NameColumn).Trim(),
                    Values = table.Columns.ToDictionary(c => c.Key, c => Json.Str(values, c.Value).Trim()),
                };
            }).ToList();
        }

        /// <summary>What has to change so the Coda table shows these items.</summary>
        public static List<Change> Compare(CodaTable table, List<Item> items)
        {
            var changes = new List<Change>();
            foreach (Item item in items)
            {
                List<CodaRow> rows = table.Rows.Where(r => item.Matches(r.Name)).ToList();
                if (rows.Count == 0 && !item.OnlyIfOnCoda) changes.Add(new Change { Name = item.Name, To = item.Values });
                foreach (CodaRow row in rows)
                {
                    Dictionary<string, string> different = item.Values.Where(v => row.Values[v.Key] != v.Value).ToDictionary(v => v.Key, v => v.Value);
                    if (different.Count > 0)
                        changes.Add(new Change { RowId = row.Id, Name = row.Name, From = different.Keys.ToDictionary(c => c, c => row.Values[c]), To = different });
                }
            }
            return changes;
        }

        /// <summary>Writes the changes, waits until Coda has applied them, then reads the table back to confirm.</summary>
        public async Task Publish(CodaTable table, List<Change> changes, List<Item> items)
        {
            if (changes.Count == 0) return;

            // Check again right before writing, the page may have been moved or renamed since it was loaded.
            await CheckPage(table.PageId);
            object current = await Send(HttpMethod.Get, TableUrl(table.Id));
            if (Json.Str(Json.Get(current, "parent"), "id") != table.PageId)
                throw new CodaException("Stopped: the table was moved to another page. Nothing was changed. Click Refresh.");

            var requests = new List<string>();
            foreach (Change change in changes.Where(c => c.RowId != null))
            {
                var body = Map("row", Map("cells", Cells(table, change.To)));
                requests.Add(Json.Str(await Send(HttpMethod.Put, TableUrl(table.Id) + "/rows/" + Uri.EscapeDataString(change.RowId), body), "requestId"));
            }

            List<object> added = changes.Where(c => c.RowId == null).Select(c =>
            {
                List<object> cells = Cells(table, c.To);
                cells.Insert(0, Cell(table.NameColumn, c.Name));
                return (object)Map("cells", cells);
            }).ToList();
            if (added.Count > 0)
                requests.Add(Json.Str(await Send(HttpMethod.Post, TableUrl(table.Id) + "/rows", Map("rows", added)), "requestId"));

            foreach (string request in requests) await WaitForMutation(request);

            for (int attempt = 0; attempt < 6; attempt++)
            {
                await LoadRows(table);
                if (Compare(table, items).Count == 0) return;
                await Task.Delay(PollDelayMs);
            }
            throw new CodaException("Coda accepted the update, but the page does not show every new version yet. Click Refresh in a minute to check.");
        }

        private static readonly Regex DateLine = new Regex(@"^Last Updated: \d{1,2} [A-Z][a-z]{2} \d{4}$");
        private static readonly Regex DateHtml = new Regex(@"^<h2>Last Updated: \d{1,2} [A-Z][a-z]{2} \d{4}</h2>$");

        /// <summary>The date in the tool's "Last Updated" heading, or null when the page does not have it.</summary>
        public async Task<string> GetDate(string pageId)
        {
            await CheckPage(pageId);
            return (await FindDateLine(pageId))?.Replace("Last Updated: ", "");
        }

        /// <summary>Text of the heading. Only a heading exactly like the one the tool writes counts, so text typed by people is never replaced.</summary>
        private async Task<string> FindDateLine(string pageId)
        {
            dateLines.Clear();
            foreach (object line in await GetAll(PageUrl(pageId) + "/content?limit=500"))
            {
                object content = Json.Get(line, "itemContent");
                string text = Json.Str(content, "content").Trim(), id = Json.Str(line, "id");
                if (id == "" || !Json.Str(content, "style").StartsWith("h") || !DateLine.IsMatch(text)) continue;
                dateLines.Add(id);
                return text;
            }
            return null;
        }

        /// <summary>Shows the date as a large heading at the top of the page: adds it once, later replaces only that line.</summary>
        public async Task SetDate(string pageId, string date)
        {
            if (await GetDate(pageId) == date) return;
            var update = new Dictionary<string, object> { { "insertionMode", dateLines.Count == 0 ? "prepend" : "replace" } };
            if (dateLines.Count > 0) update.Add("elementId", dateLines.First());
            update.Add("canvasContent", new Dictionary<string, object> { { "format", "html" }, { "content", "<h2>Last Updated: " + date + "</h2>" } });
            await WaitForMutation(Json.Str(await Send(HttpMethod.Put, PageUrl(pageId), Map("contentUpdate", update)), "requestId"));

            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (await GetDate(pageId) == date) return;
                await Task.Delay(PollDelayMs);
            }
            throw new CodaException("The versions are published, but Coda does not show the new date yet. Click Refresh in a minute to check.");
        }

        /// <summary>Adds the adapters table at the end of the page. Used once per game; later publishes update its cells.</summary>
        public async Task<CodaTable> CreateAdapterTable(string pageId, List<Adapter> adapters)
        {
            await CheckPage(pageId);
            // Never add a second copy when the first one is there but cannot be updated.
            foreach (object line in await GetAll(PageUrl(pageId) + "/content?limit=500"))
                if (Json.Str(Json.Get(line, "itemContent"), "content").Trim() == AdaptersTitle)
                    throw new CodaException("The SDK versions are up to date, but the page has an old \"" + AdaptersTitle + "\" section that the tool cannot update. "
                        + "On Coda, delete that heading and its table, then click Publish again to add the new one.");

            var html = new StringBuilder("<h3>" + AdaptersTitle + "</h3><table><thead>");
            AppendRow(html, "th", new[] { "Network" }.Concat(AdapterColumns));
            html.Append("</thead><tbody>");
            foreach (Item item in Item.From(adapters))
                AppendRow(html, "td", new[] { item.Name }.Concat(AdapterColumns.Select(c => item.Values[c])));
            html.Append("</tbody></table>");

            var content = new Dictionary<string, object> { { "format", "html" }, { "content", html.ToString() } };
            var update = new Dictionary<string, object> { { "insertionMode", "append" }, { "canvasContent", content } };
            await WaitForMutation(Json.Str(await Send(HttpMethod.Put, PageUrl(pageId), Map("contentUpdate", update)), "requestId"));

            for (int attempt = 0; attempt < 6; attempt++)
            {
                CodaTable table = await GetAdapterTable(pageId);
                if (table != null) return table;
                await Task.Delay(PollDelayMs);
            }
            throw new CodaException("The adapters table was added, but Coda does not show it to the tool yet. Click Refresh in a minute to check.");
        }

        private static void AppendRow(StringBuilder html, string tag, IEnumerable<string> cells)
        {
            html.Append("<tr>");
            foreach (string cell in cells) html.Append("<" + tag + ">").Append(WebUtility.HtmlEncode(cell)).Append("</" + tag + ">");
            html.Append("</tr>");
        }

        private async Task WaitForMutation(string requestId)
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                object status = await Send(HttpMethod.Get, "/mutationStatus/" + Uri.EscapeDataString(requestId));
                if (Json.Get(status, "completed") is bool done && done) return;
                await Task.Delay(PollDelayMs);
            }
            throw new CodaException("Coda is taking too long to save the update. Click Refresh in a minute to check.");
        }

        private async Task<List<object>> GetAll(string path)
        {
            var items = new List<object>();
            string next = path;
            while (next != null)
            {
                object page = await Send(HttpMethod.Get, next);
                items.AddRange(Json.List(page, "items"));
                string pageToken = Json.Str(page, "nextPageToken");
                // The token already carries the original parameters; Coda rejects a request that repeats them.
                next = pageToken == "" ? null : path.Split('?')[0] + "?pageToken=" + Uri.EscapeDataString(pageToken);
            }
            return items;
        }

        /// <summary>
        /// The lock. Allows only: set version cells in a row of a checked table, add rows to a checked table,
        /// add content at the end of the checked page (append cannot change what is already there),
        /// or write the "Last Updated" heading: at the top, or over the tool's own earlier heading.
        /// </summary>
        private void CheckWrite(HttpMethod method, string path, object body)
        {
            bool allowed = false;
            foreach (CodaTable table in writable.Where(t => t.PageId == checkedPageId))
            {
                string rows = TableUrl(table.Id) + "/rows";
                string[] values = table.Columns.Values.ToArray();
                if (method == HttpMethod.Put)
                    allowed |= table.Rows.Any(r => r.Id != "" && path == rows + "/" + Uri.EscapeDataString(r.Id)) && HasOnlyColumns(Json.Get(body, "row"), values);
                else if (method == HttpMethod.Post)
                    allowed |= path == rows && Json.List(body, "rows").All(row => HasOnlyColumns(row, values.Append(table.NameColumn).ToArray()));
            }
            if (method == HttpMethod.Put && checkedPageId != null && path == PageUrl(checkedPageId)) allowed = IsAppendOnly(body) || IsDateHeading(body);
            if (!allowed) throw new CodaException("Stopped: the tool tried to change something other than its tables on the Sdks page. That change was not sent.");
        }

        private static bool IsAppendOnly(object body)
        {
            var update = Json.Get(body, "contentUpdate") as Dictionary<string, object>;
            return ((Dictionary<string, object>)body).Count == 1 && update != null && update.Count == 2
                && Json.Str(update, "insertionMode") == "append" && Json.Get(update, "canvasContent") != null;
        }

        private bool IsDateHeading(object body)
        {
            var update = Json.Get(body, "contentUpdate") as Dictionary<string, object>;
            if (((Dictionary<string, object>)body).Count != 1 || update == null || !DateHtml.IsMatch(Json.Str(Json.Get(update, "canvasContent"), "content"))) return false;
            switch (Json.Str(update, "insertionMode"))
            {
                case "prepend": return update.Count == 2;
                // Without a line id Coda would replace the whole page.
                case "replace": return update.Count == 3 && dateLines.Contains(Json.Str(update, "elementId"));
                default: return false;
            }
        }

        private static bool HasOnlyColumns(object row, params string[] columns)
        {
            List<object> cells = Json.List(row, "cells");
            return cells.Count > 0 && cells.All(cell => columns.Contains(Json.Str(cell, "column")));
        }

        private async Task<object> Send(HttpMethod method, string path, object body = null)
        {
            if (method != HttpMethod.Get) CheckWrite(method, path, body);
            for (int attempt = 0; ; attempt++)
            {
                using (var request = new HttpRequestMessage(method, baseUrl + path))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    if (body != null) request.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");

                    HttpResponseMessage response;
                    try { response = await Http.SendAsync(request); }
                    catch (HttpRequestException) { throw new CodaException("Could not reach Coda. Check the internet connection."); }
                    catch (TaskCanceledException) { throw new CodaException("Coda did not answer in time. Try again."); }

                    using (response)
                    {
                        string text = await response.Content.ReadAsStringAsync();
                        int code = (int)response.StatusCode;
                        if (code == 429 && attempt < 5)
                        {
                            await Task.Delay(RetryDelayMs << attempt);
                            continue;
                        }
                        if (!response.IsSuccessStatusCode) throw new CodaException(Explain(code, text, method + " " + path.Split('?')[0]));
                        return Json.Parse(text);
                    }
                }
            }
        }

        private static string Explain(int code, string text, string request)
        {
            switch (code)
            {
                case 401: return "Coda did not accept the token. Paste it again, or create a new one.";
                case 403: return "This token is not allowed to do that. It needs read and write access, and its owner must be able to edit the doc.";
                case 404: return "Coda could not find the page or table. Check that the token can open this doc, or choose the game again.";
                case 429: return "Coda is getting too many requests. Wait a minute and try again.";
            }
            string message = "";
            try { message = Json.Str(Json.Parse(text), "message"); } catch (FormatException) { }
            return "Coda returned error " + code + (message == "" ? "" : ": " + message) + "\n" + request;
        }

        private string PageUrl(string id) => docUrl + "/pages/" + Uri.EscapeDataString(id);

        private static bool IsNamed(object page, string name) =>
            string.Equals(Json.Str(page, "name").Trim(), name, StringComparison.OrdinalIgnoreCase);

        private string TableUrl(string id) => docUrl + "/tables/" + Uri.EscapeDataString(id);

        private static string ColumnId(List<object> columns, string name)
        {
            object column = columns.FirstOrDefault(c =>
                string.Equals(Json.Str(c, "name").Trim(), name, StringComparison.OrdinalIgnoreCase) && !(Json.Get(c, "calculated") is true));
            return column == null ? null : Json.Str(column, "id");
        }

        private static Dictionary<string, object> Map(string key, object value) => new Dictionary<string, object> { { key, value } };

        private static List<object> Cells(CodaTable table, Dictionary<string, string> values) =>
            values.Select(v => Cell(table.Columns[v.Key], v.Value)).ToList();

        private static object Cell(string column, string value) =>
            new Dictionary<string, object> { { "column", column }, { "value", value } };
    }
}
