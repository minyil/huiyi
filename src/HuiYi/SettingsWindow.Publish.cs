using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Publishing;

namespace HuiYi.App;

/// The 发布 page: the Notion token and database, the Slack webhooks, and where each group's meetings go. Built in code
/// beside the other pages. The token and webhook links go straight to the key store (AIKey `notion`, `slack-<id>`);
/// settings keep only the database id, the webhooks' names and the rules.
public partial class SettingsWindow
{
    private TabItem? publishTab;
    private PasswordBox? notionTokenBox;
    private TextBlock? notionTokenState;
    private TextBox? notionLinkBox;
    private TextBlock? notionState;
    private StackPanel? slackList;
    private TextBox? slackNameBox;
    private PasswordBox? slackUrlBox;
    private TextBlock? slackState;
    private StackPanel? rulesList;

    private PublishSettings Publish => model.Settings.Publish;

    private static T Loc<T>(T target, string property, Func<string> text) where T : DependencyObject =>
        UiText.Bind(target, (property, text));

    /// Adds the page before 通用 (the last one).
    private void BuildPublishPage()
    {
        var page = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        page.Children.Add(NotionPanel());
        page.Children.Add(SlackPanel());
        page.Children.Add(RulesPanel());
        publishTab = new TabItem
        {
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 14, 0, 0),
                Content = page,
            },
        };
        UiText.Set(publishTab, "Header", () => L.T("发布"));
        Pages.Items.Insert(Math.Max(0, Pages.Items.Count - 1), publishTab);
        RenderNotionState();
        RenderSlackList();
        RenderRules();
    }

    public void ShowPublishPage()
    {
        if (publishTab != null) Pages.SelectedItem = publishTab;
    }

    private Border Panel(string title, out StackPanel body)
    {
        body = new StackPanel();
        body.Children.Add(Loc(new TextBlock { Style = (Style)FindResource("Overline") }, "Text", () => L.T(title)));
        return new Border { Style = (Style)FindResource("Panel"), Child = body };
    }

    /// A label on the left and a control 310 wide on the right, like the XAML pages' rows.
    private static Grid Row(Func<string> label, FrameworkElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = Loc(new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), TextWrapping = TextWrapping.Wrap },
            "Text", label);
        grid.Children.Add(text);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private Button PublishButton(string text, RoutedEventHandler click, bool primary = false)
    {
        var b = new Button { Style = (Style)FindResource(primary ? "PrimaryBtn" : "Btn"), Margin = new Thickness(0, 0, 8, 0) };
        UiText.Set(b, "Content", () => L.T(text));
        b.Click += click;
        return b;
    }

    private TextBlock Helper(Func<string> text) =>
        Loc(new TextBlock { Style = (Style)FindResource("Helper"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) },
            "Text", text);

    private Border NotionPanel()
    {
        var panel = Panel("Notion", out var body);
        notionTokenBox = new PasswordBox { Width = 310 };
        notionTokenBox.LostFocus += (_, _) => SaveNotionToken();
        body.Children.Add(Row(() => L.T("集成令牌"), notionTokenBox));
        notionTokenState = Helper(() => "");
        body.Children.Add(notionTokenState);
        notionLinkBox = new TextBox { Width = 310 };
        body.Children.Add(Row(() => L.T("页面或数据库链接"), notionLinkBox));
        body.Children.Add(Helper(() => L.T("在 Notion 的「设置 › 集成」新建内部集成并复制令牌，再在页面的「⋯ › 连接」里加上它。填页面链接后点「建立数据库」，或填已有数据库的链接后点「使用此数据库」。")));
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(PublishButton("建立数据库", CreateNotionDatabase_Click, primary: true));
        buttons.Children.Add(PublishButton("使用此数据库", UseNotionDatabase_Click));
        buttons.Children.Add(PublishButton("测试", TestNotion_Click));
        body.Children.Add(buttons);
        notionState = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(notionState);
        return panel;
    }

    /// Saves what was typed into the token box (nothing typed keeps the saved token) and clears the box.
    private bool SaveNotionToken()
    {
        if (notionTokenBox?.Password.Trim() is not { Length: > 0 } token) return AIKey.Read(PublishKeys.Notion) != null;
        var saved = AIKey.Save(PublishKeys.Notion, token);
        notionTokenBox.Password = "";
        RenderNotionState();
        return saved;
    }

    private void RenderNotionState()
    {
        if (notionTokenState == null || notionState == null) return;
        var token = AIKey.Read(PublishKeys.Notion);
        UiText.Set(notionTokenState, "Text", () => token != null ? L.F("已保存 {0}", AIKey.Masked(token)) : L.T("还没有令牌"));
        var db = Publish.NotionDatabaseId;
        notionState.SetResourceReference(TextBlock.ForegroundProperty, db != null ? "Ink" : "Muted");
        UiText.Set(notionState, "Text", () => db != null ? L.F("会议写入数据库 {0}", db) : L.T("还没有选择数据库"));
    }

    private void NotionMessage(string message, bool ok)
    {
        if (notionState == null) return;
        notionState.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OnAir" : "Danger");
        notionState.Text = message;
    }

    /// Runs a Notion call with the saved token, the clicked button disabled meanwhile; failures show under the buttons.
    private async Task NotionCall(object sender, Func<NotionPublisher, Task<string>> work)
    {
        if (!SaveNotionToken() || AIKey.Read(PublishKeys.Notion) is not { } token)
        {
            NotionMessage(L.T("请先填写 Notion 集成令牌"), false);
            return;
        }
        var button = sender as Button;
        if (button != null) button.IsEnabled = false;
        NotionMessage(L.T("正在连接 Notion…"), true);
        try
        {
            var message = await Task.Run(() => work(new NotionPublisher(token)));
            NotionMessage(message, true);
        }
        catch (PublishException ex)
        {
            NotionMessage(AppModel.PublishMessage(PublishTargets.Notion, ex), false);
        }
        catch (OperationCanceledException)
        {
            NotionMessage(L.T("网络连接失败"), false);
        }
        finally
        {
            if (button != null) button.IsEnabled = true;
        }
    }

    private async void CreateNotionDatabase_Click(object sender, RoutedEventArgs e)
    {
        var link = notionLinkBox?.Text ?? "";
        if (NotionPublisher.ParseId(link) == null)
        {
            NotionMessage(L.T("请填写 Notion 页面链接"), false);
            return;
        }
        await NotionCall(sender, async n =>
        {
            var id = await n.CreateDatabaseAsync(link, model.Settings.TraditionalTranscriptOn);
            await Dispatcher.InvokeAsync(() =>
            {
                Publish.NotionDatabaseId = id;
                model.SaveSettings();
                notionLinkBox!.Text = "";
            });
            return L.T("已建立「会议记录」数据库");
        });
    }

    private async void UseNotionDatabase_Click(object sender, RoutedEventArgs e)
    {
        var link = notionLinkBox?.Text ?? "";
        if (NotionPublisher.ParseId(link) == null)
        {
            NotionMessage(L.T("请填写 Notion 数据库链接"), false);
            return;
        }
        await NotionCall(sender, async n =>
        {
            var id = await n.CheckDatabaseAsync(link);
            await Dispatcher.InvokeAsync(() =>
            {
                Publish.NotionDatabaseId = id;
                model.SaveSettings();
                notionLinkBox!.Text = "";
            });
            return L.T("已连接数据库，会议将写入这里");
        });
    }

    private async void TestNotion_Click(object sender, RoutedEventArgs e)
    {
        if (Publish.NotionDatabaseId is not { } db)
        {
            NotionMessage(L.T("还没有选择数据库"), false);
            return;
        }
        await NotionCall(sender, async n =>
        {
            await n.CheckDatabaseAsync(db);
            return L.T("连接正常");
        });
    }

    private Border SlackPanel()
    {
        var panel = Panel("Slack", out var body);
        slackList = new StackPanel();
        body.Children.Add(slackList);
        slackNameBox = new TextBox { Width = 310 };
        body.Children.Add(Row(() => L.T("频道名称"), slackNameBox));
        slackUrlBox = new PasswordBox { Width = 310 };
        body.Children.Add(Row(() => L.T("Webhook 链接"), slackUrlBox));
        body.Children.Add(Helper(() => L.T("在 Slack 应用的 Incoming Webhooks 里为频道生成链接（https://hooks.slack.com/…）。链接只存在本机的密钥库里。")));
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(PublishButton("添加", AddSlack_Click, primary: true));
        body.Children.Add(buttons);
        slackState = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        body.Children.Add(slackState);
        return panel;
    }

    private void SlackMessage(string message, bool ok)
    {
        if (slackState == null) return;
        slackState.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OnAir" : "Danger");
        slackState.Text = message;
        slackState.Visibility = Visibility.Visible;
    }

    private void RenderSlackList()
    {
        if (slackList == null) return;
        slackList.Children.Clear();
        if (Publish.SlackWebhooks.Count == 0)
        {
            slackList.Children.Add(Helper(() => L.T("还没有添加频道")));
            return;
        }
        foreach (var hook in Publish.SlackWebhooks)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            var test = PublishButton("测试", (s, _) => TestSlack(s, hook));
            var remove = PublishButton("删除", (_, _) => RemoveSlack(hook));
            remove.Margin = new Thickness(0);
            actions.Children.Add(test);
            actions.Children.Add(remove);
            row.Children.Add(actions);
            var hasUrl = AIKey.Read(PublishKeys.Slack(hook.Id)) != null;
            var name = hook.Name;
            row.Children.Add(Loc(new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                "Text", () => hasUrl ? name : L.F("{0}（缺少链接）", name)));
            slackList.Children.Add(row);
        }
    }

    private void AddSlack_Click(object sender, RoutedEventArgs e)
    {
        var name = slackNameBox?.Text.Trim() ?? "";
        var url = slackUrlBox?.Password.Trim() ?? "";
        if (name.Length == 0)
        {
            SlackMessage(L.T("请填写频道名称"), false);
            return;
        }
        if (!SlackPublisher.IsWebhookUrl(url))
        {
            SlackMessage(L.T("请填写 Slack Webhook 链接（https://hooks.slack.com/…）"), false);
            return;
        }
        var hook = new SlackWebhook { Id = Guid.NewGuid().ToString("N")[..12], Name = name };
        if (!AIKey.Save(PublishKeys.Slack(hook.Id), url))
        {
            SlackMessage(L.T("无法保存到密钥库"), false);
            return;
        }
        Publish.SlackWebhooks.Add(hook);
        model.SaveSettings();
        slackNameBox!.Text = "";
        slackUrlBox!.Password = "";
        SlackMessage(L.F("已添加 {0}", name), true);
        RenderSlackList();
        RenderRules();
    }

    private void RemoveSlack(SlackWebhook hook)
    {
        if (!Dialog.Confirm(this, L.T("删除频道"), L.F("不再发送到 {0}？", hook.Name))) return;
        Publish.SlackWebhooks.RemoveAll(w => w.Id == hook.Id);
        AIKey.Remove(PublishKeys.Slack(hook.Id));
        // Rules that posted there post nowhere now.
        foreach (var rule in Publish.Groups.Values.Append(Publish.Default))
            if (rule.SlackWebhookId == hook.Id) rule.SlackWebhookId = null;
        model.SaveSettings();
        if (slackState != null) slackState.Visibility = Visibility.Collapsed;
        RenderSlackList();
        RenderRules();
    }

    private async void TestSlack(object sender, SlackWebhook hook)
    {
        if (AIKey.Read(PublishKeys.Slack(hook.Id)) is not { } url)
        {
            SlackMessage(L.T("缺少 Webhook 链接，请删除后重新添加"), false);
            return;
        }
        var button = sender as Button;
        if (button != null) button.IsEnabled = false;
        var now = DateTime.Now;
        var content = new PublishContent
        {
            Id = "test",
            Title = L.F("{0} · 测试消息", Brand.Name),
            StartedLocal = now,
            DurationMinutes = 0,
            Speakers = [],
            Final = true,
            Traditional = model.Settings.TraditionalTranscriptOn,
            Summary = L.T("这个频道会收到会议纪要和待办。"),
        };
        try
        {
            await Task.Run(() => SlackPublisher.PostAsync(url, content, null));
            SlackMessage(L.F("已发送测试消息到 {0}", hook.Name), true);
        }
        catch (PublishException ex)
        {
            SlackMessage(AppModel.PublishMessage(PublishTargets.Slack, ex), false);
        }
        catch (OperationCanceledException)
        {
            SlackMessage(L.T("网络连接失败"), false);
        }
        finally
        {
            if (button != null) button.IsEnabled = true;
        }
    }

    private Border RulesPanel()
    {
        var panel = Panel("发布规则", out var body);
        body.Children.Add(Helper(() => L.T("每个分组可以单独设置发到哪里；勾选「自动」后，会议结束、纪要写好就会在后台发布，Slack 每场只自动发一次。")));
        rulesList = new StackPanel();
        body.Children.Add(rulesList);
        return panel;
    }

    private void RenderRules()
    {
        if (rulesList == null) return;
        rulesList.Children.Clear();
        rulesList.Children.Add(RuleRow(() => L.T("默认（未分组或未单独设置的会议）"), Publish.Default, own: null));
        foreach (var group in model.Store.Groups)
        {
            var groupId = group.Id;
            var name = group.Name;
            var has = Publish.Groups.TryGetValue(groupId, out var rule) && rule != null;
            rulesList.Children.Add(RuleRow(() => name, has ? rule! : new PublishRule(), own: (groupId, has)));
        }
    }

    /// One rule: Notion, a Slack channel, automatic. A group's row first has 「单独设置」; off, it follows the default.
    private FrameworkElement RuleRow(Func<string> label, PublishRule rule, (string GroupId, bool Has)? own)
    {
        var box = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
        var head = new DockPanel();
        box.Children.Add(head);
        var controls = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var notion = Loc(new CheckBox { IsChecked = rule.Notion, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center },
            "Content", () => "Notion");
        var slack = new ComboBox { Width = 180, Margin = new Thickness(0, 0, 16, 0) };
        var none = new ComboBoxItem { Tag = null };
        UiText.Set(none, "Content", () => L.T("不发 Slack"));
        slack.Items.Add(none);
        foreach (var hook in Publish.SlackWebhooks)
            slack.Items.Add(new ComboBoxItem { Tag = hook.Id, Content = hook.Name });
        slack.SelectedItem = slack.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == rule.SlackWebhookId) ?? none;
        var auto = Loc(new CheckBox { IsChecked = rule.Auto, VerticalAlignment = VerticalAlignment.Center }, "Content", () => L.T("自动"));
        controls.Children.Add(notion);
        controls.Children.Add(slack);
        controls.Children.Add(auto);
        box.Children.Add(controls);

        void Save()
        {
            rule.Notion = notion.IsChecked == true;
            rule.SlackWebhookId = (slack.SelectedItem as ComboBoxItem)?.Tag as string;
            rule.Auto = auto.IsChecked == true;
            model.SaveSettings();
        }
        notion.Checked += (_, _) => Save();
        notion.Unchecked += (_, _) => Save();
        auto.Checked += (_, _) => Save();
        auto.Unchecked += (_, _) => Save();
        slack.SelectionChanged += (_, _) => Save();

        if (own is { } g)
        {
            var separate = Loc(new CheckBox { IsChecked = g.Has, VerticalAlignment = VerticalAlignment.Center }, "Content", () => L.T("单独设置"));
            DockPanel.SetDock(separate, Dock.Right);
            head.Children.Add(separate);
            controls.IsEnabled = g.Has;
            separate.Checked += (_, _) =>
            {
                Publish.Groups[g.GroupId] = rule;
                controls.IsEnabled = true;
                Save();
            };
            separate.Unchecked += (_, _) =>
            {
                Publish.Groups.Remove(g.GroupId);
                controls.IsEnabled = false;
                model.SaveSettings();
            };
        }
        head.Children.Add(Loc(new TextBlock { FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis }, "Text", label));
        return box;
    }
}
