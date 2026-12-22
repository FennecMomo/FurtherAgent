using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FurtherAgent.Core;

// Connection-local baseline. Every new connection starts with a full snapshot.
public sealed record SessionTextAppend(int Length, string Text);
public sealed record SessionUpdate(long Revision, long BaseRevision, int Keep, SessionView View,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SessionTextAppend? Append = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReuseOutputFiles = false);
public sealed class SessionSyncEncoder(bool textDeltas = false)
{
    internal const int ProtocolVersion = 3;
    private bool fileDeltas;
    private SessionView? previous;
    private string? fingerprint;
    private long revision;
    // An attach response is outside the notification stream. The decoder still
    // remembers its last revision, but the next push must be a fresh baseline.
    internal void ResetBaseline(bool? useTextDeltas = null, bool? useFileDeltas = null)
    {
        previous = null; fingerprint = null;
        if (useTextDeltas.HasValue) textDeltas = useTextDeltas.Value;
        if (useFileDeltas.HasValue) fileDeltas = useFileDeltas.Value;
    }
    public SessionUpdate? Encode(SessionView view)
    {
        string next = Json.Node(view).ToJsonString();
        if (next == fingerprint) return null;
        int keep = 0;
        bool reset = previous?.Id != view.Id;
        if (!reset)
            while (keep < previous!.Messages.Count && keep < view.Messages.Count && SameEntry(previous.Messages[keep], view.Messages[keep])) keep++;
        SessionTextAppend? append = null;
        if (textDeltas && !reset && keep < previous!.Messages.Count && keep < view.Messages.Count)
        {
            var before = previous.Messages[keep];
            var after = view.Messages[keep];
            if (before.Role == after.Role && before.Detail == after.Detail && before.Operations is null && after.Operations is null &&
                after.Text.Length > before.Text.Length && after.Text.StartsWith(before.Text, StringComparison.Ordinal) &&
                !SplitsSurrogate(before.Text, after.Text[before.Text.Length..]))
            {
                var candidate = new SessionTextAppend(before.Text.Length, after.Text[before.Text.Length..]);
                // Compare the removed message with its replacement envelope, leaving a margin for Keep/comma changes.
                if (JsonSerializer.SerializeToUtf8Bytes(candidate, Json.Options).Length + 16 <
                    JsonSerializer.SerializeToUtf8Bytes(after, Json.Options).Length)
                { append = candidate; keep++; }
            }
        }
        long baseline = reset ? 0 : revision;
        // A long thread may carry a file index larger than all its visible
        // messages. Only v3 peers can reuse it, and only on this exact baseline.
        bool reuseFiles = fileDeltas && !reset && view.OutputFiles is { Count: > 0 } files &&
            previous!.OutputFiles is { } priorFiles && files.SequenceEqual(priorFiles);
        previous = view with { Messages = view.Messages.ToList(), OutputFiles = view.OutputFiles?.ToList() };
        fingerprint = next;
        return new(++revision, baseline, keep, view with { Messages = view.Messages.Skip(keep).ToList(),
            OutputFiles = reuseFiles ? null : view.OutputFiles }, append, reuseFiles);
    }

    // Grouping creates fresh lists on each projection. Record equality alone
    // would resend an unchanged group and every following message on each delta.
    private static bool SameEntry(ChatEntry before, ChatEntry after) =>
        before == after || (before.Operations is { } left && after.Operations is { } right &&
            before.Role == after.Role && before.Text == after.Text && before.Detail == after.Detail &&
            left.SequenceEqual(right));

    internal static bool SplitsSurrogate(string prefix, string suffix) => prefix.Length > 0 && suffix.Length > 0 &&
        char.IsHighSurrogate(prefix[^1]) && char.IsLowSurrogate(suffix[0]);
}
public sealed class SessionSyncDecoder
{
    private SessionView? previous;
    private long revision;
    public SessionView Apply(SessionUpdate update)
    {
        if (update.Revision <= revision || update.Keep < 0 ||
            (update.BaseRevision == 0 ? update.Keep != 0 :
                update.BaseRevision != revision || previous?.Id != update.View.Id || update.Keep > previous.Messages.Count))
            throw new IOException($"会话增量基线不匹配（本地 {revision}，远端 {update.BaseRevision}→{update.Revision}，保留 {update.Keep}/{previous?.Messages.Count ?? 0}），请重新连接读取完整历史；不会重发操作。");
        if (update.ReuseOutputFiles && (update.BaseRevision == 0 || previous?.OutputFiles is not { Count: > 0 } ||
            update.View.OutputFiles is not null))
            throw new IOException("会话文件列表的增量基线不匹配。");
        var messages = update.BaseRevision == 0 ? new List<ChatEntry>() : previous!.Messages.Take(update.Keep).ToList();
        if (update.Append is { } append)
        {
            if (update.BaseRevision == 0 || messages.Count == 0 || append.Length < 0 || string.IsNullOrEmpty(append.Text) ||
                messages[^1].Text.Length != append.Length || messages[^1].Operations is not null ||
                SessionSyncEncoder.SplitsSurrogate(messages[^1].Text, append.Text))
                throw new IOException("文本增量基线不匹配，请重新连接读取完整历史；不会重发操作。");
            messages[^1] = messages[^1] with { Text = messages[^1].Text + append.Text };
        }
        messages.AddRange(update.View.Messages);
        previous = update.View with { Messages = messages,
            OutputFiles = update.ReuseOutputFiles ? previous!.OutputFiles : update.View.OutputFiles };
        revision = update.Revision;
        return previous;
    }
}

internal sealed class SessionUpdateReader(RpcPeer peer)
{
    private readonly SessionSyncDecoder decoder = new();
    private int requesting;

    internal SessionView? Read(JsonNode? node)
    {
        try
        {
            var update = Json.Read<SessionUpdate>(node) ?? throw new IOException("缺少会话增量。");
            if (update.View?.Messages is null || update.View.Prompts is null || string.IsNullOrEmpty(update.View.Id) ||
                update.View.Messages.Any(m => m?.Text is null || m.Role is null) || update.View.Prompts.Any(p => p is null))
                throw new IOException("会话快照不完整。");
            return decoder.Apply(update);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or ArgumentException)
        {
            ConnectionDiagnostics.Record("sync", "invalid-delta", error: ex);
            if (Interlocked.Exchange(ref requesting, 1) == 0) _ = RequestBaselineAsync();
            return null;
        }
    }

    private async Task RequestBaselineAsync()
    {
        try { await peer.CallAsync("session-resync", null); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { ConnectionDiagnostics.Record("sync", "resync-failed", error: ex); }
        finally { Volatile.Write(ref requesting, 0); }
    }
}
