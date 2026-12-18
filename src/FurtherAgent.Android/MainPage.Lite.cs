namespace FurtherAgent.AndroidApp;

public sealed partial class MainPage
{
    private static string LiteTitle(string path)
    {
        var name = path.TrimEnd('/', '\\').Split('/', '\\').Last();
        return name.Length > 0 ? name : path;
    }

    private async Task LiteSettingsAsync()
    {
        if (interactionBusy || connectingDevice || session.Busy || recognizingSpeech) return;
        var options = new List<string> { "连接管理" };
        if (session.Connected) options.Add("选择工作区");
        if (session.Connected && session.View is { Status: not "readOnly" })
            options.AddRange(["新建对话", "模型与思考强度"]);
        options.AddRange(["语音设置", "清理会话缓存", "检查更新"]);
        switch (await DisplayActionSheetAsync(session.View?.Cwd ?? "Lite 设置", "取消", null, options.ToArray()))
        {
            case "连接管理": await OpenConnectionAsync(); break;
            case "选择工作区": await ChooseLiteWorkspaceAsync(); break;
            case "新建对话":
                if (session.View is not { } view) break;
                if (PendingFiles.Count > 0)
                {
                    await DisplayAlertAsync("还有待发送附件", "附件只属于当前对话。请先发送，或点附件按钮从草稿移除，再新建对话。", "知道了");
                    break;
                }
                var owner = session;
                string note = string.IsNullOrEmpty(composer.Text) ? "" : "\n草稿文字会带到新对话，仍需手动发送。";
                if (await DisplayAlertAsync("新建对话",
                    $"将替换 {LiteTitle(view.Cwd)} 的当前对话。旧记录仍保留在电脑上，Lite 将不再显示。{note}", "新建", "取消")
                    && owner == session && owner.View?.Id == view.Id)
                    await Act(() => SwitchLiteAsync(view.Cwd, true));
                break;
            case "模型与思考强度": await SettingsAsync(); break;
            case "语音设置": await Navigation.PushAsync(new SpeechSettingsPage()); break;
            case "清理会话缓存": await Act(session.ClearCacheAsync); break;
            case "检查更新": await Navigation.PushAsync(new UpdatePage()); break;
        }
    }

    internal async Task ChooseLiteWorkspaceAsync()
    {
        await Act(async () =>
        {
            await session.RefreshWorkspacesAsync();
            var choices = session.Workspaces;
            var labels = choices.Select((w, i) => $"{i + 1}. {w.DisplayName}").ToArray();
            const string manual = "输入电脑上的目录路径…";
            var choice = await DisplayActionSheetAsync("选择工作区", "取消", null, [manual, .. labels]);
            int index = Array.IndexOf(labels, choice);
            string? path = choice == manual
                ? await DisplayPromptAsync("工作区目录", "输入电脑上已有目录的绝对路径", "打开", "取消", @"D:\Projects\Example")
                : index >= 0 ? choices[index].Path : null;
            if (!string.IsNullOrWhiteSpace(path)) await SwitchLiteAsync(path.Trim(), false);
        });
    }

    private async Task SwitchLiteAsync(string path, bool reset)
    {
        var owner = session;
        var previous = owner.View;
        string? draft = reset ? composer.Text : null;
        string oldKey = draftKey;
        SaveDraft();
        await owner.OpenLiteAsync(path, reset);
        if (owner != session || closed) return;
        OnChanged();
        if (!string.IsNullOrEmpty(draft) && previous is not null && owner.View is { } next &&
            previous.Cwd == next.Cwd && next.Id != previous.Id && draftKey.Length > 0 &&
            draftKey != oldKey && string.IsNullOrEmpty(composer.Text))
        {
            composer.Text = draft;
            if (Preferences.Get(oldKey, "") == draft) Preferences.Remove(oldKey);
        }
        SaveDraft();
    }
}
