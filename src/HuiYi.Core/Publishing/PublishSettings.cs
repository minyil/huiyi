namespace HuiYi.Publishing;

/// Where finished notes go (settings.json › publish). Holds no secret: the Notion token is AIKey `notion`, and each Slack
/// webhook URL is AIKey `slack-<id>` (the URL itself is what lets anyone post to the channel).
public sealed class PublishSettings
{
    /// The Notion database meetings are written into (dashed id), made by 「建立数据库」 or pasted.
    public string? NotionDatabaseId { get; set; }

    private List<SlackWebhook> slackWebhooks = [];
    public List<SlackWebhook> SlackWebhooks
    {
        get => slackWebhooks;
        set => slackWebhooks = value ?? [];
    }

    private PublishRule defaultRule = new();
    /// For meetings in no group, and groups without a rule of their own.
    public PublishRule Default
    {
        get => defaultRule;
        set => defaultRule = value ?? new();
    }

    private Dictionary<string, PublishRule> groups = new();
    /// A group's own rule, by SessionGroup.Id.
    public Dictionary<string, PublishRule> Groups
    {
        get => groups;
        set => groups = value ?? new();
    }

    /// The rule a meeting in `groupId` (null: no group) follows.
    public PublishRule RuleFor(string? groupId) =>
        groupId != null && Groups.TryGetValue(groupId, out var rule) && rule != null ? rule : Default;

    public SlackWebhook? Webhook(string? id) => id == null ? null : SlackWebhooks.FirstOrDefault(w => w.Id == id);
}

/// One Slack Incoming Webhook: a name the user knows it by ("#会议记录"); its URL is in the key store.
public sealed class SlackWebhook
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// Where a meeting is published, and whether that happens by itself when its final notes are written.
public sealed class PublishRule
{
    public bool Notion { get; set; }
    /// The Slack webhook to post to; null posts nowhere.
    public string? SlackWebhookId { get; set; }
    public bool Auto { get; set; }

    public bool HasTarget => Notion || !string.IsNullOrEmpty(SlackWebhookId);
}

[Flags]
public enum PublishTargets { None = 0, Notion = 1, Slack = 2, All = Notion | Slack }

/// The key store ids publishing uses.
public static class PublishKeys
{
    public const string Notion = "notion";
    public static string Slack(string webhookId) => "slack-" + webhookId;
}
