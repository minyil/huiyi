using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HuiYi.Publishing;

/// Why a publish failed, in fixed English (shown by the command-line tool, never the service's own text, which could
/// quote what was sent). `Status` is the HTTP status, 0 when none came back.
public sealed class PublishException(string reason, int status = 0, PublishFailure failure = PublishFailure.Http)
    : Exception(reason)
{
    public int Status { get; } = status;
    public PublishFailure Failure { get; } = failure;
}

public enum PublishFailure { NotSetUp, Unauthorized, NotFound, RateLimited, Network, Http }

/// Writes a meeting into a Notion database through the REST API (integration token, `Notion-Version: 2022-06-28`).
/// A meeting is one page found again by its 会译 ID, so publishing twice updates it instead of adding another.
public sealed partial class NotionPublisher
{
    public const string ApiVersion = "2022-06-28";
    public const string DatabaseTitle = "会议记录";
    /// The database's columns. Data, not interface: they stay Chinese whatever the app's language, in Traditional
    /// characters for those who write their transcripts that way (then these are only the names to convert from).
    public const string PropTitle = "名称", PropDate = "日期", PropGroup = "分组", PropSpeakers = "发言人",
        PropMinutes = "时长（分）", PropTodos = "待办数", PropState = "状态", PropId = "会译 ID";
    public const string StateDraft = "会中草稿", StateFinal = "定稿";
    /// Notion's limits: blocks in one append, characters in one rich text object, objects in one rich text array.
    public const int MaxBlocksPerAppend = 100, MaxTextLength = 2000, MaxRichTexts = 100;

    private static readonly string[] Columns =
        [PropTitle, PropDate, PropGroup, PropSpeakers, PropMinutes, PropTodos, PropState, PropId];

    private static readonly Uri Api = new("https://api.notion.com/v1/");
    private readonly HttpClient http;
    private readonly string token;

