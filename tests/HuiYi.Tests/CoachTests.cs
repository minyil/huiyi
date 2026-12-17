using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace HuiYi.Tests;

public sealed class CoachPromptTests
{
    private static List<TranscriptLine> Lines(params (double T, string Who, string Text)[] xs) =>
        xs.Select((x, i) => new TranscriptLine { Id = "l" + i, T = x.T, Speaker = x.Who, Src = x.Text }).ToList();

    [Fact]
    public void PromptHoldsAgendaCarriedNotesRecentLinesAndShownTips()
    {
        var lines = Lines((10, "them", "很早的一句"), (700, "them", "预算下周给"), (725, "me", "好的我记下"));
        var notes = new MeetingNotes { Summary = "讨论预算", Topics = [new() { Title = "预算", Summary = "下周给" }] };
        var shown = new List<CoachTip>
        {
            new() { Text = "追问预算的具体金额", State = CoachTipStates.Asked },
            new() { Text = "提醒对方确认上线日期", State = CoachTipStates.Ignored },
        };
        var p = CoachPrompt.Build("1. 预算\n2. 排期", ["交付报告（George）"], notes, lines, shown);
        Assert.Contains("1. 预算\n2. 排期", p);
        Assert.Contains("上次未完成", p);
        Assert.Contains("交付报告（George）", p);
        Assert.Contains("讨论预算", p);
        Assert.Contains("[11:40] 对方: 预算下周给", p);
        Assert.Contains("[12:05] 你: 好的我记下", p);
        // Only the last eight minutes go.
        Assert.DoesNotContain("很早的一句", p);
        Assert.Contains("[asked] 追问预算的具体金额", p);
        Assert.Contains("[ignored] 提醒对方确认上线日期", p);
        Assert.Contains("never repeat", p);
    }

    [Fact]
    public void PromptLeavesOutEmptyParts()
    {
        var p = CoachPrompt.Build("  ", [], null, Lines((1, "them", "你好")), []);
        Assert.DoesNotContain("Agenda", p);
        Assert.DoesNotContain("上次未完成", p);
        Assert.DoesNotContain("Notes so far", p);
        Assert.DoesNotContain("already shown", p);
    }

    [Fact]
    public void InstructionAsksForTheShapeAndLanguageAndNoMore()
    {
        var i = CoachPrompt.Instruction("Japanese");
        Assert.Contains("\"tips\"", i);
        Assert.Contains("Japanese", i);
        Assert.Contains("At most 3", i);
        Assert.Contains("40 characters", i);
    }

    [Fact]
    public void ParsesTipsLeniently()
    {
        var tips = CoachPrompt.Parse("""
            Sure: {"tips":[{"kind":"Question","text":" 问一下上线日期 ","at":"125"},
            {"kind":"weird","text":"注意预算超支"},{"text":""},"把风险记下来"]}
            """)!;
        Assert.Equal(3, tips.Count);
        Assert.Equal("question", tips[0].Kind);
        Assert.Equal("问一下上线日期", tips[0].Text);
        Assert.Equal(125, tips[0].At);
        Assert.Equal("suggestion", tips[1].Kind);
        Assert.Null(tips[1].At);
        Assert.Equal("把风险记下来", tips[2].Text);
        Assert.All(tips, t => Assert.Equal(CoachTipStates.New, t.State));
    }

    [Fact]
    public void ParsesMendedAndBareReplies()
    {
        // A missing comma between two tips and a trailing comma.
        var mended = CoachPrompt.Parse("""{"tips":[{"kind":"risk","text":"时间不够"} {"kind":"question","text":"谁负责"},]}""");
        Assert.Equal(["时间不够", "谁负责"], mended!.Select(t => t.Text));
        // The last brace missing.
        Assert.Equal("时间不够", Assert.Single(CoachPrompt.Parse("""{"tips":[{"kind":"risk","text":"时间不够"}]""")!).Text);
        var bare = CoachPrompt.Parse("""[{"kind":"offtopic","text":"偏离议程了","at":30}]""");
        Assert.Equal("offtopic", Assert.Single(bare!).Kind);
        Assert.Empty(CoachPrompt.Parse("""{"tips":[]}""")!);
        Assert.Null(CoachPrompt.Parse("I have no tips."));
        Assert.Null(CoachPrompt.Parse(""));
    }

