using System.Text.RegularExpressions;

namespace HuiYi.Publishing;

/// One meeting as it is published: names shown the way the Markdown and Word exports show them (the meeting's own
/// speaker display, else the app's), so an anonymous meeting stays anonymous in Notion and Slack too.
public sealed partial class PublishContent
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required DateTime StartedLocal { get; init; }
    public DateTime? EndedLocal { get; init; }
    public required int DurationMinutes { get; init; }
    public string? Group { get; init; }
    public required IReadOnlyList<string> Speakers { get; init; }
    /// True once the meeting ended and its notes are the final ones.
    public required bool Final { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<PublishTopic> Topics { get; init; } = [];
    /// The notes' other parts (decisions and the template's own), without the to-dos.
    public IReadOnlyList<PublishPart> Parts { get; init; } = [];
    public IReadOnlyList<PublishTodo> Todos { get; init; } = [];
    public IReadOnlyList<PublishLine> Lines { get; init; } = [];
    /// Headings, column names and labels go out in Traditional characters (the transcript setting).
    public bool Traditional { get; init; }

    /// A fixed label in the script this meeting is published in.
    public string Label(string simplified) => Label(simplified, Traditional);
    public static string Label(string simplified, bool traditional) =>
        traditional ? ChineseScript.ToTraditional(simplified) : simplified;

    [GeneratedRegex(@"[\u3040-\u30FF]")]
    private static partial Regex KanaRx();

    public static PublishContent From(Session s, SpeakerDisplayMode defaultDisplay, string? groupName, bool traditional = false)
    {
        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        var names = SpeakerLabels.Names(s);
        var numbers = SpeakerLabels.Numbers(s);
        var start = s.StartedAt.ToLocalTime();
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);

        // Words the user spelled stay as they are.
        var keep = names.Values.Concat(s.Lines.SelectMany(l => l.Fixes ?? []).Select(f => f.To))
            .Where(k => !string.IsNullOrEmpty(k)).Distinct().ToArray();
        // Text already in Traditional is left alone (里長 would become 裡長), as is Japanese; only the app's own word
        // for an unnamed speaker is put right inside it.
        string T(string text)
        {
            if (!traditional || KanaRx().IsMatch(text)) return text;
            return HeardText.ToSimplified(text) == text
                ? ChineseScript.ToTraditional(text, keep)
                : text.Replace("发言人", "發言人");
        }

        var speakers = new List<string>();
        if (s.Lines.Any(l => l.Speaker == "me")) speakers.Add("我");
        foreach (var n in numbers.Values.Distinct().Order()) speakers.Add(T(SpeakerLabels.Label(n, names, mode)));

        var topics = new List<PublishTopic>();
        var parts = new List<PublishPart>();
        var todos = new List<PublishTodo>();
        var summary = "";
        if (s.Notes is { IsEmpty: false } written)
        {
            var notes = SpeakerLabels.FormatNotes(written, names, mode);
            summary = T(notes.Summary.Trim());
            foreach (var t in notes.Topics)
            {
                var points = t.Points.Select(p => T(p.Trim())).Where(p => p.Length > 0).ToList();
                if (t.Fishbone is { } f)
                {
                    points.Add($"{Label("原因分析", traditional)}：{T(f.Question)}");
                    points.AddRange(f.Branches.Select(b => $"{T(b.Label)}：{T(b.Detail)}"));
                }
                topics.Add(new PublishTopic(At(t.Start), T(t.Title.Trim()), T((t.Summary ?? "").Trim()), points));
            }
            foreach (var part in notes.Parts().Where(p => p.Items.Count > 0 && !TodoCenter.IsTodoSection(p)))
            {
                var items = part.Items.Select(i =>
                {
                    var extra = new[] { i.Owner, i.Due }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    return T(i.Text.Trim() + (extra.Count > 0 ? $"（{string.Join("，", extra)}）" : ""));
                }).Where(x => x.Length > 0).ToList();
                if (items.Count > 0) parts.Add(new PublishPart(T(part.Title), items));
            }
            // TodoCenter's view: each item once, done when the 待办中心 marked any copy done.
            todos.AddRange(TodoCenter.Items(notes).Select(i => new PublishTodo(T(i.Text),
                i.Owner == null ? null : T(i.Owner), i.Due == null ? null : T(i.Due), i.Done == true)));
        }

        var lines = s.Lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Src))
            .Select(l => new PublishLine(At(l.T), T(SpeakerLabels.Who(l, numbers, names, mode)),
                ChineseScript.IsChinese(l.SrcLang) ? T(l.Src.Trim()) : l.Src.Trim(),
                string.IsNullOrWhiteSpace(l.Dst) ? null : ChineseScript.IsChinese(l.DstLang) ? T(l.Dst.Trim()) : l.Dst.Trim()))
            .ToList();

        return new PublishContent
        {
            Id = s.Id,
            Traditional = traditional,
            Title = T(s.DisplayTitle),
            StartedLocal = start,
            EndedLocal = s.EndedAt?.ToLocalTime(),
            DurationMinutes = (int)Math.Round(Math.Max(0, s.Duration.TotalMinutes)),
            Group = string.IsNullOrWhiteSpace(groupName) ? null : groupName.Trim(),
            Speakers = speakers,
            Final = s.EndedAt != null && s.Notes?.Final == true,
            Summary = summary,
            Topics = topics,
            Parts = parts,
            Todos = todos,
            Lines = lines,
        };
    }

    /// "12月18日 14:00 – 15:05 · 65 分钟".
    public string WhenLine()
    {
        var day = StartedLocal.Year == DateTime.Now.Year ? StartedLocal.ToString("M月d日 HH:mm") : StartedLocal.ToString("yyyy年M月d日 HH:mm");
        return $"{day}{(EndedLocal is { } e ? $" – {e:HH:mm}" : "")} · {DurationMinutes} {Label("分钟")}";
    }

    /// "2026年12月18日（周五）14:00 – 15:05（65 分钟）", for the head of the minutes.
    public string FullWhenLine() =>
        Label($"{NotesPrompt.When(StartedLocal)}{(EndedLocal is { } e ? $" – {e:HH:mm}" : "")}（{DurationMinutes} 分钟）");
}

/// `At`: the clock time the topic came up ("14:05").
public sealed record PublishTopic(string At, string Title, string Summary, IReadOnlyList<string> Points);
public sealed record PublishPart(string Title, IReadOnlyList<string> Items);
public sealed record PublishTodo(string Text, string? Owner, string? Due, bool Done)
{
    public string Line() => Text + (new[] { Owner, Due }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() is { Count: > 0 } extra
        ? $"（{string.Join("，", extra)}）" : "");
}
public sealed record PublishLine(string At, string Who, string Src, string? Dst);
