using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using HuiYi.Cli;
using HuiYi.Localization;

namespace HuiYi.App;

/// The question an AI assistant's request puts to the user: which assistant, what it wants to do, to which meetings.
/// It sits at the bottom right without taking the focus, as it may come in the middle of a meeting. Only the 允许 button
/// says yes; closing it, or leaving it until the wait is over, says no.
public sealed class AgentAskWindow : Window
{
    private const int TitlesShown = 5;

    /// How long 允许 stays off after the window opens: it comes up by itself, and a click already on its way to
    /// something else must not land on it.
    private static readonly TimeSpan ClickGuard = TimeSpan.FromMilliseconds(800);

    /// True once the user clicked 允许.
    public bool Allowed { get; private set; }

    /// `hidden` keeps the window out of screen shares, like the live panel.
    public AgentAskWindow(AgentAsk ask, bool hidden)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        Title = L.T("AI 助手请求确认");

        var danger = ask.Kind is AgentAskKind.DeleteMeetings;
        var (question, detail) = Words(ask);

        var text = new StackPanel();
        text.Children.Add(new TextBlock
        {
            Text = Title, FontSize = 12, Foreground = danger ? Theme.Danger : Theme.Primary, FontWeight = FontWeights.SemiBold,
        });
        text.Children.Add(new TextBlock
        {
            Text = question, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        });
        if (ask.Titles.Count > 0)
        {
            var list = new StackPanel();
            foreach (var title in ask.Titles.Take(TitlesShown))
                list.Children.Add(new TextBlock
                {
                    Text = title, FontSize = 13, Foreground = Theme.Ink, ToolTip = title,
                    // An address is shown whole: what it carries is what the user decides about.
                    TextTrimming = ask.Kind == AgentAskKind.ImportLink ? TextTrimming.None : TextTrimming.CharacterEllipsis,
                    TextWrapping = ask.Kind == AgentAskKind.ImportLink ? TextWrapping.Wrap : TextWrapping.NoWrap, MaxHeight = 200,
                    Margin = new Thickness(0, 2, 0, 2),
                });
            if (ask.Titles.Count > TitlesShown)
                list.Children.Add(new TextBlock
                {
                    Text = L.F("还有 {0} 场", ask.Titles.Count - TitlesShown), FontSize = 12, Foreground = Theme.Grey,
                    Margin = new Thickness(0, 2, 0, 2),
                });
            text.Children.Add(new Border
            {
                Background = Theme.SurfaceRaised, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 8, 0, 0), Child = list,
            });
        }
        text.Children.Add(new TextBlock
        {
            Text = detail, FontSize = 12, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        });

        var deny = new Button
        {
            Content = L.T("拒绝"), Style = (Style)Application.Current.FindResource("Btn"), Padding = new Thickness(14, 5, 14, 5),
            FontSize = 12, Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand,
        };
        deny.Click += (_, _) => Close();
        var allow = new Button
        {
            Content = L.T("允许"), Style = (Style)Application.Current.FindResource(danger ? "DangerBtn" : "PrimaryBtn"),
            Padding = new Thickness(14, 5, 14, 5), FontSize = 12, Cursor = Cursors.Hand, IsEnabled = false,
        };
        allow.Click += (_, _) =>
        {
            Allowed = true;
            Close();
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(deny);
        buttons.Children.Add(allow);
        var foot = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        foot.Children.Add(buttons);
        foot.Children.Add(new TextBlock
        {
            Text = L.T("2 分钟内不回应视为拒绝"), FontSize = 11, Foreground = Theme.Faint, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 10, 0),
        });
        text.Children.Add(foot);

        Content = new Border
        {
            Width = 372, Background = Theme.Surface, BorderBrush = danger ? Theme.DangerBorder : Theme.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(14), Child = text,
            Effect = new DropShadowEffect { Color = Color.FromRgb(0x1E, 0x22, 0x35), Opacity = 0.16, BlurRadius = 20, ShadowDepth = 4 },
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000); // WS_EX_NOACTIVATE
            Native.SetCapturable(this, !hidden);
        };
        var guard = new DispatcherTimer { Interval = ClickGuard };
        guard.Tick += (_, _) =>
        {
            guard.Stop();
            allow.IsEnabled = true;
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 6;
            Top = area.Bottom - ActualHeight - 6;
            guard.Start();
        };
        Closed += (_, _) => guard.Stop();
    }

    /// The question and the line under it. Meeting titles are shown apart, as they are.
    private static (string Question, string Detail) Words(AgentAsk ask)
    {
        var who = ask.Agent ?? L.T("AI 助手");
        return ask.Kind switch
        {
            AgentAskKind.DeleteMeetings => (L.F("{0} 想删除 {1} 场会议", who, ask.Titles.Count), L.T("录音也会一起删除，无法恢复。")),
            AgentAskKind.StartListening => (L.F("{0} 想开始记录会议", who), L.T("允许后会立即开始收听这台电脑的声音。")),
            AgentAskKind.ResumeMeeting => (L.F("{0} 想接着记录这场会议", who), L.T("允许后会立即开始收听这台电脑的声音。")),
            AgentAskKind.StopListening => (L.F("{0} 想结束正在进行的会议", who), L.T("确认后将停止收听并保存本场记录。")),
            AgentAskKind.Publish => (L.F("{0} 想发布到 {1}", who, ask.Target), L.T("能看到那个页面或频道的人都会看到纪要和待办。")),
            AgentAskKind.ImportLink => (L.F("{0} 想从这个地址导入", who), L.T("会译会连到这个地址。不认识，或地址里带有会议内容，请拒绝。")),
            _ => (L.F("{0} 想重新生成纪要", who), L.T("现有的纪要会被替换。")),
        };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
