using HuiYi.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

/// The meeting's agenda for the 会中助理, opened from the live panel's 提示 tab. A normal window,
/// so typing works while the live panel itself never takes focus. Unfinished to-dos of earlier
/// meetings in the same group are shown below as 上次未完成: the coach already reads them.
public sealed class AgendaWindow : Window
{
    private readonly TextBox editor;

    public AgendaWindow(string agenda, IReadOnlyList<string> carried, Action<string> onSave)
    {
        Title = L.T("议程");
        Width = 480;
        Height = carried.Count > 0 ? 500 : 400;
        MinWidth = 380;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        Background = Theme.Ground;
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var root = new DockPanel();

        var header = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 13, 18, 13),
        };
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = L.T("这场会的议程"), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink });
        titles.Children.Add(new TextBlock
        {
            Text = L.T("贴上议程或想达成的目标，会中提示会围绕它来"),
            FontSize = 11.5, Foreground = Theme.Grey, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap,
        });
        header.Child = titles;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Buttons at the bottom.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(18, 0, 18, 14) };
        var cancel = new Button { Content = L.T("取消"), Style = (Style)Application.Current.FindResource("Btn"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 72 };
        cancel.Click += (_, _) => Close();
        var save = new Button { Content = L.T("保存"), Style = (Style)Application.Current.FindResource("PrimaryBtn"), MinWidth = 72 };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        if (carried.Count > 0)
        {
            var list = new StackPanel { Margin = new Thickness(18, 0, 18, 12) };
            list.Children.Add(new TextBlock
            {
                Text = L.T("上次未完成（同分组的会议，提示会参考）"), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Theme.Grey,
                Margin = new Thickness(0, 0, 0, 4),
            });
            foreach (var item in carried.Take(6))
                list.Children.Add(new TextBlock
                {
                    Text = "· " + item, FontSize = 12.5, Foreground = Theme.Ink, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 1),
                });
            if (carried.Count > 6)
                list.Children.Add(new TextBlock { Text = L.F("还有 {0} 项", carried.Count - 6), FontSize = 12, Foreground = Theme.Grey });
            DockPanel.SetDock(list, Dock.Bottom);
            root.Children.Add(list);
        }

        editor = new TextBox
        {
            Text = agenda,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Theme.Ink,
            FontSize = 13.5,
            Padding = new Thickness(2),
        };
        var card = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(18, 14, 18, 12),
            Child = editor,
        };
        editor.GotKeyboardFocus += (_, _) => card.BorderBrush = Theme.Primary;
        editor.LostKeyboardFocus += (_, _) => card.BorderBrush = Theme.Line;
        root.Children.Add(card);

        void Commit()
        {
            onSave(editor.Text);
            Close();
        }
        save.Click += (_, _) => Commit();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; Commit(); }
        };
        Loaded += (_, _) =>
        {
            editor.Focus();
            editor.CaretIndex = editor.Text.Length;
        };
        Content = root;
    }
}
