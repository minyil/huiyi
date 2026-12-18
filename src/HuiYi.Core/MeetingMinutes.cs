using System.Text.RegularExpressions;

namespace HuiYi;

/// What a meeting says, and the app's own labels, in the script it goes out in. Text already in Traditional is left
/// alone (里長 would become 裡長), as are Japanese and the words the user spelled (names, glossary terms).
public sealed partial class MeetingScript(Session session, IReadOnlyDictionary<int, string> names, bool traditional)
{
    private readonly string[] keep = !traditional ? [] : names.Values
        .Concat(session.Lines.SelectMany(l => l.Fixes ?? []).Select(f => f.To))
        .Where(k => !string.IsNullOrEmpty(k)).Distinct().ToArray();

    [GeneratedRegex(@"[\u3040-\u30FF]")]
    private static partial Regex KanaRx();

    public static string Label(string simplified, bool traditional) =>
        traditional ? ChineseScript.ToTraditional(simplified) : simplified;

    public string Label(string simplified) => Label(simplified, traditional);

    public string Text(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!traditional || KanaRx().IsMatch(text)) return text;
        return HeardText.ToSimplified(text) == text
            ? ChineseScript.ToTraditional(text, keep)
            // Traditional already: only the app's own word for an unnamed speaker is put right inside it.
            : text.Replace("发言人", "發言人");
    }

    public string Source(TranscriptLine line) => ChineseScript.IsChinese(line.SrcLang) ? Text(line.Src) : line.Src;
    public string? Translation(TranscriptLine line) => ChineseScript.IsChinese(line.DstLang) ? Text(line.Dst) : line.Dst;
}

public enum MinutesKind { Table, Section, Topic, Paragraph, Bullet, SubBullet, Numbered }

/// One piece of the minutes. `Rows` is a table's; its first row is a heading when `HeaderRow`, else its first column is.
public sealed record MinutesBlock(MinutesKind Kind, string Text = "", IReadOnlyList<string[]>? Rows = null, bool HeaderRow = false, int Number = 0);

