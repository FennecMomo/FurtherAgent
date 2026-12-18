using FurtherAgent.Core;

namespace FurtherAgent.Mobile;

// Keep status independent of the chat transcript. A refresh must not add a
// duplicate system message, trigger a model turn, or disturb the reading window.
public sealed record SessionNotice(string Summary, string Detail)
{
    public static SessionNotice? For(SessionView? view, AgentInfo? agent)
    {
        if (view is null) return null;
        string detail = view.StatusDetail?.Trim() ?? "";
        if (view.Status is "active" or "running" or "inProgress" or "in_progress")
            return detail.StartsWith("正在重试", StringComparison.Ordinal) ? new("模型连接中断，正在重试", detail) : null;
        if (view.Status == "readOnly")
            return new("当前对话只读", detail.Length == 0 ? "请从原入口继续操作。" : detail);
        if (view.Status is not ("error" or "failed" or "systemError")) return null;
        if (agent?.Id == "codex")
        {
            // Older hosts can still return the original CLI error string.
            detail = CodexRecovery.ErrorText(Json.Node(new { message = detail }));
            if (detail.Contains("登录"))
                return new("请在电脑上检查 Codex 登录", agent.DedicatedChat
                    ? "请检查电脑上 Lite 使用的 Codex CLI 是否已登录。手机配对仍然有效，无需更换授权码。"
                    : detail);
            if (detail.Contains("拒绝了请求")) return new("请检查账号和模型权限", detail);
            if (detail.Contains("网络")) return new("电脑与模型服务连接中断", detail);
            if (detail.Contains("额度") || detail.Contains("速率")) return new("模型额度或请求受限", detail);
        }
        return new("此次任务未完成", detail.Length > 0 ? detail : "接入端没有返回具体原因。请刷新会话，核对执行结果后再操作。");
    }
}
