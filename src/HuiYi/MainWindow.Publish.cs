using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HuiYi.Localization;
using HuiYi.Publishing;

namespace HuiYi.App;

/// 发布 ▾ beside 导出: the selected meeting to Notion or a Slack channel, and a line under the title saying where it went
/// (a click opens the Notion page) or why it didn't.
public partial class MainWindow
{
    private void OnPublishChanged(string id) => Dispatcher.BeginInvoke(() =>
    {
        if (id == selected) RenderPublishStatus(id);
    });

    private void Publish_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not Button button) return;
        var id = selected;
        var settings = model.Settings.Publish;
        var publisher = model.Publisher;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var busy = model.IsPublishing(id);

        var notion = UiText.Bind(new MenuItem(), ("Header", () => L.T("发布到 Notion")));
        notion.IsEnabled = !busy && publisher.CanPublish(PublishTargets.Notion);
        notion.Click += (_, _) => _ = model.PublishMeetingAsync(id, PublishTargets.Notion, null);
        menu.Items.Add(notion);

        foreach (var hook in settings.SlackWebhooks)
        {
            var hookId = hook.Id;
            var name = hook.Name;
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.F("发送到 Slack：{0}", name)));
            item.IsEnabled = !busy && publisher.CanPublish(PublishTargets.Slack, hookId);
            item.Click += (_, _) => _ = model.PublishMeetingAsync(id, PublishTargets.Slack, hookId);
            menu.Items.Add(item);
        }

        var (ruleTargets, ruleHook) = publisher.DefaultTargets(model.Store.GroupOf(id));
        if (ruleTargets == PublishTargets.All && publisher.CanPublish(ruleTargets, ruleHook))
        {
            var both = UiText.Bind(new MenuItem(), ("Header", () => L.T("按规则发布到 Notion 和 Slack")));
            both.IsEnabled = !busy;
            both.Click += (_, _) => _ = model.PublishMeetingAsync(id, ruleTargets, ruleHook);
            menu.Items.Add(both);
        }

        menu.Items.Add(new Separator());
        var setup = UiText.Bind(new MenuItem(), ("Header", () => L.T("发布设置…")));
        setup.Click += (_, _) => ((App)Application.Current).OpenPublishSettings();
        menu.Items.Add(setup);
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void RenderPublishStatus(string id)
    {
        var record = model.PublishRecord(id);
        var error = model.PublishError(id);
        if (model.IsPublishing(id))
        {
            PublishStatusText.Foreground = Theme.Grey2;
            PublishStatusText.Cursor = null;
            UiText.Set(PublishStatusText, "Text", () => L.T("正在发布…"));
        }
        else if (error != null)
        {
            PublishStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            PublishStatusText.Cursor = null;
            UiText.Set(PublishStatusText, "Text", () => L.F("发布失败：{0}", error));
        }
        else if (record?.NotionAt != null || record?.SlackAt != null)
        {
            var parts = new List<Func<string>>();
            if (record.NotionAt is { } n) parts.Add(() => L.F("已发布到 Notion（{0:M月d日 HH:mm}）", n.ToLocalTime()));
            if (record.SlackAt is { } sl) parts.Add(() => L.F("已发送到 Slack（{0:M月d日 HH:mm}）", sl.ToLocalTime()));
            var link = record.NotionUrl != null && MarkdownDoc.IsSafeHttpUrl(record.NotionUrl);
            PublishStatusText.SetResourceReference(TextBlock.ForegroundProperty, link ? "Primary" : "Muted");
            PublishStatusText.Cursor = link ? Cursors.Hand : null;
            UiText.Set(PublishStatusText, "Text", () => string.Join(" · ", parts.Select(p => p())));
        }
        else
        {
            PublishStatusText.Visibility = Visibility.Collapsed;
            return;
        }
        PublishStatusText.Visibility = Visibility.Visible;
    }

    private void PublishStatus_Click(object sender, MouseButtonEventArgs e)
    {
        if (selected == null || model.IsPublishing(selected) || model.PublishError(selected) != null) return;
        if (model.PublishRecord(selected)?.NotionUrl is { } url && MarkdownDoc.IsSafeHttpUrl(url)) Native.Open(url);
    }
}