/// A meeting laid out as formal minutes, for the Markdown and Word exports: the meeting's particulars in a table, then
/// numbered sections (summary, what was discussed, the template's parts, people and terms). Notion's page has the same shape.
public static class MeetingMinutes
{
    /// `label` writes the app's own words (the keys are Simplified Chinese); `chinese` is false when they come out in
    /// another language, whose sections are numbered 1, 2, 3.
    public static List<MinutesBlock> Build(Session session, MeetingNotes? notes, IReadOnlyList<string> speakers, string? group,
        MeetingScript script, Func<string, string> label, bool chinese = true)
    {
        var start = session.StartedAt.ToLocalTime();
        var end = session.EndedAt?.ToLocalTime();
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        var colon = chinese ? "：" : ": ";
        string Aside(string s) => chinese ? $"（{s}）" : $" ({s})";
        var minutes = (int)Math.Round(Math.Max(0, session.Duration.TotalMinutes));
        var when = (chinese ? script.Label(NotesPrompt.When(start)) : $"{start:yyyy-MM-dd HH:mm}") + (end != null ? $" – {end:HH:mm}" : "");

        var info = new List<string[]>
        {
            new[] { label("会议名称"), script.Text(session.DisplayTitle) },
            new[] { label("会议时间"), when + Aside($"{minutes} {label("分钟")}") },
        };
        if (!string.IsNullOrWhiteSpace(group)) info.Add([label("分组"), group.Trim()]);
        if (speakers.Count > 0) info.Add([label("发言人"), string.Join(chinese ? "、" : ", ", speakers)]);
        if (notes is { IsEmpty: false })
            info.Add([label("记录状态"), label(session.EndedAt != null && notes.Final ? "定稿" : "会中草稿")]);
        var blocks = new List<MinutesBlock> { new(MinutesKind.Table, Rows: info) };
        if (notes is not { IsEmpty: false }) return blocks;

        var section = 0;
        void Section(string title)
        {
            section++;
            blocks.Add(new(MinutesKind.Section, chinese ? $"{Numeral(section)}、{title}" : $"{section}. {title}"));
        }
        void Add(MinutesKind kind, string? text, int number = 0)
        {
            if (!string.IsNullOrWhiteSpace(text)) blocks.Add(new(kind, script.Text(text.Trim()), Number: number));
        }

        if (notes.Summary.Trim().Length > 0)
        {
            Section(label("会议摘要"));
            Add(MinutesKind.Paragraph, notes.Summary);
        }
        if (notes.Topics.Count > 0)
        {
            Section(label("讨论事项"));
            var n = 0;
            foreach (var t in notes.Topics)
            {
                n++;
                blocks.Add(new(MinutesKind.Topic,
                    (chinese ? $"（{Numeral(n)}）" : $"{section}.{n} ") + script.Text(t.Title.Trim()) + Aside(At(t.Start))));
                Add(MinutesKind.Paragraph, t.Summary);
                for (var i = 0; i < t.Points.Count; i++)
                    Add(MinutesKind.Bullet, t.Points[i] + (t.PointTime(i) is { } time ? Aside(At(time)) : ""));
                if (t.Fishbone is not { } f) continue;
                blocks.Add(new(MinutesKind.Bullet, label("原因分析") + colon + script.Text(f.Question)));
                foreach (var b in f.Branches) Add(MinutesKind.SubBullet, b.Label + colon + b.Detail);
            }
        }
        var done = TodoCenter.Items(notes).Where(i => i.Done == true).Select(i => TodoCenter.ItemKey(i.Text, i.Owner, i.Due)).ToHashSet();
        foreach (var part in notes.Parts())
        {
            var items = part.Items.Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
            if (items.Count == 0) continue;
            Section(script.Text(part.Title));
            if (TodoCenter.IsTodoSection(part))
            {
                var rows = new List<string[]> { new[] { label("项次"), label("事项"), label("负责人"), label("期限"), label("状态") } };
                rows.AddRange(items.Select((item, i) => new[]
                {
                    $"{i + 1}", script.Text(item.Text.Trim()), Or(item.Owner), Or(item.Due),
                    label(done.Contains(TodoCenter.ItemKey(item.Text, item.Owner, item.Due)) ? "已完成" : "未完成"),
                }));
                blocks.Add(new(MinutesKind.Table, Rows: rows, HeaderRow: true));
                continue;
            }
            for (var i = 0; i < items.Count; i++)
            {
                var extra = new[] { items[i].Owner, items[i].Due }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                Add(MinutesKind.Numbered, items[i].Text.Trim() + (extra.Count > 0 ? Aside(string.Join(chinese ? "，" : ", ", extra)) : ""), i + 1);
            }
        }
        if (notes.Terms.Count > 0)
        {
            Section(label("人名与术语"));
            foreach (var t in NoteTerm.Ordered(notes.Terms))
                // The spelling is the point here, so a term's name and what it was heard as stay as they are.
                blocks.Add(new(MinutesKind.Bullet, t.Name + colon + script.Text(t.Note)
                    + (t.Heard.Count > 0 ? Aside($"{label("识别成")} {string.Join("、", t.Heard)}") : "")));
        }
        return blocks;

        string Or(string? s) => string.IsNullOrWhiteSpace(s) ? "—" : script.Text(s.Trim());
    }

    /// Who spoke, me first, then the voices in order.
    public static List<string> Speakers(Session s, IReadOnlyDictionary<int, string> names, SpeakerDisplayMode mode,
        Func<int, string>? numbered = null, string me = "我")
    {
        var speakers = new List<string>();
        if (s.Lines.Any(l => l.Speaker == "me")) speakers.Add(me);
        foreach (var n in SpeakerLabels.Numbers(s).Values.Distinct().Order())
            speakers.Add(SpeakerLabels.Label(n, names, mode, numbered));
        return speakers;
    }

    /// 1 → 一, 12 → 十二, 30 → 三十 (up to 99; digits beyond).
    public static string Numeral(int n)
    {
        const string digits = "零一二三四五六七八九";
        if (n is < 1 or > 99) return n.ToString();
        var (tens, ones) = (n / 10, n % 10);
        return (tens > 1 ? digits[tens].ToString() : "") + (tens > 0 ? "十" : "") + (ones > 0 ? digits[ones].ToString() : "");
    }
}
