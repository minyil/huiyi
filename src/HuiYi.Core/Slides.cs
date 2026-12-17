using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml.Packaging;
using HuiYi.Localization;

namespace HuiYi;

/// What a deck made from a meeting is for: it decides what the AI keeps and leaves out.
public enum SlidesStyle { Review, Decision, External }

/// A deck the AI planned from a meeting: a title slide, then content slides, the last one the to-dos.
public sealed class SlidesOutline
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public List<SlideOutline> Slides { get; set; } = [];
}

public sealed class SlideOutline
{
    public string Title { get; set; } = "";
    public List<string> Bullets { get; set; } = [];
    /// Speaker notes: what to say over this slide.
    public string Notes { get; set; } = "";
    /// Seconds since the meeting's start where this slide's content was said.
    public List<double> Times { get; set; } = [];
    /// A screenshot of the meeting by its file name, shown on the right half; null for none.
    public string? Image { get; set; }
    /// The to-do slide (owners and dates), always last.
    public bool Todo { get; set; }
}

/// The prompt that turns a meeting's notes and transcript into a slide outline, and its lenient parser.
public static class SlidesPrompt
{
    public const int MinSlides = 6;
    public const int MaxSlides = 12;
    public const int MaxBullets = 5;
    public const int MaxBulletChars = 60;
    public const int MaxTitleChars = 40;
    public const int MaxNotesChars = 600;

    /// Room for the transcript in the prompt; the notes, which carry most of a deck, always go in whole.
    public const int MaxTranscriptChars = 36_000;

    public static string StyleKey(SlidesStyle style) => style switch
    {
        SlidesStyle.Decision => "decision",
        SlidesStyle.External => "external",
        _ => "review",
    };

    public static SlidesStyle? ParseStyle(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        null or "" or "review" => SlidesStyle.Review,
        "decision" => SlidesStyle.Decision,
        "external" => SlidesStyle.External,
        _ => null,
    };

