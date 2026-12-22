namespace FurtherAgent.Core;

// Older hosts advertise CanSend even when the only transport is thread/queue/add.
public static class CodexDirectInput
{
    public const string Required = "仅可查看历史。请在运行 Codex 的电脑更新 FurtherAgent，在设置中点“启动实时 Codex”，再重新打开会话。";

    public static bool Unavailable(AgentInfo? agent, SessionView? view) =>
        agent is { Id: "codex", DedicatedChat: false } && view is { CanSteer: false };

    public static SessionView Normalize(AgentInfo? agent, SessionView view)
    {
        if (!Unavailable(agent, view)) return view;
        return view with
        {
            Status = view.Status is "codexStatePending" or "queued" or "inputQueued" ? "readOnly" : view.Status,
            CanSend = false, CanStop = false, CanConfigure = false, TurnId = null,
            StatusDetail = Required, Prompts = []
        };
    }
}
