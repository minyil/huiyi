using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using HuiYi.Localization;

namespace HuiYi;

public static class WordExport
{
    public static byte[] Create(Session session, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name,
        bool traditional = false, string? group = null)
    {
        var mode = SpeakerLabels.DisplayModeOf(session, defaultDisplay);
        var names = SpeakerLabels.Names(session);
        var script = new MeetingScript(session, names, traditional);
        // The document's own words follow the interface language, and in Chinese the transcript's script.
        var chinese = L.Language.StartsWith("zh", StringComparison.Ordinal);
        string Label(string text) => chinese && traditional ? script.Label(text) : L.T(text);
        string Numbered(int n) => chinese && traditional ? script.Label($"发言人 {n}") : L.F("发言人 {0}", n);
        var font = traditional || L.Language == "zh-TW" ? "Microsoft JhengHei" : "Microsoft YaHei";
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            var body = new Body();
            main.Document = new Document(body);
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                new Style(new StyleName { Val = "Normal" },
                    new StyleParagraphProperties(new SpacingBetweenLines { After = "120", Line = "288", LineRule = LineSpacingRuleValues.Auto }),
                    new StyleRunProperties(new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = font }, new FontSize { Val = "22" }))
                { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true },
                HeadingStyle("Title", "32", null), HeadingStyle("Heading1", "28", 0), HeadingStyle("Heading2", "24", 1));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = new Numbering(
                new AbstractNum(new Level(new StartNumberingValue { Val = 1 },
                    new NumberingFormat { Val = NumberFormatValues.Bullet }, new LevelText { Val = "•" },
                    new ParagraphProperties(new Indentation { Left = "360", Hanging = "240" })) { LevelIndex = 0 }) { AbstractNumberId = 1 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 });

            body.Append(Paragraph(script.Text(session.DisplayTitle), "Title"));
            var start = session.StartedAt.ToLocalTime();
            string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
            var notes = session.Notes is { IsEmpty: false } written ? SpeakerLabels.FormatNotes(written, names, mode, Numbered) : null;
            var speakers = MeetingMinutes.Speakers(session, names, mode, Numbered, Label("我")).Select(script.Text).ToList();
            foreach (var block in MeetingMinutes.Build(session, notes, speakers, group, script, Label, chinese))
                body.Append(Render(block));
            body.Append(Paragraph(Label("逐字稿"), "Heading1"));
            var numbers = SpeakerLabels.Numbers(session);
            foreach (var line in session.Lines)
            {
                var who = script.Text(SpeakerLabels.Who(line, numbers, names, mode, Numbered, Label("我"), Label("发言人")));
                var paragraph = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Normal" }),
                    new Run(new RunProperties(new Bold()), Text($"{At(line.T)} {who}  ")),
                    TextRun(script.Source(line)));
                if (!string.IsNullOrEmpty(line.Dst)) paragraph.ParagraphProperties!.Append(new KeepNext());
                body.Append(paragraph);
                if (!string.IsNullOrEmpty(line.Dst)) body.Append(Paragraph(script.Translation(line)!));
            }
            body.Append(new SectionProperties(new PageSize { Width = 11906, Height = 16838 },
                new PageMargin { Top = 1134, Right = 1134, Bottom = 1134, Left = 1134, Header = 567, Footer = 567, Gutter = 0 }));
        }
        return stream.ToArray();
    }

    private static Style HeadingStyle(string id, string size, int? level)
    {
        var properties = new StyleParagraphProperties(new KeepNext(), new SpacingBetweenLines { Before = "240", After = "120" });
        if (level is { } value) properties.Append(new OutlineLevel { Val = value });
        return new Style(new StyleName { Val = id }, new BasedOn { Val = "Normal" }, properties,
            new StyleRunProperties(new Bold(), new Color { Val = "1E2235" }, new FontSize { Val = size }))
        { Type = StyleValues.Paragraph, StyleId = id };
    }

    private static Text Text(string value) => new(value) { Space = SpaceProcessingModeValues.Preserve };

    private static Run TextRun(string value)
    {
        var run = new Run();
        var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) run.Append(new Break());
            run.Append(Text(lines[i]));
        }
        return run;
    }

    private static Paragraph Paragraph(string value, string style = "Normal") =>
        new(new ParagraphProperties(new ParagraphStyleId { Val = style }), TextRun(value));

    private static Paragraph Bullet(string value)
    {
        var paragraph = Paragraph(value);
        paragraph.ParagraphProperties!.Append(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 }));
        return paragraph;
    }

    private static OpenXmlElement Render(MinutesBlock block) => block.Kind switch
    {
        MinutesKind.Table => Table(block.Rows!, block.HeaderRow),
        MinutesKind.Section => Paragraph(block.Text, "Heading1"),
        MinutesKind.Topic => Paragraph(block.Text, "Heading2"),
        MinutesKind.Bullet => Bullet(block.Text),
        MinutesKind.SubBullet => Indented("– " + block.Text, "720", "240"),
        MinutesKind.Numbered => Indented($"{block.Number}. {block.Text}", "360", "360"),
        _ => Paragraph(block.Text),
    };

    private static Paragraph Indented(string value, string left, string hanging)
    {
        var paragraph = Paragraph(value);
        paragraph.ParagraphProperties!.Append(new Indentation { Left = left, Hanging = hanging });
        return paragraph;
    }

    /// The to-dos (five columns under a heading row), or the meeting's particulars (two, the first one its labels).
    private static Table Table(IReadOnlyList<string[]> rows, bool headerRow)
    {
        string[] widths = headerRow ? ["700", "4200", "1500", "2200", "1000"] : ["1800", "7800"];
        var table = new Table(new TableProperties(new TableWidth { Width = "9600", Type = TableWidthUnitValues.Dxa },
            new TableBorders(new TopBorder { Val = BorderValues.Single, Size = 4, Color = "D5D9E3" },
                new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "D5D9E3" },
                new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "D5D9E3" },
                new RightBorder { Val = BorderValues.Single, Size = 4, Color = "D5D9E3" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "D5D9E3" },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "D5D9E3" })),
            new TableGrid(widths.Select(w => new GridColumn { Width = w })));
        for (var r = 0; r < rows.Count; r++)
        {
            var row = new TableRow(rows[r].Select((value, i) => new TableCell(
                new TableCellProperties(new TableCellWidth { Width = widths[i], Type = TableWidthUnitValues.Dxa }), Paragraph(value))));
            if (headerRow && r == 0) row.PrependChild(new TableRowProperties(new TableHeader()));
            foreach (var (cell, i) in row.Elements<TableCell>().Select((c, i) => (c, i)))
            {
                if (headerRow ? r > 0 : i > 0) continue;
                cell.TableCellProperties!.Append(new Shading { Fill = "ECEEFC", Val = ShadingPatternValues.Clear });
                cell.Descendants<Run>().First().PrependChild(new RunProperties(new Bold()));
            }
            table.Append(row);
        }
        return table;
    }
}
