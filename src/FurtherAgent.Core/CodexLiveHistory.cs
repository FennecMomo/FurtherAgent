using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// A turn can contain thousands of tool results or inline images. A turn count
// is not a byte limit. Get the turn index first, then page its display items.
internal static class CodexLiveHistory
{
    public static async Task<JsonNode> ResumeAsync(ICodexMetadata server, string threadId, CancellationToken ct)
    {
        try
        {
            return await server.CallAsync("thread/resume", new
            {
                threadId, excludeTurns = true,
                initialTurnsPage = new { limit = 16, sortDirection = "desc", itemsView = "summary" }
            }, ct);
        }
        catch (CodexHistoryPageTooLargeException)
        {
            // initialTurnsPage cannot defer images. Even a single recent turn
            // can exceed the limit, so read metadata and a deferred page apart.
            return await server.CallAsync("thread/resume", new { threadId, excludeTurns = true }, ct);
        }
    }

    public static async Task<JsonNode> ReadPageAsync(ICodexMetadata server, string threadId, string? cursor, CancellationToken ct)
    {
        for (int limit = cursor is null ? CodexQueuedHistory.PageSize : 64; ; limit /= 2)
        {
            try
            {
                return await server.CallAsync("thread/turns/list",
                    new { threadId, cursor, limit, sortDirection = "desc", itemsView = "summary", deferImages = true }, ct);
            }
            catch (CodexHistoryPageTooLargeException) when (limit > 1) { }
            catch (CodexHistoryPageTooLargeException)
            {
                // Even the summary for a single turn can contain a huge prompt.
                // Recover its id and continuation cursor, then page the items.
                return await server.CallAsync("thread/turns/list",
                    new { threadId, cursor, limit = 1, sortDirection = "desc", itemsView = "notLoaded", deferImages = true }, ct);
            }
        }
    }

    // Summary turns can omit intermediate agent messages and accepted steering.
    // Preserve those and the operation timeline without retaining command output,
    // image data, or tool results that FurtherAgent never sends to controllers.
    public static async Task<JsonArray> ReadItemsAsync(ICodexMetadata server, string threadId, string turnId, CancellationToken ct)
    {
        var items = new JsonArray();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        int limit = 100;
        do
        {
            JsonNode page;
            try
            {
                page = await server.CallAsync("thread/items/list", new
                {
                    threadId, turnId, limit, cursor, sortDirection = "asc", deferImages = true,
                    deferOutput = new { commandExecution = true, mcpToolCall = true }
                }, ct);
            }
            catch (CodexHistoryPageTooLargeException) when (limit > 1)
            {
                limit /= 2;
                continue;
            }
            if (page["data"] is not JsonArray entries) throw new IOException("Codex 返回了无效的消息分页。");
            foreach (var entry in entries)
            {
                if (entry?["turnId"]?.GetValue<string>() != turnId || entry["item"] is not JsonObject item)
                    throw new IOException("Codex 消息分页与请求的轮次不符。");
                if (Compact(item) is { } display) items.Add(display);
            }
            cursor = page["nextCursor"]?.GetValue<string>();
            if (string.IsNullOrEmpty(cursor)) break;
            if (!cursors.Add(cursor)) throw new IOException("Codex 消息分页游标重复。");
        } while (true);
        return items;
    }

    internal static JsonObject? Compact(JsonObject item)
    {
        JsonObject Copy(params string[] fields)
        {
            var copy = new JsonObject();
            foreach (var key in fields.Prepend("id").Prepend("type"))
                if (item[key] is { } value) copy[key] = value.DeepClone();
            return copy;
        }
        switch (item["type"]?.GetValue<string>())
        {
            case "userMessage" or "steeringUserMessage":
                var user = Copy("clientId", "clientUserMessageId", "serverUserMessageId", "status");
                string key = item["type"]!.GetValue<string>() == "userMessage" ? "content" : "input";
                if (item[key] is JsonArray input)
                    user[key] = new JsonArray(input.OfType<JsonObject>().Where(c => c["type"]?.ToString() == "text")
                        .Select(c => c.DeepClone()).ToArray());
                return user;
            case "agentMessage": return Copy("text", "questions");
            case "commandExecution": return Copy("command", "status");
            case "mcpToolCall": return Copy("server", "tool", "status");
            case "fileChange":
                var change = Copy("status");
                if (item["changes"] is JsonArray files)
                    change["changes"] = new JsonArray(files.OfType<JsonObject>().Select(f =>
                        new JsonObject { ["kind"] = f["kind"]?.DeepClone(), ["path"] = f["path"]?.DeepClone() }).ToArray());
                return change;
            case "contextCompaction": return Copy();
            case "reasoning":
                var summary = Copy();
                summary["summary"] = "分析任务与规划步骤";
                return summary;
            case "error": return Copy("error", "message", "willRetry", "codexErrorInfo", "errorInfo", "codex_error_info");
            default: return null;
        }
    }
}
