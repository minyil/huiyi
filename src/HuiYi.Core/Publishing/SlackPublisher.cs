using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HuiYi.Publishing;

/// Posts a short card about a meeting to a Slack channel through an Incoming Webhook (Block Kit): title, when and how
/// long, a few summary lines, the to-dos, and the Notion page when there is one.
public static partial class SlackPublisher
{
    public const int MaxTodos = 15;
    /// Slack's limits: a header's plain text, a section's text.
    private const int MaxHeader = 150, MaxSection = 3000;

    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// True for a link that looks like an Incoming Webhook (https://hooks.slack.com/…).
    public static bool IsWebhookUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
        && u.Host.EndsWith("slack.com", StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.Length > 1;

    public static JsonObject Payload(PublishContent c, string? notionUrl)
    {
        var blocks = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "header",
                ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = Cut(c.Title, MaxHeader), ["emoji"] = true },
            },
            new JsonObject
            {
                ["type"] = "context",
                ["elements"] = new JsonArray(new JsonObject
                {
                    ["type"] = "mrkdwn",
                    ["text"] = Escape(c.WhenLine() + (c.Group != null ? " · " + c.Group : "") + (c.Final ? "" : " · " + c.Label("会中草稿"))),
                }),
            },
        };
        var summary = SummaryLines(c);
        if (summary.Count > 0) blocks.Add(Section(string.Join("\n", summary.Select(l => "• " + Escape(l)))));
        if (c.Todos.Count > 0)
        {
            var sb = new StringBuilder($"*{c.Label("待办")}（{c.Todos.Count}）*");
            foreach (var t in c.Todos.Take(MaxTodos)) sb.Append('\n').Append(t.Done ? "☑ " : "☐ ").Append(Escape(t.Line()));
            if (c.Todos.Count > MaxTodos) sb.Append("\n" + c.Label($"…还有 {c.Todos.Count - MaxTodos} 项"));
            blocks.Add(Section(sb.ToString()));
        }
        if (notionUrl != null && MarkdownDoc.IsSafeHttpUrl(notionUrl))
            blocks.Add(Section($"<{notionUrl}|{c.Label("在 Notion 中查看完整纪要")}>"));
        return new JsonObject
        {
            // What notifications and clients without blocks show.
            ["text"] = Cut(c.Title, MaxHeader),
            ["blocks"] = blocks,
        };
    }

    [GeneratedRegex(@"(?<=[。！？!?；;])|\n+|(?<=\.)\s+")]
    private static partial Regex SentenceRx();

    /// Three to five lines: the summary's sentences, topped up with topic titles when it is short.
    public static List<string> SummaryLines(PublishContent c)
    {
        var lines = SentenceRx().Split(c.Summary).Select(s => s.Trim()).Where(s => s.Length > 0).Take(5).ToList();
        foreach (var t in c.Topics)
        {
            if (lines.Count >= 3) break;
            lines.Add($"{t.At} {t.Title}".Trim());
        }
        return lines;
    }

    public static async Task PostAsync(string webhookUrl, PublishContent c, string? notionUrl, HttpClient? http = null,
        CancellationToken ct = default)
    {
        if (!IsWebhookUrl(webhookUrl)) throw new PublishException("not a Slack webhook link", 0, PublishFailure.NotSetUp);
        var body = Payload(c, notionUrl).ToJsonString(Json.Options);
        HttpResponseMessage response;
        try
        {
            response = await (http ?? Shared).PostAsync(webhookUrl.Trim(), new StringContent(body, Encoding.UTF8, "application/json"), ct);
        }
        catch (HttpRequestException e)
        {
            Log.Debug($"publish: slack network {e.GetType().Name}");
            throw new PublishException("could not reach Slack", 0, PublishFailure.Network);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            // Slack answers with a short code ("invalid_payload", "no_service"); anything else is not repeated.
            var text = (await response.Content.ReadAsStringAsync(ct)).Trim();
            var code = Regex.IsMatch(text, "^[a-z_]{1,40}$") ? text : null;
            var status = (int)response.StatusCode;
            Log.Debug($"publish: slack {status} {code ?? "-"}");
            var failure = status switch
            {
                403 or 404 or 410 => PublishFailure.NotFound,
                429 => PublishFailure.RateLimited,
                _ => PublishFailure.Http,
            };
            throw new PublishException($"Slack refused the message ({status}{(code != null ? " " + code : "")})", status, failure);
        }
    }

    private static JsonObject Section(string mrkdwn) => new()
    {
        ["type"] = "section",
        ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = Cut(mrkdwn, MaxSection) },
    };

    /// Slack's mrkdwn escapes only these three.
    public static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
