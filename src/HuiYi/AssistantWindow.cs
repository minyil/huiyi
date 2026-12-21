using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using HuiYi.Agent;
using HuiYi.Localization;

namespace HuiYi.App;

/// 会议助手: the user says what they want and the AI service set in 设置 does it, with the actions of AgentAction. Each
/// action shows as a line while it runs; what matters is asked in AgentAskWindow, as for an assistant outside the app.
public sealed class AssistantWindow : Window
{
    private static readonly string[] Examples =
    [
        "总结我正在看的这场会议，列出待办和负责人",
        "找出这个月还没有纪要的会议，帮它们生成纪要",
        "上次提到预算的是哪场会？当时怎么说的？",
        "把这场会议做成演示文稿，存到我的文档文件夹",
    ];

    private readonly AppModel model;
    private readonly Func<string?> openMeeting;
    private readonly AgentTools tools;
    private readonly AgentChat chat;

    private readonly TextBlock meta = new() { FontSize = 12, Foreground = Theme.Grey, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button clearBtn;
    private readonly StackPanel thread = new() { Margin = new Thickness(20, 16, 20, 12) };
    private readonly ScrollViewer threadScroll;
    private readonly ScrollViewer emptyScroll;
    private readonly Border errorBar;
    private readonly TextBlock errorText = new() { Foreground = Theme.Danger, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox input;
    private readonly TextBlock placeholder;
    private readonly Ellipse modelDot = new() { Width = 6.5, Height = 6.5, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock modelLabel = new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
    private readonly Button sendBtn;

    /// The card of the reply being worked on: its action lines, by number, and what it is doing now.
    private StackPanel? stepList;
    private TextBlock? doing;
    private readonly Dictionary<int, (TextBlock Mark, TextBlock Text)> stepLines = [];
    private CancellationTokenSource? running;

    /// `openMeeting` gives the id of the meeting open in the records window, which 这场会议 means.
    public AssistantWindow(AppModel model, Func<string?> openMeeting)
    {
        this.model = model;
        this.openMeeting = openMeeting;
        tools = new AgentTools(model, Paths.Roaming);
        chat = new AgentChat(model.FinalAi, tools);

        Title = L.T("会议助手");
        Width = 600;
        Height = 700;
        MinWidth = 440;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.Ground;
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var root = new DockPanel();

        // Header: what this is and which meeting it takes 这场会议 for.
        var header = new DockPanel();
        clearBtn = new Button
        {
            Content = L.T("清空"), Style = Look("GhostBtn"), FontSize = 12, Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(12, 0, 0, 0), Visibility = Visibility.Collapsed, ToolTip = L.T("清空当前对话记录"),
        };
        clearBtn.Click += (_, _) => Clear();
        DockPanel.SetDock(clearBtn, Dock.Right);
        header.Children.Add(clearBtn);
        var badge = Badge(34, 10, 16);
        badge.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(badge, Dock.Left);
        header.Children.Add(badge);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = Title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink });
        titles.Children.Add(meta);
        header.Children.Add(titles);
        var headerBar = new Border
        {
            Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(20, 14, 20, 14), Child = header,
        };
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);

        // Composer.
        var bottom = new StackPanel { Margin = new Thickness(20, 8, 20, 16) };
        errorBar = new Border
        {
            Background = Theme.DangerSoft, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed, Child = errorText,
        };
        bottom.Children.Add(errorBar);
        placeholder = new TextBlock
        {
            Text = L.T("想让我做什么？例如：把上周的会议归到「项目 A」"), Foreground = Theme.Grey2, FontSize = 13.5, IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2), TextWrapping = TextWrapping.Wrap,
        };
        input = new TextBox
        {
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Theme.Ink, CaretBrush = Theme.Primary,
            FontSize = 13.5, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 110, Padding = new Thickness(0, 1, 0, 2),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        System.Windows.Automation.AutomationProperties.SetName(input, Title);
        input.TextChanged += (_, _) => UpdateInput();
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            if (running == null) _ = Send(input.Text);
        };
        var inputArea = new Grid { MinHeight = 36 };
        inputArea.Children.Add(placeholder);
        inputArea.Children.Add(input);
        sendBtn = new Button { Padding = new Thickness(16, 6, 16, 6), FontSize = 12.5, Cursor = Cursors.Hand };
        sendBtn.Click += (_, _) =>
        {
            if (running is { } run) run.Cancel();
            else _ = Send(input.Text);
        };
        DockPanel.SetDock(sendBtn, Dock.Right);
        var foot = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        foot.Children.Add(sendBtn);
        var chipRow = new StackPanel { Orientation = Orientation.Horizontal };
        chipRow.Children.Add(modelDot);
        chipRow.Children.Add(modelLabel);
        var chip = new Border
        {
            Background = Theme.Ground, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 3, 9, 3), Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = chipRow,
        };
        chip.MouseLeftButtonUp += (_, _) => (Application.Current as App)?.OpenSettingsTab(1);
        foot.Children.Add(chip);
        var composer = new StackPanel();
        composer.Children.Add(inputArea);
        composer.Children.Add(foot);
        var composerCard = new Border
        {
            Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(1.2), CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 10, 12, 10), Child = composer,
        };
        input.GotKeyboardFocus += (_, _) => composerCard.BorderBrush = Theme.Primary;
        input.LostKeyboardFocus += (_, _) => composerCard.BorderBrush = Theme.Line;
        bottom.Children.Add(composerCard);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        // Before the first message: what it is for, and a few things to try.
        var hello = new StackPanel { MaxWidth = 480, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 24, 24, 16) };
        var mark = Badge(52, 16, 24);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.Margin = new Thickness(0, 0, 0, 14);
        hello.Children.Add(mark);
        hello.Children.Add(new TextBlock
        {
            Text = L.T("说一声，我来操作会译"), FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
        });
        hello.Children.Add(new TextBlock
        {
            Text = L.T("查会议、整理分组、勾待办、生成纪要和演示文稿。删除、发布、录制和替换纪要前会先弹窗问你。"), FontSize = 12.5,
            Foreground = Theme.Grey, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 18),
        });
        foreach (var example in Examples)
        {
            var words = L.T(example);
            var b = new Button
            {
                Content = new TextBlock { Text = words, TextWrapping = TextWrapping.Wrap, FontSize = 13 }, Style = Look("Btn"),
                Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8), Cursor = Cursors.Hand,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            // Filled in, not sent: some of them change things.
            b.Click += (_, _) =>
            {
                input.Text = words;
                input.CaretIndex = words.Length;
                input.Focus();
            };
            hello.Children.Add(b);
        }
        emptyScroll = Scroll(new Grid { Children = { hello } });
        threadScroll = Scroll(thread);
        threadScroll.Visibility = Visibility.Collapsed;
        var center = new Grid();
        center.Children.Add(emptyScroll);
        center.Children.Add(threadScroll);
        root.Children.Add(center);
        Content = root;

        chat.Stepped += step => Dispatcher.BeginInvoke(() => ShowStep(step));
        model.Ai.Changed += AiChanged;
        model.AgentAsking += Asking;
        Activated += (_, _) => RefreshMeta();
        Closed += (_, _) =>
        {
            running?.Cancel();
            model.Ai.Changed -= AiChanged;
            model.AgentAsking -= Asking;
        };
        Loaded += (_, _) => input.Focus();
        RefreshMeta();
        RefreshAi();
    }

    private void AiChanged() => Dispatcher.BeginInvoke(RefreshAi);

    private void RefreshAi()
    {
        var ready = model.FinalAi.HasKey;
        modelDot.Fill = ready ? Theme.OnAir : Theme.Warn;
        modelLabel.Text = ready ? model.FinalAi.Describe : L.T("未配置 AI 服务 · 点击去设置");
        modelLabel.Foreground = ready ? Theme.Grey : Theme.Warn;
        UpdateInput();
    }

    private void RefreshMeta()
    {
        var s = openMeeting() is { } id ? model.Store.Get(id) : null;
        meta.Text = s == null ? L.T("没有打开会议") : L.F("正在看：{0}", s.DisplayTitle);
    }

    private void UpdateInput()
    {
        placeholder.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        sendBtn.Content = running != null ? L.T("停止") : L.T("发送 ↑");
        sendBtn.Style = Look(running != null ? "Btn" : "PrimaryBtn");
        sendBtn.IsEnabled = running != null || !string.IsNullOrWhiteSpace(input.Text);
        clearBtn.IsEnabled = running == null;
    }

    private void Clear()
    {
        if (running != null) return;
        chat.Clear();
        thread.Children.Clear();
        errorBar.Visibility = threadScroll.Visibility = clearBtn.Visibility = Visibility.Collapsed;
        emptyScroll.Visibility = Visibility.Visible;
        input.Focus();
    }

    private async Task Send(string raw)
    {
        var text = raw.Trim();
        if (running != null || text.Length == 0) return;
        if (!model.FinalAi.HasKey)
        {
            ShowError(L.T("请先配置 AI 大模型后再提问，点击下方「未配置 AI 服务」可直达设置。"));
            return;
        }
        using var run = new CancellationTokenSource();
        running = run;
        errorBar.Visibility = emptyScroll.Visibility = Visibility.Collapsed;
        threadScroll.Visibility = clearBtn.Visibility = Visibility.Visible;
        input.Text = "";
        UpdateInput();
        RefreshMeta();
        thread.Children.Add(new Border
        {
            Background = Theme.Primary, CornerRadius = new CornerRadius(16, 16, 4, 16), Padding = new Thickness(14, 9, 14, 9),
            Margin = new Thickness(72, 0, 0, 12), HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 13.5, LineHeight = 20, TextWrapping = TextWrapping.Wrap },
        });
        var card = StartReply();
        tools.AgentName = L.T("会议助手");
        var open = openMeeting() is { } id ? model.Store.Get(id) : null;
        var live = model.Store.LiveId is { } liveId ? model.Store.Get(liveId) : null;
        var view = new AgentView(open?.Id, open?.DisplayTitle, live?.Id, live?.DisplayTitle);
        try
        {
            var answer = await Task.Run(() => chat.Send(text, view, run.Token));
            FinishReply(card, answer == null ? L.T("这件事步骤太多，我先停在这里。要继续的话，跟我说「继续」。")
                : answer.Length == 0 ? L.T("好了。") : answer);
        }
        catch (OperationCanceledException)
        {
            FinishReply(card, L.T("已停止。停止前做完的操作不会撤销。"));
        }
        catch (AiException e)
        {
            FinishReply(card, null);
            ShowError(Explain(e));
            if (input.Text.Length == 0) input.Text = text;
        }
        catch (Exception e)
        {
            Log.Debug($"agent: chat failed ({e.GetType().Name})");
            FinishReply(card, null);
            ShowError(L.T("回答失败，请稍后再试。"));
        }
        finally
        {
            running = null;
            UpdateInput();
            input.Focus();
        }
    }

    private static string Explain(AiException e) => e.Failure switch
    {
        AiFailure.InvalidKey => L.T("AI 服务的 key 不可用，请到设置里检查。"),
        AiFailure.Forbidden => AiClient.FormatForbiddenError(e.Detail),
        AiFailure.RateLimited => L.T("请求有点频繁，稍等几秒再试。"),
        AiFailure.Timeout => L.T("AI 太久没有回应，请再试一次，或换一个更快的模型。"),
        AiFailure.Http when e.StatusCode is 400 or 404 or 422 => L.T("这个模型可能不支持工具调用，请在设置里换一个模型。"),
        _ => L.T("这次没连上 AI 服务，请稍后再试。"),
    };

    private void ShowError(string message)
    {
        errorText.Text = message;
        errorBar.Visibility = Visibility.Visible;
    }

    /// A card for the reply, showing that it is being worked on.
    private StackPanel StartReply()
    {
        stepLines.Clear();
        stepList = new StackPanel();
        doing = new TextBlock { Text = L.T("正在思考…"), FontSize = 12.5, Foreground = Theme.Grey };
        var box = new StackPanel();
        box.Children.Add(stepList);
        box.Children.Add(doing);
        box.Children.Add(new ProgressBar
        {
            IsIndeterminate = true, Height = 3, BorderThickness = new Thickness(0), Background = Theme.PrimarySoft, Foreground = Theme.Primary,
            Margin = new Thickness(0, 10, 0, 2),
        });
        thread.Children.Add(new Border
        {
            Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(1), Padding = new Thickness(15, 12, 15, 13),
            CornerRadius = new CornerRadius(14, 14, 14, 4), Margin = new Thickness(0, 0, 32, 14), Child = box,
        });
        threadScroll.ScrollToEnd();
        return box;
    }

    /// The answer takes the place of the progress, under the actions taken. No answer and no actions leave no card.
    private void FinishReply(StackPanel box, string? answer)
    {
        while (box.Children.Count > 1) box.Children.RemoveAt(1);
        doing = null;
        if (answer == null)
        {
            if (stepLines.Count == 0 && box.Parent is UIElement card) thread.Children.Remove(card);
            return;
        }
        var body = new TextBox
        {
            Text = answer, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Theme.Ink,
            FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0),
            Margin = new Thickness(0, stepLines.Count > 0 ? 8 : 0, 0, 0),
        };
        TextBlock.SetLineHeight(body, 22);
        box.Children.Add(body);
        var copy = new Button
        {
            Content = L.T("复制"), Style = Look("GhostBtn"), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(-8, 6, 0, -4),
            FontSize = 11.5, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left,
        };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetDataObject(answer, true); copy.Content = L.T("✓ 已复制"); }
            catch (System.Runtime.InteropServices.ExternalException) { } // another program holds the clipboard
        };
        box.Children.Add(copy);
        threadScroll.ScrollToEnd();
    }

    private void ShowStep(AgentStep step)
    {
        if (stepList == null) return;
        if (!stepLines.TryGetValue(step.Number, out var line))
        {
            line = (new TextBlock { Width = 18, FontSize = 12.5 }, new TextBlock { FontSize = 12.5, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap });
            stepLines[step.Number] = line;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            row.Children.Add(line.Mark);
            row.Children.Add(line.Text);
            stepList.Children.Add(row);
        }
        line.Text.Text = ActionName(step.Action);
        (line.Mark.Text, line.Mark.Foreground) = step.Done switch
        {
            null => ("…", Theme.Primary),
            true => ("✓", Theme.OnAir),
            false => ("✕", Theme.Danger),
        };
        // The reason is for the model, in English; here it helps when something doesn't work.
        line.Text.ToolTip = step.Error;
        threadScroll.ScrollToEnd();
    }

    /// A question is on screen, in its own window at the bottom right: say so, as the user may be looking here.
    private void Asking(bool open)
    {
        if (doing != null) doing.Text = open ? L.T("等你在右下角的窗口确认…") : L.T("正在思考…");
    }

    internal static string ActionName(string action) => action switch
    {
        "list_meetings" => L.T("查看会议列表"),
        "get_meeting" => L.T("查看会议信息"),
        "read_transcript" => L.T("读逐字稿"),
        "read_notes" => L.T("读纪要"),
        "search_transcripts" => L.T("搜索逐字稿"),
        "list_todos" => L.T("查看待办"),
        "list_groups" => L.T("查看分组"),
        "list_templates" => L.T("查看纪要模板"),
        "get_status" => L.T("查看会译状态"),
        "ask_meetings" => L.T("追问会议内容"),
        "translate_text" => L.T("翻译文字"),
        "rename_meeting" => L.T("修改会议标题"),
        "move_meetings" => L.T("移动会议到分组"),
        "archive_meetings" => L.T("归档会议"),
        "restore_meetings" => L.T("恢复会议"),
        "set_todo_done" => L.T("更新待办"),
        "create_group" => L.T("新建会议分组"),
        "rename_group" => L.T("修改分组名称"),
        "delete_group" => L.T("删除空分组"),
        "import_media" => L.T("导入音视频"),
        "make_slides" => L.T("制作演示文稿"),
        "generate_notes" => L.T("生成会议纪要"),
        "start_recording" => L.T("开始录制会议"),
        "stop_recording" => L.T("结束录制会议"),
        "publish_meeting" => L.T("发布会议纪要"),
        "delete_meetings" => L.T("删除会议记录"),
        _ => action,
    };

    private static Style Look(string key) => (Style)Application.Current.FindResource(key);

    private static ScrollViewer Scroll(UIElement content) => new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = content,
    };

    private static Border Badge(double size, double radius, double glyph) => new()
    {
        Width = size, Height = size, CornerRadius = new CornerRadius(radius), Background = Theme.PrimarySoft,
        Child = new TextBlock
        {
            Text = "✦", FontSize = glyph, Foreground = Theme.Primary, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    /// A conversation as it looks after a few actions, for `--snapshot`.
    internal static AssistantWindow ForSnapshot(AppModel model, string? open)
    {
        var w = new AssistantWindow(model, () => open);
        w.emptyScroll.Visibility = Visibility.Collapsed;
        w.threadScroll.Visibility = w.clearBtn.Visibility = Visibility.Visible;
        var card = w.StartReply();
        w.ShowStep(new AgentStep(1, "list_meetings", true));
        w.ShowStep(new AgentStep(2, "generate_notes", true));
        w.ShowStep(new AgentStep(3, "delete_meetings", false, "the user declined"));
        w.FinishReply(card, "已经生成纪要。删除没有进行，因为你选择了拒绝。");
        return w;
    }
}
