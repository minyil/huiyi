using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;

namespace HuiYi.Tests;

public sealed class MinutesExportTests
{
    private static Session Meeting() => new()
    {
        Id = "m", Title = "和平港里長會議", Renamed = true,
        StartedAt = new DateTime(2026, 12, 18, 15, 19, 0, DateTimeKind.Local).ToUniversalTime(),
        EndedAt = new DateTime(2026, 12, 18, 17, 5, 0, DateTimeKind.Local).ToUniversalTime(),
        UserNotes = "自己写的",
        Lines =
        [
            new() { Id = "a", T = 0, Src = "设备检测由发言人负责", SrcLang = "zh", Voice = 1, Speaker = "them" },
            new() { Id = "b", T = 60, Src = "会議の国際化", SrcLang = "ja", Voice = 2, Speaker = "them" },
            // A voice is numbered from its second line on.
            new() { Id = "c", T = 120, Src = "会議を続けます", SrcLang = "ja", Voice = 2, Speaker = "them" },
        ],
        VoiceNames = new() { ["1"] = "范学" },
        Notes = new MeetingNotes
        {
            Final = true, Summary = "發言人1說明里長的設備需求。",
            Topics = [new() { Start = 1140, Title = "設備檢測", Summary = "說明現況", Points = ["量測馬達", "PLC 告警"],
                Fishbone = new() { Question = "為何延誤", Branches = [new() { Label = "人力", Detail = "不足" }] } }],
            Sections =
            [
                new() { Key = "conclusions", Title = "决策与结论", Style = "check", Items = [new() { Text = "先做評估" }, new() { Text = "研擬 KPI", Owner = "港方" }] },
                new() { Key = "todos", Title = "待办事项", Style = "todo", Items = [new() { Text = "提供案例 A|B", Owner = "台訊", Done = true }, new() { Text = "評估" }] },
            ],
        },
    };

    [Fact]
    public void MarkdownReadsAsTraditionalMinutes()
    {
        var md = TranscriptExport.Markdown(Meeting(), traditional: true, group: "港務").ReplaceLineEndings("\n");
        Assert.Equal("""
            # 和平港里長會議

            | 會議名稱 | 和平港里長會議 |
            |---|---|
            | **會議時間** | 2026年12月18日（週五）15:19 – 17:05（106 分鐘） |
            | **分組** | 港務 |
            | **發言人** | 范学、發言人 2 |
            | **記錄狀態** | 定稿 |

            ## 一、會議摘要

            范学說明里長的設備需求。

            ## 二、討論事項

            ### （一）設備檢測（15:38）

            說明現況

            - 量測馬達
            - PLC 告警
            - 原因分析：為何延誤
              - 人力：不足

            ## 三、決策與結論

            1. 先做評估
            2. 研擬 KPI（港方）

            ## 四、待辦事項

            | 項次 | 事項 | 負責人 | 期限 | 狀態 |
            |---|---|---|---|---|
            | 1 | 提供案例 A\|B | 台訊 | — | 已完成 |
            | 2 | 評估 | — | — | 未完成 |

            ## 我的筆記

            自己写的

            ## 逐字稿

            **15:19 范学** 設備檢測由發言人負責  

            **15:20 發言人 2** 会議の国際化  

            **15:21 發言人 2** 会議を続けます  

            """.ReplaceLineEndings("\n") + "\n", md);
    }

    [Fact]
    public void WordCarriesTheSameMinutesInTraditional()
    {
        using var stream = new MemoryStream(WordExport.Create(Meeting(), traditional: true, group: "港務"));
        using var document = WordprocessingDocument.Open(stream, false);
        var errors = new OpenXmlValidator().Validate(document).ToList();
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(e => e.Description)));
        var text = document.MainDocumentPart!.Document!.Body!.InnerText;
        foreach (var expected in new[] { "會議名稱", "一、會議摘要", "二、討論事項", "（一）設備檢測（15:38）", "三、決策與結論", "1. 先做評估", "四、待辦事項", "已完成", "逐字稿", "会議の国際化" })
            Assert.Contains(expected, text);
        foreach (var simplified in new[] { "议", "办", "状", "发言" }) Assert.DoesNotContain(simplified, text);
    }

    [Fact]
    public void SimplifiedStaysSimplified()
    {
        var md = TranscriptExport.Markdown(Meeting());
        Assert.Contains("## 一、会议摘要", md);
        Assert.Contains("设备检测由发言人负责", md);
    }
}