    [Fact]
    public void LongTipsAreCut()
    {
        var tips = CoachPrompt.Parse("{\"tips\":[{\"text\":\"" + new string('长', 100) + "\"}]}")!;
        Assert.Equal(CoachPrompt.MaxChars, tips[0].Text.Length);
    }

    [Fact]
    public void DropsRepeatsAndKeepsAtMostThree()
    {
        var existing = new List<CoachTip> { new() { Text = "追问预算的具体金额" } };
        var incoming = new[] { "追问预算的具体金额。", "追问一下预算具体金额", "确认上线日期", "确认上线日期！", "问谁负责测试", "提醒记录风险", "第五条" }
            .Select(t => new CoachTip { Text = t });
        var fresh = CoachPrompt.Fresh(existing, incoming);
        Assert.Equal(["确认上线日期", "问谁负责测试", "提醒记录风险"], fresh.Select(t => t.Text));
    }

    [Theory]
    [InlineData("Ask about the budget", "ask about the budget!", true)]
    [InlineData("确认上线日期", "确认上线日期和负责人是谁", true)]
    [InlineData("确认上线日期", "问谁负责测试", false)]
    [InlineData("Ask about the budget", "Raise the hiring risk", false)]
    public void SimilarSpotsNearIdenticalTips(string a, string b, bool similar) =>
        Assert.Equal(similar, CoachPrompt.Similar(a, b));

    [Fact]
    public void CadenceNeedsThreeNewLinesAndTheInterval()
    {
        var t0 = new DateTime(2026, 12, 18, 10, 0, 0);
        var interval = TimeSpan.FromSeconds(75);
        Assert.False(CoachPrompt.Due(12, 10, t0.AddSeconds(200), t0, interval));
        Assert.False(CoachPrompt.Due(13, 10, t0.AddSeconds(60), t0, interval));
        Assert.True(CoachPrompt.Due(13, 10, t0.AddSeconds(75), t0, interval));
        Assert.Equal(45, CoachPrompt.ClampInterval(10));
        Assert.Equal(300, CoachPrompt.ClampInterval(900));
        Assert.Equal(75, CoachPrompt.ClampInterval(0));
    }

    [Fact]
    public void RecordRoundTrips()
    {
        var folder = Path.Combine(Path.GetTempPath(), "huiyi-coach-" + Guid.NewGuid().ToString("N"));
        try
        {
            var r = new CoachRecord { Agenda = "1. 预算" };
            r.Tips.Add(new CoachTip { Kind = "risk", Text = "时间不够", At = 42, State = CoachTipStates.Ignored });
            r.Save(folder);
            var json = File.ReadAllText(Path.Combine(folder, CoachRecord.FileName));
            Assert.Contains("\"agenda\"", json);
            var back = CoachRecord.Load(folder);
            Assert.Equal("1. 预算", back.Agenda);
            var tip = Assert.Single(back.Tips);
            Assert.Equal(("risk", "时间不够", 42.0, CoachTipStates.Ignored, r.Tips[0].Id), (tip.Kind, tip.Text, tip.At!.Value, tip.State, tip.Id));
            Assert.Empty(CoachRecord.Load(Path.Combine(folder, "missing")).Tips);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }
}

[Collection("AI key store")]
public sealed class CoachEngineTests : IDisposable
{
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly string folder = Path.Combine(Path.GetTempPath(), "huiyi-coach-" + Guid.NewGuid().ToString("N"));
    private readonly List<JsonObject> requests = [];
    private Func<string> reply = () => """{"tips":[{"kind":"question","text":"追问预算的具体金额","at":12}]}""";
    private readonly AiClient ai;
    private readonly HttpClient http;

    public CoachEngineTests()
    {
        AIKey.Backend = new MemoryKeys();
        var provider = new AiProvider { Id = "coach-test", Preset = "custom", Name = "test", BaseUrl = "https://relay.example.com/v1", Model = "m" };
        AIKey.Save(provider.Id, "sk-test");
        http = AiClient.CreateDefaultHttpClient(new Stub(req =>
        {
            using var s = req.Content!.ReadAsStream();
            lock (requests) requests.Add(JsonNode.Parse(s)!.AsObject());
            var body = System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = reply() }, finish_reason = "stop" } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));
        ai = new AiClient(http) { Provider = () => provider };
        ai.Refresh();
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        http.Dispose();
        try { Directory.Delete(folder, true); } catch { }
    }

