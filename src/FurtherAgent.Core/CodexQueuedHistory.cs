using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// Native turns are ordered newest first on the wire; the shared history reader
// keeps a chronological baseline so A-side paging remains compatible.
internal sealed class CodexQueuedHistory(JsonObject thread, bool supportsPaging = true,
    string? olderCursor = null, IReadOnlySet<string>? expandedOlderTurns = null)
{
    internal const int PageSize = 16;
    internal const int DetailBatch = 64;
    internal JsonObject Thread { get; } = thread;
    internal JsonArray Turns => Thread["turns"] as JsonArray ?? [];
    internal bool HasOlder => !string.IsNullOrEmpty(olderCursor);
    internal bool NeedsDetails => Turns.Any(Summary);
    internal bool MoreDetails { get; private set; }
    internal Dictionary<string, List<ChatEntry>> Projected { get; } = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, List<ChatEntry>>? preview;
    internal IReadOnlyDictionary<string, List<ChatEntry>> Visible => preview ?? Projected;
    internal CodexSavedSession.Lifecycle Lifecycle { get; private init; } = new();
    internal IReadOnlySet<string>? ExpandedOlderTurns { get; } = expandedOlderTurns;

    internal static string TurnId(JsonNode? turn) => CodexDesktopAdapter.Text(turn?["id"] ?? turn?["turnId"]);
    private static bool Summary(JsonNode? turn) => turn?["itemsView"]?.ToString() is "summary" or "notLoaded";

    internal static async Task<CodexQueuedHistory> OpenAsync(ICodexMetadata server, string id, CancellationToken ct)
    {
        try
        {
            var metadata = await CodexSavedSession.ReadMetadataAsync(server, id, ct);
            var page = await ReadPageAsync(server, id, null, ct);
            metadata["turns"] = new JsonArray(page.Items.Reverse().Select(turn => turn?.DeepClone()).ToArray());
            return new(metadata, olderCursor: page.Older);
        }
        catch (CodexAppServerRequestException ex) when (ex.MethodNotFound)
        {
            return new(await CodexSavedSession.ReadThreadAsync(server, id, ct), false);
        }
    }

    internal async Task<CodexQueuedHistory> RefreshAsync(ICodexMetadata server, string id, CancellationToken ct)
    {
        if (!supportsPaging) return new(await CodexSavedSession.ReadThreadAsync(server, id, ct), false);
        try
        {
            var baseline = HasOlder ? await ExpandAsync(server, id, ct) : this;
            var metadata = await CodexSavedSession.ReadMetadataAsync(server, id, ct);
            var merged = await baseline.MergeAsync(server, metadata, id, ct);
            var next = new CodexQueuedHistory(merged, expandedOlderTurns: HasOlder ? baseline.ExpandedOlderTurns : null)
                { Lifecycle = Lifecycle };
            await next.HydrateAsync(server, id, this, ct);
            return next;
        }
        catch (CodexAppServerRequestException ex) when (ex.MethodNotFound)
        {
            var full = await CodexSavedSession.ReadThreadAsync(server, id, ct);
            string oldest = TurnId(Turns.FirstOrDefault());
            var older = HasOlder && oldest.Length > 0 && full["turns"] is JsonArray turns
                ? turns.TakeWhile(turn => TurnId(turn) != oldest).Select(TurnId).ToHashSet(StringComparer.Ordinal)
                : null;
            return new(full, false, expandedOlderTurns: older);
        }
    }

    // Only the initial summaries and new/unfinished turns need item pages.
    // Never ask for full native turns with inline media or tool output.
    private async Task HydrateAsync(ICodexMetadata server, string id, CodexQueuedHistory prior, CancellationToken ct)
    {
        var latest = Turns.LastOrDefault();
        var last = prior.Turns.LastOrDefault();
        long started = Environment.TickCount64;
        int olderReads = 0;
        bool unavailable = false;
        foreach (var turn in Turns.OfType<JsonObject>().Reverse())
        {
            string turnId = TurnId(turn);
            if (turnId.Length == 0) continue;
            if (turn != latest && prior.Projected.TryGetValue(turnId, out var projection))
            {
                Projected[turnId] = projection;
                continue;
            }
            if (!Summary(turn) || unavailable) continue;
            JsonArray items;
            if (turn["status"]?.ToString() == "completed" && TurnId(last) == turnId &&
                last?["status"]?.ToString() == "completed" && !Summary(last) && last["items"] is JsonArray known)
                items = known;
            else
            {
                // Keep changes in the owning desktop visible while loading older
                // pages. Publish the index promptly even on a multi-GiB thread.
                if (turn != latest)
                {
                    // Always advance at least once, even when the live turn alone
                    // exceeded the time budget. Still poll it on every pass.
                    if (olderReads >= DetailBatch || olderReads > 0 && Environment.TickCount64 - started > 1100)
                    { MoreDetails = true; continue; }
                    olderReads++;
                }
                try { items = await CodexLiveHistory.ReadItemsAsync(server, Guid.Parse(id).ToString("D"), turnId, ct); }
                catch (CodexAppServerRequestException ex) when (ex.MethodNotFound) { unavailable = true; continue; }
                catch (CodexHistoryPageTooLargeException) { items = []; }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException)
                {
                    ConnectionDiagnostics.Record("codex", "history-items-partial", error: ex);
                    unavailable = true;
                    continue;
                }
            }
            if (turn == latest)
            {
                if (items.Count == 0) continue;
                CodexLiveSession.MergeTurnItems(turn, items);
                turn["itemsView"] = "full";
                continue;
            }
            var detail = (JsonObject)turn.DeepClone();
            CodexLiveSession.MergeTurnItems(detail, items);
            var one = new JsonObject { ["turns"] = new JsonArray(detail) };
            var messages = CodexDesktopAdapter.ToView(one).Messages.Select(OperationSummary.ForTransport).ToList();
            // Empty and summary-only old turns also consumed a read. Retrying
            // them indefinitely would starve all earlier pages.
            Projected[turnId] = messages;
        }

        // Publishing every partial batch invalidates the controller's pagination
        // revision every second. Keep the first preview until the backfill is
        // complete. The current turn, its status and ownership always stay live.
        if (MoreDetails && prior.MoreDetails && TurnId(last) == TurnId(latest))
            preview = prior.Visible;
    }

    private async Task<CodexQueuedHistory> ExpandAsync(ICodexMetadata server, string id, CancellationToken ct)
    {
        var newestToOldest = new List<JsonNode?>();
        var known = Turns.Select(TurnId).ToHashSet(StringComparer.Ordinal);
        var older = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var cursor = olderCursor;
        while (!string.IsNullOrEmpty(cursor))
        {
            if (!cursors.Add(cursor)) throw new IOException("Codex 会话分页游标重复。");
            var page = await ReadPageAsync(server, id, cursor, ct);
            foreach (var turn in page.Items)
            {
                string turnId = TurnId(turn);
                if (turnId.Length == 0) throw new IOException("Codex 会话分页缺少轮次 ID。");
                if (!known.Contains(turnId) && older.Add(turnId)) newestToOldest.Add(turn);
            }
            cursor = page.Older;
        }
        var expanded = (JsonObject)Thread.DeepClone();
        expanded["turns"] = new JsonArray(newestToOldest.AsEnumerable().Reverse().Concat(Turns)
            .Select(turn => turn?.DeepClone()).ToArray());
        return new(expanded, expandedOlderTurns: older);
    }

    private async Task<JsonObject> MergeAsync(ICodexMetadata server, JsonObject metadata, string id, CancellationToken ct)
    {
        var existing = Turns;
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < existing.Count; i++)
        {
            string turnId = TurnId(existing[i]);
            if (turnId.Length == 0 || !indexes.TryAdd(turnId, i))
                return await CodexSavedSession.ReadThreadAsync(server, id, ct);
        }

        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var received = new List<JsonNode?>();
        var receivedIds = new HashSet<string>(StringComparer.Ordinal);
        int prefixLength = 0;
        while (true)
        {
            var page = await ReadPageAsync(server, id, cursor, ct);
            bool overlapping = false;
            foreach (var item in page.Items)
            {
                string turnId = TurnId(item);
                if (turnId.Length == 0) return await CodexSavedSession.ReadThreadAsync(server, id, ct);
                if (!receivedIds.Add(turnId)) continue;
                if (indexes.TryGetValue(turnId, out int index))
                {
                    prefixLength = index;
                    overlapping = true;
                }
                received.Add(item);
            }

            cursor = page.Older;
            if (overlapping)
            {
                // A cursor can stop inside the resident prefix. Keep that prefix and
                // replace its entire overlapping tail from Codex's newest snapshot.
                while (received.Count > 0 && !indexes.ContainsKey(TurnId(received[^1])))
                    received.RemoveAt(received.Count - 1);
                break;
            }
            if (string.IsNullOrEmpty(cursor)) break;
            if (!cursors.Add(cursor)) throw new IOException("Codex 会话分页游标重复。");
        }
        var turns = new JsonArray();
        foreach (var turn in existing.Take(prefixLength)) turns.Add(turn?.DeepClone());
        for (int i = received.Count - 1; i >= 0; i--) turns.Add(received[i]?.DeepClone());
        metadata["turns"] = turns;
        return metadata;
    }

    private static async Task<(JsonArray Items, string? Older)> ReadPageAsync(ICodexMetadata server, string id, string? cursor, CancellationToken ct)
    {
        var page = await CodexLiveHistory.ReadPageAsync(server, Guid.Parse(id).ToString("D"), cursor, ct);
        if (page["data"] is not JsonArray items) throw new IOException("Codex 返回了无效的会话分页。");
        return (items, page["nextCursor"]?.GetValue<string>());
    }
}