    /// The whole request as the system message: the meeting, then the task and the JSON shape.
    public static string Build(Session session, SlidesStyle style, string language, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name)
    {
        var mode = SpeakerLabels.DisplayModeOf(session, defaultDisplay);
        var numbers = SpeakerLabels.Numbers(session);
        var names = mode == SpeakerDisplayMode.NumberOnly ? new Dictionary<int, string>() : SpeakerLabels.Names(session);
        var start = session.StartedAt.ToLocalTime();
        var p = new StringBuilder();
        p.Append("You turn a meeting into a slide deck for PowerPoint. Plan the slides from the meeting record below.\n");
        p.Append($"Meeting: {session.DisplayTitle}\n");
        p.Append($"Started: {NotesPrompt.When(start)} (local time), ran {TranscriptExport.Clock(session.Duration.TotalSeconds)}.\n");
        p.Append(style switch
        {
            SlidesStyle.Decision => "Deck style: decision brief for management. Lead with the decisions taken and what is asked of the audience, then the options weighed, the reasons, risks and open questions. Skip discussion that led nowhere.\n",
            SlidesStyle.External => "Deck style: external sharing with people outside the team (customers, partners, the public). Present the subject, findings and next steps. Leave out people's names (use roles or teams instead), internal figures (budgets, costs, revenue, prices, headcount, internal targets), internal project code names, and anything said to be internal, confidential or not for sharing. When in doubt, leave it out.\n",
            _ => "Deck style: meeting review for the people who were there and teammates who missed it. Follow the meeting's topics in order: what was discussed, what was concluded, what happens next.\n",
        });

        if (session.Notes is { IsEmpty: false } raw)
        {
            var notes = SpeakerLabels.FormatNotes(raw, names, mode);
            p.Append("\nMeeting notes (already checked against the transcript; the main source for the deck):\n");
            if (!string.IsNullOrWhiteSpace(notes.Title)) p.Append($"Title: {notes.Title}\n");
            if (notes.Summary.Length > 0) p.Append($"Summary: {notes.Summary}\n");
            foreach (var t in notes.Topics)
            {
                p.Append($"Topic [{TranscriptExport.Clock(t.Start)}] {t.Title}");
                if (t.Summary.Length > 0) p.Append($": {t.Summary}");
                p.Append('\n');
                for (var i = 0; i < t.Points.Count; i++)
                    p.Append($"  - {t.Points[i]}{(t.PointTime(i) is { } pt ? $" [{TranscriptExport.Clock(pt)}]" : "")}\n");
                if (t.Fishbone is { } f)
                    p.Append($"  Causes of \"{f.Question}\": {string.Join("; ", f.Branches.Select(b => b.Label + " - " + b.Detail))}\n");
            }
            foreach (var part in notes.Parts().Where(x => x.Items.Count > 0))
            {
                p.Append($"{part.Title} ({part.Key}):\n");
                foreach (var item in part.Items)
                {
                    var extra = new List<string>();
                    if (!string.IsNullOrEmpty(item.Owner)) extra.Add("owner: " + item.Owner);
                    if (!string.IsNullOrEmpty(item.Due)) extra.Add("due: " + item.Due);
                    if (item.T is { } it) extra.Add(TranscriptExport.Clock(it));
                    p.Append($"  - {item.Text}{(extra.Count > 0 ? $" ({string.Join(", ", extra)})" : "")}\n");
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(session.UserNotes))
            p.Append($"\nThe user's own notes (high priority):\n{session.UserNotes.Trim()}\n");

        var shots = session.Snapshots?.Where(s => SafeNames.IsPlain(s.FileName)).ToList() ?? [];
        if (shots.Count > 0)
        {
            p.Append("\nScreenshots taken during the meeting (file name, mm:ss, caption):\n");
            foreach (var s in shots)
                p.Append($"  {s.FileName} [{TranscriptExport.Clock(s.T)}] {s.Caption ?? ""}\n");
        }

        p.Append("\nTranscript (mm:ss since the start, speaker, text; speech recognition makes mistakes, fix names from context):\n");
        p.Append(Transcript(session, numbers, names, mode));

        p.Append("\n\nReturn one JSON object, exactly this shape:\n");
        p.Append("{\"title\": \"the deck's title, a few words\", \"subtitle\": \"one short line: what the deck covers\",\n");
        p.Append(" \"slides\": [{\"title\": \"slide title\", \"bullets\": [\"short point\"], \"notes\": \"speaker notes: 2-4 sentences to say over this slide\", \"times\": [\"mm:ss\"], \"image\": \"a screenshot file name or null\", \"kind\": \"content\"}]}\n");
        p.Append("Rules:\n");
        p.Append($"- {MinSlides}-{MaxSlides} slides after the title slide (fewer only when the meeting was very short). Do not add a title slide or a thank-you slide to the list.\n");
        p.Append($"- At most {MaxBullets} bullets per slide, each at most {MaxBulletChars} characters: a phrase, not a sentence. Titles at most {MaxTitleChars / 2} Chinese characters or 8 words.\n");
        p.Append(style == SlidesStyle.External
            ? "- The last slide is the next steps with \"kind\": \"todo\": one bullet per action item as \"what — team or role · date\" (never a person's name; date only when said, as a real date).\n"
            : "- The last slide is the to-do list with \"kind\": \"todo\": one bullet per action item as \"what — owner · date\" (owner and date only when said; dates as real dates). If nothing was assigned, list the open next steps.\n");
        p.Append("- times: where on the transcript each slide's content was said (mm:ss), at most 3; [] when unknown.\n");
        p.Append(shots.Count > 0
            ? "- image: put a screenshot on the slide it illustrates (by its time and caption), each screenshot at most once; null otherwise.\n"
            : "- image: always null (there are no screenshots).\n");
        p.Append("- Every bullet must come from the notes or the transcript. Never invent numbers, names, dates or decisions.\n");
        p.Append($"- Write the title, subtitle, every slide title, bullet and note in {language}, even when the meeting was in another language.\n");
        p.Append("- No markdown, no bullet symbols inside the strings, no text outside the JSON.");
        return p.ToString();
    }

    /// The fixed user message.
    public static string Instruction(string language) => $"Plan the slides. Write them in {language}. Reply with the JSON only.";

    /// The transcript lines, every one when they fit; else starred lines and an even spread of the rest.
    private static string Transcript(Session session, IReadOnlyDictionary<string, int> numbers, IReadOnlyDictionary<int, string> names, SpeakerDisplayMode mode)
    {
        var rows = session.Lines.Select(l =>
        {
            var who = SpeakerLabels.Who(l, numbers, names, mode);
            var text = l.Src.Length > 300 ? l.Src[..300] + "…" : l.Src;
            return $"[{TranscriptExport.Clock(l.T)} {who}]{(l.Starred == true ? " ★" : "")} {text}";
        }).ToList();
        var total = rows.Sum(r => r.Length + 1);
        if (total <= MaxTranscriptChars) return string.Join("\n", rows);
        var keep = new SortedSet<int>(session.Lines.Select((l, i) => (l, i)).Where(x => x.l.Starred == true).Select(x => x.i));
        var used = keep.Sum(i => rows[i].Length + 1);
        var stride = Math.Max(2, (int)Math.Ceiling((double)total / MaxTranscriptChars));
        for (var i = 0; i < rows.Count; i += stride)
        {
            if (used + rows[i].Length + 1 > MaxTranscriptChars) break;
            if (keep.Add(i)) used += rows[i].Length + 1;
        }
        var sb = new StringBuilder("(long meeting: a sample of the lines)\n");
        var prev = -1;
        foreach (var i in keep)
        {
            if (prev >= 0 && i > prev + 1) sb.Append("…\n");
            sb.Append(rows[i]).Append('\n');
            prev = i;
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// The reply as an outline, mended and bounded: slide, bullet and length limits enforced, times
    /// kept within the meeting, images only from the meeting's own screenshots, the to-do slide last.
    /// Null when nothing usable came back.
    public static SlidesOutline? Parse(string raw, Session session, string todoTitle = "待办")
    {
        var a = raw.IndexOf('{');
        var b = raw.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        var root = JsonMend.Object(raw[a..(b + 1)], out var mended);
        if (root == null) return null;
        if (mended != null) Log.Debug($"slides: reply JSON mended ({mended}, {raw.Length} chars)");

        var duration = Math.Max(0, session.Lines.Count > 0 ? Math.Max(session.Lines[^1].T, session.Duration.TotalSeconds) : session.Duration.TotalSeconds);
        var images = new HashSet<string>(session.Snapshots?.Select(s => s.FileName).Where(n => SafeNames.IsPlain(n)) ?? [], StringComparer.OrdinalIgnoreCase);
        var usedImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var outline = new SlidesOutline
        {
            Title = Clip(Str(root["title"]).Trim('"', '“', '”', '「', '」', '《', '》'), 80),
            Subtitle = Clip(Str(root["subtitle"]), 120),
        };
        if (outline.Title.Length == 0) outline.Title = session.DisplayTitle;
        foreach (var node in root["slides"] as JsonArray ?? [])
        {
            if (node is not JsonObject s) continue;
            var title = Clip(Str(s["title"]), MaxTitleChars);
            var bullets = new List<string>();
            foreach (var x in s["bullets"] as JsonArray ?? [])
            {
                var text = Bullet(x is JsonObject o ? Str(o["text"]) : Str(x));
                if (text.Length > 0 && bullets.Count < MaxBullets) bullets.Add(Clip(text, MaxBulletChars));
            }
            if (title.Length == 0 && bullets.Count == 0) continue;
            if (title.Length == 0) title = Clip(bullets[0], MaxTitleChars);
            var times = new List<double>();
            foreach (var x in s["times"] as JsonArray ?? [])
                if (Seconds(x) is { } t && t >= 0 && t <= duration + 1 && times.Count < 3) times.Add(Math.Round(t, 1));
            times.Sort();
            var image = Str(s["image"]);
            string? picked = null;
            if (image.Length > 0 && images.TryGetValue(Path.GetFileName(image), out var known) && usedImages.Add(known)) picked = known;
            outline.Slides.Add(new SlideOutline
            {
                Title = title,
                Bullets = bullets,
                Notes = Clip(Str(s["notes"]), MaxNotesChars),
                Times = times,
                Image = picked,
                Todo = Str(s["kind"]).Equals("todo", StringComparison.OrdinalIgnoreCase),
            });
        }
        if (outline.Slides.Count == 0) return null;

        // One to-do slide, last. When the model left it out, the notes' own to-dos make it.
        var todo = outline.Slides.LastOrDefault(x => x.Todo);
        outline.Slides.RemoveAll(x => x.Todo && x != todo);
        if (todo != null)
        {
            outline.Slides.Remove(todo);
            outline.Slides.Add(todo);
        }
        else if (TodoSlide(session, todoTitle) is { } fromNotes)
        {
            outline.Slides.Add(fromNotes);
            todo = fromNotes;
        }
        if (outline.Slides.Count > MaxSlides)
        {
            var kept = outline.Slides.Where(x => !x.Todo).Take(todo != null ? MaxSlides - 1 : MaxSlides).ToList();
            if (todo != null) kept.Add(todo);
            outline.Slides = kept;
        }
        return outline;
    }

    /// A to-do slide from the notes' own to-dos, or null when they have none.
    internal static SlideOutline? TodoSlide(Session session, string title)
    {
        var items = session.Notes?.Parts().Where(TodoCenter.IsTodoSection).SelectMany(s => s.Items).ToList() ?? [];
        if (items.Count == 0) items = session.Notes?.Todos ?? [];
        if (items.Count == 0) return null;
        var names = SpeakerLabels.Names(session);
        return new SlideOutline
        {
            Title = title, Todo = true,
            Bullets = items.Take(MaxBullets).Select(i =>
            {
                var extra = string.Join(" · ", new[] { i.Owner, i.Due }.Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => SpeakerLabels.FormatText(x!, names, SpeakerDisplayMode.Name)));
                return Clip(extra.Length > 0 ? $"{i.Text} — {extra}" : i.Text, MaxBulletChars);
            }).ToList(),
            Times = items.Where(i => i.T != null).Select(i => i.T!.Value).OrderBy(t => t).Take(3).ToList(),
        };
    }

    private static string Str(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : "";

    /// "mm:ss", "h:mm:ss" or plain seconds.
    private static double? Seconds(JsonNode? v)
    {
        if (v is not JsonValue jv) return null;
        if (jv.TryGetValue<double>(out var d)) return d;
        if (!jv.TryGetValue<string>(out var s)) return null;
        s = s.Trim().Trim('[', ']');
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        var parts = s.Split(':');
        if (parts.Length is < 2 or > 3) return null;
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0) return null;
            total = total * 60 + n;
        }
        return total;
    }

    /// A bullet without the list mark the model sometimes writes in anyway.
    private static string Bullet(string text) => text.TrimStart('-', '•', '·', '*', '–', ' ', '\t').Trim();

    internal static string Clip(string text, int max)
    {
        text = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (text.Length <= max) return text;
        var cut = max - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }
}

/// Asks the AI for a deck's outline and writes it as a .pptx. UI-free.
public sealed class SlidesEngine(SessionStore store)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(180);

    /// The outline for meeting `sessionId`. Throws AiException when the service fails or its reply can't be read,
    /// InvalidOperationException when the meeting is gone or has nothing to make slides from.
    public async Task<SlidesOutline> GenerateOutlineAsync(AiClient ai, string sessionId, SlidesStyle style, string language,
        CancellationToken ct = default, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name)
    {
        var session = store.Snapshot(sessionId) ?? throw new InvalidOperationException("meeting not found");
        if (session.Lines.Count == 0 && session.Notes is null or { IsEmpty: true })
            throw new InvalidOperationException("meeting has no transcript yet");
        var prompt = SlidesPrompt.Build(session, style, language, defaultDisplay);
        var reply = await ai.Chat(prompt, SlidesPrompt.Instruction(language), AiClient.Priority.Notes, json: true,
            timeout: Timeout, ct: ct, temperature: 0.3);
        var outline = SlidesPrompt.Parse(reply, session, L.T("待办"));
        if (outline == null)
        {
            Log.Debug($"slides: reply unreadable ({reply.Length} chars)");
            throw new AiException(AiFailure.Parse);
        }
        Log.Debug($"slides: {SlidesPrompt.StyleKey(style)} outline with {outline.Slides.Count} slides");
        return outline;
    }

    /// Writes the deck for meeting `sessionId` to `path` through a temporary file, so a failed write leaves nothing half done.
    public void Export(string sessionId, SlidesOutline outline, string path, string language)
    {
        var session = store.Snapshot(sessionId) ?? throw new InvalidOperationException("meeting not found");
        var theme = SlidesTheme.For(language) with
        {
            Footer = session.DisplayTitle,
            Date = session.StartedAt.ToLocalTime(),
        };
        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            SlidesExport.Write(outline, temporary, theme, ImageResolver(session));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// A screenshot's file on disk by its name, only for the meeting's own screenshots that still exist.
    public Func<string, string?> ImageResolver(Session session) => name =>
    {
        var snap = session.Snapshots?.FirstOrDefault(s => string.Equals(s.FileName, name, StringComparison.OrdinalIgnoreCase));
        return snap != null && store.SnapshotPath(session.Id, snap) is { } file && File.Exists(file) ? file : null;
    };

    /// `2026-12-12 标题.pptx`, without characters a file name can't hold.
    public static string FileName(Session session)
    {
        var title = string.Concat(session.DisplayTitle.Split(Path.GetInvalidFileNameChars())).Trim();
        return $"{session.StartedAt.ToLocalTime():yyyy-MM-dd} {title}".Trim() + ".pptx";
    }
}

/// The deck's look: 会译's colours and a font that suits the language.
public sealed record SlidesTheme
{
    public string Background { get; init; } = "F5F6FA";
    public string Ink { get; init; } = "1E2235";
    public string Accent { get; init; } = "4F5BD5";
    public string Secondary { get; init; } = "646B80";
    public string Faint { get; init; } = "9AA1B2";
    public string Latin { get; init; } = "Segoe UI";
    public string EastAsian { get; init; } = "Microsoft YaHei";
    /// The language tag written on the text ("zh-CN"), so spelling and line breaking follow it.
    public string Lang { get; init; } = "zh-CN";
    /// Small text at the foot of each content slide: the meeting's name.
    public string Footer { get; init; } = "";
    /// The meeting's local start, shown on the title slide and used to turn slide times into clock times.
    public DateTime? Date { get; init; }

    /// The font and language tag for a notes language given by its English name ("Traditional Chinese").
    public static SlidesTheme For(string language) => language switch
    {
        var l when l.Contains("Traditional", StringComparison.OrdinalIgnoreCase) => new() { EastAsian = "Microsoft JhengHei", Lang = "zh-TW" },
        var l when l.Contains("Chinese", StringComparison.OrdinalIgnoreCase) => new() { EastAsian = "Microsoft YaHei", Lang = "zh-CN" },
        var l when l.Contains("Japanese", StringComparison.OrdinalIgnoreCase) => new() { EastAsian = "Yu Gothic", Lang = "ja-JP" },
        var l when l.Contains("Korean", StringComparison.OrdinalIgnoreCase) => new() { EastAsian = "Malgun Gothic", Lang = "ko-KR" },
        _ => new() { EastAsian = "Microsoft YaHei", Lang = "en-US" },
    };
}

/// Writes an outline as a 16:9 PowerPoint file: a slide master with a title and a content layout, a title
/// slide, one slide per outline slide with its bullets, speaker notes and (on the right half) a screenshot.
/// Parts are written as XML text, checked by OpenXmlValidator in the tests.
public static class SlidesExport
{
    private const long Width = 12192000, Height = 6858000;
    private const long Margin = 685800; // 0.75 in
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Ns = $"xmlns:a=\"{A}\" xmlns:r=\"{R}\" xmlns:p=\"{P}\"";

    public static void Write(SlidesOutline outline, string path, SlidesTheme theme, Func<string, string?>? image = null)
    {
        using var doc = PresentationDocument.Create(path, DocumentFormat.OpenXml.PresentationDocumentType.Presentation);
        var pres = doc.AddPresentationPart();
        var master = pres.AddNewPart<SlideMasterPart>("rId1");
        var themePart = master.AddNewPart<ThemePart>("rId3");
        Feed(themePart, Theme(theme, "会译"));
        pres.AddPart(themePart, "rId2");
        var titleLayout = master.AddNewPart<SlideLayoutPart>("rId1");
        var contentLayout = master.AddNewPart<SlideLayoutPart>("rId2");
        titleLayout.AddPart(master, "rId1");
        contentLayout.AddPart(master, "rId1");
        Feed(master, Master(theme));
        Feed(titleLayout, TitleLayout());
        Feed(contentLayout, ContentLayout());

        var notesMaster = pres.AddNewPart<NotesMasterPart>("rId3");
        Feed(notesMaster.AddNewPart<ThemePart>("rId1"), Theme(theme, "会译 Notes"));
        Feed(notesMaster, NotesMaster(theme));
        Feed(pres.AddNewPart<PresentationPropertiesPart>("rId4"), $"<p:presentationPr {Ns}/>");
        Feed(pres.AddNewPart<ViewPropertiesPart>("rId5"),
            $"<p:viewPr {Ns}><p:normalViewPr><p:restoredLeft sz=\"15620\"/><p:restoredTop sz=\"80000\"/></p:normalViewPr><p:gridSpacing cx=\"76200\" cy=\"76200\"/></p:viewPr>");
        Feed(pres.AddNewPart<TableStylesPart>("rId6"), $"<a:tblStyleLst xmlns:a=\"{A}\" def=\"{{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}}\"/>");

        var ids = new StringBuilder();
        var all = new List<(SlideOutline? Slide, bool Title)> { (null, true) };
        all.AddRange(outline.Slides.Select(s => ((SlideOutline?)s, false)));
        for (var i = 0; i < all.Count; i++)
        {
            var rel = $"rId{10 + i}";
            var part = pres.AddNewPart<SlidePart>(rel);
            part.AddPart(all[i].Title ? titleLayout : contentLayout, "rId1");
            string xml;
            string notes;
            if (all[i].Title)
            {
                xml = TitleSlide(outline, theme);
                notes = outline.Subtitle;
            }
            else
            {
                var s = all[i].Slide!;
                (long W, long H, string Rel)? picture = null;
                if (s.Image != null && image?.Invoke(s.Image) is { } file && ImageInfo(file) is { } info)
                {
                    var imagePart = part.AddImagePart(info.Type, "rId2");
                    using (var stream = File.OpenRead(file)) imagePart.FeedData(stream);
                    picture = (info.Width, info.Height, "rId2");
                }
                xml = ContentSlide(s, theme, i, all.Count - 1, picture);
                notes = NotesText(s, theme);
            }
            Feed(part, xml);
            var notesPart = part.AddNewPart<NotesSlidePart>("rId3");
            notesPart.AddPart(notesMaster, "rId1");
            notesPart.AddPart(part, "rId2");
            Feed(notesPart, NotesSlide(notes, theme));
            ids.Append($"<p:sldId id=\"{256 + i}\" r:id=\"{rel}\"/>");
        }

        Feed(pres, $"<p:presentation {Ns} saveSubsetFonts=\"1\">"
            + "<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>"
            + "<p:notesMasterIdLst><p:notesMasterId r:id=\"rId3\"/></p:notesMasterIdLst>"
            + $"<p:sldIdLst>{ids}</p:sldIdLst>"
            + $"<p:sldSz cx=\"{Width}\" cy=\"{Height}\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/>"
            + $"<p:defaultTextStyle>{Levels(theme, 1800, theme.Ink)}</p:defaultTextStyle>"
            + "</p:presentation>");

        doc.PackageProperties.Title = outline.Title;
        doc.PackageProperties.Creator = "HuiYi";
        doc.PackageProperties.Created = DateTime.UtcNow;
    }

    /// The speaker notes plus where on the recording the slide's content was said.
    private static string NotesText(SlideOutline s, SlidesTheme theme)
    {
        if (s.Times.Count == 0) return s.Notes;
        var at = string.Join(", ", s.Times.Select(t => theme.Date is { } d ? NotesPrompt.ClockAt(d, t) : TranscriptExport.Clock(t)));
        return (s.Notes.Length > 0 ? s.Notes + "\n\n" : "") + "⏱ " + at;
    }

    private static void Feed(OpenXmlPart part, string xml)
    {
        using var stream = part.GetStream(FileMode.Create, FileAccess.Write);
        var bytes = new UTF8Encoding(false).GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
        stream.Write(bytes);
    }

    /// Text safe inside XML: escaped, without the control characters XML 1.0 forbids.
    internal static string Esc(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { sb.Append(c).Append(text[++i]); continue; }
            if (char.IsSurrogate(c) || (c < 0x20 && c is not ('\t' or '\n' or '\r')) || c is '\uFFFE' or '\uFFFF') continue;
            sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => c.ToString() });
        }
        return sb.ToString();
    }

    private static string Fonts(SlidesTheme t) =>
        $"<a:latin typeface=\"{Esc(t.Latin)}\"/><a:ea typeface=\"{Esc(t.EastAsian)}\"/><a:cs typeface=\"{Esc(t.Latin)}\"/>";

    private static string Run(string text, SlidesTheme t, int size, string color, bool bold = false) =>
        $"<a:r><a:rPr lang=\"{t.Lang}\" altLang=\"en-US\" sz=\"{size}\"{(bold ? " b=\"1\"" : "")} dirty=\"0\">"
        + $"<a:solidFill><a:srgbClr val=\"{color}\"/></a:solidFill>{Fonts(t)}</a:rPr><a:t>{Esc(text)}</a:t></a:r>";

    private static string Para(string text, SlidesTheme t, int size, string color, bool bold = false, string? pPr = null) =>
        $"<a:p>{pPr ?? ""}{(text.Length > 0 ? Run(text, t, size, color, bold) : "")}<a:endParaRPr lang=\"{t.Lang}\" altLang=\"en-US\" sz=\"{size}\" dirty=\"0\"/></a:p>";

    private static string Xfrm(long x, long y, long cx, long cy) =>
        $"<a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm>";

    private static string Rect(int id, string name, long x, long y, long cx, long cy, string color) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{name}\"/><p:cNvSpPr/><p:nvPr userDrawn=\"1\"/></p:nvSpPr>"
        + $"<p:spPr>{Xfrm(x, y, cx, cy)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:solidFill><a:srgbClr val=\"{color}\"/></a:solidFill><a:ln><a:noFill/></a:ln></p:spPr>"
        + "<p:txBody><a:bodyPr rtlCol=\"0\" anchor=\"ctr\"/><a:lstStyle/><a:p><a:endParaRPr lang=\"en-US\" dirty=\"0\"/></a:p></p:txBody></p:sp>";

    /// A text box that is not a placeholder (footer, page number, time stamps).
    private static string TextBox(int id, string name, long x, long y, long cx, long cy, string paragraphs, string anchor = "t") =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{name}\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr>"
        + $"<p:spPr>{Xfrm(x, y, cx, cy)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>"
        + $"<p:txBody><a:bodyPr wrap=\"square\" lIns=\"0\" tIns=\"0\" rIns=\"0\" bIns=\"0\" rtlCol=\"0\" anchor=\"{anchor}\"><a:normAutofit/></a:bodyPr><a:lstStyle/>{paragraphs}</p:txBody></p:sp>";

    /// A placeholder shape: `ph` is its `<p:ph …/>`, `body` its paragraphs, `xfrm` its place (empty to inherit).
    private static string Placeholder(int id, string name, string ph, string xfrm, string body, string bodyPr = "<a:bodyPr/>") =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{name}\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr>{ph}</p:nvPr></p:nvSpPr>"
        + $"<p:spPr>{xfrm}</p:spPr><p:txBody>{bodyPr}<a:lstStyle/>{body}</p:txBody></p:sp>";

    private const string GroupStart = "<p:cSld>" + SpTree;
    private const string SpTree = "<p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>"
        + "<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>";

    private static string TitleSlide(SlidesOutline o, SlidesTheme t)
    {
        var date = t.Date is { } d ? d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
        var sub = Para(o.Subtitle, t, 2000, t.Secondary);
        if (date.Length > 0) sub += Para(date, t, 1400, t.Faint, pPr: "<a:pPr><a:spcBef><a:spcPts val=\"1200\"/></a:spcBef></a:pPr>");
        return $"<p:sld {Ns}>{GroupStart}"
            + Rect(2, "Accent band", 0, 0, 228600, Height, t.Accent)
            + Rect(3, "Accent bar", Margin + 228600, 2286000, 914400, 76200, t.Accent)
            + Placeholder(4, "Title", "<p:ph type=\"ctrTitle\"/>", $"<a:xfrm><a:off x=\"{Margin + 228600}\" y=\"2514600\"/><a:ext cx=\"{Width - 2 * Margin - 228600}\" cy=\"1371600\"/></a:xfrm>",
                Para(o.Title, t, 4000, t.Ink, bold: true), "<a:bodyPr anchor=\"b\"><a:normAutofit/></a:bodyPr>")
            + Placeholder(5, "Subtitle", "<p:ph type=\"subTitle\" idx=\"1\"/>", $"<a:xfrm><a:off x=\"{Margin + 228600}\" y=\"3962400\"/><a:ext cx=\"{Width - 2 * Margin - 228600}\" cy=\"1371600\"/></a:xfrm>",
                sub, "<a:bodyPr anchor=\"t\"><a:normAutofit/></a:bodyPr>")
            + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>";
    }

    private static string ContentSlide(SlideOutline s, SlidesTheme t, int number, int count, (long W, long H, string Rel)? picture)
    {
        const long top = 457200, titleH = 914400;
        var bodyTop = top + titleH + 228600;
        var bodyH = Height - bodyTop - 685800;
        var full = Width - 2 * Margin;
        var textW = picture != null ? full / 2 - 152400 : full;
        var bullet = $"<a:pPr marL=\"342900\" indent=\"-342900\"><a:spcBef><a:spcPts val=\"900\"/></a:spcBef><a:buClr><a:srgbClr val=\"{t.Accent}\"/></a:buClr><a:buFont typeface=\"Arial\"/><a:buChar char=\"•\"/></a:pPr>";
        var body = s.Bullets.Count == 0 ? Para("", t, 2000, t.Ink)
            : string.Concat(s.Bullets.Select(b => Para(b, t, picture != null ? 1800 : 2000, t.Ink, pPr: bullet)));
        var sb = new StringBuilder($"<p:sld {Ns}>{GroupStart}");
        sb.Append(Rect(2, "Accent bar", Margin - 228600, top + 182880, 76200, titleH - 365760, t.Accent));
        sb.Append(Placeholder(3, "Title", "<p:ph type=\"title\"/>", $"<a:xfrm><a:off x=\"{Margin}\" y=\"{top}\"/><a:ext cx=\"{full}\" cy=\"{titleH}\"/></a:xfrm>",
            Para(s.Title, t, 2800, t.Ink, bold: true), "<a:bodyPr anchor=\"ctr\"><a:normAutofit/></a:bodyPr>"));
        sb.Append(Placeholder(4, "Content", "<p:ph idx=\"1\"/>", $"<a:xfrm><a:off x=\"{Margin}\" y=\"{bodyTop}\"/><a:ext cx=\"{textW}\" cy=\"{bodyH}\"/></a:xfrm>",
            body, "<a:bodyPr><a:normAutofit/></a:bodyPr>"));
        var id = 5;
        if (picture is { } pic)
        {
            // Fit inside the right half, keeping the picture's shape.
            var boxX = Margin + full / 2 + 152400;
            var boxW = full / 2 - 152400;
            var boxH = bodyH;
            var scale = Math.Min((double)boxW / pic.W, (double)boxH / pic.H);
            var w = (long)(pic.W * scale);
            var h = (long)(pic.H * scale);
            var x = boxX + (boxW - w) / 2;
            var y = bodyTop + (boxH - h) / 2;
            sb.Append($"<p:pic><p:nvPicPr><p:cNvPr id=\"{id++}\" name=\"Screenshot\" descr=\"{Esc(s.Title)}\"/><p:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>"
                + $"<p:blipFill><a:blip r:embed=\"{pic.Rel}\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>"
                + $"<p:spPr>{Xfrm(x, y, w, h)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:ln w=\"9525\"><a:solidFill><a:srgbClr val=\"DADDE6\"/></a:solidFill></a:ln></p:spPr></p:pic>");
        }
        const long footY = 6858000 - 457200 - 228600;
        if (t.Footer.Length > 0)
            sb.Append(TextBox(id++, "Footer", Margin, footY, full - 1371600, 228600, Para(t.Footer, t, 1000, t.Secondary), "b"));
        sb.Append(TextBox(id++, "Page", Width - Margin - 1143000, footY, 1143000, 228600,
            Para($"{number} / {count}", t, 1000, t.Faint, pPr: "<a:pPr algn=\"r\"/>"), "b"));
        sb.Append("</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>");
        return sb.ToString();
    }

    private static string NotesSlide(string notes, SlidesTheme t)
    {
        var paragraphs = notes.Length == 0 ? Para("", t, 1200, "000000")
            : string.Concat(notes.Replace("\r\n", "\n").Split('\n').Select(line => Para(line, t, 1200, "000000")));
        return $"<p:notes {Ns}>{GroupStart}"
            + "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Slide Image\"/><p:cNvSpPr><a:spLocks noGrp=\"1\" noRot=\"1\" noChangeAspect=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"sldImg\"/></p:nvPr></p:nvSpPr><p:spPr/></p:sp>"
            + Placeholder(3, "Notes", "<p:ph type=\"body\" idx=\"1\"/>", "", paragraphs)
            + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:notes>";
    }

    private static string Levels(SlidesTheme t, int size, string color, bool bullets = false)
    {
        var sb = new StringBuilder();
        for (var level = 1; level <= 9; level++)
        {
            var mar = bullets ? $" marL=\"{342900 * level}\" indent=\"-342900\"" : $" marL=\"{457200 * (level - 1)}\"";
            var bu = bullets ? $"<a:buClr><a:srgbClr val=\"{t.Accent}\"/></a:buClr><a:buFont typeface=\"Arial\"/><a:buChar char=\"•\"/>" : "<a:buNone/>";
            var sz = bullets ? Math.Max(1200, size - 200 * (level - 1)) : size;
            sb.Append($"<a:lvl{level}pPr{mar} algn=\"l\" rtl=\"0\" eaLnBrk=\"1\" latinLnBrk=\"0\" hangingPunct=\"1\">{(bullets ? "<a:spcBef><a:spcPts val=\"900\"/></a:spcBef>" : "")}{bu}"
                + $"<a:defRPr sz=\"{sz}\" kern=\"1200\"><a:solidFill><a:srgbClr val=\"{color}\"/></a:solidFill>"
                + "<a:latin typeface=\"+mn-lt\"/><a:ea typeface=\"+mn-ea\"/><a:cs typeface=\"+mn-cs\"/></a:defRPr></a:lvl" + level + "pPr>");
        }
        return sb.ToString();
    }

    private static string Master(SlidesTheme t)
    {
        var full = Width - 2 * Margin;
        return $"<p:sldMaster {Ns}>"
            + $"<p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val=\"{t.Background}\"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>"
            + SpTree
            + Placeholder(2, "Title Placeholder", "<p:ph type=\"title\"/>", $"<a:xfrm><a:off x=\"{Margin}\" y=\"457200\"/><a:ext cx=\"{full}\" cy=\"914400\"/></a:xfrm>",
                Para("", t, 2800, t.Ink), "<a:bodyPr vert=\"horz\" anchor=\"ctr\"><a:normAutofit/></a:bodyPr>")
            + Placeholder(3, "Text Placeholder", "<p:ph type=\"body\" idx=\"1\"/>", $"<a:xfrm><a:off x=\"{Margin}\" y=\"1600200\"/><a:ext cx=\"{full}\" cy=\"4572000\"/></a:xfrm>",
                Para("", t, 2000, t.Ink), "<a:bodyPr vert=\"horz\"><a:normAutofit/></a:bodyPr>")
            + "</p:spTree></p:cSld>"
            + "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>"
            + "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/><p:sldLayoutId id=\"2147483650\" r:id=\"rId2\"/></p:sldLayoutIdLst>"
            + "<p:txStyles>"
            + $"<p:titleStyle><a:lvl1pPr algn=\"l\" rtl=\"0\" eaLnBrk=\"1\" latinLnBrk=\"0\" hangingPunct=\"1\"><a:lnSpc><a:spcPct val=\"90000\"/></a:lnSpc><a:spcBef><a:spcPct val=\"0\"/></a:spcBef><a:buNone/><a:defRPr sz=\"2800\" b=\"1\" kern=\"1200\"><a:solidFill><a:srgbClr val=\"{t.Ink}\"/></a:solidFill><a:latin typeface=\"+mj-lt\"/><a:ea typeface=\"+mj-ea\"/><a:cs typeface=\"+mj-cs\"/></a:defRPr></a:lvl1pPr></p:titleStyle>"
            + $"<p:bodyStyle>{Levels(t, 2000, t.Ink, bullets: true)}</p:bodyStyle>"
            + $"<p:otherStyle>{Levels(t, 1800, t.Ink)}</p:otherStyle>"
            + "</p:txStyles></p:sldMaster>";
    }

    private static string TitleLayout() =>
        $"<p:sldLayout {Ns} type=\"title\" preserve=\"1\"><p:cSld name=\"Title Slide\">" + SpTree
        + Placeholder(2, "Title 1", "<p:ph type=\"ctrTitle\"/>", "", "<a:p><a:endParaRPr lang=\"en-US\"/></a:p>")
        + Placeholder(3, "Subtitle 2", "<p:ph type=\"subTitle\" idx=\"1\"/>", "", "<a:p><a:endParaRPr lang=\"en-US\"/></a:p>")
        + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>";

    private static string ContentLayout() =>
        $"<p:sldLayout {Ns} type=\"obj\" preserve=\"1\"><p:cSld name=\"Title and Content\">" + SpTree
        + Placeholder(2, "Title 1", "<p:ph type=\"title\"/>", "", "<a:p><a:endParaRPr lang=\"en-US\"/></a:p>")
        + Placeholder(3, "Content Placeholder 2", "<p:ph idx=\"1\"/>", "", "<a:p><a:endParaRPr lang=\"en-US\"/></a:p>")
        + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>";

    private static string NotesMaster(SlidesTheme t) =>
        $"<p:notesMaster {Ns}><p:cSld>" + SpTree
        + "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Slide Image Placeholder\"/><p:cNvSpPr><a:spLocks noGrp=\"1\" noRot=\"1\" noChangeAspect=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"sldImg\" idx=\"2\"/></p:nvPr></p:nvSpPr>"
        + $"<p:spPr>{Xfrm(381000, 685800, 6096000, 3429000)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/><a:ln w=\"12700\"><a:solidFill><a:prstClr val=\"black\"/></a:solidFill></a:ln></p:spPr></p:sp>"
        + Placeholder(3, "Notes Placeholder", "<p:ph type=\"body\" sz=\"quarter\" idx=\"3\"/>", Xfrm(685800, 4400550, 5486400, 3600450),
            "<a:p><a:endParaRPr lang=\"en-US\"/></a:p>", "<a:bodyPr vert=\"horz\" lIns=\"91440\" tIns=\"45720\" rIns=\"91440\" bIns=\"45720\" rtlCol=\"0\"/>")
        + "</p:spTree></p:cSld>"
        + "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>"
        + $"<p:notesStyle>{Levels(t, 1200, "000000")}</p:notesStyle></p:notesMaster>";

    private static string Theme(SlidesTheme t, string name)
    {
        string Font(string tag) => $"<a:{tag}><a:latin typeface=\"{Esc(t.Latin)}\"/><a:ea typeface=\"{Esc(t.EastAsian)}\"/><a:cs typeface=\"{Esc(t.Latin)}\"/></a:{tag}>";
        string Solid(string clr) => $"<a:solidFill><a:schemeClr val=\"{clr}\"/></a:solidFill>";
        string Line(int w) => $"<a:ln w=\"{w}\" cap=\"flat\" cmpd=\"sng\" algn=\"ctr\">{Solid("phClr")}<a:prstDash val=\"solid\"/><a:miter lim=\"800000\"/></a:ln>";
        return $"<a:theme xmlns:a=\"{A}\" name=\"{Esc(name)}\"><a:themeElements>"
            + "<a:clrScheme name=\"HuiYi\">"
            + $"<a:dk1><a:srgbClr val=\"{t.Ink}\"/></a:dk1><a:lt1><a:srgbClr val=\"FFFFFF\"/></a:lt1>"
            + $"<a:dk2><a:srgbClr val=\"{t.Secondary}\"/></a:dk2><a:lt2><a:srgbClr val=\"{t.Background}\"/></a:lt2>"
            + $"<a:accent1><a:srgbClr val=\"{t.Accent}\"/></a:accent1><a:accent2><a:srgbClr val=\"22B07D\"/></a:accent2>"
            + "<a:accent3><a:srgbClr val=\"F2A93B\"/></a:accent3><a:accent4><a:srgbClr val=\"E5484D\"/></a:accent4>"
            + $"<a:accent5><a:srgbClr val=\"{t.Faint}\"/></a:accent5><a:accent6><a:srgbClr val=\"3AA0D8\"/></a:accent6>"
            + $"<a:hlink><a:srgbClr val=\"{t.Accent}\"/></a:hlink><a:folHlink><a:srgbClr val=\"7B61C9\"/></a:folHlink>"
            + "</a:clrScheme>"
            + $"<a:fontScheme name=\"HuiYi\">{Font("majorFont")}{Font("minorFont")}</a:fontScheme>"
            + "<a:fmtScheme name=\"HuiYi\">"
            + $"<a:fillStyleLst>{Solid("phClr")}{Solid("phClr")}{Solid("phClr")}</a:fillStyleLst>"
            + $"<a:lnStyleLst>{Line(6350)}{Line(12700)}{Line(19050)}</a:lnStyleLst>"
            + "<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>"
            + $"<a:bgFillStyleLst>{Solid("phClr")}{Solid("phClr")}{Solid("phClr")}</a:bgFillStyleLst>"
            + "</a:fmtScheme></a:themeElements><a:objectDefaults/><a:extraClrSchemeLst/></a:theme>";
    }

    /// A picture's kind and size in pixels from its header; null for a file that is neither PNG nor JPEG.
    internal static (PartTypeInfo Type, long Width, long Height)? ImageInfo(string file)
    {
        try
        {
            using var f = File.OpenRead(file);
            var head = new byte[Math.Min(f.Length, 512 * 1024)];
            f.ReadExactly(head);
            if (head.Length > 24 && head[0] == 0x89 && head[1] == 'P' && head[2] == 'N' && head[3] == 'G')
            {
                long w = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
                long h = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
                return w > 0 && h > 0 ? (ImagePartType.Png, w, h) : null;
            }
            if (head.Length > 4 && head[0] == 0xFF && head[1] == 0xD8)
            {
                var i = 2;
                while (i + 9 < head.Length)
                {
                    if (head[i] != 0xFF) { i++; continue; }
                    var marker = head[i + 1];
                    if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    {
                        long h = (head[i + 5] << 8) | head[i + 6];
                        long w = (head[i + 7] << 8) | head[i + 8];
                        return w > 0 && h > 0 ? (ImagePartType.Jpeg, w, h) : null;
                    }
                    if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; }
                    i += 2 + ((head[i + 2] << 8) | head[i + 3]);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
