using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HuiYi.Agent;
using HuiYi.Cli;

namespace HuiYi.Tests;

/// The assistant inside the app: a scripted AI service on one side, the real actions over a fake app on the other.
[Collection("AI key store")]
public sealed class AgentChatTests : IDisposable
{
    private const string A = "20261201-100000-aaaa";
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly FakeCliApp app = new();
    private readonly List<JsonObject> sent = [];
    private readonly Queue<Func<HttpResponseMessage>> replies = new();
    private readonly List<AgentStep> stepped = [];
    /// The checks of an answer, apart from the other requests; confirmed with OK unless the test answers them itself.
    private readonly List<string> checks = [];
    private bool answerChecks;
    private readonly AgentChat chat;
    private static readonly AgentView Nothing = new(null, null, null, null);

    public AgentChatTests()
    {
        AIKey.Backend = new Keys();
        app.Add(A, "周会", new MeetingNotes { Summary = "旧纪要" }, "第一句", "第二句");
        var local = ProviderPreset.Find("ollama").Create();
        local.Model = "gemma4";
        chat = Chat(local);
    }

    private AgentChat Chat(AiProvider provider)
    {
        var ai = new AiClient(new HttpClient(new Stub(r =>
        {
            var body = (JsonObject)JsonNode.Parse(r.Content!.ReadAsStringAsync().Result)!;
            if (Content(Messages(body)[^1]).StartsWith(AgentChat.CheckMark))
            {
                checks.Add(Content(Messages(body)[^1]));
                if (!answerChecks) Says("OK");
            }
            else sent.Add(body);
            return replies.Dequeue()();
        }))) { Provider = () => provider };
        var c = new AgentChat(ai, new AgentTools(app, app.Roaming) { AgentName = "会议助手" }) { DocumentsFolder = app.Roaming };
        c.Stepped += stepped.Add;
        return c;
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        app.Dispose();
    }

