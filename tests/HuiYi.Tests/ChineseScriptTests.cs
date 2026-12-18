using HuiYi;
using HuiYi.Audio;
using HuiYi.Speech;
using Xunit;

namespace HuiYi.Tests;

public sealed class ChineseScriptTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "huiyi-script-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    [Theory]
    [InlineData("头发发现以后", "頭髮發現以後")]
    [InlineData("皇后在公里外的水泥厂里面", "皇后在公里外的水泥廠裡面")]
    [InlineData("干部把干燥机弄干了", "幹部把乾燥機弄乾了")]
    [InlineData("台湾的平台", "台灣的平台")]
    [InlineData("范经理说范围和规范", "范經理說範圍和規範")]
    [InlineData("下午三点钟开会，五分钟", "下午三點鐘開會，五分鐘")]
    // The words stay as said: never 裝置, 檔案, 程式.
    [InlineData("设备维护的文件和程序", "設備維護的文件和程序")]
    [InlineData("SAP 系统 API v2, ok?", "SAP 系統 API v2, ok?")]
    [InlineData("", "")]
    public void WritesTraditionalCharactersAndKeepsTheWords(string heard, string written)
    {
        Assert.Equal(written, ChineseScript.ToTraditional(heard));
        Assert.Equal(written, ChineseScript.ToTraditional(written));
    }

    [Fact]
    public void GlossaryTermsStayAsTheUserSpelledThem()
    {
        var (text, fixes) = ChineseScript.ToTraditional("请于总监发现问题", [new LineFix { From = "鱼总监", To = "于总监" }]);
        Assert.Equal("請于总监發現問題", text);
        Assert.Equal("魚總監", fixes![0].From);
        Assert.Equal("于总监", fixes[0].To);
    }

    [Fact]
    public void FollowsTheInterfaceUntilChosen()
    {
        var s = new AppSettings();
        Assert.Equal(Localization.L.Language == "zh-TW", s.TraditionalTranscriptOn);
        s.TraditionalTranscript = true;
        Assert.True(s.TraditionalTranscriptOn);
        s.TraditionalTranscript = false;
        Assert.False(s.TraditionalTranscriptOn);
    }

    [Fact]
    public void ConvertsARecordedMeetingButNotItsJapanese()
    {
        var s = new Session
        {
            Title = "设备会议",
            Lines =
            [
                new() { Id = "a", Src = "设备维护", SrcLang = "zh-CN" },
                new() { Id = "b", Src = "会議の発表", SrcLang = "ja", Dst = "会议发表", DstLang = "zh-CN" },
                new() { Id = "c", Src = "已經是繁體", SrcLang = "zh-CN" },
            ],
            Cleaned = new CleanTranscript { Paragraphs = [new() { Lines = ["a"], Text = "设备维护。" }, new() { Lines = ["b"], Text = "会議の発表。" }] },
        };
        Assert.Equal(2, ChineseScript.ToTraditional(s));
        Assert.Equal("設備會議", s.Title);
        Assert.Equal("設備維護", s.Lines[0].Src);
        Assert.Equal("会議の発表", s.Lines[1].Src);
        Assert.Equal("會議發表", s.Lines[1].Dst);
        Assert.Equal(["設備維護。", "会議の発表。"], s.Cleaned.Paragraphs.Select(p => p.Text));
        Assert.Equal(0, ChineseScript.ToTraditional(s));
    }

    [Theory]
    [InlineData(true, "zh-CN", "設備维护", "設備維護")]
    [InlineData(false, "zh-CN", "设备维护", "设备维护")]
    [InlineData(true, "ja", "会議", "会議")]
    public void AMeetingsLinesComeOutInTheChosenScript(bool on, string lang, string heard, string written)
    {
        var (ctrl, store) = Meeting(on);
        ctrl.Start(new Silent());
        Final(ctrl, heard, lang);
        Assert.Equal(written, store.Get(ctrl.SessionId!)!.Lines.Single().Src);
        ctrl.Stop();
    }

    [Fact]
    public async Task TheBackgroundRefinementReplacesATraditionalLine()
    {
        var (ctrl, store) = Meeting(true);
        ctrl.RefineLine = (_, _, _) => Task.FromResult<Recognized?>(new Recognized("设备维护计划。", "zh-CN"));
        ctrl.Start(new Silent());
        Final(ctrl, "设备危护计划。", "zh-CN");
        var id = ctrl.SessionId!;
        for (var i = 0; i < 100 && store.Get(id)!.Lines[0].Src != "設備維護計劃。"; i++) await Task.Delay(20);
        Assert.Equal("設備維護計劃。", store.Get(id)!.Lines.Single().Src);
        ctrl.Stop();
    }

    [Fact]
    public void SpeakerCuesMatchEitherScript() =>
        Assert.True(SpeakerNameGuess.MatchesKeyword("下面有請陳經理", SpeakerNameGuess.DefaultKeywords));

    private (MeetingController, SessionStore) Meeting(bool traditional)
    {
        var store = new SessionStore(dir);
        var settings = new AppSettings
        {
            TraditionalTranscript = traditional, RefineWithRemoteAsr = true, SpeakerVoices = false, RedoSpeakers = false,
            KeepAudio = false, LiveNotes = false,
        };
        var ai = new AiClient { Settings = () => settings };
        var listen = new ListenEngine(null!, new ModelStore(dir));
        return (new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), listen, () => ["zh-TW"]), store);
    }

    private static void Final(MeetingController ctrl, string text, string lang)
    {
        var samples = new float[8000];
        samples[0] = 0.2f;
        typeof(MeetingController).GetMethod("OnFinal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(ctrl, [new HeardSegment(text, lang, 1.0, 2.5, false, samples)]);
    }

    private sealed class Silent : IAudioSource
    {
        public event Action<float[]>? Samples { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
