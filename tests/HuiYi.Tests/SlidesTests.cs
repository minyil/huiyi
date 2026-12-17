using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using HuiYi.Localization;
using Drawing = DocumentFormat.OpenXml.Drawing;
using Pres = DocumentFormat.OpenXml.Presentation;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class SlidesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-slides-" + Guid.NewGuid().ToString("N"));
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly string originalLang = L.Language;

    public SlidesTests()
    {
        Directory.CreateDirectory(root);
        L.SetLanguage("zh-CN");
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        L.SetLanguage(originalLang);
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    private static Session Meeting() => new()
    {
        Id = "20261212-140000", Title = "支付项目周会", Renamed = true,
        StartedAt = new DateTime(2026, 12, 12, 6, 0, 0, DateTimeKind.Utc), EndedAt = new DateTime(2026, 12, 12, 6, 30, 0, DateTimeKind.Utc),
        VoiceNames = new() { ["3"] = "王敏" },
        Lines =
        [
            new() { Id = "a", T = 5, Src = "我们先看上线时间。", Voice = 3 },
            new() { Id = "b", T = 300, Src = "灰度放在下周三，预算控制在二十万以内。", Voice = 3, Starred = true },
            new() { Id = "c", T = 1200, Src = "测试由我来负责，周五前给结论。", Speaker = "me" },
        ],
        Notes = new MeetingNotes
        {
            Title = "支付项目周会", Summary = "确认了灰度时间与测试分工。",
            Topics = [new() { Start = 5, Title = "上线安排", Summary = "灰度下周三", Points = ["灰度放在下周三"], PointTimes = [300] }],
            Sections =
            [
                new() { Key = "conclusions", Title = "结论", Style = "dot", Items = [new() { Text = "下周三灰度" }] },
                new() { Key = "todos", Title = "待办", Style = "todo", Items = [new() { Text = "完成回归测试", Owner = "你", Due = "12月18日（周五）", T = 1200 }] },
            ],
        },
        Snapshots = [new() { Id = "s1", T = 310, FileName = "s1.png", Caption = "灰度计划表" }],
    };

    [Fact]
    public void PromptCarriesNotesTodosTranscriptScreenshotsAndStyle()
    {
        var prompt = SlidesPrompt.Build(Meeting(), SlidesStyle.Review, "Simplified Chinese");
        Assert.Contains("确认了灰度时间与测试分工。", prompt);
        Assert.Contains("完成回归测试 (owner: 你, due: 12月18日（周五）", prompt);
        Assert.Contains("[05:00 王敏] ★ 灰度放在下周三", prompt);
        Assert.Contains("s1.png [05:10] 灰度计划表", prompt);
        Assert.Contains("\"kind\": \"todo\"", prompt);
        Assert.Contains("Write the title, subtitle, every slide title, bullet and note in Simplified Chinese", prompt);
        Assert.Contains("meeting review", prompt);
        var external = SlidesPrompt.Build(Meeting(), SlidesStyle.External, "English");
        Assert.Contains("Leave out people's names", external);
        Assert.Contains("never a person's name", external);
        Assert.Contains("decision brief", SlidesPrompt.Build(Meeting(), SlidesStyle.Decision, "English"));
        Assert.Contains("always null", SlidesPrompt.Build(new Session { Title = "x", Lines = [new() { Src = "hi" }] }, SlidesStyle.Review, "English"));
    }

    [Fact]
    public void LongTranscriptsAreSampledWithStarredLinesKept()
    {
        var s = Meeting();
        s.Lines = Enumerable.Range(0, 4000).Select(i => new TranscriptLine { Id = "l" + i, T = i, Src = "一句比较长的普通发言内容，用来把逐字稿撑大。" + i }).ToList();
        s.Lines[3333].Starred = true;
        s.Lines[3333].Src = "重点：这句被标星";
        var prompt = SlidesPrompt.Build(s, SlidesStyle.Review, "Simplified Chinese");
        Assert.Contains("重点：这句被标星", prompt);
        Assert.Contains("a sample of the lines", prompt);
        Assert.True(prompt.Length < SlidesPrompt.MaxTranscriptChars + 8000);
    }

    [Fact]
    public void ParseMendsJsonAndClampsEverything()
    {
        var slides = string.Join(",", Enumerable.Range(1, 15).Select(i =>
            $$"""{"title": "第{{i}}页", "bullets": ["- 要点A", "要点B", "要点C", "要点D", "要点E", "要点F"], "notes": "讲稿{{i}}", "times": ["05:00", 99999, "x"], "image": "{{(i == 2 ? "s1.png" : i == 3 ? "../secret.png" : "")}}", "kind": "content"}"""));
        var raw = "好的：\n{\"title\": \"《周会回顾》\", \"subtitle\": \"上线与分工\", \"slides\": [" + slides
            + ", {\"title\": \"待办\", \"bullets\": [\"完成回归测试 — 你 · 12月18日\"], \"kind\": \"todo\"}," // trailing comma: mended
            + "]}";
        var o = SlidesPrompt.Parse(raw, Meeting())!;
        Assert.NotNull(o);
        Assert.Equal("周会回顾", o.Title);
        Assert.Equal(SlidesPrompt.MaxSlides, o.Slides.Count);
        Assert.True(o.Slides[^1].Todo);
        Assert.Equal("待办", o.Slides[^1].Title);
        Assert.All(o.Slides, s => Assert.InRange(s.Bullets.Count, 1, SlidesPrompt.MaxBullets));
        Assert.Equal("要点A", o.Slides[0].Bullets[0]);
        Assert.Equal([300.0], o.Slides[0].Times);
        Assert.Equal("s1.png", o.Slides[1].Image);
        Assert.Null(o.Slides[2].Image);
        Assert.Null(o.Slides[0].Image);
    }

    [Fact]
    public void ParseClipsLongTextAndAddsTheTodoSlideFromNotes()
    {
        var longBullet = new string('长', 200);
        var raw = $$"""{"title": "", "slides": [{"title": "背景", "bullets": ["{{longBullet}}"], "notes": "n", "image": "s1.png"}, {"title": "再用一次", "bullets": ["x"], "image": "S1.PNG"}, {"bullets": []}]}""";
        var o = SlidesPrompt.Parse(raw, Meeting())!;
        Assert.Equal("支付项目周会", o.Title);
        Assert.Equal(SlidesPrompt.MaxBulletChars, o.Slides[0].Bullets[0].Length);
        Assert.EndsWith("…", o.Slides[0].Bullets[0]);
        Assert.Equal("s1.png", o.Slides[0].Image);
        Assert.Null(o.Slides[1].Image); // each screenshot once
        Assert.Equal(3, o.Slides.Count);
        Assert.True(o.Slides[^1].Todo);
        Assert.Equal("完成回归测试 — 你 · 12月18日（周五）", o.Slides[^1].Bullets.Single());
        Assert.Null(SlidesPrompt.Parse("no json here", Meeting()));
        Assert.Null(SlidesPrompt.Parse("{\"slides\": []}", Meeting()));
    }

    [Theory]
    [InlineData("review")]
    [InlineData("decision")]
    [InlineData("external")]
    public void StyleKeysRoundTrip(string key) => Assert.Equal(key, SlidesPrompt.StyleKey(SlidesPrompt.ParseStyle(key)!.Value));

    [Fact]
    public void WriteMakesAValidDeckWithTitlesBulletsNotesAndAPicture()
    {
        var image = Path.Combine(root, "shot.png");
        File.WriteAllBytes(image, Png(64, 32));
        var outline = new SlidesOutline
        {
            Title = "周会回顾 <&>", Subtitle = "上线与分工",
            Slides =
            [
                new() { Title = "上线安排", Bullets = ["灰度下周三", "预算二十万"], Notes = "先讲时间。", Times = [300], Image = "shot.png" },
                new() { Title = "Risks", Bullets = ["Bad \u0001 char"], Notes = "" },
                new() { Title = "待办", Bullets = ["完成回归测试 — 你 · 12月18日"], Todo = true },
            ],
        };
        var path = Path.Combine(root, "deck.pptx");
        var theme = SlidesTheme.For("Traditional Chinese") with { Footer = "支付项目周会", Date = new DateTime(2026, 12, 12, 14, 0, 0) };
        SlidesExport.Write(outline, path, theme, name => name == "shot.png" ? image : null);

        using var doc = PresentationDocument.Open(path, false);
        var errors = new OpenXmlValidator().Validate(doc).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors.Select(e => e.Description + " " + e.Part?.Uri + " " + e.Path?.XPath)));
        var pres = doc.PresentationPart!;
        var ids = pres.Presentation!.SlideIdList!.Elements<Pres.SlideId>().ToList();
        Assert.Equal(4, ids.Count);
        var slides = ids.Select(id => (SlidePart)pres.GetPartById(id.RelationshipId!)).ToList();
        string TitleOf(SlidePart s) => s.Slide!.Descendants<Pres.Shape>()
            .First(x => x.NonVisualShapeProperties!.ApplicationNonVisualDrawingProperties!.PlaceholderShape?.Type?.Value is { } t
                && (t == Pres.PlaceholderValues.Title || t == Pres.PlaceholderValues.CenteredTitle)).InnerText;
        Assert.Equal("周会回顾 <&>", TitleOf(slides[0]));
        Assert.Equal("上线安排", TitleOf(slides[1]));
        Assert.Contains("灰度下周三", slides[1].Slide!.InnerText);
        Assert.Contains("Bad  char", slides[2].Slide!.InnerText);
        Assert.Equal("待办", TitleOf(slides[3]));
        Assert.Single(slides[1].ImageParts);
        Assert.Single(slides[1].Slide!.Descendants<Pres.Picture>());
        Assert.Empty(slides[2].ImageParts);
        var notes = slides[1].NotesSlidePart!.NotesSlide!.InnerText;
        Assert.Contains("先讲时间。", notes);
        Assert.Contains("14:05", notes);
        Assert.Contains("Microsoft JhengHei", slides[1].Slide!.Descendants<Drawing.EastAsianFont>().First().Typeface!.Value);
        Assert.Equal("F5F6FA", pres.SlideMasterParts.Single().SlideMaster!.CommonSlideData!.Background!.Descendants<Drawing.RgbColorModelHex>().First().Val!.Value);
        Assert.Equal(12192000, pres.Presentation.SlideSize!.Cx!.Value);
    }

    [Fact]
    public void JpegSizeIsReadAndOtherFilesAreSkipped()
    {
        var jpeg = Path.Combine(root, "a.jpg");
        // SOI, APP0 (length 4), SOF0 with height 0x0100 and width 0x0200.
        File.WriteAllBytes(jpeg, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x01, 0x00, 0x02, 0x00, 0x03, 0, 0, 0, 0]);
        var info = SlidesExport.ImageInfo(jpeg)!.Value;
        Assert.Equal((512L, 256L), (info.Width, info.Height));
        var text = Path.Combine(root, "a.txt");
        File.WriteAllText(text, "not an image");
        Assert.Null(SlidesExport.ImageInfo(text));
    }

    [Fact]
    public async Task EngineAsksOnceWithoutMaxTokensAndExportsTheMeetingsScreenshot()
    {
        var keys = new MemoryKeys();
        AIKey.Backend = keys;
        var store = new SessionStore(Path.Combine(root, "store"));
        var id = store.Begin().Id;
        var meeting = Meeting();
        store.Mutate(id, s =>
        {
            s.Lines.AddRange(meeting.Lines);
            s.Notes = meeting.Notes;
        });
        store.End();
        var snap = store.AddSnapshot(id, 310, Png(40, 30), ".png", "灰度计划表")!;

        var provider = ProviderPreset.Find("deepseek").Create();
        AIKey.Save(provider.Id, "sk-test");
        var bodies = new List<JsonObject>();
        var reply = $$"""{"title": "周会回顾", "subtitle": "s", "slides": [{"title": "上线", "bullets": ["灰度下周三"], "notes": "n", "times": ["05:00"], "image": "{{snap.FileName}}"}, {"title": "待办", "bullets": ["测试"], "kind": "todo"}]}""";
        using var http = AiClient.CreateDefaultHttpClient(new StubHandler(req =>
        {
            bodies.Add(JsonNode.Parse(req.Content!.ReadAsStream())!.AsObject());
            var content = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = reply }, ["finish_reason"] = "stop" }) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json") };
        }));
        var ai = new AiClient(http) { Provider = () => provider };
        var engine = new SlidesEngine(store);
        var outline = await engine.GenerateOutlineAsync(ai, id, SlidesStyle.Decision, "Simplified Chinese");
        var body = Assert.Single(bodies);
        Assert.False(body.ContainsKey("max_tokens"));
        Assert.False(body.ContainsKey("max_completion_tokens"));
        Assert.Equal("json_object", body["response_format"]!["type"]!.GetValue<string>());
        Assert.Contains("decision brief", body["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Equal(snap.FileName, outline.Slides[0].Image);

        var path = Path.Combine(root, "out.pptx");
        engine.Export(id, outline, path, "Simplified Chinese");
        using var doc = PresentationDocument.Open(path, false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        Assert.Equal(3, doc.PresentationPart!.SlideParts.Count());
        Assert.Single(doc.PresentationPart.SlideParts.SelectMany(s => s.ImageParts));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        Assert.EndsWith(" 周会回顾.pptx", SlidesEngine.FileName(new Session { Title = "周会回顾", Renamed = true, StartedAt = DateTime.UtcNow }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.GenerateOutlineAsync(ai, "missing", SlidesStyle.Review, "English"));
    }

    /// A tiny valid PNG of the given size (one grey pixel row repeated; content does not matter to the deck).
    private static byte[] Png(int w, int h)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var t = Encoding.ASCII.GetBytes(type);
            var len = BitConverter.GetBytes(data.Length); Array.Reverse(len);
            var crc = BitConverter.GetBytes(Crc(t.Concat(data).ToArray())); Array.Reverse(crc);
            return [.. len, .. t, .. data, .. crc];
        }
        static uint Crc(byte[] bytes)
        {
            var c = 0xFFFFFFFFu;
            foreach (var b in bytes)
            {
                c ^= b;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            return c ^ 0xFFFFFFFFu;
        }
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = 0; // 8-bit greyscale
        var raw = new MemoryStream();
        for (var y = 0; y < h; y++) { raw.WriteByte(0); raw.Write(Enumerable.Repeat((byte)0x99, w).ToArray()); }
        var zipped = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(zipped, System.IO.Compression.CompressionLevel.Fastest, true)) raw.WriteTo(z);
        return [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", ihdr), .. Chunk("IDAT", zipped.ToArray()), .. Chunk("IEND", [])];
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class MemoryKeys : IKeyStore
    {
        private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
