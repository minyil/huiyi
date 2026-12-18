using HuiYi.Cli;
using HuiYi.Localization;
using HuiYi.Publishing;

namespace HuiYi.App;

/// 发布: finished notes and to-dos to Notion and Slack, by hand from the records window or by itself when a meeting's
/// final notes are written (the group's rule). It runs in the background and a failure never holds anything up: it shows
/// in the records window and as a toast.
public sealed partial class AppModel
{
    private PublishService? publisher;
    /// Failures of the last publish per meeting, in the interface language; kept only while the app runs.
    private readonly Dictionary<string, string> publishErrors = new();
    private readonly HashSet<string> publishing = new();

    public PublishService Publisher => publisher ??= new PublishService(() => Settings.Publish,
        new PublishLog(PublishLog.DefaultFile), AIKey.Read);

    PublishService? ICliApp.Publisher => Publisher;

    /// Raised on the UI thread when a meeting's publish state changed (started, done or failed).
    public event Action<string>? PublishChanged;

    public bool IsPublishing(string id) => publishing.Contains(id);

    public string? PublishError(string id) => publishErrors.GetValueOrDefault(id);

    public PublishRecord? PublishRecord(string id) => Publisher.Records.Get(id);

    /// The meeting as it is published, built on the UI thread from the store's copy.
    private PublishContent? PublishContentFor(string id)
    {
        if (Store.Snapshot(id) is not { } s) return null;
        var groupId = Store.GroupOf(id);
        var groupName = Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name;
        return PublishContent.From(s, Settings.SpeakerDisplay, groupName, Settings.TraditionalTranscriptOn);
    }

    /// Publishes a meeting in the background. Call on the UI thread; null when nothing was started (one is running, or
    /// nothing is set up for `targets`).
    public async Task<PublishOutcome?> PublishMeetingAsync(string id, PublishTargets targets, string? slackWebhookId)
    {
        if (targets == PublishTargets.None || publishing.Contains(id) || PublishContentFor(id) is not { } content) return null;
        publishing.Add(id);
        publishErrors.Remove(id);
        PublishChanged?.Invoke(id);
        PublishOutcome outcome;
        try
        {
            outcome = await Task.Run(() => Publisher.PublishAsync(content, targets, slackWebhookId));
        }
        catch (Exception e)
        {
            Log.Debug($"publish: failed {e.GetType().Name}");
            outcome = new PublishOutcome(null, false, [(targets, new PublishException("publish failed", 0, PublishFailure.Network))]);
        }
        finally
        {
            publishing.Remove(id);
        }
        if (!outcome.Ok)
        {
            var message = string.Join("；", outcome.Errors.Select(e => PublishMessage(e.Target, e.Error)));
            publishErrors[id] = message;
            Toast?.Invoke(L.F("发布失败：{0}", message));
        }
        PublishChanged?.Invoke(id);
        return outcome;
    }

    /// After the final notes: publish by the group's rule when it says so. Slack gets a meeting once by itself (notes
    /// written again later update the Notion page but don't post the card a second time).
    private void AutoPublish(string id)
    {
        if (IsListening && Store.LiveId == id) return;
        if (Store.Get(id) is not { EndedAt: not null }) return;
        var rule = Settings.Publish.RuleFor(Store.GroupOf(id));
        if (!rule.Auto || !rule.HasTarget) return;
        var targets = PublishTargets.None;
        if (rule.Notion) targets |= PublishTargets.Notion;
        if (!string.IsNullOrEmpty(rule.SlackWebhookId) && Publisher.Records.Get(id)?.SlackAt == null) targets |= PublishTargets.Slack;
        if (targets == PublishTargets.None) return;
        Log.Debug($"publish: auto {targets}");
        _ = PublishMeetingAsync(id, targets, rule.SlackWebhookId);
    }

    /// Why a publish failed, in the interface language.
    public static string PublishMessage(PublishTargets target, PublishException e)
    {
        var where = target == PublishTargets.Slack ? "Slack" : "Notion";
        var text = e.Failure switch
        {
            PublishFailure.NotSetUp => L.T("还没有在设置 › 发布 里配置"),
            PublishFailure.Unauthorized => L.T("令牌无效，请在设置 › 发布 里重新填写"),
            PublishFailure.NotFound => target == PublishTargets.Slack
                ? L.T("找不到这个 Webhook，请检查链接")
                : L.T("找不到页面或数据库，请确认已在 Notion 里把它连接到你的集成"),
            PublishFailure.RateLimited => L.T("请求太频繁，请稍后再试"),
            PublishFailure.Network => L.T("网络连接失败"),
            _ => L.F("服务返回错误（{0}）", e.Status),
        };
        return $"{where}：{text}";
    }
}
