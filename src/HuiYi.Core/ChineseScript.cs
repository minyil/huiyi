namespace HuiYi;

/// Chinese transcripts in Traditional characters. The recognizers write Simplified; readers of
/// Traditional get the same words in their own characters. Only the characters change, never the
/// words (设备 stays 設備, not 裝置): a transcript says what was said.
public static class ChineseScript
{
    private sealed record Table(Dictionary<string, string> Map, int Longest);

    private static readonly Lazy<Table> SimpToTrad = new(() =>
    {
        var map = new Dictionary<string, string>(54000, StringComparer.Ordinal);
        var longest = 1;
        using var stream = typeof(ChineseScript).Assembly.GetManifestResourceStream("HuiYi.s2t.txt");
        if (stream == null) return new Table(map, longest);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            map[line[..tab]] = line[(tab + 1)..];
            longest = Math.Max(longest, tab);
        }
        return new Table(map, longest);
    });

    public static bool IsChinese(string? lang) =>
        lang != null && (lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase) || lang.Equals("yue", StringComparison.OrdinalIgnoreCase));

    /// `text` in Traditional characters, the longest phrase first (发现 → 發現, 头发 → 頭髮).
    /// `keep`: words left as written (glossary terms, which the user spelled).
    public static string ToTraditional(string text, IEnumerable<string>? keep = null)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(c => c is >= '㐀' and <= '鿿')) return text;
        var kept = keep?.Where(k => k.Length > 0).OrderByDescending(k => k.Length).ToArray() ?? [];
        var (map, longest) = SimpToTrad.Value;
        var sb = new System.Text.StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (kept.FirstOrDefault(k => string.CompareOrdinal(text, i, k, 0, k.Length) == 0) is { } word)
            {
                sb.Append(word);
                i += word.Length;
                continue;
            }
            var size = Math.Min(longest, text.Length - i);
            for (; size > 0; size--)
            {
                if (!map.TryGetValue(text.Substring(i, size), out var trad)) continue;
                // A phrase must not swallow the start of a kept word.
                if (size > 1 && kept.Any(k => text.IndexOf(k, i, StringComparison.Ordinal) is var at && at > i && at < i + size)) continue;
                sb.Append(trad);
                break;
            }
            if (size == 0) sb.Append(text[i]);
            i += Math.Max(1, size);
        }
        return sb.ToString();
    }

    /// A recognized piece in Traditional characters, its glossary corrections still matching the text.
    public static (string Text, List<LineFix>? Fixes) ToTraditional(string text, IReadOnlyList<LineFix>? fixes) =>
        (ToTraditional(text, fixes?.Select(f => f.To)),
            fixes?.Select(f => new LineFix { From = ToTraditional(f.From), To = f.To }).ToList());

    /// A recorded meeting's Chinese in Traditional characters: title, transcript, Chinese
    /// translations and the cleaned transcript. Returns how many lines changed.
    public static int ToTraditional(Session session)
    {
        var changed = 0;
        var terms = session.Lines.SelectMany(l => l.Fixes ?? []).Select(f => f.To).Distinct().ToArray();
        session.Title = ToTraditional(session.Title ?? "", terms);
        foreach (var line in session.Lines)
        {
            var (src, dst) = (line.Src, line.Dst);
            if (IsChinese(line.SrcLang))
            {
                line.Src = ToTraditional(line.Src, terms);
                foreach (var f in line.Fixes ?? []) f.From = ToTraditional(f.From);
            }
            if (line.Dst != null && IsChinese(line.DstLang)) line.Dst = ToTraditional(line.Dst, terms);
            if (src != line.Src || dst != line.Dst) changed++;
        }
        var chinese = session.Lines.Where(l => IsChinese(l.SrcLang)).Select(l => l.Id).ToHashSet();
        foreach (var p in session.Cleaned?.Paragraphs ?? [])
        {
            // A Japanese paragraph shares characters with Simplified Chinese: leave it alone.
            if (!p.Lines.Any(chinese.Contains)) continue;
            p.Text = ToTraditional(p.Text, terms);
            foreach (var flag in p.Flags ?? []) flag.Text = ToTraditional(flag.Text, terms);
        }
        return changed;
    }
}
