using FurtherAgent.Core;
using FurtherAgent.Mobile;

namespace FurtherAgent.AndroidApp;

public sealed partial class MainPage
{
    // Keep the Android WebView attached throughout settings changes. Detaching it
    // during navigation can crash the native RenderThread on older WebViews.
    private void CloseModelPanel()
    {
        if (session.Busy) return;
        modelPanel.IsVisible = false;
        modelPanel.Content = null;
        chatLayer.InputTransparent = false;
    }

    private void ShowModelPanel(MobileSession session, AgentSettings settings)
    {
        var close = Ui.Button("取消", () => { CloseModelPanel(); return Task.CompletedTask; });
        var reload = Ui.Button("刷新", async () =>
        {
            try { ShowModelPanel(session, await session.GetSettingsAsync()); }
            catch (Exception ex) { await DisplayAlertAsync("读取失败", ex.Message, "知道了"); }
        });
        var heading = Ui.Text("模型与会话设置", 18, true);
        heading.VerticalTextAlignment = TextAlignment.Center;
        Ui.TextTheme(heading);
        var header = new Grid { Padding = new Thickness(12, 8), ColumnSpacing = 8,
            ColumnDefinitions = [new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto)] };
        header.Add(close); header.Add(heading, 1); header.Add(reload, 2);
        var model = new Entry { Text = settings.Model, Placeholder = "模型 ID", IsEnabled = settings.CanChangeModel };
        var provider = new Entry { Text = settings.Provider, Placeholder = "提供商（可选）", IsEnabled = settings.CanChangeModel };
        var mode = new Picker { Title = "执行模式", ItemsSource = new[] { "Build", "Plan" }, SelectedIndex = settings.Mode == "plan" ? 1 : 0, IsEnabled = settings.CanChangeMode };
        var catalog = new Picker { Title = settings.CanChangeModel ? "选择远端可用模型" : "查看远端可用模型",
            ItemsSource = settings.Models.Select(m => m.Label + " · " + m.Provider).ToArray(), IsEnabled = settings.Models.Count > 0 };
        model.IsVisible = !settings.RequireModelSelection;
        provider.IsVisible = !settings.RequireModelSelection;
        provider.IsEnabled = settings.CanChangeModel;
        var reasoning = new Picker { Title = "思考强度", IsVisible = settings.CanChangeReasoning || !string.IsNullOrEmpty(settings.ReasoningEffort) };
        Button? save = null;
        bool CanApply() => (settings.CanChangeModel || settings.CanChangeMode || settings.CanChangeReasoning) &&
            (!settings.RequireModelSelection || !settings.CanChangeModel || catalog.SelectedIndex >= 0);
        void UpdateReasoning(string? preferred)
        {
            var selected = catalog.SelectedIndex >= 0 ? settings.Models[catalog.SelectedIndex] : null;
            List<string> efforts = settings.CanChangeReasoning ? selected?.ReasoningEfforts ?? [] : preferred is { Length: > 0 } ? [preferred] : [];
            reasoning.ItemsSource = efforts; reasoning.IsEnabled = settings.CanChangeReasoning && efforts.Count > 0;
            reasoning.SelectedItem = preferred is not null && efforts.Contains(preferred) ? preferred : selected?.DefaultReasoningEffort;
            if (reasoning.SelectedIndex < 0 && efforts.Count > 0) reasoning.SelectedIndex = 0;
        }
        catalog.SelectedIndexChanged += (_, _) =>
        {
            if (!settings.CanChangeModel || catalog.SelectedIndex < 0) return;
            var item = settings.Models[catalog.SelectedIndex]; model.Text = item.Id; provider.Text = item.Provider;
            UpdateReasoning(reasoning.SelectedItem as string);
            if (save is not null) save.IsEnabled = CanApply();
        };
        catalog.SelectedIndex = settings.Models.FindIndex(m => m.Id == settings.Model);
        UpdateReasoning(settings.ReasoningEffort);
        var note = Ui.Text(settings.Detail, 13);
        save = Ui.Button("应用到此会话", async () =>
        {
            if (!CanApply()) return;
            save!.IsEnabled = false;
            try
            {
                await session.ConfigureAsync(model.Text ?? "", provider.Text ?? "", mode.SelectedIndex == 1 ? "plan" : "default", reasoning.IsEnabled ? reasoning.SelectedItem as string : null);
                CloseModelPanel();
            }
            catch (Exception ex) { await DisplayAlertAsync("设置未完成", ex.Message, "知道了"); }
            finally { save.IsEnabled = CanApply(); }
        }, true);
        save.IsEnabled = CanApply();
        var stack = new VerticalStackLayout { Padding = new Thickness(20, 8, 20, 24), Spacing = 10 };
        void Field(string label, View control)
        {
            if (!control.IsVisible) return;
            stack.Add(Ui.Text(label, 13, true));
            stack.Add(control);
        }
        stack.Add(note);
        Field("模型", catalog);
        Field("模型 ID", model);
        Field("提供商", provider);
        Field("思考强度", reasoning);
        Field("执行模式", mode);
        stack.Add(save);
        stack.Add(Ui.Text(settings.Usage ?? "此接入端暂不提供套餐限额。", 13));
        if (settings.CanChangePermissions)
        {
            var permissionOptions = settings.PermissionOptions ?? (session.Agent?.Id == "codex" ? CodexPermissions.Values.Select((value, index) => new PermissionOption(value, CodexPermissions.Labels[index])).ToList() : []);
            var selectedPermission = permissionOptions.FirstOrDefault(option => option.Value == settings.Permission);
            var permissions = new Picker { Title = "会话权限", ItemsSource = permissionOptions.Select(option => option.Label).ToArray(),
                SelectedIndex = permissionOptions.FindIndex(option => option.Value == settings.Permission), IsEnabled = permissionOptions.Count > 0 };
            var permissionNote = Ui.Text("当前权限：" + (selectedPermission?.Label ?? settings.Permission ?? "未知") + "。空闲时修改，后续轮次生效。" + (string.IsNullOrEmpty(selectedPermission?.Description) ? "" : "\n" + selectedPermission.Description), 13);
            Button? applyPermissions = null;
            applyPermissions = Ui.Button("应用权限", async () =>
            {
                if (permissions.SelectedIndex < 0) return;
                applyPermissions!.IsEnabled = false;
                try { await session.ConfigurePermissionsAsync(permissionOptions[permissions.SelectedIndex].Value); CloseModelPanel(); }
                catch (Exception ex) { await DisplayAlertAsync("权限未修改", ex.Message, "知道了"); }
                finally { applyPermissions.IsEnabled = true; }
            });
            applyPermissions.IsEnabled = permissions.SelectedIndex >= 0;
            permissions.SelectedIndexChanged += (_, _) => applyPermissions.IsEnabled = permissions.SelectedIndex >= 0;
            stack.Add(new BoxView { Color = Ui.Muted, Opacity = 0.25, HeightRequest = 1, Margin = new Thickness(0, 10) });
            Field("会话权限", permissions);
            stack.Add(permissionNote);
            stack.Add(applyPermissions);
        }
        foreach (var label in stack.Children.OfType<Label>()) Ui.TextTheme(label);
        var panel = new Grid { RowDefinitions = [new(GridLength.Auto), new(GridLength.Star)] };
        panel.Add(header);
        panel.Add(new ScrollView { Content = stack }, 0, 1);
        modelPanel.Content = panel;
        chatLayer.InputTransparent = true;
        modelPanel.IsVisible = true;
    }
}
