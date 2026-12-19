using System.Text.Json.Nodes;
using FurtherAgent.Core;

internal static class CodexRecoveryChecks
{
    public static void Run(Action<bool, string> check)
    {
        const string reused = "Your access token could not be refreshed because your refresh token was already used. Please log out and sign in again.";
        string login = CodexRecovery.ErrorText(Json.Node(new { message = reused, codex_error_info = "unauthorized" }));
        check(login.Contains("已被使用") && login.Contains("重新登录") &&
            CodexRecovery.ErrorText(Json.Node(new { error = new { code = "refresh_token_reused" } })) == login,
            "Lite distinguishes refresh token reuse from generic 401 in both native error formats");
        check(CodexRecovery.ErrorText(Json.Node(new { code = "context_length_exceeded" })).Contains("上下文") &&
            CodexRecovery.ErrorText(Json.Node(new { code = "unsupported_model" })).Contains("模型") &&
            CodexRecovery.ErrorText(Json.Node(new { httpStatusCode = 503 })).Contains("503"),
            "context, model and HTTP failures retain distinct explanations");
        check(CodexRecovery.ErrorText(Json.Node("provider offline, url: https://private.example/path")) == "provider offline" &&
            !CodexRecovery.ErrorText(Json.Node("failure\nX-Api-Key: private")).Contains("private") &&
            CodexRecovery.ErrorText(Json.Node("unexpected failure\nmore private detail")) == "unexpected failure",
            "unrecognized error keeps a useful first line but drops headers and request URLs");
        check(CodexRecovery.ErrorText(Json.Node(new { codexErrorInfo = new { httpConnectionFailed = new { httpStatusCode = 401 } } })).Contains("登录") &&
            CodexRecovery.ErrorText(Json.Node(new { codex_error_info = new { http_connection_failed = new { http_status_code = 403 } } })).Contains("权限"),
            "structured CLI status codes get actionable login or permission guidance");
        check(CodexRecovery.ErrorText(Json.Node(new { message = "request timed out" })).Contains("网络") &&
            !CodexRecovery.ErrorText(Json.Node(new { message = "connection closed Authorization: Bearer sample" })).Contains("sample"),
            "network failures explain where to check and credential-bearing details are not forwarded");
        check(AgentIndicator.From(true, false, new SessionView("legacy", "legacy", "", "systemError", null, [], [])).Label == "执行异常",
            "legacy host systemError is recognized directly by controllers");
        var state = JsonNode.Parse("""{"id":"thread","title":"test","cwd":"C:/test","threadRuntimeStatus":{"type":"systemError"},"turns":[{"turnId":"old","status":"inProgress","items":[]},{"turnId":"failed","status":"failed","error":{"message":"capacity","codexErrorInfo":"serverOverloaded"},"items":[{"type":"error","message":"capacity","errorInfo":"serverOverloaded","willRetry":false}]}]}""")!;
        var view = CodexDesktopAdapter.ToView(state);
        check(view.Status == "error" && view.TurnId is null && view.Messages.Any(m => m.Role == "系统" && m.Text.Contains("容量拥堵")), "terminal capacity error is visible and old running history does not block recovery");
        check(view.Prompts.Single().Kind == CodexRecovery.Kind && CodexMessageSubmission.Build(view, CodexRecovery.ContinueText).Method == "thread-follower-start-turn", "explicit recovery starts a new turn rather than steering a failed turn");
        check(CodexRecovery.CanReplaceLiteChat(view with { CanStop = false }) &&
            !CodexRecovery.CanReplaceLiteChat(view with { Status = "active" }) &&
            !CodexRecovery.CanReplaceLiteChat(view with { PendingMessages = 1 }) &&
            !CodexRecovery.CanReplaceLiteChat(view with { Prompts = [.. view.Prompts, new("permission", "approval", "", "", null)] }),
            "optional recovery allows a new Lite conversation but active tasks, queued messages and approvals block reset");
        state["turns"]![1]!["error"]!["codexErrorInfo"] = "usageLimitExceeded";
        check(CodexDesktopAdapter.ToView(state).Prompts.Single().Detail.Contains("等待额度恢复"), "quota exhaustion explains waiting or switching models");
        state["turns"]![1]!["status"] = "inProgress";
        state["threadRuntimeStatus"]!["type"] = "active";
        check(CodexDesktopAdapter.ToView(state).Prompts.Count == 0, "running automatic retry offers no duplicate manual recovery");
        state["turns"]![1]!["status"] = "completed";
        state["threadRuntimeStatus"]!["type"] = "idle";
        check(CodexDesktopAdapter.ToView(state).Prompts.Count == 0, "completed turn offers no stale recovery");
        state["turns"]![1]!["status"] = "failed";
        state["turns"]![1]!["error"]!["codexErrorInfo"] = "other";
        check(CodexDesktopAdapter.ToView(state).Prompts.Count == 0, "unrecognized failures do not receive a guessed recovery action");
    }
}
