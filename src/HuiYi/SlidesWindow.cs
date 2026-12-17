using HuiYi.Localization;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HuiYi.App;

/// 生成演示文稿: pick what the deck is for, wait for the AI's outline, then choose where the .pptx goes.
public sealed class SlidesWindow : Window
{
    private readonly AppModel model;
    private readonly string sessionId;
    private readonly SlidesEngine engine;
    private readonly List<(RadioButton Button, SlidesStyle Style)> styles = [];
    private readonly StackPanel progress;
    private readonly TextBlock error;
    private readonly Button generate;
    private CancellationTokenSource? running;

    public SlidesWindow(AppModel model, string sessionId)
    {
        this.model = model;
        this.sessionId = sessionId;
        engine = new SlidesEngine(model.Store);
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = System.Windows.Media.Brushes.Transparent;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
        UiText.Set(this, "Title", () => L.T("生成演示文稿"));

        var body = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
        body.Children.Add(UiText.Bind(new TextBlock { FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink,
            Margin = new Thickness(0, 0, 0, 4) }, ("Text", () => L.T("生成演示文稿"))));
        body.Children.Add(UiText.Bind(new TextBlock { FontSize = 12, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14) }, ("Text", () => L.T("AI 根据纪要和逐字稿写出幻灯片，含讲者备注和会中截图。"))));

        foreach (var (style, name, hint) in new[]
        {
            (SlidesStyle.Review, "会议回顾", "按议题回顾讨论、结论和下一步"),
            (SlidesStyle.Decision, "决策汇报", "先讲决定和需要支持的事，再讲依据与风险"),
            (SlidesStyle.External, "对外分享", "去掉人名和内部数字，适合发给外部"),
        })
        {
            var label = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
            label.Children.Add(UiText.Bind(new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink },
                ("Text", () => L.T(name))));
            label.Children.Add(UiText.Bind(new TextBlock { FontSize = 12, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0) }, ("Text", () => L.T(hint))));
            var radio = new RadioButton { GroupName = "slides-style", Content = label, IsChecked = style == SlidesStyle.Review,
                Margin = new Thickness(0, 0, 0, 10), VerticalContentAlignment = VerticalAlignment.Top };
            System.Windows.Automation.AutomationProperties.SetName(radio, L.T(name));
            styles.Add((radio, style));
            body.Children.Add(radio);
        }

        progress = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        progress.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Foreground = Theme.Primary,
            Background = Theme.Line, BorderThickness = new Thickness(0) });
        progress.Children.Add(UiText.Bind(new TextBlock { FontSize = 12, Foreground = Theme.Grey, Margin = new Thickness(0, 6, 0, 0) },
            ("Text", () => L.T("正在生成，通常需要半分钟左右…"))));
        body.Children.Add(progress);

        error = new TextBlock { Foreground = Theme.Warn, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0) };
        var cancel = UiText.Bind(new Button { IsCancel = true, Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 0, 8, 0) },
            ("Content", () => L.T("取消")));
        cancel.Click += (_, _) => Close();
        buttons.Children.Add(cancel);
        generate = UiText.Bind(new Button { IsDefault = true, Style = (Style)FindResource("PrimaryBtn") },
            ("Content", () => L.T("生成")));
        generate.Click += async (_, _) => await Generate();
        buttons.Children.Add(generate);
        body.Children.Add(buttons);

        Content = new Border
        {
            Background = Theme.Surface, BorderBrush = Theme.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Margin = new Thickness(12), Child = body,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 20, ShadowDepth = 3, Opacity = .16 }
        };
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        // Closing while the AI writes gives up on the reply.
        Closed += (_, _) => running?.Cancel();
    }

    private async Task Generate()
    {
        if (running != null) return;
        var style = styles.First(s => s.Button.IsChecked == true).Style;
        var language = model.Notes.Language();
        using var cts = new CancellationTokenSource();
        running = cts;
        SetBusy(true);
        SlidesOutline? outline = null;
        try
        {
            outline = await engine.GenerateOutlineAsync(model.SlidesAi, sessionId, style, language, cts.Token, model.Settings.SpeakerDisplay);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
        catch (AiException ex)
        {
            ShowError(ex.Failure switch
            {
                AiFailure.NoKey => L.T("还没有配置 AI 服务，请先到设置里添加。"),
                AiFailure.InvalidKey => L.T("AI 服务的 key 不可用，请到设置里检查。"),
                AiFailure.Forbidden => AiClient.FormatForbiddenError(ex.Detail),
                AiFailure.RateLimited => L.T("请求有点频繁，稍等几秒再试。"),
                AiFailure.Parse => L.T("AI 返回的内容无法读取，请再试一次。"),
                _ => L.T("这次没连上 AI 服务，请稍后再试。"),
            });
        }
        catch (InvalidOperationException)
        {
            ShowError(model.Store.Get(sessionId) == null ? L.T("会议不存在或已被删除") : L.T("这场会议还没有逐字稿，无法生成。"));
        }
        catch (OperationCanceledException ex)
        {
            Log.Debug($"slides: failed ({ex.GetType().Name})");
            ShowError(L.T("这次没连上 AI 服务，请稍后再试。"));
        }
        finally
        {
            running = null;
            if (IsLoaded) SetBusy(false);
        }
        if (outline == null || !IsLoaded) return;

        var session = model.Store.Snapshot(sessionId);
        if (session == null)
        {
            ShowError(L.T("会议不存在或已被删除"));
            return;
        }
        var dlg = new SaveFileDialog
        {
            FileName = SlidesEngine.FileName(session), Filter = L.T("演示文稿 (.pptx)") + "|*.pptx",
            DefaultExt = ".pptx", AddExtension = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            engine.Export(sessionId, outline, dlg.FileName, language);
            Native.Open(Path.GetDirectoryName(dlg.FileName)!);
            Close();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Log.Debug($"slides: export failed {e.GetType().Name}");
            ShowError(L.T("请检查文件是否正被占用，以及保存位置是否可写。"));
        }
    }

    private void SetBusy(bool busy)
    {
        progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        generate.IsEnabled = !busy;
        foreach (var (button, _) in styles) button.IsEnabled = !busy;
        if (busy) error.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        error.Text = message;
        error.Visibility = Visibility.Visible;
    }
}
