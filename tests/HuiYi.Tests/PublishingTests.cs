using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HuiYi.Publishing;
using Xunit;

namespace HuiYi.Tests;

public sealed class PublishingTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "huiyi-publish-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    private const string PageId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string DbId = "11111111-2222-3333-4444-555555555555";

    /// Answers Notion and Slack the way the real services do (enough of it), and keeps every request.
    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, JsonNode? Body, HttpRequestMessage Request)> Requests { get; } = [];
        public bool PageExists { get; set; }
        public JsonObject? Database { get; set; }
        public int ExistingChildren { get; set; } = 3;
        private int blockSeq;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var text = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            var body = string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text);
            var path = request.RequestUri!.Host == "api.notion.com" ? request.RequestUri.AbsolutePath : request.RequestUri.ToString();
            Requests.Add((request.Method, path, body, request));
            JsonNode answer;
            if (request.RequestUri.Host.EndsWith("slack.com")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
            if (path == "/v1/databases" && request.Method == HttpMethod.Post) answer = new JsonObject { ["id"] = DbId };
            else if (path.StartsWith("/v1/databases/") && path.EndsWith("/query"))
                answer = new JsonObject
                {
                    ["results"] = PageExists
                        ? new JsonArray(new JsonObject { ["id"] = PageId, ["url"] = "https://www.notion.so/old" })
                        : new JsonArray(),
                };
            else if (path.StartsWith("/v1/databases/")) answer = Database?.DeepClone() ?? new JsonObject { ["id"] = DbId };
            else if (path == "/v1/pages") answer = new JsonObject { ["id"] = PageId, ["url"] = "https://www.notion.so/new-page" };
            else if (path.StartsWith("/v1/pages/")) answer = new JsonObject { ["id"] = PageId, ["url"] = "https://www.notion.so/updated" };
            else if (path.EndsWith("/children") && request.Method == HttpMethod.Get)
                answer = new JsonObject
                {
                    ["results"] = new JsonArray(Enumerable.Range(0, ExistingChildren)
                        .Select(i => (JsonNode)new JsonObject { ["id"] = $"old-{i}" }).ToArray()),
                    ["has_more"] = false,
                };
            else if (path.EndsWith("/children") && request.Method == HttpMethod.Patch)
                answer = new JsonObject
                {
                    ["results"] = new JsonArray(body!["children"]!.AsArray()
                        .Select(_ => (JsonNode)new JsonObject { ["id"] = $"new-{++blockSeq}" }).ToArray()),
                };
            else if (request.Method == HttpMethod.Delete) answer = new JsonObject { ["archived"] = true };
            else return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"code\":\"object_not_found\"}") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static Session Meeting(int lines = 4, string summaryExtra = "")
    {
        var s = new Session
        {
            Id = "20261218-140000-abcd",
            Title = "支付项目周会",
            Renamed = true,
            StartedAt = new DateTime(2026, 12, 18, 6, 0, 0, DateTimeKind.Utc),
            EndedAt = new DateTime(2026, 12, 18, 6, 45, 0, DateTimeKind.Utc),
            VoiceNames = new() { ["1"] = "张三" },
        };
        for (var i = 0; i < lines; i++)
            s.Lines.Add(new TranscriptLine { Id = $"l{i}", T = i * 5, Speaker = i % 3 == 0 ? "me" : "them", Voice = i % 3 == 0 ? null : 1,
                Src = $"第 {i} 句：网关超时要在周五前修好", Dst = i % 2 == 0 ? $"Line {i}" : null });
        s.Notes = new MeetingNotes
        {
            Final = true,
            Summary = "张三汇报了网关超时。团队决定周五前修复。下周复查发布说明。" + summaryExtra,
            Topics = [new NoteTopic { Start = 0, Title = "网关超时", Points = ["张三负责排查", "影响支付回调"] }],
            Sections =
            [
                new NoteSection { Key = "conclusions", Title = "决议", Style = "check", Items = [new NoteItem { Text = "周五前修复" }] },
                new NoteSection
                {
                    Key = "todos", Title = "待办事项", Style = "todo",
                    Items =
                    [
                        new NoteItem { Text = "修复网关超时配置", Owner = "张三", Due = "周五" },
                        new NoteItem { Text = "同步发布说明", Owner = "我", Done = true },
                    ],
                },
            ],
            Todos = [new NoteItem { Text = "修复网关超时配置", Owner = "张三", Due = "周五" }],
        };
        return s;
    }

    [Theory]
    [InlineData("https://www.notion.so/acme/Meetings-0123456789abcdef0123456789abcdef?v=fedcba9876543210fedcba9876543210",
        "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("https://www.notion.so/no-id-here", null)]
    [InlineData("", null)]
    public void ParsesNotionIdsFromLinks(string input, string? expected) => Assert.Equal(expected, NotionPublisher.ParseId(input));

    [Fact]
    public async Task CreatesTheDatabaseWithFixedChineseColumns()
    {
        var handler = new FakeHandler();
        var notion = new NotionPublisher("secret_token", new HttpClient(handler));
        var id = await notion.CreateDatabaseAsync("https://www.notion.so/acme/Team-0123456789abcdef0123456789abcdef");

        Assert.Equal(DbId, id);
        var (method, path, body, request) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("/v1/databases", path);
        Assert.Equal("2022-06-28", request.Headers.GetValues("Notion-Version").Single());
        Assert.Equal("Bearer secret_token", request.Headers.Authorization!.ToString());
        Assert.Equal("01234567-89ab-cdef-0123-456789abcdef", (string?)body!["parent"]!["page_id"]);
        Assert.Equal("会议记录", (string?)body["title"]![0]!["text"]!["content"]);
        var props = body["properties"]!.AsObject();
        var types = props.ToDictionary(p => p.Key, p => p.Value!.AsObject().Single().Key);
        Assert.Equal(new Dictionary<string, string>
        {
            ["名称"] = "title", ["日期"] = "date", ["分组"] = "select", ["发言人"] = "multi_select",
            ["时长（分）"] = "number", ["待办数"] = "number", ["状态"] = "select", ["会译 ID"] = "rich_text",
        }, types);
        var states = props["状态"]!["select"]!["options"]!.AsArray().Select(o => (string?)o!["name"]).ToList();
        Assert.Equal(["会中草稿", "定稿"], states);
    }

    [Fact]
    public async Task CreatesAPageWhenTheMeetingIsNew()
    {
        var handler = new FakeHandler { PageExists = false };
        var content = PublishContent.From(Meeting(), SpeakerDisplayMode.Name, "支付");
        var (pageId, url) = await new NotionPublisher("t", new HttpClient(handler)).PublishAsync(DbId, content);

        Assert.Equal(PageId, pageId);
        Assert.Equal("https://www.notion.so/new-page", url);
        var query = handler.Requests[1];
        Assert.Equal($"/v1/databases/{DbId}/query", query.Path);
        Assert.Equal("会译 ID", (string?)query.Body!["filter"]!["property"]);
        Assert.Equal(content.Id, (string?)query.Body["filter"]!["rich_text"]!["equals"]);
        var create = Assert.Single(handler.Requests, r => r.Path == "/v1/pages");
        Assert.Equal(DbId, (string?)create.Body!["parent"]!["database_id"]);
        var p = create.Body["properties"]!;
        Assert.Equal("支付项目周会", (string?)p["名称"]!["title"]![0]!["text"]!["content"]);
        Assert.Equal("支付", (string?)p["分组"]!["select"]!["name"]);
        Assert.Equal(45, (int?)p["时长（分）"]!["number"]);
        Assert.Equal(2, (int?)p["待办数"]!["number"]);
        Assert.Equal("定稿", (string?)p["状态"]!["select"]!["name"]);
        Assert.Equal(content.Id, (string?)p["会译 ID"]!["rich_text"]![0]!["text"]!["content"]);
        Assert.Equal(["我", "张三"], p["发言人"]!["multi_select"]!.AsArray().Select(o => (string?)o!["name"]).ToList());
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Delete || r.Path.StartsWith("/v1/pages/"));

        // Body: particulars, numbered sections, to-dos as a table (done from the to-do center), transcript in a toggle.
        var appended = handler.Requests.Where(r => r.Path == $"/v1/blocks/{PageId}/children").SelectMany(r => r.Body!["children"]!.AsArray()).ToList();
        var types = appended.Select(b => (string?)b!["type"]).ToList();
        Assert.Equal("table", types[0]);
        Assert.Equal("toggle", types[^1]);
        Assert.Equal(["会议名称", "会议时间", "分组", "发言人", "记录状态"], Rows(appended[0]!).Select(r => r[0]).ToList());
        Assert.Equal(
        [
            ["项次", "事项", "负责人", "期限", "状态"],
            ["1", "修复网关超时配置", "张三", "周五", "未完成"],
            ["2", "同步发布说明", "我", "—", "已完成"],
        ], Rows(appended.Last(b => (string?)b!["type"] == "table")!));
        var headings = appended.Where(b => (string?)b!["type"] == "heading_2").Select(b => (string?)b!["heading_2"]!["rich_text"]![0]!["text"]!["content"]).ToList();
        Assert.Equal(["一、会议摘要", "二、讨论事项", "三、决议", "四、待办事项"], headings);
        // The toggle's lines go under the toggle itself.
        Assert.Contains(handler.Requests, r => r.Path.StartsWith("/v1/blocks/new-") && r.Path.EndsWith("/children"));
    }

    private static List<string[]> Rows(JsonNode table) => table["table"]!["children"]!.AsArray()
        .Select(r => r!["table_row"]!["cells"]!.AsArray().Select(c => (string)c![0]!["text"]!["content"]!).ToArray()).ToList();

    [Fact]
    public async Task TraditionalRenamesASimplifiedDatabaseOnceAndWritesNoSimplifiedLabel()
    {
        var session = Meeting();
        session.VoiceNames = null;
        session.Title = "和平港里長會議";
        foreach (var l in session.Lines) { l.SrcLang = "zh"; l.Dst = null; }
        session.Notes!.Summary = "发言人 1 說明里長的設備需求。";
        var content = PublishContent.From(session, SpeakerDisplayMode.Name, null, traditional: true);
        Assert.Equal("發言人 1 說明里長的設備需求。", content.Summary);
        Assert.Equal("和平港里長會議", content.Title);
        Assert.Contains("網關超時", content.Lines[0].Src);

        var old = new JsonObject
        {
            ["id"] = DbId, ["title"] = new JsonArray(new JsonObject { ["plain_text"] = "会议记录" }),
            ["properties"] = NotionPublisher.DatabaseSchema(),
        };
        var handler = new FakeHandler { PageExists = true, Database = old };
        await new NotionPublisher("t", new HttpClient(handler)).PublishAsync(DbId, content);
        var rename = handler.Requests[1];
        Assert.Equal(HttpMethod.Patch, rename.Method);
        Assert.Equal("會議記錄", (string?)rename.Body!["title"]![0]!["text"]!["content"]);
        Assert.Equal("發言人", (string?)rename.Body["properties"]!["发言人"]!["name"]);
        Assert.Equal("會譯 ID", (string?)handler.Requests[2].Body!["filter"]!["property"]);
        var sent = string.Join("\n", handler.Requests.Skip(2).Select(r => r.Body?.ToJsonString(Json.Options)));
        foreach (var simplified in new[] { "会", "议", "发", "办", "状态", "时", "项", "负责", "记录", "讨论" })
            Assert.DoesNotContain(simplified, sent);

        // Renamed already: nothing to rename, whichever script this computer writes.
        var renamed = new JsonObject { ["id"] = DbId, ["properties"] = NotionPublisher.DatabaseSchema(traditional: true) };
        foreach (var traditional in new[] { true, false })
        {
            handler = new FakeHandler { Database = renamed };
            await new NotionPublisher("t", new HttpClient(handler)).PublishAsync(DbId,
                PublishContent.From(session, SpeakerDisplayMode.Name, null, traditional));
            Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path.StartsWith("/v1/databases/"));
            Assert.Equal("會譯 ID", (string?)handler.Requests[1].Body!["filter"]!["property"]);
        }
    }

    [Theory]
    [InlineData(1, "一")]
    [InlineData(10, "十")]
    [InlineData(12, "十二")]
    [InlineData(30, "三十")]
    public void NumbersSectionsInChinese(int n, string expected) => Assert.Equal(expected, NotionPublisher.Numeral(n));

    [Fact]
    public void LongToDoTablesStayWithinNotionsLimit()
    {
        var session = Meeting();
        session.Notes!.Sections = null;
        session.Notes.Todos = Enumerable.Range(0, 150).Select(i => new NoteItem { Text = $"事项 {i}" }).ToList();
        var table = NotionPublisher.Body(PublishContent.From(session, SpeakerDisplayMode.Name, null)).Last(b => (string?)b.Json["type"] == "table");
        Assert.Equal(100, table.Json["table"]!["children"]!.AsArray().Count);
        Assert.Equal(51, table.Children.Count);
    }

    [Fact]
    public async Task UpdatesTheExistingPageAndReplacesItsContent()
    {
        var handler = new FakeHandler { PageExists = true, ExistingChildren = 3 };
        var content = PublishContent.From(Meeting(), SpeakerDisplayMode.Name, null);
        var (pageId, url) = await new NotionPublisher("t", new HttpClient(handler)).PublishAsync(DbId, content);

        Assert.Equal(PageId, pageId);
        Assert.Equal("https://www.notion.so/updated", url);
        Assert.DoesNotContain(handler.Requests, r => r.Path == "/v1/pages");
        var update = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path == $"/v1/pages/{PageId}");
        Assert.Null(update.Body!["properties"]!["分组"]!["select"]);
        var deletes = handler.Requests.Where(r => r.Method == HttpMethod.Delete).Select(r => r.Path).ToList();
        Assert.Equal(["/v1/blocks/old-0", "/v1/blocks/old-1", "/v1/blocks/old-2"], deletes);
        // Old blocks go before new ones are appended.
        var lastDelete = handler.Requests.FindLastIndex(r => r.Method == HttpMethod.Delete);
        var firstAppend = handler.Requests.FindIndex(r => r.Method == HttpMethod.Patch && r.Path.EndsWith("/children"));
        Assert.True(lastDelete < firstAppend);
    }

    [Fact]
    public async Task AppendsAtMostAHundredBlocksAndTwoThousandCharactersEach()
    {
        var handler = new FakeHandler();
        var session = Meeting(lines: 900, summaryExtra: new string('长', 4500));
        // Many topic points make the top level alone go past one append.
        session.Notes!.Topics[0].Points = Enumerable.Range(0, 150).Select(i => $"要点 {i}").ToList();
        var content = PublishContent.From(session, SpeakerDisplayMode.Name, null);
        await new NotionPublisher("t", new HttpClient(handler)).PublishAsync(DbId, content);

        var appends = handler.Requests.Where(r => r.Method == HttpMethod.Patch && r.Path.EndsWith("/children")).ToList();
        Assert.True(appends.Count(r => r.Path == $"/v1/blocks/{PageId}/children") >= 2);
        Assert.All(appends, r => Assert.InRange(r.Body!["children"]!.AsArray().Count, 1, 100));
        var contents = appends.SelectMany(r => r.Body!["children"]!.AsArray())
            .SelectMany(b => b!.AsObject().Where(kv => kv.Value is JsonObject o && o["rich_text"] != null).SelectMany(kv => kv.Value!["rich_text"]!.AsArray()))
            .Select(t => (string)t!["text"]!["content"]!).ToList();
        Assert.All(contents, c => Assert.True(c.Length <= 2000, $"{c.Length}"));
        // Nothing lost: the whole summary arrives, split.
        Assert.Contains(contents, c => c.Length == 2000);
        var transcript = string.Join("", appends.Where(r => r.Path != $"/v1/blocks/{PageId}/children")
            .SelectMany(r => r.Body!["children"]!.AsArray()).Select(b => (string)b!["paragraph"]!["rich_text"]![0]!["text"]!["content"]!));
        Assert.Contains("第 899 句", transcript);
        Assert.True(appends.Count(r => r.Path != $"/v1/blocks/{PageId}/children") >= 1);
    }

    [Fact]
    public void SplitsWithoutBreakingSurrogatePairs()
    {
        var text = string.Concat(Enumerable.Repeat("😀", 1500));
        var pieces = NotionPublisher.Split(text, 2000);
        Assert.All(pieces, p => Assert.True(p.Length <= 2000 && !char.IsHighSurrogate(p[^1])));
        Assert.Equal(text, string.Concat(pieces));
    }

    [Fact]
    public void SlackPayloadHasTitleWhenSummaryTodosAndTheNotionLink()
    {
        var content = PublishContent.From(Meeting(), SpeakerDisplayMode.Name, "支付");
        var payload = SlackPublisher.Payload(content, "https://www.notion.so/page");
        var blocks = payload["blocks"]!.AsArray();
        Assert.Equal("header", (string?)blocks[0]!["type"]);
        Assert.Equal("支付项目周会", (string?)blocks[0]!["text"]!["text"]);
        Assert.Contains("45 分钟", (string?)blocks[1]!["elements"]![0]!["text"]);
        var texts = blocks.Skip(2).Select(b => (string?)b!["text"]!["text"]).ToList();
        var summary = texts[0]!.Split('\n');
        Assert.InRange(summary.Length, 3, 5);
        Assert.Contains("☐ 修复网关超时配置（张三，周五）", texts[1]);
        Assert.Contains("☑ 同步发布说明（我）", texts[1]);
        Assert.Equal("<https://www.notion.so/page|在 Notion 中查看完整纪要>", texts[^1]);
        Assert.Equal("支付项目周会", (string?)payload["text"]);
    }

    [Fact]
    public async Task SlackPostsToTheWebhookAndReportsItsErrorCode()
    {
        var handler = new FakeHandler();
        var content = PublishContent.From(Meeting(), SpeakerDisplayMode.Name, null);
        await SlackPublisher.PostAsync("https://hooks.slack.com/services/T/B/x", content, null, new HttpClient(handler));
        var post = Assert.Single(handler.Requests);
        Assert.Equal("https://hooks.slack.com/services/T/B/x", post.Path);
        Assert.NotNull(post.Body!["blocks"]);

        await Assert.ThrowsAsync<PublishException>(() =>
            SlackPublisher.PostAsync("https://example.com/hook", content, null, new HttpClient(handler)));
    }

    [Fact]
    public async Task AnonymousMeetingsStayAnonymousInNotionAndSlack()
    {
        var session = Meeting();
        session.SpeakerDisplay = SpeakerDisplayMode.NumberOnly;
        var content = PublishContent.From(session, SpeakerDisplayMode.Name, null);
        Assert.Equal(["我", "发言人 1"], content.Speakers);

        var handler = new FakeHandler();
        await new NotionPublisher("t", new HttpClient(handler)).PublishAsync(DbId, content);
        var sent = string.Join("\n", handler.Requests.Select(r => r.Body?.ToJsonString(Json.Options)));
        Assert.DoesNotContain("张三", sent);
        Assert.Contains("发言人 1", sent);
        Assert.DoesNotContain("张三", SlackPublisher.Payload(content, null).ToJsonString(Json.Options));

        // The app-wide default applies when the meeting has none of its own.
        session.SpeakerDisplay = null;
        var byDefault = PublishContent.From(session, SpeakerDisplayMode.NumberOnly, null);
        Assert.DoesNotContain("张三", JsonSerializer.Serialize(byDefault, Json.Options));
    }

    [Fact]
    public void SettingsKeepNoSecrets()
    {
        var settings = new AppSettings();
        settings.Publish.NotionDatabaseId = DbId;
        settings.Publish.SlackWebhooks.Add(new SlackWebhook { Id = "w1", Name = "#会议记录" });
        settings.Publish.Default = new PublishRule { Notion = true, SlackWebhookId = "w1", Auto = true };
        settings.Publish.Groups["g1"] = new PublishRule { Notion = false };
        var json = JsonSerializer.Serialize(settings, Json.Options);

        Assert.DoesNotContain("hooks.slack.com", json);
        Assert.DoesNotContain("secret_", json);
        var publish = JsonNode.Parse(json)!["publish"]!;
        Assert.Equal(["id", "name"], publish["slackWebhooks"]![0]!.AsObject().Select(kv => kv.Key).ToList());

        var back = JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!;
        Assert.Equal("w1", back.Publish.RuleFor(null).SlackWebhookId);
        Assert.False(back.Publish.RuleFor("g1").Notion);
        Assert.True(back.Publish.RuleFor("other").Notion);
        // Older settings without the section read as empty.
        Assert.NotNull(JsonSerializer.Deserialize<AppSettings>("{\"publish\":null}", Json.Options)!.Publish);
    }

    [Fact]
    public async Task ServiceReadsSecretsFromTheKeyStoreLinksSlackToNotionAndLogs()
    {
        var keys = new Dictionary<string, string>
        {
            ["notion"] = "secret_abc",
            ["slack-w1"] = "https://hooks.slack.com/services/T/B/x",
        };
        var settings = new PublishSettings { NotionDatabaseId = DbId, SlackWebhooks = [new SlackWebhook { Id = "w1", Name = "#会议记录" }] };
        var handler = new FakeHandler();
        var log = new PublishLog(Path.Combine(dir, "publish.json"));
        var service = new PublishService(() => settings, log, k => keys.GetValueOrDefault(k), new HttpClient(handler));
        var content = PublishContent.From(Meeting(), SpeakerDisplayMode.Name, null);

        Assert.Equal((PublishTargets.All, "w1"), service.DefaultTargets(null));
        var outcome = await service.PublishAsync(content, PublishTargets.All, "w1");

        Assert.True(outcome.Ok);
        Assert.True(outcome.SlackSent);
        var slack = handler.Requests.Single(r => r.Path.StartsWith("https://hooks.slack.com"));
        Assert.Contains("https://www.notion.so/new-page", slack.Body!.ToJsonString());
        var record = new PublishLog(Path.Combine(dir, "publish.json")).Get(content.Id)!;
        Assert.Equal(PageId, record.NotionPageId);
        Assert.NotNull(record.NotionAt);
        Assert.NotNull(record.SlackAt);
        var logged = File.ReadAllText(Path.Combine(dir, "publish.json"));
        Assert.DoesNotContain("secret_abc", logged);
        Assert.DoesNotContain("hooks.slack.com", logged);

        // Not set up: reported per target, the other still goes.
        keys.Remove("notion");
        var partial = await service.PublishAsync(content, PublishTargets.All, "w1");
        Assert.True(partial.SlackSent);
        Assert.Equal(PublishFailure.NotSetUp, Assert.Single(partial.Errors).Error.Failure);
    }

    [Fact]
    public async Task NotionErrorsKeepOnlyTheirCode()
    {
        var handler = new ErrorHandler();
        var e = await Assert.ThrowsAsync<PublishException>(() =>
            new NotionPublisher("t", new HttpClient(handler)).CheckDatabaseAsync(DbId));
        Assert.Equal(PublishFailure.Unauthorized, e.Failure);
        Assert.Equal("Notion refused the request (401 unauthorized)", e.Message);
    }

    private static async Task<HuiYi.Cli.CliMessage> RunCli(FakeCliApp app, object args)
    {
        HuiYi.Cli.CliMessage? last = null;
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!;
        await new HuiYi.Cli.CliCommands(app).Run(new HuiYi.Cli.CliRequest("publish", json),
            m => { last = m; return Task.CompletedTask; }, CancellationToken.None);
        return last!;
    }

    [Fact]
    public async Task CliPublishGoesThroughTheAppsPublisher()
    {
        using var app = new FakeCliApp();
        const string id = "20261201-100000-aaaa";
        app.Add(id, "周会", new MeetingNotes { Summary = "预算批了。下周上线。需要复查。" }, "第一句");

        var none = await RunCli(app, new { id });
        Assert.Equal("error", none.Kind);
        Assert.Equal(HuiYi.Cli.CliExit.Failed, none.Code);

        var handler = new FakeHandler();
        var settings = new PublishSettings { SlackWebhooks = [new SlackWebhook { Id = "w1", Name = "#a" }] };
        app.Publisher = new PublishService(() => settings, new PublishLog(Path.Combine(dir, "publish.json")),
            k => k == "slack-w1" ? "https://hooks.slack.com/services/T/B/x" : null, new HttpClient(handler));

        var usage = await RunCli(app, new { id, to = "email" });
        Assert.Equal(HuiYi.Cli.CliExit.Usage, usage.Code);

        var notion = await RunCli(app, new { id, to = "notion" });
        Assert.Equal("error", notion.Kind);
        Assert.Contains("Notion is not set up", notion.Text);

        // No --to: the default rule has no target, so every place set up (Slack here).
        var ok = await RunCli(app, new { id = "latest" });
        Assert.Equal("result", ok.Kind);
        Assert.True(ok.Data!.Value.GetProperty("slack").GetBoolean());
        Assert.Single(handler.Requests);
    }

    private sealed class ErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"code\":\"unauthorized\",\"message\":\"API token is invalid. 张三\"}"),
            });
    }
}