    private void Reply(JsonObject message) => replies.Enqueue(() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["message"] = message.DeepClone(), ["finish_reason"] = "stop" }),
        }.ToJsonString(), Encoding.UTF8, "application/json"),
    });

    private void Says(string text) => Reply(new JsonObject { ["role"] = "assistant", ["content"] = text });

    private void Calls(params (string Name, object Args)[] calls) => Reply(new JsonObject
    {
        ["role"] = "assistant", ["content"] = null,
        ["tool_calls"] = new JsonArray(calls.Select((c, i) => (JsonNode)new JsonObject
        {
            ["id"] = "c" + i, ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = JsonSerializer.Serialize(c.Args) },
        }).ToArray()),
    });

    private static JsonArray Messages(JsonObject body) => (JsonArray)body["messages"]!;
    private static string Role(JsonNode? m) => m!["role"]!.GetValue<string>();
    private static string Content(JsonNode? m) => m!["content"]!.GetValue<string>();

    [Fact]
    public async Task ActsThenAnswers()
    {
        Calls(("rename_meeting", new { id = A, title = "支付周会" }));
        Says("<think>hm</think>改好了");
        Assert.Equal("改好了", await chat.Send("把标题改成支付周会", new AgentView(A, "周会", null, null), CancellationToken.None));
        Assert.Equal("支付周会", app.Store.Get(A)!.Title);
        Assert.Equal([null, true], stepped.Select(s => s.Done));
        Assert.Equal(["system", "user"], Messages(sent[0]).Select(Role));
        Assert.Contains(A, Content(Messages(sent[0])[0]));
        Assert.Equal(["system", "user", "assistant", "tool"], Messages(sent[1]).Select(Role));
        Assert.Equal("c0", Messages(sent[1])[3]!["tool_call_id"]!.GetValue<string>());
    }

    /// A model that says it did something it didn't is told what really ran, and does it.
    [Fact]
    public async Task AClaimedChangeIsMadeGood()
    {
        answerChecks = true;
        Says("已经改好标题了");
        Calls(("rename_meeting", new { id = A, title = "支付周会" }));
        Says("标题改成了支付周会");
        Says("OK");
        Assert.Equal("标题改成了支付周会", await chat.Send("改个标题", Nothing, CancellationToken.None));
        Assert.Equal("支付周会", app.Store.Get(A)!.Title);
        Assert.Contains("message: none", checks[0]);
        Assert.Contains("rename_meeting", checks[1]);
        // Neither the false claim nor the check stays in the conversation.
        answerChecks = false;
        Says("不客气");
        await chat.Send("谢谢", Nothing, CancellationToken.None);
        Assert.Equal(["system", "user", "assistant", "tool", "assistant", "user"], Messages(sent[^1]).Select(Role));
        Assert.DoesNotContain("已经改好", sent[^1].ToJsonString());
    }

    [Fact]
    public async Task AnEmptyAnswerIsAskedForAgain()
    {
        Calls(("rename_meeting", new { id = A, title = "支付周会" }));
        Says("");
        Says("改好了");
        Assert.Equal("改好了", await chat.Send("改个标题", Nothing, CancellationToken.None));
        Assert.Contains("rename_meeting {", Assert.Single(checks));
    }

    /// The rules for every AI request hold here too: no token limit, thinking off.
    [Fact]
    public async Task RequestsFollowTheGlobalRules()
    {
        Says("你好");
        await chat.Send("你好", Nothing, CancellationToken.None);
        var body = Assert.Single(sent);
        Assert.False(body.ContainsKey("max_tokens") || body.ContainsKey("max_completion_tokens"));
        Assert.Equal("none", body["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(AgentAction.All.Count, body["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task DeletingStillTakesAYes()
    {
        app.Answer = (_, _) => Task.FromResult(AgentAnswer.Declined);
        Calls(("delete_meetings", new { ids = new[] { A } }));
        Says("没有删除");
        await chat.Send("删掉周会", Nothing, CancellationToken.None);
        Assert.NotNull(app.Store.Get(A));
        Assert.Equal("会议助手", Assert.Single(app.Asked).Agent);
        Assert.False(stepped[^1].Done);
        Assert.Empty(checks);
        Assert.Contains("declined", Content(Messages(sent[1])[3]));
    }

    /// What the windows changed a moment ago is what the assistant reads.
    [Fact]
    public async Task ReadsUnsavedChanges()
    {
        app.Store.Flush();
        app.Store.Mutate(A, s => s.Notes = new MeetingNotes { Summary = "刚改的纪要" });
        Calls(("read_notes", new { id = A }));
        Says("好");
        await chat.Send("纪要说什么", Nothing, CancellationToken.None);
        Assert.Contains("刚改的纪要", Content(Messages(sent[1])[3]));
    }

    [Fact]
    public async Task BadCallsAreExplainedToTheModel()
    {
        Reply(new JsonObject
        {
            ["role"] = "assistant", ["content"] = "",
            ["tool_calls"] = new JsonArray(
                new JsonObject { ["function"] = new JsonObject { ["name"] = "list_groups", ["arguments"] = "{oops" } },
                new JsonObject { ["function"] = new JsonObject { ["name"] = "fly", ["arguments"] = new JsonObject() } }),
        });
        Says("抱歉");
        Assert.Equal("抱歉", await chat.Send("x", Nothing, CancellationToken.None));
        var m = Messages(sent[1]);
        Assert.Contains("JSON", Content(m[3]));
        Assert.Contains("unknown tool", Content(m[4]));
        // Ids the service left out are made up, and match.
        Assert.Equal(m[2]!["tool_calls"]![1]!["id"]!.GetValue<string>(), m[4]!["tool_call_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task StoppingKeepsTheConversationUsable()
    {
        using var stop = new CancellationTokenSource();
        app.Answer = async (_, ct) =>
        {
            stop.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return AgentAnswer.Allowed;
        };
        Calls(("delete_meetings", new { ids = new[] { A } }), ("rename_meeting", new { id = A, title = "x" }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat.Send("删掉", Nothing, stop.Token));
        Assert.Equal("周会", app.Store.Get(A)!.Title);
        Says("好");
        await chat.Send("算了", Nothing, CancellationToken.None);
        // Both calls have their answer, or the service would refuse the conversation.
        Assert.Equal(["system", "user", "assistant", "tool", "tool", "user"], Messages(sent[^1]).Select(Role));
    }

    [Fact]
    public async Task AFailedMessageIsNotSaidTwice()
    {
        replies.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
        var e = await Assert.ThrowsAsync<AiException>(() => chat.Send("你好", Nothing, CancellationToken.None));
        Assert.Equal(400, e.StatusCode);
        Says("好");
        await chat.Send("你好", Nothing, CancellationToken.None);
        Assert.Equal(["system", "user"], Messages(sent[^1]).Select(Role));
    }

    [Fact]
    public async Task StopsAModelThatNeverFinishes()
    {
        for (var i = 0; i < AgentChat.MaxRounds; i++) Calls(("list_groups", new { }));
        Assert.Null(await chat.Send("x", Nothing, CancellationToken.None));
        Assert.Empty(replies);
    }

    /// A long meeting on a local model: the transcript comes in parts, and the conversation stays within what fits.
    [Fact]
    public async Task StaysWithinTheModelsContext()
    {
        var budget = ProviderPreset.Find("ollama").AgentChars;
        app.Add("20261205-100000-long", "长会", null, Enumerable.Range(0, 1000).Select(i => $"第{i}句" + new string('话', 40)).ToArray());
        for (var i = 0; i < 4; i++) Calls(("read_transcript", new { id = "20261205", offset = i * 100 }));
        Says("读完了");
        await chat.Send("总结", Nothing, CancellationToken.None);
        Assert.Contains("offset", Content(Messages(sent[1])[3]));
        foreach (var body in sent)
            Assert.True(Messages(body).Skip(1).Sum(m => Content(m).Length) <= budget);
        Assert.Contains("第300句", Content(Messages(sent[^1])[^1]));
        Assert.Contains("left out", Content(Messages(sent[^1])[3]));
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private sealed class Keys : IKeyStore
    {
        public string? Read(string providerId) => null;
        public bool Save(string providerId, string key) => true;
        public void Remove(string providerId) { }
    }
}
