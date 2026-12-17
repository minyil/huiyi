using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;

namespace HuiYi.App;

/// 设置 › AI 服务 › 按用途分配: a service, model and backup per AI role (`AiRoles`).
public partial class SettingsWindow
{
    private sealed record RoleBoxes(ComboBox Service, ComboBox Model, ComboBox Backup, ComboBox BackupModel);

    private readonly Dictionary<AiRole, RoleBoxes> roleBoxes = [];
    /// Models each service listed (fetched once per window, when a model box first opens).
    private readonly Dictionary<string, List<string>> roleModels = [];

    private static string RoleName(AiRole role) => role switch
    {
        AiRole.Coach => L.T("会中助理"),
        AiRole.LiveNotes => L.T("会中纪要"),
        _ => L.T("会后整理"),
    };

    private static string RoleHint(AiRole role) => role switch
    {
        AiRole.Coach => L.T("开会时每一两分钟给出该追问的问题和提醒，选响应最快的模型。"),
        AiRole.LiveNotes => L.T("开会时大约每 45 秒更新一次纪要。"),
        _ => L.T("会议结束后的纪要、整理稿、追问和演示文稿，选最准的模型。"),
    };

    /// Rebuilt whenever the list of services changes.
    private void RenderRoles()
    {
        RolesPanel.Children.Clear();
        roleBoxes.Clear();
        var was = loading;
        loading = true;
        foreach (var role in AiRoles.All)
        {
            var title = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
            UiText.Set(title, "Text", () => RoleName(role));
            var hint = new TextBlock { Style = (Style)FindResource("Helper"), Margin = new Thickness(0, 0, 0, 4) };
            UiText.Set(hint, "Text", () => RoleHint(role));
            var boxes = new RoleBoxes(new ComboBox { Width = 190 }, ModelCombo(), new ComboBox { Width = 190 }, ModelCombo());
            roleBoxes[role] = boxes;
            RolesPanel.Children.Add(title);
            RolesPanel.Children.Add(hint);
            RolesPanel.Children.Add(RoleRow(() => L.T("使用"), boxes.Service, boxes.Model));
            RolesPanel.Children.Add(RoleRow(() => L.T("备用"), boxes.Backup, boxes.BackupModel));
            FillRole(role);
            boxes.Service.SelectionChanged += (_, _) => RoleServiceChanged(role, backup: false);
            boxes.Backup.SelectionChanged += (_, _) => RoleServiceChanged(role, backup: true);
            foreach (var (box, backup) in new[] { (boxes.Model, false), (boxes.BackupModel, true) })
            {
                box.DropDownOpened += async (_, _) => await LoadRoleModels(role, backup);
                box.SelectionChanged += (_, _) => { if (!loading) Dispatcher.BeginInvoke(() => SaveRole(role)); };
                box.LostKeyboardFocus += (_, _) => SaveRole(role);
            }
        }
        loading = was;
    }

    private static ComboBox ModelCombo() => new()
    {
        Width = 230, IsEditable = true, MaxDropDownHeight = 360, Margin = new Thickness(8, 0, 0, 0),
    };

    private DockPanel RoleRow(Func<string> label, ComboBox service, ComboBox modelBox)
    {
        var row = new DockPanel { Style = (Style)FindResource("Row") };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(service);
        right.Children.Add(modelBox);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        UiText.Set(text, "Text", label);
        row.Children.Add(text);
        return row;
    }

    private void FillRole(AiRole role)
    {
        var s = model.Settings;
        var b = roleBoxes[role];
        s.AiRoles.TryGetValue(AiRoles.Key(role), out var choice);
        var services = s.Providers.Select(p => (p.Id, $"{p.Name} · {p.Model}")).ToArray();
        Fill(b.Service, [("", L.T("跟随当前服务")), .. services], choice?.ProviderId ?? "");
        Fill(b.Backup, [("", L.T("不用备用")), .. services], choice?.FallbackProviderId ?? "");
        SetRoleModel(b.Model, ServiceFor(TagOf(b.Service), backup: false), choice?.Model);
        SetRoleModel(b.BackupModel, ServiceFor(TagOf(b.Backup), backup: true), choice?.FallbackModel);
    }

    /// The service a box names; "跟随当前服务" is the service in use, "不用备用" is none.
    private AiProvider? ServiceFor(string id, bool backup) =>
        id.Length > 0 ? model.Settings.Providers.FirstOrDefault(p => p.Id == id) : backup ? null : model.Settings.ActiveProvider();

    private void SetRoleModel(ComboBox box, AiProvider? service, string? chosen)
    {
        box.Items.Clear();
        box.IsEnabled = service != null;
        if (service == null) { box.Text = ""; return; }
        var list = roleModels.TryGetValue(service.Id, out var fetched) ? fetched : [.. service.Info.Models];
        foreach (var m in list.Prepend(service.Model).Distinct()) box.Items.Add(new ComboBoxItem { Content = m, Tag = m });
        box.Text = string.IsNullOrWhiteSpace(chosen) ? service.Model : chosen;
    }

    private void RoleServiceChanged(AiRole role, bool backup)
    {
        if (loading) return;
        var b = roleBoxes[role];
        var was = loading;
        loading = true;
        // Another service: start from its own model.
        if (backup) SetRoleModel(b.BackupModel, ServiceFor(TagOf(b.Backup), true), null);
        else SetRoleModel(b.Model, ServiceFor(TagOf(b.Service), false), null);
        loading = was;
        SaveRole(role);
    }

    private async Task LoadRoleModels(AiRole role, bool backup)
    {
        var b = roleBoxes[role];
        var box = backup ? b.BackupModel : b.Model;
        if (ServiceFor(TagOf(backup ? b.Backup : b.Service), backup) is not { } service || roleModels.ContainsKey(service.Id)) return;
        try
        {
            var list = await AiClient.ListModels(service);
            roleModels[service.Id] = list;
            var text = box.Text;
            var was = loading;
            loading = true;
            SetRoleModel(box, service, text);
            loading = was;
        }
        catch (Exception)
        {
            // Not every service lists its models; typing the name works the same.
            roleModels[service.Id] = [];
        }
    }

    private void SaveRole(AiRole role)
    {
        if (loading || !roleBoxes.TryGetValue(role, out var b)) return;
        var s = model.Settings;
        var key = AiRoles.Key(role);
        var main = ServiceFor(TagOf(b.Service), false);
        var backup = ServiceFor(TagOf(b.Backup), true);
        var choice = new AiRoleChoice
        {
            ProviderId = TagOf(b.Service) is { Length: > 0 } id ? id : null,
            Model = OtherModel(main, b.Model.Text),
            FallbackProviderId = backup?.Id,
            FallbackModel = OtherModel(backup, b.BackupModel.Text),
        };
        s.AiRoles.TryGetValue(key, out var old);
        if (old != null && old.ProviderId == choice.ProviderId && old.Model == choice.Model
            && old.FallbackProviderId == choice.FallbackProviderId && old.FallbackModel == choice.FallbackModel) return;
        if (old == null && choice.IsEmpty) return;
        if (choice.IsEmpty) s.AiRoles.Remove(key);
        else s.AiRoles[key] = choice;
        model.SaveSettings();
    }

    /// Only a model other than the service's own is kept, so editing the service later carries over.
    private static string? OtherModel(AiProvider? service, string text)
    {
        var m = text.Trim();
        return service == null || m.Length == 0 || m == service.Model ? null : m;
    }
}
