using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class AiRolesTests : IDisposable
{
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly MemoryKeys keys = new();

    public AiRolesTests() => AIKey.Backend = keys;

    public void Dispose() => AIKey.Backend = originalBackend;

    private static AiProvider Service(string id, string preset, string url, string model) =>
        new() { Id = id, Preset = preset, Name = id, BaseUrl = url, Model = model };

    [Fact]
    public void RoleWithoutChoiceUsesTheServiceInUseAndHasNoBackup()
    {
        var a = Service("a", "custom", "https://a.example/v1", "m1");
        var settings = new AppSettings { Providers = [a], ActiveProviderId = "a" };

        foreach (var role in AiRoles.All)
        {
            Assert.Same(a, settings.RoleProvider(role));
            Assert.Null(settings.RoleProvider(role, fallback: true));
        }
    }

    [Fact]
    public void RoleCanAskAnotherModelOfAServiceKeepingItsKey()
    {
        var a = Service("a", "piproxy", "http://host:9876/v1", "openai-codex/gpt-6-luna");
        var b = Service("b", "ollama", "http://host:11434/v1", "gemma4:12b-it-qat");
        var settings = new AppSettings { Providers = [a, b], ActiveProviderId = "b" };
        settings.AiRoles[AiRoles.Key(AiRole.Coach)] = new AiRoleChoice
        {
            ProviderId = "a", Model = "github-copilot/claude-haiku-5.5", FallbackProviderId = "a",
        };

        var coach = settings.RoleProvider(AiRole.Coach)!;
        Assert.Equal("a", coach.Id);
        Assert.Equal("github-copilot/claude-haiku-5.5", coach.Model);
        Assert.Equal("http://host:9876/v1", coach.BaseUrl);
        // The backup is the same service with its own model: a different model, so it counts.
        Assert.Equal("openai-codex/gpt-6-luna", settings.RoleProvider(AiRole.Coach, true)!.Model);
        Assert.Same(b, settings.RoleProvider(AiRole.LiveNotes));
    }

    [Fact]
    public void BackupIdenticalToTheMainServiceIsIgnored()
    {
        var a = Service("a", "custom", "https://a.example/v1", "m1");
        var settings = new AppSettings { Providers = [a], ActiveProviderId = "a" };
        settings.AiRoles[AiRoles.Key(AiRole.Final)] = new AiRoleChoice { FallbackProviderId = "a" };

        Assert.Null(settings.RoleProvider(AiRole.Final, fallback: true));
    }

    [Fact]
    public void PruneForgetsDeletedServices()
    {
        var a = Service("a", "custom", "https://a.example/v1", "m1");
        var settings = new AppSettings { Providers = [a], ActiveProviderId = "a" };
        settings.AiRoles["coach"] = new AiRoleChoice { ProviderId = "gone", Model = "x" };
        settings.AiRoles["final"] = new AiRoleChoice { ProviderId = "a", FallbackProviderId = "gone" };

        Assert.True(AiRoles.Prune(settings));

        Assert.False(settings.AiRoles.ContainsKey("coach"));
        Assert.Equal("a", settings.AiRoles["final"].ProviderId);
        Assert.Null(settings.AiRoles["final"].FallbackProviderId);
        Assert.False(AiRoles.Prune(settings));
    }

    [Fact]
    public void RolesSurviveASettingsRoundTrip()
    {
        var settings = new AppSettings();
        settings.AiRoles["coach"] = new AiRoleChoice { ProviderId = "a", Model = "m2" };
        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.Equal("m2", back.AiRoles["coach"].Model);
    }

    [Fact]
    public async Task PiProxyRequestsLeaveTemperatureOutAndNeverSendMaxTokens()
    {
        var bodies = new List<JsonObject>();
        using var http = AiClient.CreateDefaultHttpClient(new Stub(req => Reply(bodies, req, "ok")));
        var p = Service("pi", "piproxy", "http://host:9876", "openai-codex/gpt-6-luna");
        AIKey.Save(p.Id, "pi-key-123456");
        var ai = new AiClient(http) { Provider = () => p };

        Assert.Equal("ok", await ai.Chat("content", "instruction", AiClient.Priority.Notes));

        var body = Assert.Single(bodies);
        Assert.False(body.ContainsKey("temperature"));
        Assert.False(body.ContainsKey("max_tokens"));
        Assert.False(body.ContainsKey("max_completion_tokens"));
        Assert.Equal("openai-codex/gpt-6-luna", (string?)body["model"]);
    }

    [Fact]
    public async Task OllamaRequestsTurnThinkingOff()
    {
        var bodies = new List<JsonObject>();
        using var http = AiClient.CreateDefaultHttpClient(new Stub(req => Reply(bodies, req, "ok")));
        var p = Service("ol", "ollama", "http://host:11434", "gemma4:12b-it-qat");
        var ai = new AiClient(http) { Provider = () => p };

        await ai.Chat("content", "instruction", AiClient.Priority.Notes);

        var body = Assert.Single(bodies);
        Assert.Equal("none", (string?)body["reasoning_effort"]);
        Assert.NotNull(body["temperature"]);
    }

    [Fact]
    public async Task ChatFallsBackToTheRoleBackupWhenTheMainServiceFails()
    {
        var hosts = new List<string>();
        using var http = AiClient.CreateDefaultHttpClient(new Stub(req =>
        {
            hosts.Add(req.RequestUri!.Host);
            return req.RequestUri.Host == "home.example"
                ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{}") }
                : Json("""{"choices":[{"message":{"content":"from backup"},"finish_reason":"stop"}]}""");
        }));
        var main = Service("main", "custom", "https://home.example/v1", "m");
        var backup = Service("backup", "custom", "https://cloud.example/v1", "m");
        AIKey.Save(main.Id, "k-main-123456");
        AIKey.Save(backup.Id, "k-backup-123456");
        var settings = new AppSettings { Providers = [main, backup], ActiveProviderId = "main" };
        settings.AiRoles["final"] = new AiRoleChoice { FallbackProviderId = "backup" };
        var root = new AiClient(http) { Provider = settings.ActiveProvider };
        var final = root.CreateSibling(() => settings.RoleProvider(AiRole.Final));
        final.Fallback = root.CreateSibling(() => settings.RoleProvider(AiRole.Final, true));

        Assert.Equal("from backup", await final.Chat("c", "i", AiClient.Priority.Translate));
        Assert.Equal(["home.example", "cloud.example"], hosts);
    }

    [Fact]
    public async Task WithoutABackupTheFailureStillSurfaces()
    {
        using var http = AiClient.CreateDefaultHttpClient(new Stub(_ =>
            new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{}") }));
        var main = Service("main", "custom", "https://home.example/v1", "m");
        AIKey.Save(main.Id, "k-main-123456");
        var ai = new AiClient(http) { Provider = () => main };

        await Assert.ThrowsAsync<AiException>(() => ai.Chat("c", "i", AiClient.Priority.Translate));
    }

    private static HttpResponseMessage Reply(List<JsonObject> bodies, HttpRequestMessage req, string text)
    {
        bodies.Add(JsonNode.Parse(req.Content!.ReadAsStringAsync().Result)!.AsObject());
        return Json($$"""{"choices":[{"message":{"content":"{{text}}"},"finish_reason":"stop"}]}""");
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class MemoryKeys : IKeyStore
    {
        private readonly Dictionary<string, string> keys = [];
        public string? Read(string providerId) => keys.GetValueOrDefault(providerId);
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
