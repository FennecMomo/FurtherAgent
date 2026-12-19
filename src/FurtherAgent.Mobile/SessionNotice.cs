using FurtherAgent.Core;

namespace FurtherAgent.Mobile;

// Keep status independent of the chat transcript. A refresh must not add a
// duplicate system message, trigger a model turn, or disturb the reading window.
public sealed record SessionNotice(string Summary, string Detail)
{
    public static bool IsFailure(string status) => status is "error" or "failed" or "systemError";

    public static SessionNotice? For(SessionView? view, AgentInfo? agent)
    {
        if (view is null) return null;
        string detail = view.StatusDetail?.Trim() ?? "";
        if (view.Status is "active" or "running" or "inProgress" or "in_progress")
            return detail.StartsWith("正在重试", StringComparison.Ordinal) ? new("模型连接中断，正在重试", detail) : null;
        if (view.Status == "readOnly")
            return new("当前对话只读", detail.Length == 0 ? "请从原入口继续操作。" : detail);
        if (!IsFailure(view.Status)) return null;
        return Failure(detail, agent);
    }

    public static SessionNotice Failure(string? reason, AgentInfo? agent)
    {
        string detail = reason?.Trim() ?? "";
        if (agent?.Id == "codex")
        {
            // Older hosts can still return the original CLI error string.
            detail = CodexRecovery.ErrorText(Json.Node(detail));
            if (detail.Contains("登录") && agent.DedicatedChat)
                detail += "\n\n手机与接入端的配对仍然有效，无需更换授权码。";
        }
        if (detail.Length == 0)
            return new("执行异常，接入端没有返回原因", "请刷新状态，核对电脑上的任务记录。刷新不会重新发送消息。");
        string summary = detail.Split(['。', '\n', '\r'], 2)[0].Trim();
        if (summary.Length == 0) summary = "此次任务未完成";
        if (summary.Length > 64) summary = summary[..(char.IsHighSurrogate(summary[63]) ? 63 : 64)] + "…";
        return new(summary, detail);
    }
}
