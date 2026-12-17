using System.Text.Json;

namespace HuiYi.Publishing;

/// What was published for one meeting (publish.json in the data folder; kept apart from session.json, whose format
/// stays Cicada's).
public sealed class PublishRecord
{
    public string? NotionPageId { get; set; }
    public string? NotionUrl { get; set; }
    public DateTime? NotionAt { get; set; }
    public DateTime? SlackAt { get; set; }
}

/// publish.json: meeting id → PublishRecord. Thread-safe.
public sealed class PublishLog(string file)
{
    private readonly object gate = new();
    private Dictionary<string, PublishRecord>? records;

    public static string DefaultFile => Path.Combine(Paths.Roaming, "publish.json");

    public PublishRecord? Get(string sessionId)
    {
        lock (gate)
        {
            return Load().TryGetValue(sessionId, out var r) ? Copy(r) : null;
        }
    }

    public void Update(string sessionId, Action<PublishRecord> change)
    {
        lock (gate)
        {
            var all = Load();
            if (!all.TryGetValue(sessionId, out var r)) all[sessionId] = r = new PublishRecord();
            change(r);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var temp = file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(all, Json.Options));
                File.Move(temp, file, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"publish: log save failed {e.GetType().Name}");
            }
        }
    }

    private Dictionary<string, PublishRecord> Load()
    {
        if (records != null) return records;
        try
        {
            if (File.Exists(file))
                records = JsonSerializer.Deserialize<Dictionary<string, PublishRecord>>(File.ReadAllText(file), Json.Options);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug($"publish: log unreadable {e.GetType().Name}");
        }
        return records ??= new();
    }

    private static PublishRecord Copy(PublishRecord r) => new()
    {
        NotionPageId = r.NotionPageId, NotionUrl = r.NotionUrl, NotionAt = r.NotionAt, SlackAt = r.SlackAt,
    };
}

/// What one publish did: the Notion link when it went there, whether Slack got it, and the failures (by target).
public sealed record PublishOutcome(string? NotionUrl, bool SlackSent, IReadOnlyList<(PublishTargets Target, PublishException Error)> Errors)
{
    public bool Ok => Errors.Count == 0;
}

/// Publishes a meeting to the places asked for, reading the token and webhook links from the key store, and notes
/// what went where in the PublishLog. Notion goes first, so the Slack card can link to the page.
public sealed class PublishService(Func<PublishSettings> settings, PublishLog log, Func<string, string?> readKey, HttpClient? http = null)
{
    public PublishLog Records { get; } = log;

    /// True when `targets` can be published to with the settings and keys there are.
    public bool CanPublish(PublishTargets targets, string? slackWebhookId = null)
    {
        var s = settings();
        if (targets.HasFlag(PublishTargets.Notion) && (s.NotionDatabaseId == null || readKey(PublishKeys.Notion) == null)) return false;
        if (targets.HasFlag(PublishTargets.Slack) && SlackUrl(s, slackWebhookId) == null) return false;
        return targets != PublishTargets.None;
    }

    /// The places a meeting in `groupId` goes by its rule, or, with no rule target, every place that is set up.
    public (PublishTargets Targets, string? SlackWebhookId) DefaultTargets(string? groupId)
    {
        var s = settings();
        var rule = s.RuleFor(groupId);
        if (rule.HasTarget)
            return ((rule.Notion ? PublishTargets.Notion : 0) | (string.IsNullOrEmpty(rule.SlackWebhookId) ? 0 : PublishTargets.Slack),
                rule.SlackWebhookId);
        var targets = PublishTargets.None;
        if (CanPublish(PublishTargets.Notion)) targets |= PublishTargets.Notion;
        var first = s.SlackWebhooks.FirstOrDefault(w => readKey(PublishKeys.Slack(w.Id)) != null);
        if (first != null) targets |= PublishTargets.Slack;
        return (targets, first?.Id);
    }

    public async Task<PublishOutcome> PublishAsync(PublishContent content, PublishTargets targets, string? slackWebhookId,
        CancellationToken ct = default)
    {
        var s = settings();
        var errors = new List<(PublishTargets, PublishException)>();
        string? notionUrl = null;
        if (targets.HasFlag(PublishTargets.Notion))
        {
            try
            {
                var token = readKey(PublishKeys.Notion);
                if (token == null || string.IsNullOrEmpty(s.NotionDatabaseId))
                    throw new PublishException("Notion is not set up", 0, PublishFailure.NotSetUp);
                var (pageId, url) = await new NotionPublisher(token, http).PublishAsync(s.NotionDatabaseId, content, ct);
                notionUrl = url;
                Records.Update(content.Id, r =>
                {
                    r.NotionPageId = pageId;
                    r.NotionUrl = url;
                    r.NotionAt = DateTime.UtcNow;
                });
                Log.Debug("publish: notion ok");
            }
            catch (PublishException e)
            {
                errors.Add((PublishTargets.Notion, e));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                errors.Add((PublishTargets.Notion, TimedOut("Notion")));
            }
        }
        var slackSent = false;
        if (targets.HasFlag(PublishTargets.Slack))
        {
            try
            {
                var url = SlackUrl(s, slackWebhookId) ?? throw new PublishException("Slack is not set up", 0, PublishFailure.NotSetUp);
                await SlackPublisher.PostAsync(url, content, notionUrl ?? Records.Get(content.Id)?.NotionUrl, http, ct);
                Records.Update(content.Id, r => r.SlackAt = DateTime.UtcNow);
                slackSent = true;
                Log.Debug("publish: slack ok");
            }
            catch (PublishException e)
            {
                errors.Add((PublishTargets.Slack, e));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                errors.Add((PublishTargets.Slack, TimedOut("Slack")));
            }
        }
        return new PublishOutcome(notionUrl, slackSent, errors);
    }

    /// An HTTP request's own timeout (not the caller giving up).
    private static PublishException TimedOut(string service)
    {
        Log.Debug($"publish: {service.ToLowerInvariant()} timed out");
        return new PublishException($"{service} timed out", 0, PublishFailure.Network);
    }

    /// The webhook link for `id`, or for the only/first webhook with a link when `id` is null.
    private string? SlackUrl(PublishSettings s, string? id)
    {
        if (id != null) return s.Webhook(id) != null ? readKey(PublishKeys.Slack(id)) : null;
        return s.SlackWebhooks.Select(w => readKey(PublishKeys.Slack(w.Id))).FirstOrDefault(u => u != null);
    }
}
