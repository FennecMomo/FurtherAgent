using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

public static class CodexRecovery
{
    public const string Kind = "codex/recoverTurn";
    // A recovery suggestion is an optional new turn. It is not an outstanding
    // tool approval and must not force a user to submit another model request.
    public static bool CanReplaceLiteChat(SessionView view) =>
        view.Status is "idle" or "error" && view.CanStop != true && string.IsNullOrEmpty(view.TurnId) &&
        view.PendingMessages is null or 0 && view.Prompts.All(prompt => prompt.Kind == Kind);
    public const string ContinueText = "请接着完成刚才因模型服务限制而中断的任务，先核对已有结果，避免重复执行已经完成的操作。";
    public static string ErrorText(JsonNode? error)
    {
        if (error is null) return "";
        var obj = error as JsonObject;
        var info = obj?["errorInfo"] ?? obj?["codexErrorInfo"] ?? obj?["codex_error_info"];
        string code = CodexDesktopAdapter.Text(info);
        string message = CodexDesktopAdapter.Text(obj?["message"] ?? error as JsonValue).Trim();
        // CLI errors may include a request URL, headers and trace identifiers.
        // Use a short actionable explanation instead of transporting those details.
        string http = "";
        if (info is JsonObject fields)
        {
            foreach (var field in fields.Select(f => f.Value).OfType<JsonObject>().Prepend(fields))
            {
                http = CodexDesktopAdapter.Text(field["httpStatusCode"] ?? field["http_status_code"]);
                if (http.Length > 0) break;
            }
        }
        bool Has(string fragment) => message.Contains(fragment, StringComparison.OrdinalIgnoreCase);
        if (http == "401" || code == "unauthorized" || Has("401 Unauthorized") || Has("missing bearer") || Has("not logged in"))
            return "Codex 登录失效或尚未登录。请在接入端电脑上检查此会话使用的账号，完成登录后再发送。";
        if (http == "403" || Has("403 Forbidden"))
            return "模型服务拒绝了请求。请检查账号权限、模型可用性和接入端的网络。";
        if (code != "usageLimitExceeded" && (http == "429" || Has("429 Too Many Requests")))
            return "模型请求受到限制。请检查额度，或稍后再试。";
        if (code is "requestTimeout" or "responseStreamDisconnected" || Has("timed out") || Has("request timeout") || Has("stream disconnected"))
            return "接入端与模型服务的连接超时或中断。请检查电脑网络，核对已有回复后再继续。";
        string hint = code switch
        {
            "usageLimitExceeded" => "模型使用额度已达上限。请等待额度恢复，或在模型设置中选择仍可用的模型，再手动继续任务。",
            "rateLimitExceeded" => "模型请求速率已达上限。可以稍后手动继续，或切换可用模型。",
            "serverOverloaded" => "模型服务容量拥堵，当前请求未能完成。可以稍后手动继续，或切换可用模型。",
            "policyCapacityUnavailable" or "flexUnavailable" => "模型服务容量受限，当前请求未能完成。可以稍后手动继续，或切换可用模型。",
            _ => ""
        };
        if (hint.Length > 0) return hint;
        if (Has("authorization:") || Has("bearer ") || Has("token=") || Has("api_key") || Has("sk-"))
            return "模型请求失败。请在接入端电脑上检查登录和服务配置。";
        if (message.Length <= 512) return message;
        return message[..(char.IsHighSurrogate(message[511]) ? 511 : 512)] + "…";
    }
    internal static string TurnDetail(JsonNode? turn)
    {
        if (turn is not JsonObject || CodexDesktopAdapter.Text(turn["status"]) is "completed" or "interrupted") return "";
        return ErrorText(turn["error"] ?? (turn["items"] as JsonArray)?.LastOrDefault(i =>
            i is JsonObject && CodexDesktopAdapter.Text(i["type"]) == "error"));
    }
    public static PendingPrompt? Pending(JsonNode? latest, string runtime)
    {
        if (latest is null || runtime == "active" || CodexDesktopAdapter.Text(latest["status"]) != "failed") return null;
        var error = latest["error"] ?? (latest["items"] as JsonArray)?.LastOrDefault(i => CodexDesktopAdapter.Text(i?["type"]) == "error");
        if (error is not JsonObject) return null;
        string code = CodexDesktopAdapter.Text(error["codexErrorInfo"] ?? error["errorInfo"] ?? error["codex_error_info"]);
        string id = CodexDesktopAdapter.Text(latest["turnId"] ?? latest["id"]);
        bool usageLimit = code is "usageLimitExceeded" or "rateLimitExceeded";
        if (id.Length == 0 || (!usageLimit && code is not ("serverOverloaded" or "policyCapacityUnavailable" or "flexUnavailable"))) return null;
        return new("codex-recovery:" + id, Kind, usageLimit ? "模型额度已用尽" : "模型服务拥堵",
            ErrorText(error) + "\n继续会发送一条继续任务的消息，开始新一轮；不会自动重放原始请求。", null);
    }
}