    private static List<TranscriptLine> Said(int n, double from = 0) =>
        Enumerable.Range(0, n).Select(i => new TranscriptLine { Id = Guid.NewGuid().ToString("N"), T = from + i * 5, Src = "第" + i + "句" }).ToList();

    [Fact]
    public async Task RunAddsTipsSavesThemAndSendsNoTokenLimit()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var s = store.Begin();
        s.Lines = Said(4);
        var coach = new CoachEngine(ai, store) { Language = () => "Simplified Chinese" };
        coach.Begin(s.Id);
        coach.SetAgenda("  1. 预算  ");
        await coach.Run(s.Id);
        Assert.Equal(CoachEngine.State.Idle, coach.Status);
        var tip = Assert.Single(coach.Tips);
        Assert.Equal("追问预算的具体金额", tip.Text);
        Assert.Equal(12, tip.At);
        var body = Assert.Single(requests);
        Assert.False(body.ContainsKey("max_tokens"));
        Assert.False(body.ContainsKey("max_completion_tokens"));
        var system = body["messages"]![0]!["content"]!.GetValue<string>();
        Assert.Contains("1. 预算", system);
        Assert.Contains("Simplified Chinese", body["messages"]![1]!["content"]!.GetValue<string>());

        // The same tip again is not added; the shown one goes back with its state.
        coach.SetTipState(tip.Id, CoachTipStates.Asked);
        await coach.Run(s.Id);
        Assert.Single(coach.Tips);
        Assert.Contains("[asked] 追问预算的具体金额", requests[1]["messages"]![0]!["content"]!.GetValue<string>());
        coach.Finish();

        // Reopened: the agenda and the tips are still there, in coach.json, not in session.json.
        var again = new CoachEngine(ai, store);
        again.Show(s.Id);
        Assert.Equal("1. 预算", again.Agenda);
        Assert.Equal(CoachTipStates.Asked, Assert.Single(again.Tips).State);
        Assert.True(File.Exists(Path.Combine(store.SessionFolder(s.Id), CoachRecord.FileName)));
        store.SaveNow(s.Id);
        Assert.DoesNotContain("agenda", File.ReadAllText(Path.Combine(store.SessionFolder(s.Id), "session.json")));
    }

    [Fact]
    public async Task OffSendsNothingAndABadReplyOnlySetsTheStatus()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var s = store.Begin();
        s.Lines = Said(5);
        var on = false;
        var coach = new CoachEngine(ai, store) { On = () => on };
        coach.Begin(s.Id);
        await coach.Run(s.Id);
        Assert.Empty(requests);
        Assert.Equal(CoachEngine.State.Off, coach.Status);
        on = true;
        reply = () => "not json at all";
        await coach.Run(s.Id);
        Assert.Single(requests);
        Assert.Equal(CoachEngine.State.Failed, coach.Status);
        Assert.Empty(coach.Tips);
        coach.Finish();
    }

    [Fact]
    public void CarriedTodosComeFromEarlierMeetingsOfTheSameGroup()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var group = store.CreateGroup("Alpha");
        var earlier = store.Begin(group.Id);
        // A meeting with nothing said is dropped when it ends.
        store.Mutate(earlier.Id, x => { x.StartedAt = DateTime.UtcNow.AddDays(-7); x.Lines = Said(2); });
        store.SetNotes(earlier.Id, new MeetingNotes
        {
            Summary = "x",
            Todos = [new() { Text = "交付报告", Owner = "George" }, new() { Text = "已完成的事", Done = true }],
        });
        store.End();
        var other = store.Begin();
        store.Mutate(other.Id, x => { x.StartedAt = DateTime.UtcNow.AddDays(-3); x.Lines = Said(2); });
        store.SetNotes(other.Id, new MeetingNotes { Summary = "y", Todos = [new() { Text = "别组的事" }] });
        store.End();
        var now = store.Begin(group.Id);
        Assert.Equal(["交付报告（George）"], CoachPrompt.Carried(store, now.Id));
        Assert.Empty(CoachPrompt.Carried(store, other.Id));
        store.End();
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private sealed class MemoryKeys : IKeyStore
    {
        private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
