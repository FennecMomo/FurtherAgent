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
        if (obj?["error"] is JsonObject nested && obj["message"] is null) obj = nested;
        var info = obj?["errorInfo"] ?? obj?["codexErrorInfo"] ?? obj?["codex_error_info"] ?? obj?["code"];
        string code = CodexDesktopAdapter.Text(info);
        string message = CodexDesktopAdapter.Text(obj?["message"] ?? error as JsonValue).Trim();
        // CLI errors may include a request URL, headers and trace identifiers.
        // Use a short actionable explanation instead of transporting those details.
        string http = CodexDesktopAdapter.Text(obj?["httpStatusCode"] ?? obj?["http_status_code"]);
        if (http.Length == 0 && info is JsonObject fields)
        {
            foreach (var field in fields.Select(f => f.Value).OfType<JsonObject>().Prepend(fields))
            {
                http = CodexDesktopAdapter.Text(field["httpStatusCode"] ?? field["http_status_code"]);
                if (http.Length > 0) break;
            }
        }
        bool Has(string fragment) => message.Contains(fragment, StringComparison.OrdinalIgnoreCase);
        if (code == "refresh_token_reused" || Has("refresh_token_reused") || Has("refresh token was already used") ||
            Has("refresh token has already been used"))
            return "Codex 登录过期，续期凭据已被使用。请在电脑上重新登录 Codex 后再试。";
        if (code is "token_expired" or "refresh_token_expired" or "refresh_token_revoked" ||
            Has("token has expired") || Has("token could not be refreshed") || Has("refresh token was revoked"))
            return "Codex 登录已过期，无法自动续期。请在电脑上重新登录 Codex 后再试。";
        if (http == "401" || Has("401 Unauthorized"))
            return "Codex 登录失效或尚未登录（HTTP 401）。请在电脑上检查 Codex 登录后再发送。";
        if (code == "unauthorized" || Has("missing bearer") || Has("not logged in"))
            return "Codex 登录失效或尚未登录。请在接入端电脑上检查此会话使用的账号，完成登录后再发送。";
        if (http == "403" || Has("403 Forbidden"))
            return "模型服务拒绝了请求（HTTP 403）。请检查账号权限、模型可用性和接入端的网络。";
        if (code != "usageLimitExceeded" && (http == "429" || Has("429 Too Many Requests")))
            return "模型请求受到限制（HTTP 429）。请检查额度，或稍后再试。";
        if (code is "requestTimeout" or "responseStreamDisconnected" || Has("timed out") || Has("request timeout") || Has("stream disconnected"))
            return "接入端与模型服务的连接超时或中断。请检查电脑网络，核对已有回复后再继续。";
        if (code is "contextWindowExceeded" or "context_length_exceeded" || Has("exceeds the context window") || Has("context length exceeded"))
            return "会话内容超过模型的上下文上限。请缩短消息或新建对话后再试。";
        if (code is "model_not_found" or "unsupported_model" || Has("model is not supported") || Has("model is not available"))
            return "所选模型不可用或当前账号无权使用。请在模型设置中选择其他可用模型。";
        string hint = code switch
        {
            "usageLimitExceeded" => "模型使用额度已达上限。请等待额度恢复，或在模型设置中选择仍可用的模型，再手动继续任务。",
            "rateLimitExceeded" => "模型请求速率已达上限。可以稍后手动继续，或切换可用模型。",
            "serverOverloaded" => "模型服务容量拥堵，当前请求未能完成。可以稍后手动继续，或切换可用模型。",
            "policyCapacityUnavailable" or "flexUnavailable" => "模型服务容量受限，当前请求未能完成。可以稍后手动继续，或切换可用模型。",
            _ => ""
        };
        if (hint.Length > 0) return hint;
        if (Has("authorization") || Has("bearer ") || Has("token=") || Has("_token") || Has("token:") || Has("token\"") ||
            Has("access token") || Has("refresh token") || Has("api_key") || Has("api-key") || Has("api key") ||
            Has("apikey") || Has("sk-") || Has("cookie") || Has("password") || Has("secret") || Has("eyJ"))
            return "模型请求失败。请在接入端电脑上检查登录和服务配置。";
        // Diagnostic trailers can contain request addresses, private headers and identifiers.
        foreach (var marker in new[] { "\n", "\r", "https://", "http://", "wss://", "ws://", "url:", "request id:", "request_id:", "cf-ray:", "headers:" })
            if (message.IndexOf(marker, StringComparison.OrdinalIgnoreCase) is int pos && pos >= 0)
                message = message[..pos].TrimEnd(' ', ',', ';', '，');
        if (message.Length == 0 && http.Length == 3 && http.All(char.IsAsciiDigit))
            return $"模型服务返回 HTTP {http}。请检查服务状态和账号权限。";
        if (message.Length <= 512) return message;
        return message[..(char.IsHighSurrogate(message[511]) ? 511 : 512)] + "…";
    }
    internal static string TurnDetail(JsonNode? turn)
    {
        if (turn is not JsonObject || CodexDesktopAdapter.Text(turn["status"]) is "completed" or "interrupted") return "";
        string reason = ErrorText(turn["error"]);
        if (reason.Length > 0) return reason;
        return ErrorText((turn["items"] as JsonArray)?.LastOrDefault(i =>
            i is JsonObject && CodexDesktopAdapter.Text(i["type"]) == "error" && i["willRetry"]?.ToString() != "true"));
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