    public NotionPublisher(string token, HttpClient? http = null)
    {
        this.token = token.Trim();
        this.http = http ?? Shared;
    }

    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(40) };

    [GeneratedRegex(@"[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}")]
    private static partial Regex IdRx();

    /// The dashed id in a Notion page or database link ("https://www.notion.so/ws/Title-0123…cdef?v=…") or a bare id;
    /// null when there is none. The link's `?v=` (a view) and `#…` are not the object's id, so they are cut off first.
    public static string? ParseId(string? linkOrId)
    {
        if (string.IsNullOrWhiteSpace(linkOrId)) return null;
        var s = linkOrId.Trim();
        var cut = s.IndexOfAny(['?', '#']);
        if (cut >= 0) s = s[..cut];
        var matches = IdRx().Matches(s);
        if (matches.Count == 0) return null;
        var hex = matches[^1].Value.Replace("-", "").ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// The new database's columns.
    public static JsonObject DatabaseSchema(bool traditional = false)
    {
        string L(string name) => PublishContent.Label(name, traditional);
        return new JsonObject
        {
            [L(PropTitle)] = new JsonObject { ["title"] = new JsonObject() },
            [L(PropDate)] = new JsonObject { ["date"] = new JsonObject() },
            [L(PropGroup)] = new JsonObject { ["select"] = new JsonObject() },
            [L(PropSpeakers)] = new JsonObject { ["multi_select"] = new JsonObject() },
            [L(PropMinutes)] = new JsonObject { ["number"] = new JsonObject { ["format"] = "number" } },
            [L(PropTodos)] = new JsonObject { ["number"] = new JsonObject { ["format"] = "number" } },
            [L(PropState)] = new JsonObject
            {
                ["select"] = new JsonObject
                {
                    ["options"] = new JsonArray(
                        new JsonObject { ["name"] = L(StateDraft), ["color"] = "yellow" },
                        new JsonObject { ["name"] = L(StateFinal), ["color"] = "green" }),
                },
            },
            [L(PropId)] = new JsonObject { ["rich_text"] = new JsonObject() },
        };
    }

    /// Makes the 会议记录 database under a page shared with the integration; returns its id.
    public async Task<string> CreateDatabaseAsync(string parentPageLinkOrId, bool traditional = false, CancellationToken ct = default)
    {
        var parent = ParseId(parentPageLinkOrId) ?? throw new PublishException("not a Notion page link", 0, PublishFailure.NotFound);
        var body = new JsonObject
        {
            ["parent"] = new JsonObject { ["type"] = "page_id", ["page_id"] = parent },
            ["title"] = RichText(PublishContent.Label(DatabaseTitle, traditional)),
            ["properties"] = DatabaseSchema(traditional),
        };
        var r = await SendAsync(HttpMethod.Post, "databases", body, ct);
        return Str(r, "id") ?? throw new PublishException("Notion returned no database id");
    }

    /// Checks that `databaseLinkOrId` is a database the integration can write to; returns its dashed id.
    public async Task<string> CheckDatabaseAsync(string databaseLinkOrId, CancellationToken ct = default)
    {
        var id = ParseId(databaseLinkOrId) ?? throw new PublishException("not a Notion database link", 0, PublishFailure.NotFound);
        var r = await SendAsync(HttpMethod.Get, $"databases/{id}", null, ct);
        return Str(r, "id") ?? id;
    }

    /// What each of `Columns` is called in this database: either script, whichever is there. A database made in
    /// Simplified is renamed once when the user publishes in Traditional, never back, so two computers with different
    /// settings can share it. Renaming keeps every value; if Notion refuses it, the old names are used.
    private async Task<Dictionary<string, string>> ColumnNamesAsync(string databaseId, bool traditional, CancellationToken ct)
    {
        var db = await SendAsync(HttpMethod.Get, $"databases/{databaseId}", null, ct);
        var there = (db["properties"] as JsonObject)?.Select(p => p.Key).ToHashSet() ?? [];
        var names = new Dictionary<string, string>();
        var renames = new JsonObject();
        foreach (var column in Columns)
        {
            var trad = PublishContent.Label(column, true);
            names[column] = there.Contains(trad) ? trad : there.Contains(column) ? column : PublishContent.Label(column, traditional);
            if (traditional && names[column] != trad) renames[column] = new JsonObject { ["name"] = trad };
        }
        var title = string.Concat((db["title"] as JsonArray)?.Select(t => Str(t, "plain_text")) ?? []);
        var retitle = traditional && title == DatabaseTitle;
        if (renames.Count == 0 && !retitle) return names;
        var body = new JsonObject();
        if (renames.Count > 0) body["properties"] = renames;
        if (retitle) body["title"] = RichText(PublishContent.Label(DatabaseTitle, true));
        try
        {
            await SendAsync(HttpMethod.Patch, $"databases/{databaseId}", body, ct);
            foreach (var column in renames.Select(x => x.Key)) names[column] = PublishContent.Label(column, true);
        }
        catch (PublishException e) when (e.Failure is PublishFailure.Http or PublishFailure.NotFound)
        {
            Log.Debug("publish: notion columns not renamed");
        }
        return names;
    }

    /// Creates or updates the meeting's page and replaces its content; returns the page's id and link.
    public async Task<(string PageId, string? Url)> PublishAsync(string databaseId, PublishContent c, CancellationToken ct = default)
    {
        var names = await ColumnNamesAsync(databaseId, c.Traditional, ct);
        var properties = Properties(c, names);
        var query = new JsonObject
        {
            ["filter"] = new JsonObject { ["property"] = names[PropId], ["rich_text"] = new JsonObject { ["equals"] = c.Id } },
            ["page_size"] = 1,
        };
        var found = await SendAsync(HttpMethod.Post, $"databases/{databaseId}/query", query, ct);
        var existing = found["results"] is JsonArray { Count: > 0 } results ? results[0] : null;
        string pageId;
        string? url;
        if (existing != null)
        {
            pageId = Str(existing, "id") ?? throw new PublishException("Notion returned a page without an id");
            var updated = await SendAsync(HttpMethod.Patch, $"pages/{pageId}", new JsonObject { ["properties"] = properties }, ct);
            url = Str(updated, "url") ?? Str(existing, "url");
            await ClearChildrenAsync(pageId, ct);
        }
        else
        {
            var created = await SendAsync(HttpMethod.Post, "pages", new JsonObject
            {
                ["parent"] = new JsonObject { ["database_id"] = databaseId },
                ["properties"] = properties,
            }, ct);
            pageId = Str(created, "id") ?? throw new PublishException("Notion returned no page id");
            url = Str(created, "url");
        }
        await AppendAsync(pageId, Body(c), ct);
        return (pageId, url);
    }

    /// The page's column values.
    public static JsonObject Properties(PublishContent c, IReadOnlyDictionary<string, string> names)
    {
        var date = new JsonObject { ["start"] = Iso(c.StartedLocal) };
        if (c.EndedLocal is { } end) date["end"] = Iso(end);
        return new JsonObject
        {
            [names[PropTitle]] = new JsonObject { ["title"] = RichText(c.Title) },
            [names[PropDate]] = new JsonObject { ["date"] = date },
            [names[PropGroup]] = new JsonObject { ["select"] = c.Group == null ? null : new JsonObject { ["name"] = OptionName(c.Group) } },
            [names[PropSpeakers]] = new JsonObject
            {
                ["multi_select"] = new JsonArray(c.Speakers.Select(OptionName).Where(n => n.Length > 0).Distinct()
                    .Select(n => (JsonNode)new JsonObject { ["name"] = n }).ToArray()),
            },
            [names[PropMinutes]] = new JsonObject { ["number"] = c.DurationMinutes },
            [names[PropTodos]] = new JsonObject { ["number"] = c.Todos.Count },
            [names[PropState]] = new JsonObject { ["select"] = new JsonObject { ["name"] = c.Label(c.Final ? StateFinal : StateDraft) } },
            [names[PropId]] = new JsonObject { ["rich_text"] = RichText(c.Id) },
        };
    }

    /// A select option's name: Notion refuses commas in it and more than 100 characters.
    private static string OptionName(string s)
    {
        var name = s.Replace(',', ' ').Replace('，', ' ').Trim();
        return name.Length > 100 ? name[..100] : name;
    }

    private static string Iso(DateTime local) => new DateTimeOffset(local).ToString("yyyy-MM-dd'T'HH:mm:sszzz");

    /// The page laid out as meeting minutes: the meeting's particulars in a table, then numbered sections (summary,
    /// what was discussed, decisions and the template's other parts, to-dos as a table), the transcript folded away last.
    public static List<NotionBlock> Body(PublishContent c)
    {
        var blocks = new List<NotionBlock>();
        var info = new List<string[]>
        {
            new[] { c.Label("会议名称"), c.Title },
            new[] { c.Label("会议时间"), c.FullWhenLine() },
        };
        if (c.Group != null) info.Add([c.Label("分组"), c.Group]);
        if (c.Speakers.Count > 0) info.Add([c.Label("发言人"), string.Join("、", c.Speakers)]);
        info.Add([c.Label("记录状态"), c.Label(c.Final ? StateFinal : StateDraft)]);
        blocks.Add(Table(info, headerRow: false, headerColumn: true));

        var section = 0;
        void Heading(string title) => blocks.Add(Block("heading_2", $"{Numeral(++section)}、{title}"));
        if (c.Summary.Length > 0)
        {
            Heading(c.Label("会议摘要"));
            blocks.AddRange(Paragraphs(c.Summary));
        }
        if (c.Topics.Count > 0)
        {
            Heading(c.Label("讨论事项"));
            var n = 0;
            foreach (var t in c.Topics)
            {
                blocks.Add(Block("heading_3", $"（{Numeral(++n)}）{t.Title}{(t.At.Length > 0 ? $"（{t.At}）" : "")}"));
                if (t.Summary.Length > 0) blocks.AddRange(Paragraphs(t.Summary));
                foreach (var p in t.Points) blocks.Add(Block("bulleted_list_item", p));
            }
        }
        foreach (var part in c.Parts)
        {
            Heading(part.Title);
            foreach (var item in part.Items) blocks.Add(Block("numbered_list_item", item));
        }
        if (c.Todos.Count > 0)
        {
            Heading(c.Label("待办事项"));
            var rows = new List<string[]> { new[] { c.Label("项次"), c.Label("事项"), c.Label("负责人"), c.Label("期限"), c.Label("状态") } };
            rows.AddRange(c.Todos.Select((t, i) => new[]
            {
                $"{i + 1}", t.Text, Or(t.Owner), Or(t.Due), c.Label(t.Done ? "已完成" : "未完成"),
            }));
            blocks.Add(Table(rows, headerRow: true, headerColumn: false));
        }
        if (c.Lines.Count > 0)
        {
            blocks.Add(new NotionBlock(new JsonObject { ["object"] = "block", ["type"] = "divider", ["divider"] = new JsonObject() }));
            var toggle = Block("toggle", c.Label($"附件：逐字稿（{c.Lines.Count} 句）"));
            toggle.Children.AddRange(TranscriptBlocks(c.Lines));
            blocks.Add(toggle);
        }
        return blocks;

        static string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : s.Trim();
    }

    /// 1 → 一, 12 → 十二, 30 → 三十 (up to 99; digits beyond).
    public static string Numeral(int n)
    {
        const string digits = "零一二三四五六七八九";
        if (n is < 1 or > 99) return n.ToString();
        var (tens, ones) = (n / 10, n % 10);
        return (tens > 1 ? digits[tens].ToString() : "") + (tens > 0 ? "十" : "") + (ones > 0 ? digits[ones].ToString() : "");
    }

    /// A table. Notion wants its first rows with it, at most MaxBlocksPerAppend; the rest are appended under it.
    private static NotionBlock Table(IReadOnlyList<string[]> rows, bool headerRow, bool headerColumn)
    {
        static JsonObject Row(string[] cells) => new()
        {
            ["object"] = "block",
            ["type"] = "table_row",
            ["table_row"] = new JsonObject { ["cells"] = new JsonArray(cells.Select(x => (JsonNode)RichText(x)).ToArray()) },
        };
        var table = new NotionBlock(new JsonObject
        {
            ["object"] = "block",
            ["type"] = "table",
            ["table"] = new JsonObject
            {
                ["table_width"] = rows[0].Length,
                ["has_column_header"] = headerRow,
                ["has_row_header"] = headerColumn,
                ["children"] = new JsonArray(rows.Take(MaxBlocksPerAppend).Select(r => (JsonNode)Row(r)).ToArray()),
            },
        });
        table.Children.AddRange(rows.Skip(MaxBlocksPerAppend).Select(r => new NotionBlock(Row(r))));
        return table;
    }

    /// The transcript as paragraphs of several lines each, so a long meeting takes a few dozen blocks, not thousands.
    public static List<NotionBlock> TranscriptBlocks(IReadOnlyList<PublishLine> lines)
    {
        var blocks = new List<NotionBlock>();
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            var text = $"{l.At} {l.Who}：{l.Src}" + (l.Dst != null ? $"\n{l.Dst}" : "");
            if (sb.Length > 0 && sb.Length + 2 + text.Length > MaxTextLength)
            {
                blocks.AddRange(Paragraphs(sb.ToString()));
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(text);
        }
        if (sb.Length > 0) blocks.AddRange(Paragraphs(sb.ToString()));
        return blocks;
    }

    /// One paragraph block per MaxTextLength * MaxRichTexts characters (one in practice).
    private static IEnumerable<NotionBlock> Paragraphs(string text)
    {
        var pieces = Split(text, MaxTextLength);
        for (var i = 0; i < pieces.Count; i += MaxRichTexts)
        {
            var block = Block("paragraph", "");
            block.Json["paragraph"]!["rich_text"] = Texts(pieces.Skip(i).Take(MaxRichTexts));
            yield return block;
        }
    }

    private static NotionBlock Block(string type, string text)
    {
        var json = new JsonObject
        {
            ["object"] = "block",
            ["type"] = type,
            [type] = new JsonObject { ["rich_text"] = RichText(text) },
        };
        return new NotionBlock(json);
    }

    /// Text as a rich text array, cut into pieces Notion accepts (at most MaxRichTexts of them; beyond is dropped).
    public static JsonArray RichText(string text) => Texts(Split(text, MaxTextLength).Take(MaxRichTexts));

    private static JsonArray Texts(IEnumerable<string> pieces) =>
        new(pieces.Select(p => (JsonNode)new JsonObject { ["type"] = "text", ["text"] = new JsonObject { ["content"] = p } }).ToArray());

    /// Pieces of at most `max` UTF-16 units, never cutting a surrogate pair in two. "" for empty text.
    public static List<string> Split(string text, int max)
    {
        if (text.Length <= max) return [text];
        var pieces = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var n = Math.Min(max, text.Length - i);
            if (i + n < text.Length && char.IsHighSurrogate(text[i + n - 1])) n--;
            pieces.Add(text.Substring(i, n));
            i += n;
        }
        return pieces;
    }

    /// Archives every block on the page (Notion keeps them in its trash), page by page of the listing.
    private async Task ClearChildrenAsync(string pageId, CancellationToken ct)
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var path = $"blocks/{pageId}/children?page_size=100" + (cursor != null ? "&start_cursor=" + Uri.EscapeDataString(cursor) : "");
            var r = await SendAsync(HttpMethod.Get, path, null, ct);
            if (r["results"] is JsonArray results)
                ids.AddRange(results.Select(b => Str(b, "id")).OfType<string>());
            cursor = r["has_more"]?.GetValue<bool>() == true ? Str(r, "next_cursor") : null;
        } while (cursor != null);
        foreach (var id in ids) await SendAsync(HttpMethod.Delete, $"blocks/{id}", null, ct);
    }

    /// Appends blocks MaxBlocksPerAppend at a time; a block with children gets them appended under it the same way.
    private async Task AppendAsync(string parentId, IReadOnlyList<NotionBlock> blocks, CancellationToken ct)
    {
        for (var i = 0; i < blocks.Count; i += MaxBlocksPerAppend)
        {
            var batch = blocks.Skip(i).Take(MaxBlocksPerAppend).ToList();
            var body = new JsonObject { ["children"] = new JsonArray(batch.Select(b => (JsonNode)b.Json.DeepClone()).ToArray()) };
            var r = await SendAsync(HttpMethod.Patch, $"blocks/{parentId}/children", body, ct);
            var made = r["results"] as JsonArray;
            for (var j = 0; j < batch.Count; j++)
            {
                if (batch[j].Children.Count == 0) continue;
                var id = made != null && j < made.Count ? Str(made[j], "id") : null;
                if (id == null) throw new PublishException("Notion returned no block id");
                await AppendAsync(id, batch[j].Children, ct);
            }
        }
    }

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(Api, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("Notion-Version", ApiVersion);
            if (body != null)
                request.Content = new StringContent(body.ToJsonString(Json.Options), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (HttpRequestException e)
            {
                Log.Debug($"publish: notion network {e.GetType().Name}");
                throw new PublishException("could not reach Notion", 0, PublishFailure.Network);
            }
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                    await Task.Delay(wait > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : wait, ct);
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw Failure((int)response.StatusCode, text);
                try
                {
                    return JsonNode.Parse(text.Length == 0 ? "{}" : text) ?? new JsonObject();
                }
                catch (JsonException)
                {
                    throw new PublishException("Notion returned unreadable data");
                }
            }
        }
    }

    /// Only Notion's error code is kept (e.g. "object_not_found"): its message can quote what was sent.
    private static PublishException Failure(int status, string body)
    {
        string? code = null;
        try { code = JsonNode.Parse(body)?["code"]?.GetValue<string>(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        if (code != null && !Regex.IsMatch(code, "^[a-z_]{1,40}$")) code = null;
        Log.Debug($"publish: notion {status} {code ?? "-"}");
        var failure = status switch
        {
            401 => PublishFailure.Unauthorized,
            403 or 404 => PublishFailure.NotFound,
            429 => PublishFailure.RateLimited,
            _ => PublishFailure.Http,
        };
        return new PublishException($"Notion refused the request ({status}{(code != null ? " " + code : "")})", status, failure);
    }

    private static string? Str(JsonNode? node, string name) =>
        node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// A block to append, with the blocks that go inside it (a toggle's, a long table's).
public sealed record NotionBlock(JsonObject Json)
{
    public List<NotionBlock> Children { get; } = [];
}
